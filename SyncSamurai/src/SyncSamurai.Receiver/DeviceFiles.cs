using System.Text;
using System.Text.Json;
using SyncSamurai.Core;
using SyncSamurai.Protocol;

namespace SyncSamurai.Receiver;

/// <summary>
/// The files of a device's running (or last) backup, for the Device Monitor. A device reports only what changed, about
/// once a second, and each change is added to "device-status\&lt;id&gt;.files": the first line names the run, then one file
/// change to a line. The receiver (maybe the service) writes it; the app reads on from where it got to.
/// </summary>
public static class DeviceFiles
{
    /// <summary>Files of one run that are listed; the rest are only counted, in the job's totals.</summary>
    public const int MaxFiles = 50_000;
    private const long MaxBytes = 64 * 1024 * 1024;
    private static readonly object Gate = new();

    private static string FileOf(AppPaths p, string id) =>
        id.Length is > 0 and <= 64 && id.All(char.IsLetterOrDigit) ? Path.Combine(p.DataDir, "device-status", id + ".files")
            : throw new ArgumentException("bad device id");

    public static void Append(AppPaths paths, string id, string runId, IReadOnlyList<FileProgress> changed)
    {
        static string Cut(string? s, int max) => s is null ? "" : s[..Math.Min(s.Length, max)];
        string run = new(Cut(runId, 64).Where(char.IsAsciiLetterOrDigit).ToArray());
        long now = Api.ToUnixMs(DateTime.UtcNow);
        var lines = new StringBuilder();
        foreach (var f in changed.Take(5000))
        {
            if (f is null || f.Id < 0 || f.Id >= MaxFiles) continue;
            var clean = new FileProgress(f.Id, Cut(f.Job, 120), Cut(f.Path, 500), Math.Clamp(f.Size, 0, long.MaxValue / 1000),
                Math.Clamp(f.MtimeMs, 0, 253_000_000_000_000), Cut(f.Action, 12), Cut(f.State, 8), Math.Clamp(f.Percent, 0, 100),
                Cut(f.Message, 200), now);
            lines.Append(JsonSerializer.Serialize(clean, Api.Json)).Append('\n');
        }
        if (lines.Length == 0 || run.Length == 0) return;
        string file = FileOf(paths, id);
        lock (Gate)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                bool same = FirstLine(file) == run;
                if (same && new FileInfo(file).Length > MaxBytes) return;
                using var stream = new FileStream(file, same ? FileMode.Append : FileMode.Create, FileAccess.Write, FileShare.Read | FileShare.Delete);
                var bytes = Encoding.UTF8.GetBytes(same ? lines.ToString() : run + "\n" + lines);
                stream.Write(bytes);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* only the monitor misses out */ }
        }
    }

    private static string FirstLine(string file)
    {
        try
        {
            using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete));
            return reader.ReadLine() ?? "";
        }
        catch (FileNotFoundException) { return ""; }
    }

    public static void Forget(AppPaths paths, string id)
    {
        try { File.Delete(FileOf(paths, id)); }
        catch (Exception ex) when (ex is IOException or DirectoryNotFoundException or UnauthorizedAccessException) { }
    }

    /// <summary>One device's list as far as it has been read.</summary>
    public sealed class Reader(AppPaths paths, string id)
    {
        private long _at;

        public string RunId { get; private set; } = "";
        public Dictionary<int, FileProgress> Files { get; } = new();

        /// <summary>Takes in what was added since last time; true if anything changed.</summary>
        public bool Read()
        {
            try
            {
                string file = FileOf(paths, id);
                if (!File.Exists(file)) return Reset("");
                string run = FirstLine(file);
                using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                bool changed = (run != RunId || stream.Length < _at) && Reset(run);
                if (stream.Length == _at) return changed;
                stream.Position = _at;
                var added = new byte[stream.Length - _at];
                int got = stream.ReadAtLeast(added, added.Length, throwOnEndOfStream: false);
                int end = Array.LastIndexOf(added, (byte)'\n', got - 1, got);   // a line still being written waits for next time
                if (end < 0) return changed;
                _at += end + 1;
                foreach (var line in Encoding.UTF8.GetString(added, 0, end).Split('\n'))
                {
                    if (!line.StartsWith('{')) continue;
                    try
                    {
                        if (JsonSerializer.Deserialize<FileProgress>(line, Api.Json) is not { } f) continue;
                        Files[f.Id] = f;
                        changed = true;
                    }
                    catch (JsonException) { /* a damaged line is passed over */ }
                }
                return changed;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
        }

        private bool Reset(string run)
        {
            bool had = Files.Count > 0;
            Files.Clear();
            RunId = run;
            _at = 0;
            return had;
        }
    }
}
