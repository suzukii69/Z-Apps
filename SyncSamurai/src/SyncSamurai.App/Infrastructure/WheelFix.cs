using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace SyncSamurai.App.Infrastructure;

/// <summary>
/// Mouse-wheel behaviour for the whole program.
/// Windows sends a wheel message for every tiny turn of a free-spinning or high-resolution wheel (and of a touchpad), and WPF
/// scrolls a full 3 lines for each one whatever its size, so a short flick flew to the very top or bottom of a list. Here the
/// amount scrolled follows the size of the turn: a standard notch is 3 lines, a small turn a fraction of that.
/// An open menu also keeps the wheel to itself, so it can't scroll the list behind it (a menu belongs, logically, to the
/// list it was opened from, and used to pass the wheel on to it).
/// </summary>
public static class WheelFix
{
    private sealed class Rest { public double Delta; }
    private static readonly ConditionalWeakTable<ScrollViewer, Rest> Left = new();

    public static void Install()
    {
        EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.PreviewMouseWheelEvent, new MouseWheelEventHandler(OnScrollViewerWheel));
        EventManager.RegisterClassHandler(typeof(ContextMenu), UIElement.MouseWheelEvent, new MouseWheelEventHandler(OnMenuWheel));
        EventManager.RegisterClassHandler(typeof(MenuItem), UIElement.MouseWheelEvent, new MouseWheelEventHandler(OnMenuWheel));
    }

    private static void OnMenuWheel(object sender, MouseWheelEventArgs e) => e.Handled = true;

    private static void OnScrollViewerWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || Keyboard.Modifiers != ModifierKeys.None || sender is not ScrollViewer sv) return;
        // Act only for the innermost scroll viewer that can scroll under the pointer (the one WPF would use).
        if (ScrollTarget(e.OriginalSource as DependencyObject) != sv) return;

        var rest = Left.GetOrCreateValue(sv);
        rest.Delta += e.Delta;
        int lines = (int)Math.Truncate(rest.Delta / 40.0); // a standard notch (120) is 3 lines; smaller turns add up
        rest.Delta -= lines * 40.0;
        e.Handled = true;
        for (int i = 0; i < Math.Abs(lines); i++)
        {
            if (lines > 0) sv.LineUp(); else sv.LineDown();
        }
    }

    private static ScrollViewer? ScrollTarget(DependencyObject? from)
    {
        for (var d = from; d is not null; d = d is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
            if (d is ScrollViewer sv && sv.ScrollableHeight > 0 && sv.ComputedVerticalScrollBarVisibility == Visibility.Visible)
                return sv;
        return null;
    }
}
