using SyncSamurai.Core.Hotkeys;

namespace SyncSamurai.Tests;

public class HotkeyTests
{
    [Theory]
    [InlineData("Alt+A", KeyMods.Alt, "A")]
    [InlineData("F5", KeyMods.None, "F5")]
    [InlineData("ctrl+shift+f9", KeyMods.Ctrl | KeyMods.Shift, "F9")]
    [InlineData("Ctrl+1", KeyMods.Ctrl, "D1")]
    [InlineData("Alt+Esc", KeyMods.Alt, "Escape")]
    [InlineData("Alt+PageDown", KeyMods.Alt, "Next")]
    public void ParsesAndShowsFriendlyNames(string text, KeyMods mods, string key)
    {
        Assert.True(KeyChord.TryParse(text, out var chord));
        Assert.Equal(new KeyChord(mods, key), chord);
        Assert.True(KeyChord.TryParse(chord.ToString(), out var again));
        Assert.Equal(chord, again);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Alt+")]
    [InlineData("Ctrl+Ctrl+A")]
    [InlineData("Alt+Banana")]
    [InlineData("Hyper+A")]
    [InlineData("Ctrl+Alt")]
    public void RejectsNonsense(string text) => Assert.False(KeyChord.TryParse(text, out _));

    [Fact]
    public void DefaultsFollowGoodSyncAndDoNotClash()
    {
        var map = new HotkeyMap();
        Assert.Equal("analyze", map.Find(KeyChord.ParseOrNull("Alt+A")!.Value));
        Assert.Equal("analyze", map.Find(KeyChord.ParseOrNull("F5")!.Value));
        Assert.Equal("sync", map.Find(KeyChord.ParseOrNull("F7")!.Value));
        Assert.Equal("analyzeSync", map.Find(KeyChord.ParseOrNull("F9")!.Value));
        Assert.Equal("pause", map.Find(KeyChord.ParseOrNull("Alt+Z")!.Value));
        Assert.Equal("delete", map.Find(KeyChord.ParseOrNull("Delete")!.Value));
        Assert.Equal("auto", map.Find(KeyChord.ParseOrNull("F4")!.Value));
        Assert.Equal("new", map.Find(KeyChord.ParseOrNull("Ctrl+N")!.Value)); // the shortcut from before still works

        var problems = map.FindProblems();
        Assert.DoesNotContain(problems, p => p.Level >= ProblemLevel.Warning);
    }

    [Fact]
    public void AllDefaultsAreValidShortcuts()
    {
        foreach (var c in HotkeyCatalog.All)
            foreach (var d in c.Defaults)
                Assert.True(KeyChord.TryParse(d, out _), $"{c.Id}: {d}");
    }

    [Fact]
    public void ChangesAreSavedAsDifferencesOnly_AndComeBack()
    {
        var map = new HotkeyMap();
        Assert.Empty(map.ToOverrides());

        map.Set("sync", 0, KeyChord.ParseOrNull("Ctrl+Alt+S"));
        map.Set("pause", 0, null);
        var saved = map.ToOverrides();
        Assert.Equal(new[] { "pause", "sync" }, saved.Keys.OrderBy(k => k));

        var back = new HotkeyMap(saved);
        Assert.Equal(KeyChord.ParseOrNull("Ctrl+Alt+S"), back.Get("sync", 0));
        Assert.Equal(KeyChord.ParseOrNull("Alt+S"), back.Get("sync", 1));
        Assert.Null(back.Get("pause", 0));
        Assert.Equal(KeyChord.ParseOrNull("F5"), back.Get("analyze", 0)); // untouched

        back.Reset("pause");
        Assert.Equal(KeyChord.ParseOrNull("Alt+Z"), back.Get("pause", 0));
        back.ResetAll();
        Assert.Empty(back.ToOverrides());
    }

    [Fact]
    public void DamagedSettingsAreIgnoredNotFatal()
    {
        var map = new HotkeyMap(new Dictionary<string, string[]>
        {
            ["sync"] = new[] { "not a key", "Alt+S" },
            ["noSuchCommand"] = new[] { "F1" },
        });
        Assert.Null(map.Get("sync", 0));
        Assert.Equal(KeyChord.ParseOrNull("Alt+S"), map.Get("sync", 1));
    }

    [Fact]
    public void TwoCommandsWithTheSameShortcutAreReported()
    {
        var map = new HotkeyMap();
        var chord = KeyChord.ParseOrNull("Alt+A")!.Value;
        Assert.Equal("analyze", map.OwnerOf(chord, "sync"));
        Assert.Null(map.OwnerOf(chord, "analyze"));

        map.Set("sync", 0, chord);
        var clash = Assert.Single(map.FindProblems(), p => p.Level == ProblemLevel.Blocked);
        Assert.Contains("Alt+A", clash.Text);
        Assert.Contains("Analyze", clash.Text);
        Assert.Contains("Sync", clash.Text);
    }

    [Theory]
    [InlineData("Alt+F4", ProblemLevel.Blocked)]
    [InlineData("Alt+Tab", ProblemLevel.Blocked)]
    [InlineData("Ctrl+Alt+Delete", ProblemLevel.Blocked)]
    [InlineData("Win+A", ProblemLevel.Blocked)]
    [InlineData("A", ProblemLevel.Blocked)]
    [InlineData("Space", ProblemLevel.Blocked)]
    [InlineData("Shift+A", ProblemLevel.Blocked)]
    [InlineData("Left", ProblemLevel.Blocked)]
    [InlineData("Ctrl+C", ProblemLevel.Warning)]
    [InlineData("Ctrl+Left", ProblemLevel.Warning)]
    [InlineData("Ctrl+Alt+K", ProblemLevel.Warning)]
    [InlineData("F1", ProblemLevel.Warning)]
    [InlineData("F10", ProblemLevel.Warning)]
    [InlineData("Delete", ProblemLevel.Note)]
    [InlineData("Esc", ProblemLevel.Note)]
    [InlineData("F5", ProblemLevel.Note)]
    [InlineData("Alt+A", ProblemLevel.Note)]
    [InlineData("Ctrl+Shift+F12", ProblemLevel.Note)]
    public void RulesGradeShortcuts(string text, ProblemLevel expected)
    {
        var chord = KeyChord.ParseOrNull(text)!.Value;
        Assert.Equal(expected, HotkeyRules.Worst(HotkeyRules.Check(chord)));
    }

    [Fact]
    public void KeysWithoutCtrlOrAltOnlyWorkInTheJobList()
    {
        Assert.True(KeyChord.ParseOrNull("Delete")!.Value.IsListKey);
        Assert.False(KeyChord.ParseOrNull("F5")!.Value.IsListKey);
        Assert.False(KeyChord.ParseOrNull("Alt+Delete")!.Value.IsListKey);
        Assert.True(KeyChord.ParseOrNull("Ctrl+V")!.Value.IsTextEditing);
        Assert.False(KeyChord.ParseOrNull("Alt+V")!.Value.IsTextEditing);
    }
}
