using System.Text.RegularExpressions;

namespace ClaudeSkydive.Voice;

/// <summary>What was said, turned into what is typed: spoken commands, spacing.</summary>
public static class Spoken
{
    private static readonly Regex Scratch = new(@"\bscratch that\b[\s.,!?]*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    // The models punctuate around commands ("Hello. New line. World."): the punctuation they add goes with them.
    private static readonly Regex NewParagraph = new(@"[\s,]*\bnew paragraph\b[\s.,!?]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex NewLine = new(@"[\s,]*\b(new line|next line)\b[\s.,!?]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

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
