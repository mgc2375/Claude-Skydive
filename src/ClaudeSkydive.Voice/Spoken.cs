using System.Text.RegularExpressions;

namespace ClaudeSkydive.Voice;

/// <summary>What was said, turned into what is typed: spoken commands, spacing.</summary>
public static class Spoken
{
    private static readonly Regex Scratch = new(@"\bscratch that\b[\s.,!?]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // The models punctuate around commands ("Hello. New line. World."): the punctuation they add goes with them.
    private static readonly Regex NewParagraph = new(@"[\s,]*\bnew paragraph\b[\s.,!?]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NewLine = new(@"[\s,]*\b(new line|next line)\b[\s.,!?]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // "Claude, ...", "Hey Claude ...", and how the models sometimes hear the name. "Cloud" only with a pause after it
    // ("Cloud, open the sheet"), since "cloud" starts ordinary sentences.
    private static readonly Regex ToClaude = new(
        @"^\W*(?:(?:hey|ok|okay)[\s,]+)?(?:(?:claude|claud|clawed|clod)\b[\s,.:;!?-]*|cloud[,.:;!?-]+\s*)(?<rest>.+)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Singleline);

    /// <summary>Your fixes for words the models mishear, as whole words in any case ({"rebit": "Revit"}).</summary>
    public static string Fix(string heard, IReadOnlyDictionary<string, string> replace)
    {
        if (replace.Count == 0 || heard.Length == 0) return heard;
        foreach (var (from, to) in replace.OrderByDescending(r => r.Key.Length))
        {
            if (string.IsNullOrWhiteSpace(from)) continue;
            heard = Regex.Replace(heard, $@"(?<![\w]){Regex.Escape(from.Trim())}(?![\w])", to.Replace("$", "$$"), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        }
        return heard;
    }

    /// <summary>The instruction when what was heard starts with "Claude, ..."; null when it is ordinary dictation.</summary>
    public static string? ForClaude(string heard)
    {
        var m = ToClaude.Match(heard.Trim());
        if (!m.Success) return null;
        var rest = m.Groups["rest"].Value.Trim();
        if (!rest.Any(char.IsLetterOrDigit)) return null; // just the name: nothing to do
        return char.ToUpperInvariant(rest[0]) + rest[1..];
    }

    private static readonly Regex Filler = new(@"^\W*(?:(?:u+h+|u+m+|e+r+m*|a+h+|m+h*m+|h+m+)\W*)+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex StopListening = new(@"^\W*(?:(?:ok|okay|claude)\W+)?stop listening\W*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Only "um", "uh", "hmm": not worth a message.</summary>
    public static bool IsFiller(string heard) => Filler.IsMatch(heard);

    /// <summary>"Stop listening", and nothing else.</summary>
    public static bool IsStopListening(string heard) => StopListening.IsMatch(heard);

    /// <summary>The text to type; empty when there is nothing to type (silence, or "scratch that").</summary>
    public static string ToTyped(string heard, bool commands, bool trailingSpace)
    {
        var t = heard.Trim();
        if (t.Length == 0) return "";
        if (commands)
        {
            if (Scratch.IsMatch(t)) return ""; // "... scratch that" at the end: this whole stretch is dropped
            t = NewParagraph.Replace(t, "\n\n");
            t = NewLine.Replace(t, "\n");
            t = Regex.Replace(t, @"\n([a-z])", m => "\n" + char.ToUpperInvariant(m.Groups[1].Value[0]));
            t = t.Trim(' ');
        }
        if (t.Trim().Length == 0 && !t.Contains('\n')) return "";
        if (trailingSpace && t.Length > 0 && !char.IsWhiteSpace(t[^1])) t += " ";
        return t;
    }
}
