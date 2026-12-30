// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>Row of ticks, every nth one tall. The filled ones have the accent color, from the right (buffer) or all of them (progress).</summary>
public sealed class TickScale : FrameworkElement
{
    public static readonly DependencyProperty FilledProperty =
        DependencyProperty.Register(nameof(Filled), typeof(int), typeof(TickScale), new FrameworkPropertyMetadata(0, FrameworkPropertyMetadataOptions.AffectsRender));

    // follows the accent color
    private static readonly DependencyProperty AccentProperty =
        DependencyProperty.Register("Accent", typeof(Brush), typeof(TickScale), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public int Filled { get => (int)GetValue(FilledProperty); set => SetValue(FilledProperty, value); }
    public int Count { get; set; } = 12;
    public int Every { get; set; } = 12;

    /// <summary>Fixed distance between two ticks; 0 = spread over the whole width.</summary>
    public double Pitch { get; set; }

    public TickScale() => SetResourceReference(AccentProperty, "AccentBrush");

    protected override void OnRender(DrawingContext dc)
    {
        double step = Pitch > 0 ? Pitch : (ActualWidth - 2) / Math.Max(1, Count - 1);
        var empty = (Brush)FindResource("SurfaceRaisedBrush");
        for (int i = 0; i < Count; i++)
        {
            double height = i % Every == 0 ? ActualHeight : ActualHeight * 0.55;
            dc.DrawRectangle(i >= Count - Filled ? (Brush)GetValue(AccentProperty) : empty, null, new Rect(i * step, ActualHeight - height, 2, height));
        }
    }
}
