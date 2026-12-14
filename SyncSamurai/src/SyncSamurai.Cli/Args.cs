using System.Text.Json;
using SyncSamurai.Core;
using SyncSamurai.Core.Execution;
using SyncSamurai.Core.Models;
using SyncSamurai.Protocol;
using SyncSamurai.Core.Planning;
using SyncSamurai.Core.Scanning;

namespace SyncSamurai.Cli;

/// <summary>Minimal argument reader: positional words in order, plus --name value / --flag anywhere.</summary>
internal sealed class Args
{
    private static readonly HashSet<string> ValueOptions = new(StringComparer.OrdinalIgnoreCase)
    {
        "--data-dir", "--left", "--right", "--direction", "--conflicts", "--threads", "--change-limit", "--max-fill",
        "--max-delete-percent", "--keep-days", "--time-tolerance", "--exclude", "--include",
        "--every", "--daily", "--days", "--change-delay",
        "--after", "--before", "--from", "--host", "--links", "--max-change-percent", "--max-minutes", "--notify", "--password", "--port", "--reconnect", "--speed-limit", "--start-delay", "--user", "--vault-password", "--wait-before-sync", "--wait-locks", "--folder", "--only", "--existing",
    };

    private readonly List<string> _positional = new();
    private readonly List<(string Name, string? Value)> _options = new();
    private readonly HashSet<int> _used = new();
    private int _next;

    public Args(string[] argv)
    {
        for (int i = 0; i < argv.Length; i++)
        {
            string a = argv[i];
            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                if (ValueOptions.Contains(a))
                {
                    if (i + 1 >= argv.Length) throw new UsageException($"{a} needs a value.");
                    _options.Add((a, argv[++i]));
                }
                else _options.Add((a, null));
            }
            else _positional.Add(a);
        }
    }

    public string? Next() => _next < _positional.Count ? _positional[_next++] : null;

    public string? Option(string name) => Options(name).LastOrDefault();

    public IEnumerable<string> Options(string name)
    {
        var list = new List<string>();
        for (int i = 0; i < _options.Count; i++)
            if (_options[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase) && _options[i].Value is { } v)
            {
                _used.Add(i);
                list.Add(v);
            }
        return list;
    }

    public bool Flag(string name)
    {
        bool found = false;
        for (int i = 0; i < _options.Count; i++)
            if (_options[i].Name.Equals(name, StringComparison.OrdinalIgnoreCase) && _options[i].Value is null)
            {
                _used.Add(i);
                found = true;
            }
        return found;
    }

    public void EnsureAllUsed()
    {
        Option("--data-dir");
        var unknown = _options.Where((o, i) => !_used.Contains(i)).Select(o => o.Name).ToList();
        if (unknown.Count > 0) throw new UsageException($"Unknown option(s): {string.Join(", ", unknown)}");
        if (_next < _positional.Count) throw new UsageException($"Unexpected argument: {_positional[_next]}");
    }
}

internal sealed class ConsoleProgress : IProgress<SyncProgress>
{
    private readonly bool _enabled;
    private DateTime _last = DateTime.MinValue;

    public ConsoleProgress(bool quiet)
    {
        _enabled = quiet && !Console.IsOutputRedirected;
    }

    public void Report(SyncProgress p)
    {
        if (!_enabled || (DateTime.UtcNow - _last).TotalMilliseconds < 250) return;
        _last = DateTime.UtcNow;
        int pct = p.Total == 0 ? 100 : (int)(p.Done * 100L / p.Total);
        string line = $"\r  {pct,3}%  {p.Done:N0}/{p.Total:N0} items  {Program.Bytes(p.BytesDone)} of {Program.Bytes(p.BytesTotal)}";
        Console.Write(line.PadRight(Math.Max(line.Length, Console.WindowWidth - 1)));
    }

    public void Done()
    {
        if (_enabled) Console.WriteLine();
    }
}
