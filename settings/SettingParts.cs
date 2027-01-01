// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace WrenClip.Settings;

// Small building blocks of the settings pages: rounded corners of a card, icon in a button, soft edge when scrolling

/// <summary>Clips the content of a card at its rounded corners. WPF does not do this by itself with CornerRadius.</summary>
public static class RoundClip
{
    public static readonly DependencyProperty RadiusProperty =
        DependencyProperty.RegisterAttached("Radius", typeof(double), typeof(RoundClip), new PropertyMetadata(0.0, OnRadiusChanged));

    public static double GetRadius(DependencyObject d) => (double)d.GetValue(RadiusProperty);
    public static void SetRadius(DependencyObject d, double value) => d.SetValue(RadiusProperty, value);

    private static void OnRadiusChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        element.SizeChanged -= OnSizeChanged;
        if ((double)e.NewValue <= 0)
        {
            element.Clip = null;
            return;
        }
        element.SizeChanged += OnSizeChanged;
        if (element.ActualWidth > 0) Shape(element, element.RenderSize);
    }

    private static void OnSizeChanged(object sender, SizeChangedEventArgs e)
    {
        Shape((FrameworkElement)sender, e.NewSize);
    }

    private static void Shape(FrameworkElement element, Size size)
    {
        double radius = GetRadius(element);
        element.Clip = new RectangleGeometry(new Rect(size), radius, radius);
    }
}

/// <summary>Icon before the label of a button: local:ButtonGlyph.Glyph="&amp;#xE768;"</summary>
public static class ButtonGlyph
{
    public static readonly DependencyProperty GlyphProperty =
        DependencyProperty.RegisterAttached("Glyph", typeof(string), typeof(ButtonGlyph), new PropertyMetadata("", OnGlyphChanged));

    public static string GetGlyph(DependencyObject d) => (string)d.GetValue(GlyphProperty);
    public static void SetGlyph(DependencyObject d, string value) => d.SetValue(GlyphProperty, value);

    private static void OnGlyphChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not ContentControl control) return;
        if (e.NewValue is not string { Length: > 0 } glyph)
        {
            control.ClearValue(ContentControl.ContentTemplateProperty);
            return;
        }
        var icon = new FrameworkElementFactory(typeof(TextBlock));
        icon.SetValue(TextBlock.TextProperty, glyph);
        icon.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        icon.SetValue(TextBlock.FontSizeProperty, 13.0);
        icon.SetValue(TextBlock.FontWeightProperty, FontWeights.Normal);
        icon.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        icon.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 9, 0));
        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new Binding());
        text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        var row = new FrameworkElementFactory(typeof(StackPanel));
        row.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        row.AppendChild(icon);
        row.AppendChild(text);
        control.ContentTemplate = new DataTemplate { VisualTree = row };
    }
}

/// <summary>
/// Rounds the corners of the area below by painting over just the four corners in the color of the frame. A rounded clip
/// (RoundClip) would look the same, but would have to clip the whole view on every frame, which noticeably slows scrolling.
/// </summary>
public sealed class CornerMask : FrameworkElement
{
    private const double Radius = 6;

    /// <summary>The area reaches to the right and the bottom edge of the window.</summary>
    public bool OnlyTopLeft { get; set; }

    public CornerMask() => IsHitTestVisible = false;

    protected override void OnRender(DrawingContext dc)
    {
        var brush = (Brush)FindResource("FrameBrush");
        double w = ActualWidth, h = ActualHeight;
        if (w < 2 * Radius || h < 2 * Radius) return;
        // a hair beyond the edge, otherwise the content shimmers through at the border
        Corner(0, 0, 1, 1);
        if (OnlyTopLeft) return;
        Corner(w, 0, -1, 1);
        Corner(0, h, 1, -1);
        Corner(w, h, -1, -1);

        void Corner(double x, double y, double sx, double sy)
        {
            var shape = new StreamGeometry();
            using (var g = shape.Open())
            {
                g.BeginFigure(new Point(x - sx, y - sy), true, true);
                g.LineTo(new Point(x + Radius * sx, y - sy), false, false);
                g.LineTo(new Point(x + Radius * sx, y), false, false);
                g.ArcTo(new Point(x, y + Radius * sy), new Size(Radius, Radius), 0, false, sx * sy > 0 ? SweepDirection.Counterclockwise : SweepDirection.Clockwise, false, false);
                g.LineTo(new Point(x - sx, y + Radius * sy), false, false);
            }
            shape.Freeze();
            dc.DrawGeometry(brush, null, shape);
        }
    }
}

/// <summary>
/// Soft transition at the top and bottom edge of a scroll area: the content fades into the background as long as more follows
/// there. Lies over the ScrollViewer (Target), lets clicks through and leaves the scroll bar free.
/// </summary>
public sealed class EdgeFade : Grid
{
    private const double BarWidth = 16;  // space for the scroll bar

    public static readonly DependencyProperty TargetProperty =
        DependencyProperty.Register(nameof(Target), typeof(ScrollViewer), typeof(EdgeFade), new PropertyMetadata(null, OnTargetChanged));
    public static readonly DependencyProperty IsTallProperty =
        DependencyProperty.Register(nameof(IsTall), typeof(bool), typeof(EdgeFade), new PropertyMetadata(false, (d, _) => ((EdgeFade)d).Shape()));

    private readonly Border _top = new() { Height = 32, VerticalAlignment = VerticalAlignment.Top, Opacity = 0 };
    private readonly Border _bottom = new() { VerticalAlignment = VerticalAlignment.Bottom, Opacity = 0 };
    private bool _topOn, _bottomOn;

    public ScrollViewer? Target { get => (ScrollViewer?)GetValue(TargetProperty); set => SetValue(TargetProperty, value); }

    /// <summary>Key of the color the content fades into.</summary>
    public string Ground { get; set; } = "BgBrush";

    /// <summary>Taller and denser: the save bar is currently floating at the bottom.</summary>
    public bool IsTall { get => (bool)GetValue(IsTallProperty); set => SetValue(IsTallProperty, value); }

    // as a default, not in the constructor: there it would override the margin from a template
    static EdgeFade() => MarginProperty.OverrideMetadata(typeof(EdgeFade), new FrameworkPropertyMetadata(new Thickness(0, 0, BarWidth, 0)));

    /// <summary>0 if there is a fixed head at the top: then the content fades out softly only at the bottom.</summary>
    public double TopHeight { get => _top.Height; set => _top.Height = value; }

    public EdgeFade()
    {
        IsHitTestVisible = false;
        Children.Add(_top);
        Children.Add(_bottom);
        Loaded += (_, _) =>
        {
            Shape();
            Update();
        };
    }

    private static void OnTargetChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var fade = (EdgeFade)d;
        if (e.OldValue is ScrollViewer old) old.ScrollChanged -= fade.OnScrolled;
        if (e.NewValue is ScrollViewer now) now.ScrollChanged += fade.OnScrolled;
        fade.Update();
    }

    private void OnScrolled(object sender, ScrollChangedEventArgs e)
    {
        if (ReferenceEquals(e.OriginalSource, Target)) Update();  // lists inside the content report here too
    }

    private void Shape()
    {
        Color solid = (TryFindResource(Ground) as SolidColorBrush)?.Color ?? Colors.Black;
        Color clear = Color.FromArgb(0, solid.R, solid.G, solid.B);
        _bottom.Height = IsTall ? 132 : 44;
        _bottom.Background = Fade(clear, solid, IsTall ? 0.78 : 1);
        _top.Background = Fade(solid, clear, 1);
    }

    private static LinearGradientBrush Fade(Color from, Color to, double end)
    {
        var brush = new LinearGradientBrush(from, to, 90) { EndPoint = new Point(0, end), StartPoint = new Point(0, 0) };
        brush.Freeze();
        return brush;
    }

    private void Update()
    {
        if (Target is not { } scroll) return;
        Show(_top, ref _topOn, scroll.VerticalOffset > 4);
        Show(_bottom, ref _bottomOn, scroll.VerticalOffset < scroll.ScrollableHeight - 4);
    }

    private static void Show(UIElement edge, ref bool shown, bool show)
    {
        if (shown == show) return;
        shown = show;
        if (Motion.Enabled && edge.IsVisible) edge.BeginAnimation(OpacityProperty, new DoubleAnimation(show ? 1 : 0, Motion.Fast));
        else
        {
            edge.BeginAnimation(OpacityProperty, null);
            edge.Opacity = show ? 1 : 0;
        }
    }
}
