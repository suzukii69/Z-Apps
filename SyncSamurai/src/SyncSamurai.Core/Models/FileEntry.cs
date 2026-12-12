namespace SyncSamurai.Core.Models;

/// <summary>One file or folder found while scanning a side. RelPath uses '\' and has no leading separator.</summary>
public sealed record FileEntry(string RelPath, bool IsDir, long Size, long MtimeTicksUtc, FileAttributes Attributes)
{
    public DateTime MtimeUtc => new(MtimeTicksUtc, DateTimeKind.Utc);

    /// <summary>Set when this entry is a symbolic link that should be recreated as a link (LinkHandling.CopyLink).</summary>
    public string? LinkTarget { get; init; }
}

/// <summary>What both sides looked like the last time a path was successfully synced.</summary>
public sealed record StateRecord(string RelPath, bool IsDir, long LSize, long LMtime, long RSize, long RMtime);

public enum Side { Left, Right }

public static class SideExtensions
{
    public static Side Other(this Side s) => s == Side.Left ? Side.Right : Side.Left;
}
