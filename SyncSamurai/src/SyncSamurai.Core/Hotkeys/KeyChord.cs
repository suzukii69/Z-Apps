namespace SyncSamurai.Core.Hotkeys;

[Flags]
public enum KeyMods { None = 0, Ctrl = 1, Alt = 2, Shift = 4, Win = 8 }

/// <summary>
/// One keyboard shortcut: modifier keys plus one key, such as Alt+A or F5. Keys are stored under their WPF names
/// ("Escape", "D1", "Prior"); people see friendlier ones ("Esc", "1", "PageUp"). Both are understood when reading.
/// </summary>
public readonly record struct KeyChord(KeyMods Mods, string Key)
{
    private static readonly (string Canonical, string Shown)[] Friendly =
    {
        ("Escape", "Esc"), ("Return", "Enter"), ("Back", "Backspace"), ("Prior", "PageUp"), ("Next", "PageDown"),
        ("OemPlus", "Plus"), ("OemMinus", "Minus"), ("OemComma", "Comma"), ("OemPeriod", "Period"),
        ("D0", "0"), ("D1", "1"), ("D2", "2"), ("D3", "3"), ("D4", "4"), ("D5", "5"), ("D6", "6"), ("D7", "7"), ("D8", "8"), ("D9", "9"),
    };

    private static readonly Dictionary<string, string> ShownByCanonical = Friendly.ToDictionary(f => f.Canonical, f => f.Shown, StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, string> CanonicalByShown = Friendly.ToDictionary(f => f.Shown, f => f.Canonical, StringComparer.OrdinalIgnoreCase);

    /// <summary>The keys a shortcut may use (others, such as the Windows key or media keys, are not offered).</summary>
    public static readonly IReadOnlyCollection<string> SupportedKeys = BuildSupported();

    private static readonly HashSet<string> SupportedSet = new(SupportedKeys, StringComparer.OrdinalIgnoreCase);

    private static List<string> BuildSupported()
    {
        var keys = new List<string>();
        for (char c = 'A'; c <= 'Z'; c++) keys.Add(c.ToString());
        for (int i = 0; i <= 9; i++) keys.Add("D" + i);
        for (int i = 1; i <= 24; i++) keys.Add("F" + i);
        for (int i = 0; i <= 9; i++) keys.Add("NumPad" + i);
        keys.AddRange(new[]
        {
            "Escape", "Return", "Space", "Tab", "Back", "Delete", "Insert", "Home", "End", "Prior", "Next",
            "Left", "Right", "Up", "Down", "OemPlus", "OemMinus", "OemComma", "OemPeriod",
            "Multiply", "Divide", "Add", "Subtract", "Decimal",
        });
        return keys;
    }

    public static string CanonicalKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return "";
        key = key.Trim();
        if (CanonicalByShown.TryGetValue(key, out var canonical)) key = canonical;
        return SupportedSet.Contains(key) ? SupportedKeys.First(k => k.Equals(key, StringComparison.OrdinalIgnoreCase)) : "";
    }

    public static bool TryParse(string? text, out KeyChord chord)
    {
        chord = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        if (parts.Any(p => p.Length == 0)) return false;
        var mods = KeyMods.None;
        for (int i = 0; i < parts.Length - 1; i++)
        {
            var m = parts[i].ToLowerInvariant() switch
            {
                "ctrl" or "control" => KeyMods.Ctrl,
                "alt" => KeyMods.Alt,
                "shift" => KeyMods.Shift,
                "win" or "windows" => KeyMods.Win,
                _ => KeyMods.None,
            };
            if (m == KeyMods.None || mods.HasFlag(m)) return false;
            mods |= m;
        }
        string key = CanonicalKey(parts[^1]);
        if (key.Length == 0) return false;
        chord = new KeyChord(mods, key);
        return true;
    }

    public static KeyChord? ParseOrNull(string? text) => TryParse(text, out var c) ? c : null;

    public string ShownKey => ShownByCanonical.TryGetValue(Key, out var s) ? s : Key;

    /// <summary>"Ctrl+Alt+A": the form shown to people and saved in settings.</summary>
    public override string ToString() =>
        (Mods.HasFlag(KeyMods.Ctrl) ? "Ctrl+" : "") + (Mods.HasFlag(KeyMods.Alt) ? "Alt+" : "") +
        (Mods.HasFlag(KeyMods.Shift) ? "Shift+" : "") + (Mods.HasFlag(KeyMods.Win) ? "Win+" : "") + ShownKey;

    public bool IsFunctionKey => Key.Length is 2 or 3 && Key[0] == 'F' && int.TryParse(Key.AsSpan(1), out int n) && n is >= 1 and <= 24;

    public bool IsLetterOrDigit => (Key.Length == 1 && char.IsAsciiLetter(Key[0])) || (Key.Length == 2 && Key[0] == 'D' && char.IsAsciiDigit(Key[1]));

    /// <summary>No Ctrl, Alt or Windows key, and not a function key: a key that is also used for typing and moving around.</summary>
    public bool IsPlain => (Mods & (KeyMods.Ctrl | KeyMods.Alt | KeyMods.Win)) == 0 && !IsFunctionKey;

    /// <summary>Plain keys that are safe to use, but only act while the job list has the focus (so typing is never hijacked).</summary>
    public bool IsListKey => IsPlain && Key is "Escape" or "Delete" or "Insert";

    /// <summary>A shortcut that means something while typing in a text box (copy, paste, move by word, delete, ...).</summary>
    public bool IsTextEditing
    {
        get
        {
            if (IsListKey) return true;
            if (Mods.HasFlag(KeyMods.Ctrl) && !Mods.HasFlag(KeyMods.Alt) && Key is "C" or "X" or "V" or "A" or "Z" or "Y" or "Left" or "Right" or "Home" or "End" or "Back" or "Delete" or "Insert")
                return true;
            return Mods == KeyMods.Shift && Key is "Delete" or "Insert";
        }
    }
}
