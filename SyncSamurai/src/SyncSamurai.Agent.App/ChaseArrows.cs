using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Path = Avalonia.Controls.Shapes.Path;   // not the file-system one

namespace SyncSamurai.AgentApp;

/// <summary>The busy mark: two neon green arrows chasing each other round a circle (App.axaml turns it).</summary>
public sealed class ChaseArrows : Panel
{
    private const string Arcs = "M2.83,6.12 A5.5,5.5 0 0 1 12.76,5.25 M13.17,9.88 A5.5,5.5 0 0 1 3.24,10.75";
    private const string Heads = "M15.2,3.85 L14.36,8.02 L10.34,6.65 Z M0.8,12.15 L1.64,7.98 L5.66,9.35 Z";

    public ChaseArrows()
    {
        Width = Height = 16;
        IBrush neon = Brush.Parse("#39FF14"), edge = Brush.Parse("#127A00");   // the dark edge keeps it visible on white
        Children.Add(new Path { Data = Geometry.Parse(Arcs), Stroke = edge, StrokeThickness = 3.8 });
        Children.Add(new Path { Data = Geometry.Parse(Arcs), Stroke = neon, StrokeThickness = 2.2 });
        Children.Add(new Path { Data = Geometry.Parse(Heads), Fill = neon, Stroke = edge, StrokeThickness = 0.8 });
    }
}
