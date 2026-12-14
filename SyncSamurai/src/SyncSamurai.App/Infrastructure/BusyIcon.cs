using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Path = System.Windows.Shapes.Path;   // not the file-system one

namespace SyncSamurai.App.Infrastructure;

/// <summary>The busy mark, as in the agent: two neon green arrows chasing each other round a circle. Turns only while shown.</summary>
public sealed class ChaseArrows : Grid
{
    private static readonly Geometry Arcs = Shape("M2.83,6.12 A5.5,5.5 0 0 1 12.76,5.25 M13.17,9.88 A5.5,5.5 0 0 1 3.24,10.75");
    private static readonly Geometry Heads = Shape("M15.2,3.85 L14.36,8.02 L10.34,6.65 Z M0.8,12.15 L1.64,7.98 L5.66,9.35 Z");
    private static readonly Brush Neon = Paint(0x39, 0xFF, 0x14), Edge = Paint(0x12, 0x7A, 0x00);   // the dark edge keeps it visible on white
    private readonly RotateTransform _turn = new();

    public ChaseArrows()
    {
        Width = Height = 16;
        VerticalAlignment = VerticalAlignment.Center;
        RenderTransformOrigin = new Point(0.5, 0.5);
        RenderTransform = _turn;
        Children.Add(new Path { Data = Arcs, Stroke = Edge, StrokeThickness = 3.8 });
        Children.Add(new Path { Data = Arcs, Stroke = Neon, StrokeThickness = 2.2 });
        Children.Add(new Path { Data = Heads, Fill = Neon, Stroke = Edge, StrokeThickness = 0.8 });
        IsVisibleChanged += (_, _) => Turn();
    }

    private void Turn()
    {
        if (!IsVisible) { _turn.BeginAnimation(RotateTransform.AngleProperty, null); return; }
        var round = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.9)) { RepeatBehavior = RepeatBehavior.Forever };
        Timeline.SetDesiredFrameRate(round, 30);
        _turn.BeginAnimation(RotateTransform.AngleProperty, round);
    }

    private static Geometry Shape(string data)
    {
        var shape = Geometry.Parse(data);
        shape.Freeze();
        return shape;
    }

    private static Brush Paint(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }
}

/// <summary>A row's status picture: its still glyph, or the chasing arrows while it is at work.</summary>
public sealed class StatusIcon : Grid
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(StatusIcon),
        new PropertyMetadata("", (d, e) => ((StatusIcon)d)._glyph.Text = (string?)e.NewValue ?? ""));
    public static readonly DependencyProperty BrushProperty = DependencyProperty.Register(nameof(Brush), typeof(Brush), typeof(StatusIcon),
        new PropertyMetadata(null, (d, e) =>
        {
            var glyph = ((StatusIcon)d)._glyph;
            if (e.NewValue is Brush brush) glyph.Foreground = brush;
            else glyph.ClearValue(TextBlock.ForegroundProperty);
        }));
    public static readonly DependencyProperty SpinningProperty = DependencyProperty.Register(nameof(Spinning), typeof(bool), typeof(StatusIcon),
        new PropertyMetadata(false, (d, e) => ((StatusIcon)d).Show((bool)e.NewValue)));

    private readonly TextBlock _glyph = new() { VerticalAlignment = VerticalAlignment.Center };
    private ChaseArrows? _arrows;   // made only for the rows that ever need it

    public StatusIcon()
    {
        Width = 16;
        VerticalAlignment = VerticalAlignment.Center;
        _glyph.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        Children.Add(_glyph);
    }

    public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }
    public Brush? Brush { get => (Brush?)GetValue(BrushProperty); set => SetValue(BrushProperty, value); }
    public bool Spinning { get => (bool)GetValue(SpinningProperty); set => SetValue(SpinningProperty, value); }
    public double GlyphSize { get => _glyph.FontSize; set => _glyph.FontSize = value; }

    private void Show(bool spinning)
    {
        if (spinning && _arrows is null) Children.Add(_arrows = new ChaseArrows { HorizontalAlignment = HorizontalAlignment.Left });
        if (_arrows is not null) _arrows.Visibility = spinning ? Visibility.Visible : Visibility.Collapsed;
        _glyph.Visibility = spinning ? Visibility.Collapsed : Visibility.Visible;
    }
}
