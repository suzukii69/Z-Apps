using System.Windows;
using System.Windows.Media.Imaging;
using SyncSamurai.Core;

namespace SyncSamurai.App.Infrastructure;

/// <summary>Puts the chosen logo where every window, picture and the tray icon look for it.</summary>
public static class LogoManager
{
    public static string Current { get; private set; } = Logos.Default;
    public static event Action? Changed;

    public static Uri Picture(string id) => new($"pack://application:,,,/Assets/logos/{id}.png");
    public static Uri IconFile(string id) => new($"pack://application:,,,/Assets/logos/{id}.ico");

    public static void Apply(string? id)
    {
        Current = Logos.Find(id);
        var res = Application.Current.Resources;
        res["AppLogo"] = new BitmapImage(Picture(Current));
        // The largest frame of the .ico: Windows scales it down for the title bar and taskbar.
        var frames = BitmapDecoder.Create(IconFile(Current), BitmapCreateOptions.None, BitmapCacheOption.OnLoad).Frames;
        res["AppIcon"] = frames.OrderByDescending(f => f.PixelWidth).First();
        Changed?.Invoke();
    }
}
