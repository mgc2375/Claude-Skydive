namespace ClaudeSkydive.Voice;

/// <summary>Speech audio as the models take it: 16 kHz, mono, 16-bit.</summary>
public static class Pcm
{
    public const int Rate = 16000;
    public static int Samples(int ms) => Rate * ms / 1000;
    public static double Seconds(int samples) => samples / (double)Rate;

    /// <summary>A WAV file around the samples.</summary>
    public static byte[] Wav(ReadOnlySpan<short> samples)
    {
        var data = samples.Length * 2;
        var b = new byte[44 + data];
        var s = b.AsSpan();
        "RIFF"u8.CopyTo(s);
        BitConverter.TryWriteBytes(s[4..], 36 + data);
        "WAVEfmt "u8.CopyTo(s[8..]);
        BitConverter.TryWriteBytes(s[16..], 16);
        BitConverter.TryWriteBytes(s[20..], (short)1);     // PCM
        BitConverter.TryWriteBytes(s[22..], (short)1);     // mono
        BitConverter.TryWriteBytes(s[24..], Rate);
        BitConverter.TryWriteBytes(s[28..], Rate * 2);
        BitConverter.TryWriteBytes(s[32..], (short)2);
        BitConverter.TryWriteBytes(s[34..], (short)16);
        "data"u8.CopyTo(s[36..]);
        BitConverter.TryWriteBytes(s[40..], data);
        for (var i = 0; i < samples.Length; i++) BitConverter.TryWriteBytes(s[(44 + i * 2)..], samples[i]);
        return b;
    }

    /// <summary>The samples of a 16 kHz mono 16-bit WAV (the first "data" chunk).</summary>
    public static short[] FromWav(byte[] wav)
    {
        var i = 12;
        while (i + 8 <= wav.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(wav, i, 4);
            var len = BitConverter.ToInt32(wav, i + 4);
            if (id == "data")
            {
                len = Math.Min(len, wav.Length - i - 8);
                var o = new short[len / 2];
                Buffer.BlockCopy(wav, i + 8, o, 0, o.Length * 2);
                return o;
            }
            i += 8 + len + (len & 1);
        }
        throw new FormatException("no audio in that WAV");
    }

    public static byte[] Bytes(ReadOnlySpan<short> samples)
    {
        var b = new byte[samples.Length * 2];
        for (var i = 0; i < samples.Length; i++) BitConverter.TryWriteBytes(b.AsSpan(i * 2), samples[i]);
        return b;
    }

    /// <summary>Any microphone's float samples (interleaved channels, any rate) to 16 kHz mono 16-bit.</summary>
    public sealed class Converter
    {
        private readonly int _rate, _channels;
        private double _pos; // where the next output sample falls, in input samples from the start of the next block
        private float _last;
        public Converter(int rate, int channels) { _rate = rate; _channels = Math.Max(1, channels); }

        public short[] Convert(ReadOnlySpan<float> interleaved)
        {
            var frames = interleaved.Length / _channels;
            if (frames == 0) return Array.Empty<short>();
            var mono = new float[frames];
            for (var f = 0; f < frames; f++)
            {
                float sum = 0;
                for (var c = 0; c < _channels; c++) sum += interleaved[f * _channels + c];
                mono[f] = sum / _channels;
            }
            if (_rate == Rate) { _last = mono[^1]; return mono.Select(ToShort).ToArray(); }
            var step = (double)_rate / Rate;
            var output = new List<short>((int)(frames / step) + 2);
            // Downsampling: average the input span each output sample covers (a box filter keeps speech clean);
            // upsampling: linear between neighbours.
            while (step > 1 ? _pos < frames : _pos <= frames - 1)
            {
                float v;
                if (step > 1)
                {
                    int a = (int)Math.Floor(_pos), b = Math.Min(frames, (int)Math.Floor(_pos + step));
                    if (b <= a) b = Math.Min(frames, a + 1);
                    float s = 0;
                    for (var k = Math.Max(0, a); k < b; k++) s += mono[k];
                    v = s / Math.Max(1, b - Math.Max(0, a));
                }
                else
                {
                    // Position -1 is the previous block's last sample.
                    var i = (int)Math.Floor(_pos);
                    var t = (float)(_pos - i);
                    var x0 = i < 0 ? _last : mono[i];
                    var x1 = mono[Math.Min(i + 1, frames - 1)];
                    v = x0 + (x1 - x0) * t;
                }
                output.Add(ToShort(v));
                _pos += step;
            }
            _pos -= frames;
            _last = mono[^1];
            return output.ToArray();
        }

        private static short ToShort(float v) => (short)Math.Clamp((int)Math.Round(v * 32767f), short.MinValue, short.MaxValue);
    }

    /// <summary>Loudness of a stretch (root mean square, 0..32768).</summary>
    public static double Rms(ReadOnlySpan<short> s)
    {
        if (s.Length == 0) return 0;
        double sum = 0;
        foreach (var v in s) sum += (double)v * v;
        return Math.Sqrt(sum / s.Length);
    }

    /// <summary>
    /// The middle of the last pause (at least minMs below the quiet level) that ends between from and to, or -1.
    /// Speech settled up to a real pause never has a word cut in two.
    /// </summary>
    public static int LastPause(ReadOnlySpan<short> s, int from, int to, int minMs = 350, double quiet = 250)
    {
        var win = Samples(50);
        var need = Math.Max(1, minMs / 50);
        from = Math.Clamp(from, 0, s.Length);
        to = Math.Clamp(to, from, s.Length);
        var run = 0;
        for (var end = to - win; end >= from; end -= win)
        {
            if (Rms(s.Slice(end, win)) < quiet) { if (++run >= need) return end + run * win / 2; }
            else if (run >= need) break;
            else run = 0;
        }
        return run >= need ? from + run * win / 2 : -1;
    }

    /// <summary>The quietest 100 ms between from and to (sample indexes): the place to split speech.</summary>
    public static int QuietestPoint(ReadOnlySpan<short> s, int from, int to)
    {
        var win = Samples(100);
        from = Math.Clamp(from, 0, s.Length);
        to = Math.Clamp(to, from, s.Length);
        if (to - from < win) return to;
        var best = to; var bestRms = double.MaxValue;
        for (var i = from; i + win <= to; i += win / 2)
        {
            var r = Rms(s.Slice(i, win));
            if (r < bestRms) { bestRms = r; best = i + win / 2; }
        }
        return best;
    }
}
