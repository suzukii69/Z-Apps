using SyncSamurai.Protocol;
using System.Text.RegularExpressions;
using SyncSamurai.Core.Models;

namespace SyncSamurai.Core.Scanning;

/// <summary>
/// Decides which paths take part in a job.
/// Pattern rules: '*' matches within one folder level, '**' matches across levels, '?' one character.
/// A pattern without '/' matches the item name anywhere; with '/' it matches the path from the job root.
/// A trailing '/' makes a pattern match folders only. GoodSync's forms work too, so a pasted GoodSync list does what it did there:
/// "name *.tmp" (match the item name anywhere) and "path /Photos/Raw" (match the path from the job's top folder).
/// </summary>
public sealed class PathFilter
{
    public const string DataFolderName = "_ssync";
    public const string TempSuffix = ".ssync-tmp";
    public const string GoodSyncFolderName = "_gsdata_";

    private readonly FilterOptions _opt;
    private readonly List<Rule> _include;
    private readonly List<Rule> _exclude;

    private static readonly string[] SystemFolders = { "$RECYCLE.BIN", "System Volume Information" };
    private static readonly Rule[] TempRules =
    {
        Rule.Parse("*.tmp"), Rule.Parse("~$*"), Rule.Parse("Thumbs.db"), Rule.Parse("*.~tmp"),
    };

    public PathFilter(FilterOptions options)
    {
        _opt = options;
        _include = options.Include.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Rule.Parse).ToList();
        _exclude = options.Exclude.Where(p => !string.IsNullOrWhiteSpace(p)).Select(Rule.Parse).ToList();
    }

    public bool HasIncludeRules => _include.Count > 0;

    /// <summary>True if the item (and, for folders, everything inside it) should be ignored.</summary>
    public bool IsExcluded(string relPath, bool isDir, FileAttributes attrs)
    {
        string p = relPath.Replace('\\', '/');
        string name = p[(p.LastIndexOf('/') + 1)..];

        // SyncSamurai's own data folder and in-flight temp files are never synced.
        if (string.Equals(p, DataFolderName, StringComparison.OrdinalIgnoreCase)) return true;
        if (!isDir && name.EndsWith(TempSuffix, StringComparison.OrdinalIgnoreCase)) return true;
        // The note a multi-target job leaves at the top of each target belongs to that target only.
        if (!isDir && !p.Contains('/') && BackupSet.IsSetFile(name)) return true;

        if (_opt.ExcludeGoodSyncData && isDir && string.Equals(name, GoodSyncFolderName, StringComparison.OrdinalIgnoreCase))
            return true;

        if (_opt.ExcludeSystem)
        {
            if (isDir && !p.Contains('/') && SystemFolders.Any(s => s.Equals(name, StringComparison.OrdinalIgnoreCase)))
                return true;
            if (attrs.HasFlag(FileAttributes.System) && attrs.HasFlag(FileAttributes.Hidden)) return true;
        }
        if (_opt.ExcludeHidden && attrs.HasFlag(FileAttributes.Hidden)) return true;
        if (_opt.ExcludeTemp && !isDir && TempRules.Any(r => r.Matches(p, name, isDir))) return true;

        if (_exclude.Any(r => r.Matches(p, name, isDir))) return true;

        // Include rules apply to files only; folders are always walked so matching files inside are found.
        if (!isDir && _include.Count > 0 && !_include.Any(r => r.Matches(p, name, isDir))) return true;

        return false;
    }

    private sealed class Rule
    {
        private readonly Regex _regex;
        private readonly bool _dirOnly;
        private readonly bool _anchored;

        private Rule(Regex regex, bool dirOnly, bool anchored)
        {
            _regex = regex; _dirOnly = dirOnly; _anchored = anchored;
        }

        public static Rule Parse(string pattern)
        {
            string p = pattern.Trim();
            bool? forceAnchor = null;
            if (p.StartsWith("name ", StringComparison.OrdinalIgnoreCase)) { p = p[5..].Trim(); forceAnchor = false; }
            else if (p.StartsWith("path ", StringComparison.OrdinalIgnoreCase)) { p = p[5..].Trim(); forceAnchor = true; }
            p = p.Replace('\\', '/');
            bool dirOnly = p.EndsWith('/');
            p = p.TrimEnd('/');
            bool anchored = forceAnchor ?? p.Contains('/');
            p = p.TrimStart('/');
            return new Rule(new Regex("^" + GlobToRegex(p) + "$",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled), dirOnly, anchored);
        }

        public bool Matches(string path, string name, bool isDir)
        {
            if (_dirOnly && !isDir) return false;
            return _regex.IsMatch(_anchored ? path : name);
        }

        private static string GlobToRegex(string glob)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 0; i < glob.Length; i++)
            {
                char c = glob[i];
                if (c == '*')
                {
                    bool doubleStar = i + 1 < glob.Length && glob[i + 1] == '*';
                    if (doubleStar)
                    {
                        i++;
                        if (i + 1 < glob.Length && glob[i + 1] == '/') { i++; sb.Append("(?:.*/)?"); }
                        else sb.Append(".*");
                    }
                    else sb.Append("[^/]*");
                }
                else if (c == '?') sb.Append("[^/]");
                else sb.Append(Regex.Escape(c.ToString()));
            }
            return sb.ToString();
        }
    }
}
