// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Side panels: size, canvas and adjustments with preview.
internal partial class ImageEditorWindow
{
    private int _previewVersion;
    private bool _previewRunning;
    private Action? _previewNext;

    private StackPanel OpenPanel(string title, Action apply)
    {
        _surface.CommitText();
        _surface.Select();
        _surface.ClearCrop();
        var content = new StackPanel { Margin = new Thickness(18, 14, 18, 14) };
        var head = new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) };
        head.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
        content.Children.Add(head);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(18, 8, 18, 16) };
        buttons.Children.Add(Action(L.T("Abbrechen"), "Btn", "Esc", ClosePanel));
        buttons.Children.Add(Action(L.T("Anwenden"), "BtnPrimary", L.T("Änderung übernehmen"), () =>
        {
            apply();
        }));
        // Grid instead of DockPanel: Tab goes through the fields first, then to the buttons
        var layout = new Grid();
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        Grid.SetRow(buttons, 1);
        layout.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false });
        layout.Children.Add(buttons);
        _side.Child = layout;
        _side.Visibility = Visibility.Visible;
        // Copy, Upload, Done would take the image WITHOUT the preview (e.g. without pixelating): apply or cancel first
        Enable(false);
        // the first field gets the focus as soon as the side panel is filled
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (_side.Child != layout) return;
            content.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
            (Keyboard.FocusedElement as TextBox)?.SelectAll();
        });
        return content;
    }

    private void Enable(bool on) =>
        _toolbar.IsEnabled = _toolbar.History.IsEnabled = _toolbar.ObjectActions.IsEnabled = _operations.IsEnabled = _actions.IsEnabled = _surface.IsEnabled = on;

    internal void ClosePanel()
    {
        _previewVersion++;
        _previewNext = null;
        _side.Child = null;
        _side.Visibility = Visibility.Collapsed;
        if (_openKnob != null)
        {
            _openKnob.ClearValue(BackgroundProperty);
            _openKnob.ClearValue(ForegroundProperty);
            _openKnob.ClearValue(OpacityProperty);
            _openKnob = null;
        }
        _preview.Visibility = Visibility.Collapsed;
        _preview.Source = null;
        _surface.Visibility = Visibility.Visible;
        Enable(true);
        Zoom(_zoom);
        Focus();
    }

    private static TextBlock Caption(Panel into, string text)
    {
        var block = new TextBlock { Text = text, Margin = new Thickness(0, 10, 0, 4), FontSize = 12, TextWrapping = TextWrapping.Wrap };
        block.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        into.Children.Add(block);
        return block;
    }

    private static TextBox Number(Panel into, string label, int value)
    {
        var row = new DockPanel { Margin = new Thickness(0, 6, 0, 0) };
        var box = new TextBox { Text = value.ToString(CultureInfo.InvariantCulture), Width = 110, MaxLength = 6 };
        box.SetResourceReference(StyleProperty, "Input");
        System.Windows.Automation.AutomationProperties.SetName(box, label);
        DockPanel.SetDock(box, Dock.Right);
        row.Children.Add(box);
        row.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center });
        into.Children.Add(row);
        return box;
    }

    private static int Value(TextBox box, int fallback) => int.TryParse(box.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

    private static void SliderRow(Panel into, string label, double min, double max, double value, Action<double> set)
    {
        // name above, the value to the right of the slider
        var shown = new TextBlock { FontSize = 12, Width = 36, TextAlignment = TextAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Text = Math.Round(value, 2).ToString(Lang.Culture) };
        shown.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        System.Windows.Documents.Typography.SetNumeralAlignment(shown, FontNumeralAlignment.Tabular);
        var slider = new Slider { Minimum = min, Maximum = max, Value = value, IsMoveToPointEnabled = true };
        slider.SetResourceReference(StyleProperty, "Range");
        System.Windows.Automation.AutomationProperties.SetName(slider, label);
        slider.ValueChanged += (_, e) =>
        {
            double v = max <= 4 ? Math.Round(e.NewValue, 2) : Math.Round(e.NewValue);
            shown.Text = v.ToString(Lang.Culture);
            set(v);
        };
        var row = new DockPanel();
        DockPanel.SetDock(shown, Dock.Right);
        row.Children.Add(shown);
        row.Children.Add(slider);
        into.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 10, 0, 2) });
        into.Children.Add(row);
    }

    private static CheckBox SwitchRow(Panel into, string label, bool value, Action<bool> set)
    {
        var box = new CheckBox { Content = label, IsChecked = value, Margin = new Thickness(0, 8, 0, 0) };
        box.SetResourceReference(StyleProperty, "Check");
        box.Click += (_, _) => set(box.IsChecked == true);
        into.Children.Add(box);
        return box;
    }

    // ------------------------------------------------------------------ Size

    private void ShowResize()
    {
        int w = _surface.PixelWidth, h = _surface.PixelHeight;
        TextBox width = null!, height = null!;
        bool keep = true, busy = false;
        var content = OpenPanel(L.T("Größe ändern"), () =>
        {
            int nw = Math.Clamp(Value(width, w), 1, 16000), nh = Math.Clamp(Value(height, h), 1, 16000);
            if ((long)nw * nh > 48_000_000)
            {
                AppDialog.Notify(this, L.T("Zu groß"), L.T("So große Bilder lassen sich nicht bearbeiten."));
                return;
            }
            ClosePanel();
            Apply(image => ImageOps.Resize(image, nw, nh));
        });
        width = Number(content, L.T("Breite"), w);
        height = Number(content, L.T("Höhe"), h);
        SwitchRow(content, L.T("Seitenverhältnis beibehalten"), true, v => keep = v);
        void Follow(TextBox from, TextBox to, double ratio)
        {
            if (busy || !keep || Value(from, 0) <= 0) return;
            busy = true;
            to.Text = Math.Max(1, (int)Math.Round(Value(from, 0) * ratio)).ToString(CultureInfo.InvariantCulture);
            busy = false;
        }
        width.TextChanged += (_, _) => Follow(width, height, (double)h / w);
        height.TextChanged += (_, _) => Follow(height, width, (double)w / h);
        Caption(content, L.T("In Prozent"));
        var percent = new WrapPanel();
        foreach (int p in new[] { 25, 50, 75, 150, 200 })
        {
            var button = Action($"{p} %", "Btn", $"{p} %", () =>
            {
                busy = true;
                width.Text = Math.Max(1, w * p / 100).ToString(CultureInfo.InvariantCulture);
                height.Text = Math.Max(1, h * p / 100).ToString(CultureInfo.InvariantCulture);
                busy = false;
            });
            button.MinWidth = 0;
            button.Margin = new Thickness(0, 0, 6, 6);
            percent.Children.Add(button);
        }
        content.Children.Add(percent);
    }

    // ------------------------------------------------------------------ Canvas

    private void ShowCanvas()
    {
        TextBox left = null!, top = null!, right = null!, bottom = null!;
        var fill = Colors.White;
        bool transparent = false;
        var content = OpenPanel(L.T("Leinwand und Rand"), () =>
        {
            int l = Math.Clamp(Value(left, 0), -16000, 4000), t = Math.Clamp(Value(top, 0), -16000, 4000);
            int r = Math.Clamp(Value(right, 0), -16000, 4000), b = Math.Clamp(Value(bottom, 0), -16000, 4000);
            long w = (long)_surface.PixelWidth + l + r, h = (long)_surface.PixelHeight + t + b;
            if (w < 1 || h < 1 || w > 16000 || h > 16000 || w * h > 48_000_000)
            {
                AppDialog.Notify(this, L.T("Ungültige Größe"), L.T("Mit diesen Rändern bliebe kein brauchbares Bild."));
                return;
            }
            ClosePanel();
            Apply(image => ImageOps.Canvas(image, l, t, r, b, transparent ? Colors.Transparent : fill));
        });
        Caption(content, L.T("Ränder in Pixeln, negative Werte schneiden ab"));
        left = Number(content, L.T("Links"), 20);
        top = Number(content, L.T("Oben"), 20);
        right = Number(content, L.T("Rechts"), 20);
        bottom = Number(content, L.T("Unten"), 20);
        SwitchRow(content, L.T("Durchsichtig"), false, v => transparent = v);
        Caption(content, L.T("Randfarbe"));
        var picker = new ColorPicker(fill) { Padding = new Thickness(10) };
        picker.Picked += c => fill = Color.FromRgb(c.R, c.G, c.B);
        content.Children.Add(picker);
    }

    // ------------------------------------------------------------------ Adjustments

    private void ShowAdjust()
    {
        var values = new Adjustments();
        if (Current() is not { } full) return;
        // preview on a scaled-down version, lengths scaled down accordingly
        double f = Math.Min(1, 1600.0 / Math.Max(full.PixelWidth, full.PixelHeight));
        var small = f < 1 ? ImageOps.Resize(full, Math.Max(1, (int)(full.PixelWidth * f)), Math.Max(1, (int)(full.PixelHeight * f))) : full;

        var content = OpenPanel(L.T("Anpassungen"), () =>
        {
            var chosen = values;
            ClosePanel();
            if (!chosen.IsNeutral) Apply(image => ImageOps.Adjust(image, chosen));
        });
        void Set(Adjustments a)
        {
            values = a;
            Preview(small, a.Scaled(f), f);
        }
        SliderRow(content, L.T("Helligkeit"), -100, 100, 0, v => Set(values with { Brightness = v }));
        SliderRow(content, L.T("Kontrast"), -100, 100, 0, v => Set(values with { Contrast = v }));
        SliderRow(content, L.T("Sättigung"), -100, 100, 0, v => Set(values with { Saturation = v }));
        SliderRow(content, L.T("Farbton"), -180, 180, 0, v => Set(values with { Hue = v }));
        SliderRow(content, "Gamma", 0.2, 3, 1, v => Set(values with { Gamma = v }));
        SwitchRow(content, L.T("Graustufen"), false, v => Set(values with { Gray = v }));
        SwitchRow(content, L.T("Sepia"), false, v => Set(values with { Sepia = v }));
        SwitchRow(content, L.T("Farben umkehren"), false, v => Set(values with { Invert = v }));
        SliderRow(content, L.T("Schärfen"), 0, 200, 0, v => Set(values with { Sharpen = v }));
        SliderRow(content, L.T("Weichzeichnen"), 0, 40, 0, v => Set(values with { Blur = v }));
        SliderRow(content, L.T("Verpixeln"), 0, 60, 0, v => Set(values with { Pixelate = v }));
        SliderRow(content, L.T("Runde Ecken"), 0, 200, 0, v => Set(values with { Corners = v }));
        SliderRow(content, L.T("Rahmen"), 0, 40, 0, v => Set(values with { Border = v }));
        var colors = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        var swatches = new List<(Border Box, Color Color)>();
        void Mark(Color chosen)
        {
            // selected color with a border in the accent color
            foreach (var (box, color) in swatches)
            {
                box.BorderThickness = new Thickness(color == chosen ? 2 : 1);
                box.SetResourceReference(Border.BorderBrushProperty, color == chosen ? "AccentBrush" : "StrokeStrongBrush");
            }
        }
        foreach (string hex in new[] { "#000000", "#FFFFFF", "#55565C", "#E5484D", "#FFD60A", "#46C45A", "#3B9EFF" })
        {
            var color = (Color)ColorConverter.ConvertFromString(hex);
            var swatch = new Border { Width = 20, Height = 20, CornerRadius = new CornerRadius(10), Background = new SolidColorBrush(color) };
            swatches.Add((swatch, color));
            var button = new Button { Content = swatch, ToolTip = L.T("Rahmenfarbe") };
            button.SetResourceReference(StyleProperty, "BtnIcon");
            button.Width = button.Height = 32;
            button.Click += (_, _) =>
            {
                Mark(color);
                Set(values with { BorderColor = color });
            };
            colors.Children.Add(button);
        }
        Mark(values.BorderColor);
        content.Children.Add(colors);
        SliderRow(content, L.T("Schatten"), 0, 80, 0, v => Set(values with { Shadow = v }));
        Caption(content, L.T("Wasserzeichen"));
        var mark = new TextBox { MaxLength = 120 };
        mark.SetResourceReference(StyleProperty, "Input");
        System.Windows.Automation.AutomationProperties.SetName(mark, L.T("Wasserzeichen"));
        mark.TextChanged += (_, _) => Set(values with { Watermark = mark.Text });
        content.Children.Add(mark);
        var place = new ComboBox { Margin = new Thickness(0, 8, 0, 0) };
        foreach (string item in new[] { L.T("Oben links"), L.T("Oben rechts"), L.T("Unten links"), L.T("Unten rechts"), L.T("Mitte") }) place.Items.Add(item);
        place.SelectedIndex = values.WatermarkPosition;
        System.Windows.Automation.AutomationProperties.SetName(place, L.T("Position"));
        place.SelectionChanged += (_, _) => Set(values with { WatermarkPosition = place.SelectedIndex });
        content.Children.Add(place);
        SliderRow(content, L.T("Schriftgröße"), 8, 200, 32, v => Set(values with { WatermarkSize = v }));
        SliderRow(content, L.T("Deckkraft"), 5, 100, 60, v => Set(values with { WatermarkOpacity = v }));
    }

    /// <summary>Compute in the background; while a pass is running, only the newest request counts.</summary>
    private async void Preview(BitmapSource small, Adjustments values, double f)
    {
        int version = ++_previewVersion;
        if (_previewRunning)
        {
            _previewNext = () => Preview(small, values, f);
            return;
        }
        _previewRunning = true;
        try
        {
            var pixels = await Task.Run(() => ImageOps.Pixels(small, values));
            if (_side.Visibility == Visibility.Visible && (version == _previewVersion || _previewNext != null))
            {
                var shown = ImageOps.Decorate(pixels, values);
                _preview.Source = shown;
                double scale = _zoom / Dpi / f;  // preview pixels to window points
                _preview.Width = shown.PixelWidth * scale;
                _preview.Height = shown.PixelHeight * scale;
                _preview.Visibility = Visibility.Visible;
                _surface.Visibility = Visibility.Collapsed;
            }
        }
        catch (Exception e)
        {
            DebugLog.Write("EDITOR", "Preview failed: " + e.Message);
        }
        _previewRunning = false;
        var next = _previewNext;
        _previewNext = null;
        next?.Invoke();
    }
}
