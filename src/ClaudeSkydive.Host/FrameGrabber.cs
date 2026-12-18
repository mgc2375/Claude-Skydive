using System.Diagnostics;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Host;

/// <summary>The eyes' camera: a small copy of the whole desktop many times a second, fed to the perception hub.</summary>
public sealed class FrameGrabber : IDisposable
{
    private readonly PerceptionHub _hub;
    private readonly IPlatform _platform;
    private readonly int _fps, _maxWidth;
    private readonly Thread _thread;
    private volatile bool _stop;
    private long _seq;
    private readonly Func<bool> _wanted;

    public FrameGrabber(PerceptionHub hub, IPlatform platform, int fps, int maxWidth = 960, Func<bool>? wanted = null)
    {
        _hub = hub;
        _platform = platform;
        _fps = Math.Clamp(fps, 1, 60);
        _maxWidth = maxWidth;
        _wanted = wanted ?? (() => true);
        _thread = new Thread(Run) { IsBackground = true, Name = "claude-skydive eyes", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    public double LastGrabMs { get; private set; }

    private void Run()
    {
        var period = TimeSpan.FromSeconds(1.0 / _fps);
        var sw = Stopwatch.StartNew();
        while (!_stop)
        {
            // Nobody looking: a screenshot is dear (it goes through several system services), so take none.
            if (!_wanted()) { _hub.FellAsleep(); Thread.Sleep(50); continue; }
            var start = sw.Elapsed;
            try
            {
                var frame = _platform.GrabFrame(Interlocked.Increment(ref _seq), _maxWidth);
                if (frame is not null) _hub.AddFrame(frame);
                _hub.Tick();
            }
            catch (Exception ex) { Log.Error($"frame grab: {ex.Message}"); Thread.Sleep(500); }
            LastGrabMs = (sw.Elapsed - start).TotalMilliseconds;
            var rest = period - (sw.Elapsed - start);
            if (rest > TimeSpan.Zero) Thread.Sleep(rest);
        }
    }

    public void Dispose()
    {
        _stop = true;
        _thread.Join(TimeSpan.FromSeconds(2));
    }
}
