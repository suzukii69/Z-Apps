namespace SyncSamurai.Core.Hotkeys;

public sealed record HotkeyCommand(string Id, string Title, string Group, string Explain, string[] Defaults);

/// <summary>
/// The commands that can have a shortcut. The defaults follow GoodSync, which acts on the job selected in the left panel:
/// Alt+A / F5 analyze, Alt+S / F7 sync, Alt+Y / F9 analyze and sync, Alt+Z pause, Alt+O options, Alt+N new, Alt+D / Del delete,
/// Alt+C clone, F2 rename, Alt+L logs, F4 automatic runs, Alt+P program options. The shortcuts SyncSamurai had before (Ctrl+N, Ctrl+E) stay.
/// </summary>
public static class HotkeyCatalog
{
    public const string JobGroup = "Selected job (left panel)";
    public const string ProgramGroup = "Program";

    public static readonly IReadOnlyList<HotkeyCommand> All = new[]
    {
        new HotkeyCommand("analyze", "Analyze", JobGroup, "Compare both sides without changing anything", new[] { "F5", "Alt+A" }),
        new HotkeyCommand("sync", "Sync", JobGroup, "Analyze if needed, then carry out the plan", new[] { "F7", "Alt+S" }),
        new HotkeyCommand("analyzeSync", "Analyze and Sync", JobGroup, "Always compare again first, then sync", new[] { "F9", "Alt+Y" }),
        new HotkeyCommand("pause", "Pause or resume", JobGroup, "Pause the running sync, or carry on", new[] { "Alt+Z" }),
        new HotkeyCommand("stop", "Stop", JobGroup, "Stop after the files currently being copied", new[] { "Alt+T" }),
        new HotkeyCommand("options", "Job Options", JobGroup, "Folders and options of the job", new[] { "Alt+O", "Ctrl+E" }),
        new HotkeyCommand("rename", "Rename", JobGroup, "Rename the job", new[] { "F2" }),
        new HotkeyCommand("clone", "Clone", JobGroup, "Duplicate the job", new[] { "Alt+C" }),
        new HotkeyCommand("new", "New Job", JobGroup, "Create a new job", new[] { "Alt+N", "Ctrl+N" }),
        new HotkeyCommand("delete", "Delete", JobGroup, "Delete the job (your files are not touched); Delete works while the job list has the focus", new[] { "Alt+D", "Delete" }),
        new HotkeyCommand("logs", "Open logs", JobGroup, "Open the folder with the job's run logs kept on this PC", Array.Empty<string>()),
        new HotkeyCommand("swap", "Swap Job Sides", JobGroup, "Exchange the Left and Right folders", new[] { "Alt+W" }),
        new HotkeyCommand("checksums", "Analyze: Compare CheckSums", JobGroup, "Read every file and compare checksums (slow)", new[] { "Alt+M" }),
        new HotkeyCommand("bodies", "Analyze: Compare Bodies", JobGroup, "Read every file and compare byte by byte (very slow)", new[] { "Alt+B" }),
        new HotkeyCommand("changes", "List of Changes", JobGroup, "Show what the last Analyze found", new[] { "Alt+I" }),
        new HotkeyCommand("logsLeft", "Logs on Left Side", JobGroup, "Open the run logs kept in the Left folder", new[] { "Alt+L" }),
        new HotkeyCommand("logsRight", "Logs on Right Side", JobGroup, "Open the run logs kept in the Right folder", new[] { "Alt+R" }),
        new HotkeyCommand("clear", "Clear", JobGroup, "Clear the last Analyze result from the screen", new[] { "Escape" }),
        new HotkeyCommand("auto", "Automatic runs on or off", ProgramGroup, "Turn all automatic runs on or off", new[] { "F4" }),
        new HotkeyCommand("settings", "Settings", ProgramGroup, "Open the program settings", new[] { "Alt+P" }),
        new HotkeyCommand("shortcuts", "Keyboard shortcuts", ProgramGroup, "Open this list of shortcuts", Array.Empty<string>()),
    };

    public static HotkeyCommand? Find(string id) => All.FirstOrDefault(c => c.Id == id);
}

public enum ProblemLevel { Note, Warning, Blocked }

/// <summary>Something to know about a shortcut. Blocked ones can't be used; warnings can, after being told.</summary>
public sealed record HotkeyProblem(ProblemLevel Level, string Text, string? CommandId = null, KeyChord? Chord = null);

/// <summary>What each command's shortcuts are right now: the defaults, with whatever the user changed.</summary>
public sealed class HotkeyMap
{
    public const int Slots = 2;

    private readonly Dictionary<string, KeyChord?[]> _chords = new();

    public HotkeyMap(IDictionary<string, string[]>? overrides = null)
    {
        foreach (var c in HotkeyCatalog.All) _chords[c.Id] = DefaultsOf(c);
        if (overrides is null) return;
        foreach (var (id, texts) in overrides)
        {
            if (!_chords.TryGetValue(id, out var slots) || texts is null) continue;
            for (int i = 0; i < Slots; i++) slots[i] = i < texts.Length ? KeyChord.ParseOrNull(texts[i]) : null;
        }
    }

    private static KeyChord?[] DefaultsOf(HotkeyCommand c)
    {
        var slots = new KeyChord?[Slots];
        for (int i = 0; i < Slots && i < c.Defaults.Length; i++) slots[i] = KeyChord.ParseOrNull(c.Defaults[i]);
        return slots;
    }

    public KeyChord? Get(string id, int slot) => _chords.TryGetValue(id, out var s) && slot is >= 0 and < Slots ? s[slot] : null;

    public IEnumerable<KeyChord> Chords(string id) => _chords.TryGetValue(id, out var s) ? s.Where(c => c is not null).Select(c => c!.Value) : Enumerable.Empty<KeyChord>();

    public void Set(string id, int slot, KeyChord? chord)
    {
        if (_chords.TryGetValue(id, out var s) && slot is >= 0 and < Slots) s[slot] = chord;
    }

    public void Reset(string id)
    {
        if (HotkeyCatalog.Find(id) is { } c) _chords[id] = DefaultsOf(c);
    }

    public void ResetAll()
    {
        foreach (var c in HotkeyCatalog.All) _chords[c.Id] = DefaultsOf(c);
    }

    /// <summary>The command that has this shortcut (the first in the list's order), or null.</summary>
    public string? Find(KeyChord chord) => OwnerOf(chord, null);

    /// <summary>The command, other than <paramref name="exceptId"/>, that has this shortcut.</summary>
    public string? OwnerOf(KeyChord chord, string? exceptId)
    {
        foreach (var c in HotkeyCatalog.All)
            if (c.Id != exceptId && _chords[c.Id].Any(x => x == chord)) return c.Id;
        return null;
    }

    public bool IsDefault(string id)
    {
        var c = HotkeyCatalog.Find(id);
        return c is not null && _chords[id].SequenceEqual(DefaultsOf(c));
    }

    /// <summary>Only what differs from the defaults, for settings.json (empty text = no shortcut in that place).</summary>
    public Dictionary<string, string[]> ToOverrides()
    {
        var result = new Dictionary<string, string[]>();
        foreach (var c in HotkeyCatalog.All)
            if (!IsDefault(c.Id)) result[c.Id] = _chords[c.Id].Select(x => x?.ToString() ?? "").ToArray();
        return result;
    }

    /// <summary>Everything worth knowing about the shortcuts as they stand: clashes between commands, and keys with other meanings.</summary>
    public List<HotkeyProblem> FindProblems()
    {
        var problems = new List<HotkeyProblem>();
        foreach (var c in HotkeyCatalog.All)
        {
            var own = _chords[c.Id];
            for (int i = 0; i < Slots; i++)
            {
                if (own[i] is not { } chord) continue;
                foreach (var p in HotkeyRules.Check(chord))
                    problems.Add(p with { Text = $"{c.Title}: {chord}: {p.Text}", CommandId = c.Id, Chord = chord });
                if (i == 1 && own[0] == chord)
                    problems.Add(new HotkeyProblem(ProblemLevel.Note, $"{c.Title}: {chord} is set twice for the same command.", c.Id, chord));
                if (OwnerOf(chord, c.Id) is { } other && string.CompareOrdinal(c.Id, other) < 0)
                    problems.Add(new HotkeyProblem(ProblemLevel.Blocked,
                        $"{chord} is used by both \"{c.Title}\" and \"{HotkeyCatalog.Find(other)!.Title}\". Only the first one in the list would work.", c.Id, chord));
            }
        }
        return problems;
    }
}
