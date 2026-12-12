using System.Runtime.InteropServices;
using System.Windows.Input;
using SyncSamurai.Core.Hotkeys;

namespace SyncSamurai.App.Infrastructure;

/// <summary>The Windows side of shortcuts: reading key presses, and asking Windows whether another program holds a combination.</summary>
public static class HotkeyKeys
{
    public static bool IsModifier(Key key) =>
        key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin;

    public static KeyChord? From(ModifierKeys modifiers, Key key)
    {
        string name = KeyChord.CanonicalKey(key.ToString());
        if (name.Length == 0) return null;
        var mods = KeyMods.None;
        if (modifiers.HasFlag(ModifierKeys.Control)) mods |= KeyMods.Ctrl;
        if (modifiers.HasFlag(ModifierKeys.Alt)) mods |= KeyMods.Alt;
        if (modifiers.HasFlag(ModifierKeys.Shift)) mods |= KeyMods.Shift;
        if (modifiers.HasFlag(ModifierKeys.Windows)) mods |= KeyMods.Win;
        return new KeyChord(mods, name);
    }

    /// <summary>The shortcut a key press makes (Alt combinations arrive as "System" keys).</summary>
    public static KeyChord? FromEvent(KeyEventArgs e)
    {
        var key = e.Key switch
        {
            Key.System => e.SystemKey,
            Key.ImeProcessed => e.ImeProcessedKey,
            Key.DeadCharProcessed => e.DeadCharProcessedKey,
            _ => e.Key,
        };
        return IsModifier(key) ? null : From(Keyboard.Modifiers, key);
    }

    /// <summary>"Ctrl+Alt+" while only modifier keys are held.</summary>
    public static string ModifierText(ModifierKeys m) =>
        (m.HasFlag(ModifierKeys.Control) ? "Ctrl+" : "") + (m.HasFlag(ModifierKeys.Alt) ? "Alt+" : "") +
        (m.HasFlag(ModifierKeys.Shift) ? "Shift+" : "") + (m.HasFlag(ModifierKeys.Windows) ? "Win+" : "");

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint modifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private const int ErrorHotkeyAlreadyRegistered = 1409;

    /// <summary>
    /// Asks Windows whether another program (or Windows) has registered this combination for the whole system: such a shortcut
    /// goes to that program first and may never reach SyncSamurai. True: taken. False: free. Null: couldn't tell.
    /// Call on the window's thread; the combination is released again straight away.
    /// </summary>
    public static bool? TakenByAnotherProgram(KeyChord chord)
    {
        if (!Enum.TryParse<Key>(chord.Key, out var key)) return null;
        int vk = KeyInterop.VirtualKeyFromKey(key);
        if (vk == 0) return null;
        uint mods = 0x4000; // no auto-repeat
        if (chord.Mods.HasFlag(KeyMods.Alt)) mods |= 1;
        if (chord.Mods.HasFlag(KeyMods.Ctrl)) mods |= 2;
        if (chord.Mods.HasFlag(KeyMods.Shift)) mods |= 4;
        if (chord.Mods.HasFlag(KeyMods.Win)) mods |= 8;
        const int id = 0x5353; // "SS"
        if (RegisterHotKey(IntPtr.Zero, id, mods, (uint)vk))
        {
            UnregisterHotKey(IntPtr.Zero, id);
            return false;
        }
        return Marshal.GetLastWin32Error() == ErrorHotkeyAlreadyRegistered ? true : null;
    }
}
