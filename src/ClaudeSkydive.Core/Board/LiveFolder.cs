using System.Text.Json;
using System.Threading.Channels;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Board;

/// <summary>
/// The shared desk on disk. Everything that happens is written here as it happens, and brains can
/// post work by dropping files in, using nothing but ordinary file tools:
///   state.md           what is going on right now (rewritten continuously)
///   events.jsonl       the timeline, appended
///   jobs/inbox/        drop a job (or an array of jobs) as .json here (write *.tmp, then rename); picked up at once
///   jobs/accepted/     inbox files that were queued
///   jobs/rejected/     inbox files that were not, with a .error.txt saying why
///   jobs/results/      one .json per finished job
///   clips/             the latest looks (image + .json layout)
///   routines/          saved routines (playbooks that worked, with {{placeholders}})
///   learning/decisions.jsonl   every decision the model made and how the job ended
/// Coordinates in files are physical screen pixels.
/// </summary>
public sealed class LiveFolder : IDisposable
{
    public const long MaxEventsBytes = 20_000_000;
    public const int KeepClips = 100;
    /// <summary>How long an inbox file must be unchanged before it is read (write to .tmp and rename to skip the wait).</summary>
    public static readonly TimeSpan QuietPeriod = TimeSpan.FromMilliseconds(150);

    private readonly PerceptionHub _eyes;
    private readonly BoardScheduler _board;
    private readonly Func<string> _summary;
    private readonly Channel<string> _eventLines = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly Channel<string> _learning = Channel.CreateUnbounded<string>(new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _cts = new();
    private readonly FileSystemWatcher? _watcher;
    private readonly Task _writer, _scanner, _stateLoop, _learner;
    private readonly SemaphoreSlim _scanNow = new(0);
    private readonly object _scanGate = new();
    private int _stateDirty = 1;
    private long _clipSeq;

    public string Root { get; }
    public string Inbox => Path.Combine(Root, "jobs", "inbox");

    public LiveFolder(string root, PerceptionHub eyes, BoardScheduler board, Func<string> summary)
    {
        Root = Path.GetFullPath(root);
        _eyes = eyes;
        _board = board;
        _summary = summary;
        foreach (var d in new[] { Inbox, Dir("jobs", "accepted"), Dir("jobs", "rejected"), Dir("jobs", "results"), Dir("clips") })
            Directory.CreateDirectory(d);

        eyes.EventAdded += OnEvent;
        board.Changed += OnJob;
        board.Decided += OnDecided;
        Directory.CreateDirectory(Dir("learning"));
        try
        {
            _watcher = new FileSystemWatcher(Inbox, "*.json") { EnableRaisingEvents = true, NotifyFilter = NotifyFilters.FileName | NotifyFilters.LastWrite };
            _watcher.Created += (_, _) => _scanNow.Release();
            _watcher.Renamed += (_, _) => _scanNow.Release();
            _watcher.Changed += (_, _) => _scanNow.Release();
        }
        catch { _watcher = null; /* the periodic scan still picks files up */ }

        _writer = Task.Run(WriteEvents);
        _learner = Task.Run(() => Append(_learning, Dir("learning", "decisions.jsonl")));
        _scanner = Task.Run(ScanLoop);
        _stateLoop = Task.Run(StateLoop);
    }

    private string Dir(params string[] parts) => Path.Combine(new[] { Root }.Concat(parts).ToArray());

    private void OnEvent(PerceptionEvent e)
    {
        _eventLines.Writer.TryWrite(Json.Serialize(e));
        Interlocked.Exchange(ref _stateDirty, 1);
    }

    /// <summary>
    /// The learning log: what the decision model was asked, what it chose, and (on a separate line, when
    /// the job ends) how it turned out. Rows a brain resolved, or that ended done, are training data
    /// for fine-tuning the model on this PC's own work.
    /// </summary>
    private void OnDecided(string job, DecisionRequest request, Decision d)
    {
        var line = JsonSerializer.Serialize(new
        {
            at = DateTime.UtcNow, job, state = request.State, options = request.Options.Select(o => new { name = o.Name, description = o.Description }),
            choice = d.Choice, confidence = Math.Round(d.Confidence, 4), probabilities = d.Probabilities, engine = d.Engine,
        }, Json.Options);
        _learning.Writer.TryWrite(line);
    }

    private void OnJob(JobStatus s)
    {
        Interlocked.Exchange(ref _stateDirty, 1);
        if (!s.Final) return;
        if (s.DecidedBy is not null)
            _learning.Writer.TryWrite(JsonSerializer.Serialize(new { at = DateTime.UtcNow, job = s.Id, outcome = s.State, chosen = s.Chosen, detail = s.Detail }, Json.Options));
        try { AtomicWrite(Dir("jobs", "results", Safe(s.Id) + ".json"), JsonSerializer.Serialize(s, Json.Options)); }
        catch { /* best effort: the board itself is the source of truth */ }
    }

    // ------------------------------------------------------------------ inbox

    private async Task ScanLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { await _scanNow.WaitAsync(TimeSpan.FromMilliseconds(500), _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            ScanInbox();
        }
    }

    /// <summary>Queue every job file in the inbox (oldest first). Public so tests and callers can force a pass.</summary>
    public void ScanInbox()
    {
        // One scan at a time: the watcher and a forced pass must never both take the same file.
        lock (_scanGate) ScanInboxLocked();
    }

    private void ScanInboxLocked()
    {
        IEnumerable<FileInfo> files;
        try { files = new DirectoryInfo(Inbox).GetFiles("*.json").OrderBy(f => f.LastWriteTimeUtc).ThenBy(f => f.Name).ToList(); }
        catch { return; }
        foreach (var f in files)
        {
            string text;
            if (!f.Exists) continue;
            // A file still being written must not be read half-done: wait until it has been quiet briefly.
            if (DateTime.UtcNow - f.LastWriteTimeUtc < QuietPeriod)
            {
                _ = Task.Delay(QuietPeriod).ContinueWith(_ => { try { _scanNow.Release(); } catch (ObjectDisposedException) { } });
                continue;
            }
            try { text = File.ReadAllText(f.FullName); }
            catch (IOException) { continue; } // still being written: next pass
            if (string.IsNullOrWhiteSpace(text)) continue;
            try
            {
                var jobs = text.TrimStart().StartsWith('[')
                    ? Json.Deserialize<List<JobSpec>>(text)
                    : new List<JobSpec> { Json.Deserialize<JobSpec>(text) };
                var ids = _board.Post(jobs);
                Move(f, Dir("jobs", "accepted", f.Name));
                _eyes.Add(PerceptionEvent.Note, $"inbox file {f.Name} queued as {string.Join(", ", ids)}");
            }
            catch (Exception ex) when (ex is JsonException or GestureException or NotSupportedException)
            {
                var target = Dir("jobs", "rejected", f.Name);
                Move(f, target);
                try { File.WriteAllText(target + ".error.txt", ex.Message); } catch { }
                _eyes.Add(PerceptionEvent.Note, $"inbox file {f.Name} rejected: {ex.Message}");
            }
        }
    }

    private static void Move(FileInfo f, string target)
    {
        try { File.Move(f.FullName, target, overwrite: true); }
        catch { try { f.Delete(); } catch { } }
    }

    // ------------------------------------------------------------------ outputs

    private async Task WriteEvents()
    {
        var path = Dir("events.jsonl");
        try
        {
            while (await _eventLines.Reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                var batch = new List<string>();
                while (_eventLines.Reader.TryRead(out var line)) batch.Add(line);
                try
                {
                    if (File.Exists(path) && new FileInfo(path).Length > MaxEventsBytes) File.Move(path, path + ".1", overwrite: true);
                    await File.AppendAllLinesAsync(path, batch, _cts.Token).ConfigureAwait(false);
                }
                catch (IOException) { /* next batch */ }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task Append(Channel<string> lines, string path)
    {
        try
        {
            while (await lines.Reader.WaitToReadAsync(_cts.Token).ConfigureAwait(false))
            {
                var batch = new List<string>();
                while (lines.Reader.TryRead(out var line)) batch.Add(line);
                try { await File.AppendAllLinesAsync(path, batch, _cts.Token).ConfigureAwait(false); }
                catch (IOException) { }
            }
        }
        catch (OperationCanceledException) { }
    }

    private async Task StateLoop()
    {
        while (!_cts.IsCancellationRequested)
        {
            try { await Task.Delay(250, _cts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (Interlocked.Exchange(ref _stateDirty, 0) == 0) continue;
            try { AtomicWrite(Dir("state.md"), _summary()); } catch { Interlocked.Exchange(ref _stateDirty, 1); }
        }
    }

    /// <summary>Save a look's image and layout; returns the image path.</summary>
    public string WriteClip(byte[] image, string extension, object meta)
    {
        var n = Interlocked.Increment(ref _clipSeq);
        var stamp = $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{n:D4}";
        var imagePath = Dir("clips", stamp + extension);
        File.WriteAllBytes(imagePath, image);
        File.WriteAllText(Dir("clips", stamp + ".json"), JsonSerializer.Serialize(meta, Json.Options));
        try
        {
            foreach (var old in new DirectoryInfo(Dir("clips")).GetFiles().OrderByDescending(f => f.Name).Skip(KeepClips * 2))
                old.Delete();
        }
        catch { }
        return imagePath;
    }

    private static void AtomicWrite(string path, string text)
    {
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, text);
        File.Move(tmp, path, overwrite: true);
    }

    private static string Safe(string id) => string.Concat(id.Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '_'));

    public void Dispose()
    {
        _eyes.EventAdded -= OnEvent;
        _board.Changed -= OnJob;
        _board.Decided -= OnDecided;
        _learning.Writer.TryComplete();
        _cts.Cancel();
        _eventLines.Writer.TryComplete();
        _watcher?.Dispose();
        try { Task.WaitAll(new[] { _writer, _scanner, _stateLoop, _learner }, TimeSpan.FromSeconds(2)); } catch { }
    }
}
