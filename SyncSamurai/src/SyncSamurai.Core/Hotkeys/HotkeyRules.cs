namespace SyncSamurai.Core.Hotkeys;

/// <summary>Which shortcuts can't be used, and which need a second thought, whatever else is assigned.</summary>
public static class HotkeyRules
{
    /// <summary>What Windows keeps for itself: these never reach a program.</summary>
    private static readonly (KeyMods Mods, string Key, string Reason)[] Reserved =
    {
        (KeyMods.Alt, "F4", "Alt+F4 closes the window."),
        (KeyMods.Alt, "Tab", "Alt+Tab switches programs."),
        (KeyMods.Alt | KeyMods.Shift, "Tab", "Alt+Shift+Tab switches programs."),
        (KeyMods.Ctrl | KeyMods.Alt, "Tab", "Ctrl+Alt+Tab switches programs."),
        (KeyMods.Alt, "Escape", "Alt+Esc switches programs."),
        (KeyMods.Alt, "Space", "Alt+Space opens the window menu."),
        (KeyMods.Ctrl, "Escape", "Ctrl+Esc opens the Start menu."),
        (KeyMods.Ctrl | KeyMods.Shift, "Escape", "Ctrl+Shift+Esc opens Task Manager."),
        (KeyMods.Ctrl | KeyMods.Alt, "Delete", "Ctrl+Alt+Delete is the Windows security screen."),
    };

    public static List<HotkeyProblem> Check(KeyChord chord)
    {
        var list = new List<HotkeyProblem>();
        void Add(ProblemLevel level, string text) => list.Add(new HotkeyProblem(level, text, null, chord));

        if (chord.Mods.HasFlag(KeyMods.Win))
        {
            Add(ProblemLevel.Blocked, "Shortcuts with the Windows key belong to Windows.");
            return list;
        }
        foreach (var r in Reserved)
            if (r.Mods == chord.Mods && r.Key == chord.Key)
            {
                Add(ProblemLevel.Blocked, r.Reason + " Windows keeps it.");
                return list;
            }

        if (chord.IsPlain && !chord.IsListKey)
        {
            Add(ProblemLevel.Blocked, "A key with no Ctrl or Alt is used for typing and moving around, so it would fire at the wrong time. Add Ctrl or Alt, or use an F key.");
            return list;
        }
        if (chord.IsListKey)
            Add(ProblemLevel.Note, $"{chord.ShownKey} only works while the job list (left panel) has the focus, so it never interferes with typing.");
        if (chord.IsTextEditing && !chord.IsListKey)
            Add(ProblemLevel.Warning, "This also edits text (copy, paste, move by word, delete), so it will not work while typing in a text box.");
        if (chord.Mods == (KeyMods.Ctrl | KeyMods.Alt) && chord.IsLetterOrDigit)
            Add(ProblemLevel.Warning, "On many keyboard layouts Ctrl+Alt is the AltGr key, which types special characters.");
        if (chord.Key == "F1" && chord.Mods == KeyMods.None)
            Add(ProblemLevel.Warning, "F1 is the Help key in Windows programs.");
        if (chord.Key == "F10" && chord.Mods is KeyMods.None or KeyMods.Shift)
            Add(ProblemLevel.Warning, chord.Mods == KeyMods.None ? "Windows uses F10 to open a program's menu." : "Shift+F10 opens the right-click menu.");
        if (chord.Key == "Tab" && chord.Mods.HasFlag(KeyMods.Ctrl))
            Add(ProblemLevel.Warning, "Ctrl+Tab moves between tabs and fields in many windows.");
        return list;
    }

    public static ProblemLevel Worst(IEnumerable<HotkeyProblem> problems) =>
        problems.Select(p => p.Level).DefaultIfEmpty(ProblemLevel.Note).Max();
}
