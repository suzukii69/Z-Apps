using System.Windows;
using System.IO;
using System.Windows.Input;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.Core.Hotkeys;

namespace SyncSamurai.App.ViewModels;

/// <summary>Keyboard shortcuts: which key does what, saved in settings.json (only what differs from the defaults).</summary>
public sealed partial class MainViewModel
{
    public HotkeyMap Hotkeys { get; private set; } = new();

    /// <summary>Raised after the shortcuts were changed and saved, so tooltips and menus can show the new keys.</summary>
    public event Action? HotkeysChanged;

    private string _activeGroups = "";

    /// <summary>Names of the job groups with a job running or waiting, as "|Backup Jobs|" (the group headings show a busy icon).</summary>
    public string ActiveGroups
    {
        get => _activeGroups;
        private set => Set(ref _activeGroups, value);
    }

    private void RefreshActiveGroups()
    {
        var names = Jobs.Where(j => j.IsActive).Select(j => j.GroupName).Distinct().OrderBy(n => n);
        var text = string.Join("", names.Select(n => $"|{n}|"));
        if (Application.Current?.Dispatcher is { } d && !d.CheckAccess()) d.BeginInvoke(() => ActiveGroups = text);
        else ActiveGroups = text;
    }

    public ICommand AnalyzeAndSyncCommand { get; private set; } = null!;

    private void InitHotkeys()
    {
        Hotkeys = new HotkeyMap(Settings.Hotkeys);
        // Like Sync, but always compares again first (so what is copied is what is there now, not what was seen earlier).
        AnalyzeAndSyncCommand = new RelayCommand(() =>
        {
            if (!SettlePending(Selected!, "analyze and sync")) return;
            Selected!.AnalysisIsFresh = false;
            _ = SyncAsync(Selected!);
        }, () => !IsBusy && Selected is not null);
    }

    public void SaveHotkeys()
    {
        Settings.Hotkeys = Hotkeys.ToOverrides();
        try { Settings.Save(_paths); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Log("Couldn't save the keyboard shortcuts: " + ex.Message); }
        HotkeysChanged?.Invoke();
    }

    /// <summary>The shortcut text of a command: the first one, or all of them separated by commas.</summary>
    public string KeyText(string id, bool all = false)
    {
        var chords = Hotkeys.Chords(id).Select(c => c.ToString()).ToList();
        return all ? string.Join(", ", chords) : chords.FirstOrDefault() ?? "";
    }

    /// <summary>The command a shortcut runs. (The shortcuts window itself belongs to the main window.)</summary>
    public ICommand? CommandFor(string id) => id switch
    {
        "analyze" => AnalyzeCommand,
        "sync" => SyncCommand,
        "analyzeSync" => AnalyzeAndSyncCommand,
        "pause" => PauseCommand,
        "stop" => StopCommand,
        "options" => EditJobCommand,
        "rename" => RenameJobCommand,
        "clone" => CloneJobCommand,
        "new" => NewJobCommand,
        "delete" => DeleteJobCommand,
        "logs" => OpenLogsCommand,
        "auto" => ToggleAutomationCommand,
        "settings" => SettingsCommand,
        _ => null,
    };

    /// <summary>At start: a shortcut that another program holds system-wide may never reach SyncSamurai. Say so in the log.</summary>
    public void CheckShortcutsAtStart()
    {
        foreach (var c in HotkeyCatalog.All)
            foreach (var chord in Hotkeys.Chords(c.Id))
                if (HotkeyKeys.TakenByAnotherProgram(chord) == true)
                    Log($"Shortcut {chord} ({c.Title}) is also registered system-wide by another program, so it may not reach SyncSamurai. You can change it in Preferences > Keyboard shortcuts.");
    }
}
