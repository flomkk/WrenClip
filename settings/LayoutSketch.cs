// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>Small sketch of a gallery layout: large clip and tiles filled, the Replay field lighter.</summary>
public sealed class LayoutSketch : FrameworkElement
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind), typeof(string), typeof(LayoutSketch),
        new FrameworkPropertyMetadata("standard", FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty BrushProperty = DependencyProperty.Register(nameof(Brush), typeof(Brush), typeof(LayoutSketch),
        new FrameworkPropertyMetadata(Brushes.White, FrameworkPropertyMetadataOptions.AffectsRender));

    public string Kind { get => (string)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public Brush Brush { get => (Brush)GetValue(BrushProperty); set => SetValue(BrushProperty, value); }

    // x, y, width, height on 24 × 16; opacity
    private static (double X, double Y, double W, double H, double Alpha)[] Parts(string kind) => kind switch
    {
        "highlights" => [(0, 0, 10, 9, 1), (11, 0, 3.5, 4, 0.7), (15.5, 0, 3.5, 4, 0.7), (11, 5, 3.5, 4, 0.7), (15.5, 5, 3.5, 4, 0.7), (20, 0, 4, 9, 0.4),
                         (0, 10.5, 5.25, 5.5, 0.7), (6.25, 10.5, 5.25, 5.5, 0.7), (12.5, 10.5, 5.25, 5.5, 0.7), (18.75, 10.5, 5.25, 5.5, 0.7)],
        "split" => [(0, 0, 8, 7, 1), (0, 8, 8, 8, 0.4), (9.5, 0, 6.75, 7.5, 0.7), (17.25, 0, 6.75, 7.5, 0.7), (9.5, 8.5, 6.75, 7.5, 0.7), (17.25, 8.5, 6.75, 7.5, 0.7)],
        _ => [(0, 0, 17, 9, 1), (18, 0, 6, 9, 0.4),
              (0, 10.5, 5.25, 5.5, 0.7), (6.25, 10.5, 5.25, 5.5, 0.7), (12.5, 10.5, 5.25, 5.5, 0.7), (18.75, 10.5, 5.25, 5.5, 0.7)],
    };

    protected override void OnRender(DrawingContext dc)
    {
        double sx = ActualWidth / 24, sy = ActualHeight / 16, round = Math.Min(3, sx * 0.8);
        foreach (var p in Parts(Kind))
        {
            dc.PushOpacity(p.Alpha);
            dc.DrawRoundedRectangle(Brush, null, new Rect(p.X * sx, p.Y * sy, p.W * sx, p.H * sy), round, round);
            dc.Pop();
        }
    }
}
