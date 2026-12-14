using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;

namespace SyncSamurai.AgentApp;

public static class Scroll
{
    /// <summary>
    /// Scroll bars both ways: the content fills the space there is, but is never squeezed below the size it needs.
    /// <paramref name="minHeight"/> is for content that fills its height (a list); leave it out for content that is as
    /// tall as what is in it. Returns what to call after the needed size changes.
    /// </summary>
    public static Action Fit(ScrollViewer scroll, Control content, double minWidth, Func<double>? minHeight = null)
    {
        scroll.HorizontalScrollBarVisibility = ScrollBarVisibility.Auto;
        scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        scroll.Content = content;
        // Sized from the scroll viewer's own bounds, never its viewport: the viewport changes when a bar comes or goes,
        // and content sized from it would flip between the two for ever. A bar's width is always left free for the same
        // reason: content that fits beside one bar never calls up the other.
        void Size()
        {
            const double Bar = 16;
            var room = scroll.Bounds.Size;
            if (room.Width <= 0) return;
            content.Width = Math.Max(minWidth, Math.Floor(room.Width - content.Margin.Left - content.Margin.Right) - Bar);
            if (minHeight is not null)
                content.Height = Math.Max(minHeight(), Math.Floor(room.Height - content.Margin.Top - content.Margin.Bottom) - Bar);
        }
        scroll.PropertyChanged += (_, e) => { if (e.Property == Visual.BoundsProperty) Size(); };
        return Size;
    }

    public static ScrollViewer Around(Control content, double minWidth)
    {
        var scroll = new ScrollViewer();
        Fit(scroll, content, minWidth);
        return scroll;
    }
}
