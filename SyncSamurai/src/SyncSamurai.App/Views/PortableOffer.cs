using System.Windows;
using SyncSamurai.Core;

namespace SyncSamurai.App.Views;

/// <summary>Asks whether a folder on a removable drive should be followed by the drive's name instead of its letter.</summary>
internal static class PortableOffer
{
    /// <summary>The portable form of the folder if there is one and the user wants it, otherwise the folder as given.</summary>
    public static string Ask(Window? owner, string path)
    {
        if (PortableDrives.FormOf(path) is not { } portable) return path;
        VolumePath.IsLabelPath(portable, out var label);
        var answer = ThemedBox.Show(owner,
            $"A removable drive with the volume name '{label}' was detected.\n\n" +
            $"We suggest the portable folder path\n{portable}\n" +
            $"instead of\n{path}\n\n" +
            "The drive is then found even if Windows gives it another letter.\n\nUse the portable folder path?",
            "Removable drive detected", MessageBoxButton.YesNo, MessageBoxImage.Question);
        return answer == MessageBoxResult.Yes ? portable : path;
    }
}
