namespace SyncSamurai.Core.Logging;

/// <summary>
/// Thread-safe per-run log file: "HH:mm:ss  message". Optionally echoes lines to a callback (console/GUI).
/// The file is only created when the first line is written, so quiet automatic runs leave no empty logs behind.
/// </summary>
public sealed class JobLogger : IDisposable
{
    private readonly string? _path;
    private readonly Action<string>? _echo;
    private readonly object _lock = new();
    private StreamWriter? _writer;
    private readonly List<(string Dir, int KeepDays)> _copies = new();

    public JobLogger(string? filePath, Action<string>? echo = null, string? prefix = null)
    {
        _path = filePath;
        _echo = echo;
        Prefix = prefix;
    }

    /// <summary>Path of the log file (it exists only once something was logged).</summary>
    public string? FilePath => _path;

    /// <summary>Added in front of echoed lines (e.g. the job name for automatic runs).</summary>
    public string? Prefix { get; }

    public void Info(string message) => Write("   ", message);
    public void Error(string message) => Write("ERR", message);

    private void Write(string level, string message)
    {
        string line = $"{DateTime.Now:HH:mm:ss} {level} {message}";
        lock (_lock)
        {
            if (_writer is null && _path is not null)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
                _writer = new StreamWriter(new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read)) { AutoFlush = true };
            }
            _writer?.WriteLine(line);
            _echo?.Invoke(Prefix is null ? line : $"{line[..12]}[{Prefix}] {line[12..]}");
        }
    }

    /// <summary>
    /// When the run is over, also leave a copy of its log in this folder (inside the job's own folders), and drop
    /// copies there older than <paramref name="keepDays"/> days (0 = keep all). Never fails the run.
    /// </summary>
    public void AlsoSaveTo(string dir, int keepDays)
    {
        lock (_lock) _copies.Add((dir, keepDays));
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_writer is null) return;
            _writer.Dispose();
            _writer = null;
            foreach (var (dir, keepDays) in _copies) SaveCopy(dir, keepDays);
            _copies.Clear();
        }
    }

    private void SaveCopy(string dir, int keepDays)
    {
        try
        {
            string data = Path.GetDirectoryName(dir)!;
            if (!Directory.Exists(Path.GetDirectoryName(data))) return; // the drive is gone
            if (!Directory.Exists(data)) Directory.CreateDirectory(data).Attributes |= FileAttributes.Hidden;
            Directory.CreateDirectory(dir);
            File.Copy(_path!, Path.Combine(dir, Path.GetFileName(_path!)), overwrite: true);
            if (keepDays <= 0) return;
            foreach (var old in Directory.EnumerateFiles(dir, "*.log"))
                if (File.GetLastWriteTime(old) < DateTime.Now.AddDays(-keepDays)) File.Delete(old);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the run's own log is still kept */ }
    }
}
