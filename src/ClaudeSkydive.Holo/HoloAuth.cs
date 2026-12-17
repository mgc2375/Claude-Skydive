using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ClaudeSkydive.Holo;

/// <summary>The add-in's secret and the check of skydived's first line.</summary>
public static class HoloAuth
{
    /// <summary>32 random bytes, base64.</summary>
    public static string NewSecret()
    {
        var b = new byte[32];
        using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(b);
        return Convert.ToBase64String(b);
    }

    /// <summary>
    /// True only if <paramref name="line"/> is exactly a <c>{"t":"auth","secret":"..."}</c> message whose
    /// secret equals <paramref name="expectedSecret"/>. The secrets are compared through SHA-256 in
    /// constant time, so neither their content nor their length leaks through timing.
    /// </summary>
    public static bool CheckLine(string? line, string expectedSecret)
    {
        if (line is null || string.IsNullOrEmpty(expectedSecret)) return false;
        if (Encoding.UTF8.GetByteCount(line) > HoloLimits.MaxAuthLineBytes) return false;
        HoloMessage? m;
        try { m = HoloMessage.Parse(line); }
        catch (HoloFormatException) { return false; }
        return m is HoloAuthMessage a && SecretsEqual(a.Secret, expectedSecret);
    }

    /// <summary>Constant-time comparison of two secrets.</summary>
    public static bool SecretsEqual(string given, string expected)
    {
        byte[] x, y;
        using (var sha = SHA256.Create())
        {
            x = sha.ComputeHash(Encoding.UTF8.GetBytes(given ?? ""));
            y = sha.ComputeHash(Encoding.UTF8.GetBytes(expected ?? ""));
        }
        var diff = 0;
        for (var k = 0; k < x.Length; k++) diff |= x[k] ^ y[k];
        return diff == 0;
    }
}

/// <summary>
/// Splits a byte stream into newline-delimited UTF-8 lines ("\n" or "\r\n"), refusing any line longer
/// than the limit (the connection should then end).
/// </summary>
public sealed class HoloLineReader
{
    private readonly MemoryStream _partial = new();

    public HoloLineReader(int maxLineBytes = HoloLimits.MaxLineBytes) => MaxLineBytes = maxLineBytes;

    public int MaxLineBytes { get; set; }

    /// <summary>The complete lines in this chunk (empty lines are skipped).</summary>
    public List<string> Push(byte[] buffer, int offset, int count)
    {
        var lines = new List<string>();
        var start = offset;
        var end = offset + count;
        for (var k = offset; k < end; k++)
        {
            if (buffer[k] != (byte)'\n') continue;
            _partial.Write(buffer, start, k - start);
            Check();
            var bytes = _partial.ToArray();
            _partial.SetLength(0);
            var n = bytes.Length;
            if (n > 0 && bytes[n - 1] == (byte)'\r') n--;
            if (n > 0) lines.Add(Encoding.UTF8.GetString(bytes, 0, n));
            start = k + 1;
        }
        _partial.Write(buffer, start, end - start);
        Check();
        return lines;
    }

    private void Check()
    {
        if (_partial.Length > MaxLineBytes)
            throw new HoloFormatException(string.Format(CultureInfo.InvariantCulture, "a line is longer than {0} bytes", MaxLineBytes));
    }
}

/// <summary>revit.json: where the add-in listens and its secret.</summary>
public sealed class HoloEndpoint
{
    public HoloEndpoint(int port, string secret, int pid) { Port = port; Secret = secret; Pid = pid; }
    public int Port { get; }
    public string Secret { get; }
    public int Pid { get; }

    public string ToJson() => new JsonWriter().Begin().Prop("port", Port).Prop("secret", Secret).Prop("pid", Pid).End();

    public static HoloEndpoint Parse(string json)
    {
        if (JsonReader.Parse(json) is not Dictionary<string, object?> o) throw new HoloFormatException("revit.json must be an object");
        var port = o.TryGetValue("port", out var p) && p is JsonNumber pn ? (int)pn.AsLong() : throw new HoloFormatException("revit.json has no port");
        var secret = o.TryGetValue("secret", out var s) && s is string ss ? ss : throw new HoloFormatException("revit.json has no secret");
        var pid = o.TryGetValue("pid", out var d) && d is JsonNumber dn ? (int)dn.AsLong() : 0;
        return new HoloEndpoint(port, secret, pid);
    }

    /// <summary>Writes the file through a temporary file, so a reader never sees half of it.</summary>
    public void Write(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        var tmp = path + ".tmp";
        File.WriteAllText(tmp, ToJson(), new UTF8Encoding(false));
        if (File.Exists(path)) File.Replace(tmp, path, null);
        else File.Move(tmp, path);
    }

    public static HoloEndpoint Read(string path) => Parse(File.ReadAllText(path));
}
