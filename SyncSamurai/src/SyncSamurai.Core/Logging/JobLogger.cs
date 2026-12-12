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

    public void Dispose()
    {
        lock (_lock) _writer?.Dispose();
    }
}
