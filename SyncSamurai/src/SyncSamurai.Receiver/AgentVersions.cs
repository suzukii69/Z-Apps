namespace SyncSamurai.Receiver;

/// <summary>What an agent of a given version can be asked to do.</summary>
public static class AgentVersions
{
    /// <summary>Starting single jobs and stopping came with 1.2.6.</summary>
    public static bool CanStartAndStop(string? version) => AtLeast(version, new(1, 2, 6));

    /// <summary>Reporting each file, for the Device Monitor's file list, came with 1.3.1.</summary>
    public static bool ReportsFiles(string? version) => AtLeast(version, new(1, 3, 1));

    private static bool AtLeast(string? version, Version wanted) =>
        Version.TryParse((version ?? "").Split('(', '+', ' ')[0].TrimStart('v'), out var v) && v >= wanted;
}
