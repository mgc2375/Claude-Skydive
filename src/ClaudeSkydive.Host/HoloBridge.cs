using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClaudeSkydive.Gestures;
using ClaudeSkydive.Perception;

namespace ClaudeSkydive.Host;

/// <summary>
/// Holo mode, on the machine running Revit: passes the hologram messages (docs/holo.md) between the
/// gesture link from the Mac and the Revit add-in on this machine (loopback only, with the secret from
/// revit.json). It adds nothing of its own, except:
/// <list type="bullet">
/// <item>It tells the brains what the user picked in the hologram, by name and element id.</item>
/// <item>It stops the stream when the Mac goes away.</item>
/// </list>
/// </summary>
public sealed class HoloBridge : IDisposable
{
    /// <summary>The link's frames are capped at 64 KB; holo messages are meant to stay under 48 KB.</summary>
    public const int MaxMessage = 60 * 1024;

    private readonly PerceptionHub? _eyes;
    private readonly Func<string> _revitFile;
    private readonly object _gate = new();
    private readonly Dictionary<long, string> _names = new();
    private GestureLink.Channel? _mac;
    private TcpClient? _revit;
    private StreamWriter? _toRevit;
    private readonly SemaphoreSlim _revitLock = new(1, 1);
    private bool _on;
    public event Action<string>? Said;

    public HoloBridge(PerceptionHub? eyes, Func<string>? revitFile = null)
    {
        _eyes = eyes;
        _revitFile = revitFile ?? (() => Path.Combine(DaemonInfo.Directory, "revit.json"));
    }

    public static bool IsHolo(JsonNode m) => m["t"]?.GetValue<string>() is { } t && t.StartsWith("holo", StringComparison.Ordinal);

    /// <summary>A paired Mac connected or left.</summary>
    public void OnChannel(GestureLink.Channel ch, bool up)
    {
        lock (_gate)
        {
            if (up) { _mac = ch; return; }
            if (!ReferenceEquals(_mac, ch)) return;
            _mac = null;
        }
        if (_on) _ = ToRevit(new JsonObject { ["t"] = "holo", ["on"] = false }); // nobody is looking any more
        _on = false;
    }

    /// <summary>A non-gesture message from the Mac.</summary>
    public async Task OnMac(string device, JsonNode m, GestureLink.Channel ch)
    {
        if (!IsHolo(m)) return;
        lock (_gate) _mac = ch;
        switch (m["t"]!.GetValue<string>())
        {
            case "holo":
                _on = m["on"]?.GetValue<bool>() ?? false;
                Said?.Invoke(_on ? $"{device} switched to holo: sending Revit's 3D view" : $"{device} left holo");
                break;
            case "holo-select":
                var ids = (m["ids"]?.AsArray() ?? new JsonArray()).Select(n => n?.GetValue<long>() ?? 0).Where(i => i != 0).ToList();
                string Name(long id) { lock (_gate) return _names.TryGetValue(id, out var n) ? $"{n} (element {id})" : $"element {id}"; }
                if (ids.Count > 0)
                    _eyes?.Add(PerceptionEvent.Pointing, $"the user picked {string.Join(", ", ids.Select(Name))} in the Revit model hologram: that is what they mean");
                break;
        }
        if (!await ToRevit(m).ConfigureAwait(false))
            await ToMac(new JsonObject { ["t"] = "holo-error", ["msg"] = "Revit's holo add-in is not running on the office PC (no revit.json, or it does not answer)." }).ConfigureAwait(false);
    }

    private async Task<bool> ToRevit(JsonNode m)
    {
        await _revitLock.WaitAsync().ConfigureAwait(false);
        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (_toRevit is null && !await ConnectRevit().ConfigureAwait(false)) return false;
                try
                {
                    await _toRevit!.WriteLineAsync(m.ToJsonString()).ConfigureAwait(false);
                    await _toRevit.FlushAsync().ConfigureAwait(false);
                    return true;
                }
                catch (Exception ex) when (ex is IOException or ObjectDisposedException or SocketException) { DropRevit(); }
            }
            return false;
        }
        finally { _revitLock.Release(); }
    }

    private async Task<bool> ConnectRevit()
    {
        JsonNode? info;
        try { info = JsonNode.Parse(await File.ReadAllTextAsync(_revitFile()).ConfigureAwait(false)); }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return false; }
        var port = info?["port"]?.GetValue<int>() ?? 0;
        var secret = info?["secret"]?.GetValue<string>();
        if (port is <= 0 or > 65535 || string.IsNullOrEmpty(secret)) return false;
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await tcp.ConnectAsync(System.Net.IPAddress.Loopback, port, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { tcp.Dispose(); return false; }
        var stream = tcp.GetStream();
        var writer = new StreamWriter(stream, new UTF8Encoding(false)) { NewLine = "\n" };
        await writer.WriteLineAsync(new JsonObject { ["t"] = "auth", ["secret"] = secret }.ToJsonString()).ConfigureAwait(false);
        await writer.FlushAsync().ConfigureAwait(false);
        _revit = tcp;
        _toRevit = writer;
        _ = Task.Run(() => ReadRevit(tcp, stream));
        Said?.Invoke("connected to Revit's holo add-in");
        return true;
    }

    private async Task ReadRevit(TcpClient tcp, NetworkStream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8);
        try
        {
            while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.Length > MaxMessage) { Said?.Invoke($"dropped an oversized holo message ({line.Length} bytes)"); continue; }
                JsonNode? m;
                try { m = JsonNode.Parse(line); } catch (JsonException) { continue; }
                if (m is null || !IsHolo(m)) continue;
                Remember(m);
                await ToMac(m).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException) { }
        finally
        {
            await _revitLock.WaitAsync().ConfigureAwait(false);
            try { if (ReferenceEquals(_revit, tcp)) DropRevit(); } finally { _revitLock.Release(); }
            Said?.Invoke("Revit's holo add-in went away");
        }
    }

    /// <summary>Element names, so a pick reads as "Single-Flush door (element 123)" to the brains.</summary>
    private void Remember(JsonNode m)
    {
        var t = m["t"]?.GetValue<string>();
        if (t == "holo-begin") lock (_gate) _names.Clear();
        if (t != "holo-meta") return;
        var id = m["id"]?.GetValue<long>() ?? 0;
        var name = string.Join(" ", new[] { m["cat"]?.GetValue<string>(), m["name"]?.GetValue<string>() }.Where(s => !string.IsNullOrWhiteSpace(s)));
        if (m["level"]?.GetValue<string>() is { Length: > 0 } level) name += $" on {level}";
        lock (_gate) _names[id] = name;
    }

    private async Task ToMac(JsonNode m)
    {
        GestureLink.Channel? ch;
        lock (_gate) ch = _mac;
        if (ch is null) return;
        try { await ch.SendAsync(m, CancellationToken.None).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or CryptographicException or System.Net.WebSockets.WebSocketException) { }
    }

    private void DropRevit()
    {
        try { _toRevit?.Dispose(); } catch { }
        _revit?.Dispose();
        _toRevit = null;
        _revit = null;
    }

    public void Dispose() => DropRevit();
}
