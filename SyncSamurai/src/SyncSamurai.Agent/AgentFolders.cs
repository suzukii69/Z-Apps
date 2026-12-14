using SyncSamurai.Protocol;

namespace SyncSamurai.Agent;

/// <summary>Backups, syncs and restores on this computer never work in the same folder at the same time.</summary>
internal static class AgentFolders
{
    /// <summary>Claims a folder for a job, or returns null and says who has it. A folder that isn't a full path isn't claimed.</summary>
    public static FolderClaim? Claim(string who, string folder, out FolderInUse? inUse) =>
        FolderClaim.TryAcquire(Path.Combine(AgentConfig.Folder, "locks", "folders"), $"{Environment.ProcessId}:{who}", $"'{who}'",
            Path.IsPathFullyQualified(folder) ? new[] { folder } : Array.Empty<string>(), out inUse);
}
