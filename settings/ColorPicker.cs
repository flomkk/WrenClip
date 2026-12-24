// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>Color picker for the custom accent color: field for saturation and brightness, bar for the hue, input as #RRGGBB.</summary>
public sealed class ColorPicker : Border
{
    private const double FieldWidth = 228, FieldHeight = 138;

    private readonly Canvas _field = new() { Width = FieldWidth, Height = FieldHeight, Cursor = Cursors.Cross, ClipToBounds = true };
    private readonly Canvas _strip = new() { Width = FieldWidth, Height = 14, Margin = new Thickness(0, 12, 0, 0), Cursor = Cursors.Hand };
    private readonly Border _spot = new() { Width = 14, Height = 14, CornerRadius = new CornerRadius(7), BorderThickness = new Thickness(2), BorderBrush = Brushes.White, IsHitTestVisible = false };
    private readonly Border _mark = new() { Width = 6, Height = 20, CornerRadius = new CornerRadius(3), Background = Brushes.White, IsHitTestVisible = false };
    private readonly TextBox _hex = new() { Width = 110, MaxLength = 7 };
    private readonly Border _sample = new() { Width = 34, Height = 34, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 10, 0) };
    private readonly SolidColorBrush _hue = new();
    private double _h, _s = 1, _v = 1;
    private bool _typing;

    /// <summary>On every change, also while dragging.</summary>
    public event Action<Color>? Picked;

    /// <summary>Puts the keyboard focus on the color value so that a color can also be entered without a mouse.</summary>
    public void FocusValue()
    {
        _hex.Focus();
        _hex.SelectAll();
    }

    public ColorPicker(Color start)
    {
        SetResourceReference(BackgroundProperty, "MenuBrush");
        SetResourceReference(BorderBrushProperty, "MenuStrokeBrush");
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(12);
        Padding = new Thickness(14);

        _field.Background = _hue;
        _field.Children.Add(Layer(new LinearGradientBrush(Colors.White, Color.FromArgb(0, 255, 255, 255), 0)));
        _field.Children.Add(Layer(new LinearGradientBrush(Color.FromArgb(0, 0, 0, 0), Colors.Black, 90)));
        _field.Children.Add(_spot);
        var rainbow = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        for (int i = 0; i <= 6; i++) rainbow.GradientStops.Add(new GradientStop(FromHsv(i * 60 % 360, 1, 1), i / 6.0));
        _strip.Background = rainbow;
        _strip.Children.Add(_mark);
        Canvas.SetTop(_mark, -3);

        Drag(_field, p =>
        {
            _s = Math.Clamp(p.X / FieldWidth, 0, 1);
            _v = 1 - Math.Clamp(p.Y / FieldHeight, 0, 1);
        });
        Drag(_strip, p => _h = Math.Clamp(p.X / FieldWidth, 0, 1) * 359.9);

        _hex.SetResourceReference(StyleProperty, "Input");
        System.Windows.Automation.AutomationProperties.SetName(_hex, L.T("Farbwert"));
        _hex.TextChanged += (_, _) =>
        {
            if (_typing || Accent.Parse(_hex.Text) is not { } color) return;
            _typing = true;
            Take(color);
            Show();
            Picked?.Invoke(color);
            _typing = false;
        };
        _hex.PreviewKeyDown += (_, e) => e.Handled = e.Key == Key.Enter;  // otherwise Enter triggers "Save"

        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 14, 0, 0) };
        row.Children.Add(_sample);
        row.Children.Add(_hex);
        var all = new StackPanel();
        all.Children.Add(_field);
        all.Children.Add(_strip);
        all.Children.Add(row);
        Child = all;
        Take(start);
        Show();
        _typing = true;
        _hex.Text = Accent.Hex(start);
        _typing = false;
    }

    private static Border Layer(Brush brush) => new() { Width = FieldWidth, Height = FieldHeight, Background = brush, IsHitTestVisible = false };

    private void Drag(Canvas area, Action<Point> move)
    {
        void Move(MouseEventArgs e)
        {
            move(e.GetPosition(area));
            Color color = FromHsv(_h, _s, _v);
            Show();
            _typing = true;
            _hex.Text = Accent.Hex(color);
            _typing = false;
            Picked?.Invoke(color);
        }
        area.MouseLeftButtonDown += (_, e) => { area.CaptureMouse(); Move(e); e.Handled = true; };
        area.MouseMove += (_, e) => { if (area.IsMouseCaptured) Move(e); };
        area.MouseLeftButtonUp += (_, _) => area.ReleaseMouseCapture();
    }

    private void Show()
    {
        _hue.Color = FromHsv(_h, 1, 1);
        Color color = FromHsv(_h, _s, _v);
        _spot.Background = _sample.Background = new SolidColorBrush(color);
        Canvas.SetLeft(_spot, _s * FieldWidth - 7);
        Canvas.SetTop(_spot, (1 - _v) * FieldHeight - 7);
        Canvas.SetLeft(_mark, _h / 360 * FieldWidth - 3);
    }

    private void Take(Color c)
    {
        double r = c.R / 255.0, g = c.G / 255.0, b = c.B / 255.0, max = Math.Max(r, Math.Max(g, b)), d = max - Math.Min(r, Math.Min(g, b));
        _v = max;
        _s = max <= 0 ? 0 : d / max;
        if (d <= 0) return;  // gray: the hue stays
        _h = 60 * (max == r ? ((g - b) / d + 6) % 6 : max == g ? (b - r) / d + 2 : (r - g) / d + 4);
    }

    private static Color FromHsv(double h, double s, double v)
    {
        double Part(double n)
        {
            double k = (n + h / 60) % 6;
            return v - v * s * Math.Max(0, Math.Min(1, Math.Min(k, 4 - k)));
        }
        return Color.FromRgb((byte)Math.Round(Part(5) * 255), (byte)Math.Round(Part(3) * 255), (byte)Math.Round(Part(1) * 255));
    }
}
