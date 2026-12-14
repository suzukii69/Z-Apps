namespace SyncSamurai.Core;

/// <summary>Checks shared by Job Options and the main screen's "Change folder".</summary>
public static class JobRules
{
    /// <summary>A problem with a job's two folders, in words, or null if they're fine.</summary>
    public static string? CheckFolders(string leftPath, string rightPath)
    {
        if (leftPath.Length == 0 || rightPath.Length == 0) return "Please choose both a Left and a Right folder.";
        static bool Full(string p) => VolumePath.IsLabelPath(p, out _) || Path.IsPathFullyQualified(p);
        if (!Full(leftPath) || !Full(rightPath))
            return @"Folders need a full path, like D:\Photos, \\NAS\Share\Photos or [DRIVELABEL]:\Photos (a drive found by its label, whatever its letter).";

        // Compare as written for label paths (the drive may not be connected right now).
        static string Norm(string p) => (VolumePath.IsLabelPath(p, out _) ? p : Path.GetFullPath(p)).TrimEnd('\\') + "\\";
        string l = Norm(leftPath), r = Norm(rightPath);
        if (l.StartsWith(r, StringComparison.OrdinalIgnoreCase) || r.StartsWith(l, StringComparison.OrdinalIgnoreCase))
            return "Left and Right must be different folders, and neither may be inside the other.";
        return null;
    }

    /// <summary>Tidies a typed or pasted folder path (spaces and quotes around it).</summary>
    public static string CleanPath(string path) => path.Trim().Trim('"').Trim();
}
