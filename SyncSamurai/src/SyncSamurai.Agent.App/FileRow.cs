using System.ComponentModel;
using Avalonia;
using Avalonia.Media;
using SyncSamurai.Protocol;

namespace SyncSamurai.AgentApp;

/// <summary>A line of the file list, laid out as sync programs do: what is on this side, the way it goes, and what has
/// arrived on the other. A line is a file, or a job or folder that holds files.</summary>
public sealed class FileRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    private readonly string _kind = "";

    public FileRow(RunItem i)
    {
        Id = i.Id;
        Job = i.Job;
        Size = i.Size;
        int slash = i.Path.LastIndexOf('/');
        Name = i.Path[(slash + 1)..];
        Folder = slash < 0 ? "" : i.Path[..slash];
        Modified = Text.Date(i.MtimeMs);
        _kind = i.Action;
        ActionText = i.Action switch
        {
            "get" => "Copy from the PC",
            "conflict" => "Keep both",
            "delete" => "Remove here",
            "delete-pc" => "Remove on the PC",
            "copy" => "Copy to the target",
            _ => "Copy to the PC",
        };
        Apply(i);
    }

    /// <summary>A job or folder line.</summary>
    public FileRow(string key) => Key = key;

    public int Id { get; }
    public string Key { get; } = "";
    public bool IsHeader => Key.Length > 0;
    public bool IsJob => IsHeader && !Key.Contains('\n');
    public bool IsFolder => IsHeader && !IsJob;
    public bool IsFile => !IsHeader;
    public string Job { get; } = "";
    /// <summary>The file's name, or the job's or folder's.</summary>
    public string Name { get; private set; } = "";
    public string Folder { get; } = "";
    public long Size { get; private set; }
    public string Modified { get; } = "";
    public string State { get; private set; } = "";
    public int Percent { get; private set; }
    public bool IsCopying => State == "copying";

    public string Chevron { get; private set; } = "";
    public Thickness Indent { get; private set; } = new(2, 0, 0, 0);
    public FontWeight Weight => IsHeader ? FontWeight.SemiBold : FontWeight.Normal;
    public string LeftSize { get; private set; } = "";
    public string LeftDate { get; private set; } = "";
    public string RightSize { get; private set; } = "";
    public string RightDate { get; private set; } = "";
    /// <summary>The mark between the two sides.</summary>
    public string Arrow { get; private set; } = "";
    public IBrush ArrowColor { get; private set; } = Brushes.Gray;
    public string ActionText { get; } = "";
    public string Status { get; private set; } = "";

    private static readonly IBrush Green = new SolidColorBrush(Color.Parse("#2E9E3E"));
    private static readonly IBrush Red = new SolidColorBrush(Color.Parse("#D13438"));
    private static readonly IBrush Grey = new SolidColorBrush(Color.Parse("#8A8F96"));

    /// <summary>How much of this file has reached the far side.</summary>
    private long Arrived => State == "done" ? Size : IsCopying ? Size * Percent / 100 : 0;

    public void Apply(RunItem i)
    {
        State = i.State;
        Percent = i.Percent;
        Status = i.State switch
        {
            "copying" => $"Copying {i.Percent}%",
            "done" => "Done",
            "failed" => "Failed: " + i.Message,
            _ => "Waiting",
        };

        bool removing = _kind.StartsWith("delete"), done = State == "done";
        (Arrow, ArrowColor) = State switch
        {
            "done" => (removing ? "✕" : "=", Green),
            "failed" => ("!", Red),
            "copying" => ("", Green),   // the spinning arrows are drawn instead
            _ => (removing ? "✕" : _kind == "get" ? "⇦" : _kind == "conflict" ? "⇔" : "⇨", Grey),
        };
        // The side the file comes from keeps its size and date; the other one fills in as it arrives.
        string size = Text.Bytes(Size), there = done ? size : IsCopying ? Text.Bytes(Arrived) : "", when = done ? Modified : "";
        (LeftSize, LeftDate, RightSize, RightDate) = _kind switch
        {
            "get" => (there, when, size, Modified),
            "delete" => done ? ("", "", "", "") : (size, Modified, "", ""),
            "delete-pc" => done ? ("", "", "", "") : ("", "", size, Modified),
            _ => (size, Modified, there, when),
        };
        Changed(nameof(State), nameof(Percent), nameof(Status), nameof(IsCopying), nameof(Arrow), nameof(ArrowColor),
            nameof(LeftSize), nameof(LeftDate), nameof(RightSize), nameof(RightDate));
    }

    /// <summary>Where the line sits in the tree.</summary>
    public void Place(int depth)
    {
        if (Indent.Left == 2 + depth * 16) return;
        Indent = new(2 + depth * 16, 0, 0, 0);
        Changed(nameof(Indent));
    }

    /// <summary>What a job or folder line says about everything under it.</summary>
    public void Sum(FileTree.Line<FileRow> line)
    {
        int count = line.Files.Count, done = 0, failed = 0;
        long size = 0, arrived = 0;
        FileRow? copying = null;
        foreach (var f in line.Files)
        {
            size += f.Size;
            arrived += f.Arrived;
            if (f.State == "done") done++;
            else if (f.State == "failed") failed++;
            else if (f.IsCopying) copying = f;
        }
        Name = line.Name;
        Size = size;
        Chevron = line.Open ? "⌄" : "›";
        LeftSize = Text.Bytes(size);
        LeftDate = RightDate = "(Folder)";
        RightSize = arrived > 0 ? Text.Bytes(arrived) : "";
        (Arrow, ArrowColor) = failed > 0 ? ("!", Red) : done == count ? ("=", Green) : ("○", copying is null ? Grey : Green);
        Status = (copying is not null ? (line.Open ? "Copying · " : $"Copying {copying.Name} · ") : "") +
                 $"{done:N0} of {count:N0} done" + (failed > 0 ? $" · {failed:N0} failed" : "");
        Changed(nameof(Name), nameof(Chevron), nameof(LeftSize), nameof(LeftDate), nameof(RightSize), nameof(RightDate),
            nameof(Arrow), nameof(ArrowColor), nameof(Status));
    }

    private void Changed(params string[] names)
    {
        foreach (var p in names) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(p));
    }
}
