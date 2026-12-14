using SyncSamurai.Core.Automation;
using SyncSamurai.Core.Execution;

namespace SyncSamurai.App.ViewModels;

/// <summary>
/// Progress of automatic runs, whether this app or the background service is doing them: a bar above the list for the
/// selected job, the bar on each file being copied, and the percentage on the job.
/// </summary>
public sealed partial class MainViewModel
{
    private readonly HashSet<JobItemViewModel> _liveJobs = new();
    private readonly List<RowViewModel> _liveRows = new();
    private (string JobId, DateTime When, long Bytes) _lastLive;

    private bool _isLive;
    private double _livePercent;
    private string _liveText = "", _liveSpeed = "", _liveTitle = "";

    /// <summary>The selected job is being synced by an automatic run.</summary>
    public bool IsLive { get => _isLive; private set => Set(ref _isLive, value); }
    public string LiveTitle { get => _liveTitle; private set => Set(ref _liveTitle, value); }
    public double LivePercent { get => _livePercent; private set => Set(ref _livePercent, value); }
    public string LiveText { get => _liveText; private set => Set(ref _liveText, value); }
    public string LiveSpeed { get => _liveSpeed; private set => Set(ref _liveSpeed, value); }

    private void ShowLiveRuns()
    {
        LiveRun? selected = null;
        foreach (var job in Jobs)
        {
            if (IsBusy && job == _runningJob) continue; // a run started here draws its own progress
            var run = LiveRuns.Read(_paths, job.Job.Id);
            if (run is null)
            {
                if (_liveJobs.Remove(job)) job.RecordStamp = default; // finished: read its result again
                continue;
            }
            _liveJobs.Add(job);
            job.State = JobState.Busy;
            job.StatusText = run.Waiting.Length > 0 ? run.Waiting : $"Running automatically… {run.Percent:0}%";
            if (job == Selected) selected = run;
        }
        ShowSelectedLive(selected);
    }

    private void ShowSelectedLive(LiveRun? run)
    {
        foreach (var row in _liveRows) row.ClearCopying();
        _liveRows.Clear();
        IsLive = run is not null;
        if (run is null || Selected is not { } job) return;

        foreach (var file in run.Files)
        {
            if (job.FindRow(file.Path) is not { } row) continue;
            row.SetCopying(file.Bytes > 0 ? file.Done * 100.0 / file.Bytes : 100);
            _liveRows.Add(row);
        }
        LiveTitle = run.Waiting.Length > 0 ? "Automatic run on hold" : "Running in the background";
        LivePercent = run.Percent;
        if (run.Waiting.Length > 0)
        {
            (LiveText, LiveSpeed, _lastLive) = (run.Waiting, "", default);
            return;
        }
        string name = run.Files.Count > 0 ? "  ·  " + run.Files[0].Path : "";
        LiveText = $"{run.Percent:0}%  ·  {run.Done:N0} of {run.Total:N0}  ·  " +
                   $"{Sizes.Bytes(run.BytesDone)} of {Sizes.Bytes(run.BytesTotal)}{name}";
        double seconds = (run.WhenUtc - _lastLive.When).TotalSeconds;
        if (_lastLive.JobId == job.Job.Id && seconds > 0)
            LiveSpeed = Sizes.Bytes((long)(Math.Max(0, run.BytesDone - _lastLive.Bytes) / seconds)) + "/s";
        else if (_lastLive.JobId != job.Job.Id) LiveSpeed = "";
        _lastLive = (job.Job.Id, run.WhenUtc, run.BytesDone);
    }
}
