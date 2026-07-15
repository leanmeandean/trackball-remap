using System;
using System.Collections.Generic;

namespace TrackballRemap.Core;

/// <summary>Human-readable key names &lt;-&gt; Windows virtual-key codes.</summary>
public static class KeyCatalog
{
    public const string None = "(None)";

    // Ordered for display in combo boxes.
    private static readonly (string Name, ushort Vk)[] Entries;

    private static readonly Dictionary<string, ushort> ByName =
        new(StringComparer.OrdinalIgnoreCase);

    static KeyCatalog()
    {
        var list = new List<(string, ushort)> { (None, 0) };

        for (char c = 'A'; c <= 'Z'; c++) list.Add((c.ToString(), (ushort)c));
        for (char c = '0'; c <= '9'; c++) list.Add((c.ToString(), (ushort)c));
        for (int f = 1; f <= 12; f++) list.Add(($"F{f}", (ushort)(0x70 + f - 1)));

        list.AddRange(new (string, ushort)[]
        {
            ("Space", 0x20), ("Enter", 0x0D), ("Tab", 0x09), ("Escape", 0x1B),
            ("Backspace", 0x08), ("Caps Lock", 0x14),
            ("Left Shift", 0xA0), ("Right Shift", 0xA1),
            ("Left Ctrl", 0xA2), ("Right Ctrl", 0xA3),
            ("Left Alt", 0xA4), ("Right Alt", 0xA5),
            ("Up Arrow", 0x26), ("Down Arrow", 0x28), ("Left Arrow", 0x25), ("Right Arrow", 0x27),
            ("Insert", 0x2D), ("Delete", 0x2E), ("Home", 0x24), ("End", 0x23),
            ("Page Up", 0x21), ("Page Down", 0x22),
            ("Comma ,", 0xBC), ("Period .", 0xBE), ("Slash /", 0xBF),
            ("Semicolon ;", 0xBA), ("Quote '", 0xDE),
            ("Bracket [", 0xDB), ("Bracket ]", 0xDD),
            ("Minus -", 0xBD), ("Equals =", 0xBB), ("Backtick `", 0xC0), ("Backslash \\", 0xDC),
            ("Numpad 0", 0x60), ("Numpad 1", 0x61), ("Numpad 2", 0x62), ("Numpad 3", 0x63),
            ("Numpad 4", 0x64), ("Numpad 5", 0x65), ("Numpad 6", 0x66), ("Numpad 7", 0x67),
            ("Numpad 8", 0x68), ("Numpad 9", 0x69),
            ("Numpad +", 0x6B), ("Numpad -", 0x6D), ("Numpad *", 0x6A), ("Numpad /", 0x6F),
        });

        Entries = list.ToArray();
        foreach (var (name, vk) in Entries)
            ByName[name] = vk;
    }

    public static IReadOnlyList<string> Names
    {
        get
        {
            var names = new string[Entries.Length];
            for (int i = 0; i < Entries.Length; i++) names[i] = Entries[i].Name;
            return names;
        }
    }

    /// <summary>Resolve a key name to its VK code; 0 means "no key / pass through".</summary>
    public static ushort ToVk(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return 0;
        return ByName.TryGetValue(name.Trim(), out ushort vk) ? vk : (ushort)0;
    }
}
