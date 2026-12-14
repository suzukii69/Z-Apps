using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using SyncSamurai.Protocol;

namespace SyncSamurai.App.Infrastructure;

/// <summary>A newer SyncSamurai Pro found at the update location.</summary>
public sealed record UpdateInfo(Version Version, string Location, string File, string? Sha256, string Notes)
{
    public string Text => Updater.Display(Version);
}

/// <summary>
/// Looks for, downloads and installs newer versions of SyncSamurai itself. The update location is either a web
/// address (https) or a folder / network share that holds <c>latest.json</c> and the setup file, or simply the
/// folders <c>tools\Build-Dist.ps1</c> produces (<c>v1.0-Beta\SyncSamuraiPro-Setup_v1.0-Beta.exe</c>). The libraries and .NET are
/// bundled inside every setup, so installing a newer setup is also how those get updated.
/// </summary>
public static class Updater
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    public static Version Current => Parse(AppVersion.Text) ?? new Version(1, 0, 0, 0);

    /// <summary>Reads "1.1.0(Beta)", "1.1.0-Beta" or "1.1.0" (a missing third number counts as 0). The fourth part is 0 for a
    /// beta and 1 for a finished release, so 1.1.0 finished counts as newer than 1.1.0(Beta).</summary>
    public static Version? Parse(string? s)
    {
        var m = Regex.Match((s ?? "").Trim(), @"^(\d{1,4})\.(\d{1,4})(?:\.(\d{1,4}))?(\(Beta\)|-Beta)?$", RegexOptions.IgnoreCase);
        return m.Success ? new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value),
            m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0, m.Groups[4].Success ? 0 : 1) : null;
    }

    public static string Display(Version v) => $"{v.Major}.{v.Minor}.{v.Build}{(v.Revision == 0 ? "(Beta)" : "")}";

    private static bool IsWeb(string source) => source.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                                                source.StartsWith("https://", StringComparison.OrdinalIgnoreCase);

    /// <summary>Returns the newest version found if it is newer than this one, otherwise null. Throws with a plain message if the location can't be read.</summary>
    public static async Task<UpdateInfo?> CheckAsync(string source, CancellationToken ct = default)
    {
        source = (source ?? "").Trim().Trim('"');
        if (source.Length == 0) throw new InvalidOperationException("No update location is set yet.");
        UpdateInfo? found = IsWeb(source) ? await FromWebAsync(source, ct) : FromFolder(source);
        return found is not null && found.Version > Current ? found : null;
    }

    private static async Task<UpdateInfo?> FromWebAsync(string source, CancellationToken ct)
    {
        if (!source.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Web update locations must start with https:// (plain http isn't safe for downloading programs).");
        string manifestUrl = source.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? source : source.TrimEnd('/') + "/latest.json";
        string json;
        try { json = await Http.GetStringAsync(manifestUrl, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        { throw new InvalidOperationException("Couldn't reach the update location: " + ex.Message); }
        return FromManifest(json, manifestUrl[..(manifestUrl.LastIndexOf('/') + 1)], requireHash: true);
    }

    private static UpdateInfo? FromFolder(string folder)
    {
        if (!Directory.Exists(folder)) throw new InvalidOperationException("The update folder can't be reached: " + folder);
        string manifest = Path.Combine(folder, "latest.json");
        if (File.Exists(manifest)) return FromManifest(File.ReadAllText(manifest), folder, requireHash: false);

        // No manifest: take the highest SyncSamuraiPro-Setup_v*.exe (setups of the old, pre-Pro numbering are ignored) in the folder or its v* sub-folders.
        UpdateInfo? best = null;
        foreach (string f in Directory.EnumerateFiles(folder, "SyncSamuraiPro-Setup_v*.exe", SearchOption.AllDirectories))
        {
            if (f.Split(Path.DirectorySeparatorChar).Length - folder.Split(Path.DirectorySeparatorChar).Length > 2) continue;
            var m = Regex.Match(Path.GetFileName(f), @"_v(\d+\.\d+(\.\d+)?(-Beta)?)\.exe$", RegexOptions.IgnoreCase);
            if (!m.Success || Parse(m.Groups[1].Value) is not { } v) continue;
            if (best is null || v > best.Version) best = new UpdateInfo(v, Path.GetDirectoryName(f)!, Path.GetFileName(f), null, "");
        }
        return best;
    }

    private static UpdateInfo? FromManifest(string json, string location, bool requireHash)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        string? ver = r.TryGetProperty("version", out var v) ? v.GetString() : null;
        string? file = r.TryGetProperty("file", out var f) ? f.GetString() : null;
        string? sha = r.TryGetProperty("sha256", out var h) ? h.GetString() : null;
        string notes = r.TryGetProperty("notes", out var n) ? (n.ValueKind == JsonValueKind.Array ? string.Join("\n", n.EnumerateArray().Select(x => "• " + x.GetString())) : n.GetString() ?? "") : "";
        if (Parse(ver) is not { } version || string.IsNullOrWhiteSpace(file))
            throw new InvalidOperationException("The update information (latest.json) isn't in the expected format.");
        if (file.Contains('/') || file.Contains('\\') || !file.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("The update information names a file that isn't a plain setup program.");
        if (requireHash && string.IsNullOrWhiteSpace(sha))
            throw new InvalidOperationException("The update information has no checksum (sha256), so it can't be trusted.");
        return new UpdateInfo(version, location, file, sha, notes);
    }

    /// <summary>Gets the setup file into a temporary folder (copying or downloading it) and checks its checksum. Returns its path.</summary>
    public static async Task<string> FetchAsync(UpdateInfo info, IProgress<double>? progress, CancellationToken ct = default)
    {
        string dir = Path.Combine(Path.GetTempPath(), "SyncSamurai-Update");
        Directory.CreateDirectory(dir);
        string target = Path.Combine(dir, info.File);
        string part = target + ".part";
        if (IsWeb(info.Location))
        {
            using var resp = await Http.GetAsync(info.Location.TrimEnd('/') + "/" + Uri.EscapeDataString(info.File), HttpCompletionOption.ResponseHeadersRead, ct);
            resp.EnsureSuccessStatusCode();
            long total = resp.Content.Headers.ContentLength ?? 0;
            await using var src = await resp.Content.ReadAsStreamAsync(ct);
            await using var dst = File.Create(part);
            var buf = new byte[81920]; long done = 0; int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                if (total > 0) progress?.Report((double)done / total);
            }
        }
        else
        {
            string from = Path.Combine(info.Location, info.File);
            await using var src = File.OpenRead(from);
            await using var dst = File.Create(part);
            var buf = new byte[1 << 20]; long done = 0, total = src.Length; int n;
            while ((n = await src.ReadAsync(buf, ct)) > 0)
            {
                await dst.WriteAsync(buf.AsMemory(0, n), ct);
                done += n;
                progress?.Report((double)done / Math.Max(1, total));
            }
        }
        if (!string.IsNullOrWhiteSpace(info.Sha256))
        {
            string actual;
            await using (var fs = File.OpenRead(part)) actual = Convert.ToHexString(await SHA256.HashDataAsync(fs, ct));
            if (!actual.Equals(info.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                File.Delete(part);
                throw new InvalidOperationException("The downloaded file doesn't match its checksum, so it was thrown away. Nothing was installed.");
            }
        }
        File.Move(part, target, overwrite: true);
        return target;
    }

    /// <summary>Starts the setup quietly (it closes this program, keeps all settings, installs and reopens SyncSamurai).</summary>
    public static void StartSetup(string setupPath)
    {
        bool allUsers = (Environment.ProcessPath ?? "").StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), StringComparison.OrdinalIgnoreCase);
        var start = new ProcessStartInfo(setupPath, "/SILENT /SUPPRESSMSGBOXES /NORESTART /RELAUNCH " + (allUsers ? "/ALLUSERS" : "/CURRENTUSER")) { UseShellExecute = true };
        // Ask for approval here: left to itself Setup restarts its own file to get it, which Windows can refuse (error 5).
        if (allUsers) start.Verb = "runas";
        Process.Start(start);
    }
}
