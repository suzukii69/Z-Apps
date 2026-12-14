using System.IO;
using System.Windows.Data;
using System.Windows.Input;
using SyncSamurai.App.Infrastructure;
using SyncSamurai.Core;
using SyncSamurai.Core.Automation;
using SyncSamurai.Core.State;

namespace SyncSamurai.App.ViewModels;

/// <summary>
/// What is on screen: one job (with its saved results), or the All Jobs / Backup Jobs / Sync Jobs overview.
/// The last thing looked at is remembered and shown again next time.
/// </summary>
public sealed partial class MainViewModel
{
    public const string AllJobs = "all";

    private string? _overview;
    private bool _viewRestored;
    private JobItemViewModel? _runningJob;
    private readonly PathProbe _probe = new(wait: TimeSpan.FromSeconds(3));
    private bool _checkingConnections;

    /// <summary>Null while a job is shown.</summary>
    public string? Overview => _overview;
    public bool ShowsOverview => _overview is not null && Jobs.Count > 0;
    public string OverviewTitle => _overview is null or AllJobs ? "All Jobs" : _overview;
    public ListCollectionView? OverviewJobs { get; private set; }
    public string OverviewCounts { get; private set; } = "";

    public string CountDone { get; private set; } = "";
    public string CountEqual { get; private set; } = "";

    public ICommand ToggleFolderCommand { get; private set; } = null!;
    public ICommand ToggleLogCommand { get; private set; } = null!;

    private void InitViewCommands()
    {
        ToggleFolderCommand = new RelayCommand(p =>
        {
            if (p is not RowViewModel { HasChildren: true } row) return;
            row.IsExpanded = !row.IsExpanded;
            ApplyFilter();
        });
        ToggleLogCommand = new RelayCommand(() => PreferAppLog(UsesJobLog), () => !IsBusy && _jobLog.Count > 0);
    }

    // ---------------- which view ----------------

    private void RestoreView()
    {
        string last = Settings.LastView;
        var job = last.StartsWith("job:", StringComparison.Ordinal) ? Jobs.FirstOrDefault(j => j.Job.Id == last[4..]) : null;
        if (job is not null) Selected = job;
        else if (last.Length > 0 && !last.StartsWith("job:", StringComparison.Ordinal)) ShowOverview(last);
        else Selected = Jobs.FirstOrDefault();
        _viewRestored = true;
    }

    private void Remember(string view)
    {
        if (!_viewRestored || Settings.LastView == view) return;
        Settings.LastView = view;
        try { Settings.Save(_paths); } catch { /* not important */ }
    }

    public void ShowOverview(string key)
    {
        _overview = key;
        Selected = null;
        OverviewJobs = new ListCollectionView(Jobs)
        {
            Filter = o => _overview is null or AllJobs || (o is JobItemViewModel j && j.GroupName == _overview),
        };
        OverviewJobs.SortDescriptions.Add(new System.ComponentModel.SortDescription(nameof(JobItemViewModel.Name), System.ComponentModel.ListSortDirection.Ascending));
        Remember(key);
        CountOverview();
        RaiseOverview();
        CheckConnections();
    }

    private void RaiseOverview()
    {
        foreach (var n in new[] { nameof(Overview), nameof(ShowsOverview), nameof(OverviewTitle), nameof(OverviewJobs) }) Raise(n);
    }

    private void CountOverview()
    {
        if (_overview is null) return;
        var shown = Jobs.Where(j => _overview == AllJobs || j.GroupName == _overview).ToList();
        string counts = Plural(shown.Count, "job") + string.Concat(shown.GroupBy(j => j.BadgeText).OrderByDescending(g => g.Count())
            .Select(g => $"  ·  {g.Count()} {g.Key.Trim('(', ')').ToLowerInvariant()}"));
        if (counts == OverviewCounts) return;
        OverviewCounts = counts;
        Raise(nameof(OverviewCounts));
    }

    private void OnJobSelected(JobItemViewModel? job)
    {
        if (job is not null)
        {
            if (_overview is not null) { _overview = null; RaiseOverview(); }
            Remember("job:" + job.Job.Id);
            _ = LoadResultsAsync(job);
        }
        _preferAppLog = false;
        LoadJobLog(job);
    }

    // ---------------- saved results ----------------

    /// <summary>Picks up statuses written by this app, the command line or the background service.</summary>
    private void RefreshRecords()
    {
        foreach (var job in Jobs)
        {
            var stamp = RunRecords.Stamp(_paths, job.Job.Id);
            if (stamp == job.RecordStamp && job.Record is not null) continue;
            job.RecordStamp = stamp;
            var record = RunRecords.LoadStatus(_paths, job.Job.Id);
            if (record is null) continue;
            job.SetRecord(record);
            if (job == Selected) { _ = LoadResultsAsync(job); LoadJobLog(job); }
        }
        CountOverview();
    }

    private async Task LoadResultsAsync(JobItemViewModel job)
    {
        if (job == _runningJob || job.AnalysisIsFresh) return;
        if (job.Record?.ItemsUtc is not { } when || job.ResultsUtc == when || job.ClearedResultsUtc == when) return;
        string id = job.Job.Id;
        var rows = await Task.Run(() => RowViewModel.FromRecord(RunRecords.LoadItems(_paths, id)));
        if (job == _runningJob || job.AnalysisIsFresh || rows.Count == 0) return;
        job.SetSavedRows(rows, when);
        if (Selected != job) return;
        Filter = rows.Any(r => r.IsChange) ? RowFilter.Changes : RowFilter.All;
        ApplyFilter();
    }

    /// <summary>The run's rows are already on screen, so only the status is read back.</summary>
    private void AfterRun()
    {
        var job = _runningJob;
        _runningJob = null;
        if (job is null) return;
        job.RecordStamp = RunRecords.Stamp(_paths, job.Job.Id);
        if (RunRecords.LoadStatus(_paths, job.Job.Id) is { } record)
        {
            job.ResultsUtc = record.ItemsUtc;
            // Keep the wording the run just gave the job; only the badge and icon come from the saved status.
            string text = job.StatusText;
            job.SetRecord(record);
            job.StatusText = text;
        }
        if (job == Selected) LoadJobLog(job);
        CountOverview();
    }

    /// <summary>Automatic jobs: are both folders there right now? Checked in the background (a sleeping NAS is slow).</summary>
    private void CheckConnections()
    {
        if (_checkingConnections) return;
        var jobs = Jobs.Where(j => j.Job.Automation.Enabled && j.Job.Automation.HasAnyTrigger)
            .Select(j => (Item: j, j.Job.LeftPath, j.Job.RightPath)).ToList();
        foreach (var j in Jobs.Where(j => !(j.Job.Automation.Enabled && j.Job.Automation.HasAnyTrigger))) j.Reachable = null;
        if (jobs.Count == 0) return;
        _checkingConnections = true;
        bool There(string path) => VolumePath.TryResolve(path) is { } real && _probe.IsReachable(real);
        Task.Run(() => jobs.Select(j => (j.Item, Ok: There(j.LeftPath) && There(j.RightPath))).ToList()).ContinueWith(t =>
        {
            _checkingConnections = false;
            if (t.IsFaulted) return;
            foreach (var (item, ok) in t.Result) item.Reachable = ok;
            CountOverview();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    // ---------------- folder tree ----------------

    public bool TreeView
    {
        get => Settings.ResultsTree;
        set
        {
            if (Settings.ResultsTree == value) return;
            Settings.ResultsTree = value;
            try { Settings.Save(_paths); } catch { /* not important */ }
            Raise();
            ApplyFilter();
        }
    }

    /// <summary>In tree view: the matching rows with the folders they sit in, each folder's contents under it.</summary>
    private List<RowViewModel> Arrange(JobItemViewModel job, List<RowViewModel> matching)
    {
        if (!TreeView)
        {
            foreach (var r in matching) { r.Depth = 0; r.HasChildren = false; }
            return matching;
        }
        var wanted = new HashSet<RowViewModel>(matching);
        foreach (var row in matching)
        {
            for (int cut = row.RelPath.LastIndexOf('\\'); cut > 0; cut = row.RelPath.LastIndexOf('\\', cut - 1))
            {
                if (job.FindRow(row.RelPath[..cut]) is { } parent && !wanted.Add(parent)) break;
            }
        }
        // '\' sorted before every other character keeps "Photos\a" next to "Photos", not after "Photos old".
        var ordered = wanted.OrderBy(r => r.RelPath.Replace('\\', '\u0001'), StringComparer.OrdinalIgnoreCase).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            var r = ordered[i];
            r.Depth = r.RelPath.Count(c => c == '\\');
            r.HasChildren = r.IsDir && i + 1 < ordered.Count
                            && ordered[i + 1].RelPath.StartsWith(r.RelPath + "\\", StringComparison.OrdinalIgnoreCase);
        }
        var shown = new List<RowViewModel>(ordered.Count);
        string? closed = null;
        foreach (var r in ordered)
        {
            if (closed is not null && r.RelPath.StartsWith(closed, StringComparison.OrdinalIgnoreCase)) continue;
            closed = r.HasChildren && !r.IsExpanded ? r.RelPath + "\\" : null;
            shown.Add(r);
        }
        return shown;
    }

    // ---------------- the log under a job ----------------

    private List<string> _jobLog = new();
    private bool _preferAppLog;

    private bool UsesJobLog => !_preferAppLog && !IsBusy && _jobLog.Count > 0;
    public System.Collections.IEnumerable ShownLog => UsesJobLog ? _jobLog : LogLines;
    public string LogSourceText => UsesJobLog ? "This job's last run  ⇄  app log" : "App log  ⇄  this job's last run";
    public bool CanSwitchLog => !IsBusy && _jobLog.Count > 0;

    private void PreferAppLog(bool app)
    {
        _preferAppLog = app;
        RaiseLogSource();
    }

    private void RaiseLogSource()
    {
        Raise(nameof(ShownLog)); Raise(nameof(LogSourceText)); Raise(nameof(CanSwitchLog));
    }

    private void LoadJobLog(JobItemViewModel? job)
    {
        _jobLog = new();
        if (job is not null)
        {
            try
            {
                var newest = new DirectoryInfo(JobCleanup.LogsDirOf(_paths, job.Job)) is { Exists: true } dir
                    ? dir.EnumerateFiles("*.log").OrderByDescending(f => f.Name, StringComparer.Ordinal).FirstOrDefault()
                    : null;
                if (newest is not null) _jobLog = File.ReadLines(newest.FullName).TakeLast(500).ToList();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* being written */ }
        }
        RaiseLogSource();
    }
}
