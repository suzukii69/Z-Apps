using System.Windows;
using System.Windows.Controls;

namespace SyncSamurai.App.Infrastructure;

/// <summary>
/// Two groups on one line, the first at the left and the second at the right. When they don't both fit, the second
/// goes on its own line underneath, so buttons are never squeezed, cut off or drawn over each other.
/// </summary>
public sealed class SpreadPanel : Panel
{
    private const double Gap = 8;
    private bool _stacked;

    protected override Size MeasureOverride(Size available)
    {
        if (InternalChildren.Count != 2) return default;
        UIElement first = InternalChildren[0], second = InternalChildren[1];
        var free = new Size(double.PositiveInfinity, double.PositiveInfinity);
        first.Measure(free);
        second.Measure(free);
        _stacked = first.DesiredSize.Width + Gap + second.DesiredSize.Width > available.Width;
        if (!_stacked)
            return new Size(first.DesiredSize.Width + Gap + second.DesiredSize.Width, Math.Max(first.DesiredSize.Height, second.DesiredSize.Height));
        var narrow = new Size(available.Width, double.PositiveInfinity);
        first.Measure(narrow);
        second.Measure(narrow);
        return new Size(Math.Max(first.DesiredSize.Width, second.DesiredSize.Width), first.DesiredSize.Height + Gap + second.DesiredSize.Height);
    }

    protected override Size ArrangeOverride(Size final)
    {
        if (InternalChildren.Count != 2) return final;
        UIElement first = InternalChildren[0], second = InternalChildren[1];
        double right = Math.Max(0, final.Width - second.DesiredSize.Width);
        if (_stacked)
        {
            first.Arrange(new Rect(0, 0, final.Width, first.DesiredSize.Height));
            second.Arrange(new Rect(right, first.DesiredSize.Height + Gap, second.DesiredSize.Width, second.DesiredSize.Height));
        }
        else
        {
            first.Arrange(new Rect(0, 0, first.DesiredSize.Width, final.Height));
            second.Arrange(new Rect(right, 0, second.DesiredSize.Width, final.Height));
        }
        return final;
    }
}
