namespace ClaudeSkydive;

public sealed record KeyCombo(IReadOnlyList<ushort> Modifiers, ushort Key);

/// <summary>Key names to Windows virtual-key codes. Kept here, not in the daemon, so it can be tested anywhere.</summary>
public static class Keys
{
    public const ushort Shift = 0x10, Control = 0x11, Alt = 0x12, Win = 0x5B;

    private static readonly Dictionary<string, ushort> Named = new(StringComparer.OrdinalIgnoreCase)
    {
        ["ctrl"] = Control, ["control"] = Control, ["shift"] = Shift, ["alt"] = Alt, ["win"] = Win, ["windows"] = Win, ["cmd"] = Win, ["command"] = Win, ["meta"] = Win,
        ["option"] = Alt, ["opt"] = Alt,
        ["enter"] = 0x0D, ["return"] = 0x0D, ["tab"] = 0x09, ["esc"] = 0x1B, ["escape"] = 0x1B, ["space"] = 0x20,
        ["backspace"] = 0x08, ["delete"] = 0x2E, ["del"] = 0x2E, ["insert"] = 0x2D, ["ins"] = 0x2D,
        ["home"] = 0x24, ["end"] = 0x23, ["pageup"] = 0x21, ["pgup"] = 0x21, ["pagedown"] = 0x22, ["pgdn"] = 0x22,
        ["up"] = 0x26, ["down"] = 0x28, ["left"] = 0x25, ["right"] = 0x27,
        ["printscreen"] = 0x2C, ["apps"] = 0x5D, ["menu"] = 0x5D, ["pause"] = 0x13, ["capslock"] = 0x14,
        ["plus"] = 0xBB, ["equals"] = 0xBB, ["minus"] = 0xBD, ["comma"] = 0xBC, ["period"] = 0xBE,
        [";"] = 0xBA, ["="] = 0xBB, [","] = 0xBC, ["-"] = 0xBD, ["."] = 0xBE, ["/"] = 0xBF, ["`"] = 0xC0,
        ["["] = 0xDB, ["\\"] = 0xDC, ["]"] = 0xDD, ["'"] = 0xDE,
    };

    private static readonly HashSet<ushort> ModifierKeys = new() { Control, Shift, Alt, Win };

    /// <summary>Keys Windows needs flagged as extended for them to behave as the named key.</summary>
    private static readonly HashSet<ushort> Extended = new()
        { 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E, 0x5B, 0x5D, 0x2C };

    public static bool IsExtended(ushort vk) => Extended.Contains(vk);
    public static bool IsModifier(ushort vk) => ModifierKeys.Contains(vk);

    public static bool TryVirtualKey(string name, out ushort vk)
    {
        vk = 0;
        if (string.IsNullOrEmpty(name)) return false;
        if (Named.TryGetValue(name, out vk)) return true;
        if (name.Length == 1)
        {
            var c = char.ToUpperInvariant(name[0]);
            if (c is >= 'A' and <= 'Z' or >= '0' and <= '9') { vk = c; return true; }
        }
        if (name.Length is 2 or 3 && (name[0] is 'f' or 'F') && int.TryParse(name.AsSpan(1), out var n) && n is >= 1 and <= 24)
        {
            vk = (ushort)(0x70 + n - 1);
            return true;
        }
        return false;
    }

    /// <summary>"ctrl+shift+s" → modifiers [ctrl, shift], key s. A lone modifier ("alt") is a key on its own.</summary>
    public static KeyCombo Parse(string combo)
    {
        if (string.IsNullOrWhiteSpace(combo)) throw new FormatException("No key given.");
        var parts = combo.Trim() == "+" ? new[] { "plus" } : combo.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Any(p => p.Length == 0))
            throw new FormatException($"'{combo}' has an empty part; write the plus key as 'plus', e.g. ctrl+plus.");
        var codes = new List<ushort>();
        foreach (var p in parts)
        {
            if (!TryVirtualKey(p, out var vk))
                throw new FormatException($"'{p}' is not a key name (use e.g. ctrl, shift, alt, win, enter, esc, tab, f2, a-z, 0-9, up, pagedown, plus).");
            codes.Add(vk);
        }
        var mods = codes.Take(codes.Count - 1).ToList();
        if (mods.FirstOrDefault(m => !IsModifier(m)) is var bad && bad != 0)
            throw new FormatException($"In '{combo}', only the last key may be a non-modifier.");
        return new KeyCombo(mods, codes[^1]);
    }

    public static IReadOnlyList<ushort> ParseModifiers(IEnumerable<string>? names)
    {
        var list = new List<ushort>();
        foreach (var n in names ?? Enumerable.Empty<string>())
        {
            if (!TryVirtualKey(n, out var vk) || !IsModifier(vk))
                throw new FormatException($"'{n}' is not a modifier (ctrl, shift, alt, win).");
            list.Add(vk);
        }
        return list;
    }
}
