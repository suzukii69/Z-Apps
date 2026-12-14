using System.IO;
using System.Windows;
using System.Windows.Media;

namespace SyncSamurai.App.Infrastructure;

/// <summary>
/// Sound effects for finished and failed jobs. The sounds ship in the "Sounds" folder next to the program (the
/// sub-folders are the groups shown in the list); a choice is stored relative to that folder, or as a full path
/// when the user picked a file of their own.
/// </summary>
public static class SoundFx
{
    public const string DefaultSuccess = @"Positive_Success_Sounds\success-chime.mp3";
    public const string DefaultError = @"Errors_Failures\boing-sound-effect.mp3";

    private static readonly string[] Extensions = [".mp3", ".wav", ".wma", ".m4a", ".aac"];
    private static MediaPlayer? _player;

    public static string Folder => Path.Combine(AppContext.BaseDirectory, "Sounds");

    /// <summary>Every sound in the Sounds folder: (relative path, nice name, group).</summary>
    public static List<(string Key, string Name, string Group)> Library()
    {
        var list = new List<(string, string, string)>();
        try
        {
            if (!Directory.Exists(Folder)) return list;
            foreach (string f in Directory.EnumerateFiles(Folder, "*", SearchOption.AllDirectories)
                         .Where(f => Extensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)))
            {
                string rel = Path.GetRelativePath(Folder, f);
                string group = Path.GetDirectoryName(rel) is { Length: > 0 } d ? d.Replace('_', ' ') : "Other sounds";
                list.Add((rel, Nice(Path.GetFileNameWithoutExtension(f)), group));
            }
        }
        catch { /* no sounds to offer */ }
        return list.OrderBy(x => x.Item3, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Item2, StringComparer.OrdinalIgnoreCase).ToList();
    }

    public static string Nice(string fileName)
    {
        string s = fileName.Replace('_', ' ').Replace('-', ' ').Trim();
        return s.Length == 0 ? fileName : char.ToUpperInvariant(s[0]) + s[1..];
    }

    /// <summary>The file for a stored choice, or null for "no sound" or a file that's gone.</summary>
    public static string? Resolve(string? choice)
    {
        if (string.IsNullOrWhiteSpace(choice)) return null;
        string path = Path.IsPathFullyQualified(choice) ? choice : Path.Combine(Folder, choice);
        return File.Exists(path) ? path : null;
    }

    public static void Play(string? choice)
    {
        string? file = Resolve(choice);
        if (file is null) return;
        var ui = Application.Current?.Dispatcher;
        if (ui is null) return;
        ui.BeginInvoke(() =>
        {
            try
            {
                _player?.Close();
                _player = new MediaPlayer { Volume = 1.0 };
                _player.Open(new Uri(file));
                _player.Play();
            }
            catch { /* no sound device or an unreadable file: stay quiet */ }
        });
    }

    public static void Stop() => Application.Current?.Dispatcher.BeginInvoke(() => { try { _player?.Stop(); } catch { } });
}
