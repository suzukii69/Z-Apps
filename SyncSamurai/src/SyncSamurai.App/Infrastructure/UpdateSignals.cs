using System.Threading;

namespace SyncSamurai.App.Infrastructure;

/// <summary>
/// Named events that let Setup (packaging\ssupdate.exe) see whether SyncSamurai is running a job, and ask it to
/// stop its jobs and close before an update. Names are fixed, so the helper needs no knowledge of data folders.
/// </summary>
public static class UpdateSignals
{
    /// <summary>Set (signalled) while this app is running a job, manual or automatic.</summary>
    public const string BusyName = @"Local\SyncSamurai.JobsRunning";

    /// <summary>Setup signals this to ask every running SyncSamurai to stop its jobs and exit.</summary>
    public const string QuitName = @"Local\SyncSamurai.QuitForUpdate";

    private static EventWaitHandle? _busy;
    private static bool _lastBusy;

    public static void SetBusy(bool busy)
    {
        try
        {
            _busy ??= new EventWaitHandle(false, EventResetMode.ManualReset, BusyName);
            if (busy == _lastBusy) return;
            _lastBusy = busy;
            if (busy) _busy.Set(); else _busy.Reset();
        }
        catch { /* only used by Setup; never worth failing over */ }
    }

    /// <summary>Calls <paramref name="onQuit"/> (on a background thread) when Setup asks the app to close.</summary>
    public static void ListenForQuit(Action onQuit)
    {
        EventWaitHandle quit;
        try { quit = new EventWaitHandle(false, EventResetMode.ManualReset, QuitName); }
        catch { return; }
        new Thread(() =>
        {
            quit.WaitOne();
            onQuit();
        }) { IsBackground = true, Name = "UpdateQuitListener" }.Start();
    }
}
