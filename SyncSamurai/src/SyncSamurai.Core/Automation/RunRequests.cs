using System.Text.Json;

namespace SyncSamurai.Core.Automation;

public sealed record PendingRun(string JobId, DateTime NotBeforeUtc);

/// <summary>
/// Runs the user asked for that can't start yet: "when the other job has finished" or "at 14:00". Kept in a file, so
/// they survive closing the app, and taken by whoever runs the automatic jobs (the app or the background service).
/// </summary>
public static class PendingRuns
{
    private static string FileOf(AppPaths p) => Path.Combine(p.DataDir, "pending-runs.json");

    public static List<PendingRun> List(AppPaths paths)
    {
        try { return Read(paths); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    private static List<PendingRun> Read(AppPaths paths) =>
        File.Exists(FileOf(paths)) ? JsonSerializer.Deserialize<List<PendingRun>>(File.ReadAllText(FileOf(paths))) ?? new() : new();

    /// <summary>Asks for a run; a job has at most one waiting, the newest request.</summary>
    public static void Add(AppPaths paths, string jobId, DateTime notBeforeUtc) =>
        Change(paths, list =>
        {
            list.RemoveAll(r => r.JobId == jobId);
            list.Add(new PendingRun(jobId, notBeforeUtc));
            return true;
        });

    /// <summary>False if it wasn't waiting (someone else took it).</summary>
    public static bool Remove(AppPaths paths, string jobId) => Change(paths, list => list.RemoveAll(r => r.JobId == jobId) > 0);

    /// <summary>The job ids that are due and may start now; they are no longer waiting afterwards.</summary>
    public static List<string> Take(AppPaths paths, DateTime nowUtc, Func<string, bool> canStart) =>
        List(paths).Where(r => r.NotBeforeUtc <= nowUtc && canStart(r.JobId) && Remove(paths, r.JobId)).Select(r => r.JobId).ToList();

    private static bool Change(AppPaths paths, Func<List<PendingRun>, bool> change)
    {
        Directory.CreateDirectory(paths.DataDir);
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                using var gate = new FileStream(FileOf(paths) + ".gate", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                List<PendingRun> list;
                try { list = Read(paths); } // not List: a queue that can't be read just now must not be replaced by an empty one
                catch (JsonException)
                {
                    File.Move(FileOf(paths), FileOf(paths) + ".damaged", overwrite: true);
                    list = new();
                }
                if (!change(list)) return false;
                File.WriteAllText(FileOf(paths) + ".tmp", JsonSerializer.Serialize(list));
                File.Move(FileOf(paths) + ".tmp", FileOf(paths), overwrite: true);
                return true;
            }
            catch (IOException) when (attempt < 100) { Thread.Sleep(20); }
        }
    }
}

/// <summary>"Stop that job", for a run in another process (the background service): a small file the run looks for.</summary>
public static class StopRequests
{
    private static string FileOf(AppPaths p, string jobId) => Path.Combine(p.DataDir, "results", JobStore.SafeFileName(jobId) + ".stop");

    public static void Ask(AppPaths paths, string jobId)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileOf(paths, jobId))!);
        File.WriteAllText(FileOf(paths, jobId), "");
    }

    /// <summary>Cancels the returned token when a stop is asked for after now. Dispose when the run ends.</summary>
    public static Watch Follow(AppPaths paths, string jobId, CancellationToken also) => new(FileOf(paths, jobId), also);

    public sealed class Watch : IDisposable
    {
        private readonly CancellationTokenSource _cts;
        private readonly Timer _timer;
        private readonly string _file;

        internal Watch(string file, CancellationToken also)
        {
            _file = file;
            Forget();
            _cts = CancellationTokenSource.CreateLinkedTokenSource(also);
            _timer = new Timer(_ =>
            {
                if (!File.Exists(_file)) return;
                try { _cts.Cancel(); } catch (ObjectDisposedException) { /* the run just ended */ }
            }, null, 500, 500);
        }

        public CancellationToken Token => _cts.Token;

        private void Forget()
        {
            try { File.Delete(_file); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        public void Dispose()
        {
            _timer.Dispose();
            Forget();
            _cts.Dispose();
        }
    }
}
