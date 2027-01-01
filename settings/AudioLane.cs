// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>
/// Running waveform of a track, −60 … 0 dB: green is fine, yellow loud (from −15 dB), red just before clipping (from −5 dB).
/// Dashed lines show the noise gate. It is only drawn when a new value arrives.
/// </summary>
public sealed class AudioLane : FrameworkElement
{
    private const double Step = 4, BarWidth = 2.6, High = 45 / 60.0, Loud = 55 / 60.0;

    public static readonly DependencyProperty WaveProperty =
        DependencyProperty.Register(nameof(Wave), typeof(Waveform), typeof(AudioLane), new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender, OnWaveChanged));
    public static readonly DependencyProperty GateProperty =
        DependencyProperty.Register(nameof(Gate), typeof(int), typeof(AudioLane), new FrameworkPropertyMetadata(AudioSourceRow.GateOff, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ShowGateProperty =
        DependencyProperty.Register(nameof(ShowGate), typeof(bool), typeof(AudioLane), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty BlankProperty =
        DependencyProperty.Register(nameof(Blank), typeof(bool), typeof(AudioLane), new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public Waveform? Wave { get => (Waveform?)GetValue(WaveProperty); set => SetValue(WaveProperty, value); }
    public int Gate { get => (int)GetValue(GateProperty); set => SetValue(GateProperty, value); }
    public bool ShowGate { get => (bool)GetValue(ShowGateProperty); set => SetValue(ShowGateProperty, value); }

    /// <summary>Draw nothing (muted, off).</summary>
    public bool Blank { get => (bool)GetValue(BlankProperty); set => SetValue(BlankProperty, value); }

    /// <summary>Without its own dark background.</summary>
    public bool Plain { get; set; }

    public AudioLane()
    {
        Loaded += (_, _) => Listen(Wave);
        Unloaded += (_, _) => Forget(Wave);
    }

    private static void OnWaveChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var lane = (AudioLane)d;
        lane.Forget((Waveform?)e.OldValue);
        if (lane.IsLoaded) lane.Listen((Waveform?)e.NewValue);
    }

    private void Listen(Waveform? wave)
    {
        if (wave == null) return;
        wave.Changed -= InvalidateVisual;
        wave.Changed += InvalidateVisual;
        InvalidateVisual();
    }

    private void Forget(Waveform? wave)
    {
        if (wave != null) wave.Changed -= InvalidateVisual;
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth, height = ActualHeight;
        if (width <= 0 || height <= 0) return;
        // Without clipping and with one geometry per color: several lanes, 20 times per second, would otherwise cost a third of a processor core
        if (!Plain) dc.DrawRoundedRectangle((Brush)FindResource("InnerBrush"), null, new Rect(0, 0, width, height), 5, 5);
        if (!Blank && Wave is { } wave)
        {
            int shown = Math.Min(wave.Count, (int)(width / Step));
            Bars("SurfaceRaisedBrush", p => p <= 0);
            Bars("LevelGoodBrush", p => p > 0 && p <= High);
            Bars("LevelHighBrush", p => p > High && p <= Loud);
            Bars("DangerBrush", p => p > Loud);

            void Bars(string brush, Func<float, bool> mine)
            {
                var shape = new StreamGeometry();
                bool any = false;
                using (var g = shape.Open())
                    for (int i = 0; i < shown; i++)
                    {
                        float p = wave[wave.Count - shown + i];
                        if (!mine(p)) continue;
                        any = true;
                        double bar = Math.Max(1.5, Math.Max(0, p - 0.12) / 0.88 * (height - 8));
                        double x = width - (shown - i) * Step, y = (height - bar) / 2;
                        g.BeginFigure(new Point(x, y), true, true);
                        g.PolyLineTo([new Point(x + BarWidth, y), new Point(x + BarWidth, y + bar), new Point(x, y + bar)], false, false);
                    }
                if (!any) return;
                shape.Freeze();
                dc.DrawGeometry((Brush)FindResource(brush), null, shape);
            }
        }
        if (ShowGate && Gate > AudioSourceRow.GateOff)
        {
            double half = Math.Max(1, ((Gate + 60) / 60.0 - 0.12) / 0.88 * (height - 8) / 2);
            var pen = new Pen((Brush)FindResource("MutedBrush"), 1) { DashStyle = new DashStyle([4, 4], 0) };
            foreach (double y in new[] { height / 2 - half, height / 2 + half })
                dc.DrawLine(pen, new Point(0, Math.Round(y) + 0.5), new Point(width, Math.Round(y) + 0.5));
        }
    }
}
