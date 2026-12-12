namespace SyncSamurai.Core.Scanning;

/// <summary>
/// Folder choices made in the "Choose folders" window are stored as ordinary exclude rules of the form "/Photos/2024/"
/// (a leading slash anchors the rule to the job's top folder). This reads and writes just those rules and leaves
/// every other exclude pattern alone.
/// </summary>
public static class FolderRules
{
    /// <summary>The rule for one folder, given its path from the job's top folder.</summary>
    public static string Rule(string rel) => "/" + rel.Replace('\\', '/').Trim('/') + "/";

    /// <summary>True for a rule written by the folder chooser: "/a/b/" with no wildcards.</summary>
    public static bool IsFolderRule(string line, out string rel)
    {
        rel = "";
        string t = line.Trim().Replace('\\', '/');
        if (t.Length < 3 || t[0] != '/' || t[^1] != '/') return false;
        if (t.IndexOfAny(new[] { '*', '?' }) >= 0) return false;
        rel = t.Trim('/');
        return rel.Length > 0;
    }

    /// <summary>The folders (paths from the top folder) that the rules exclude.</summary>
    public static HashSet<string> Excluded(IEnumerable<string> lines)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var l in lines) if (IsFolderRule(l, out var rel)) set.Add(rel);
        return set;
    }

    /// <summary>
    /// The exclude lines with the old folder rules replaced by the given folders. A folder inside an excluded folder
    /// needs no rule of its own. Other lines keep their order and come first.
    /// </summary>
    public static List<string> Merge(IEnumerable<string> lines, IEnumerable<string> excludedFolders)
    {
        var result = lines.Where(l => !string.IsNullOrWhiteSpace(l) && !IsFolderRule(l, out _)).ToList();
        var all = excludedFolders.Select(f => f.Replace('\\', '/').Trim('/')).Where(f => f.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var f in all)
        {
            bool covered = all.Any(a => !a.Equals(f, StringComparison.OrdinalIgnoreCase) &&
                                        f.StartsWith(a + "/", StringComparison.OrdinalIgnoreCase));
            if (!covered) result.Add(Rule(f));
        }
        return result;
    }
}
