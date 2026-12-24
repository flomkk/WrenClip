// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace WrenClip.Settings;

/// <summary>What the preview should show (matches the switches under "overlay" in the settings).</summary>
public sealed record OverlayView(string Style, bool Cpu, bool CpuTemp, bool Gpu, bool GpuTemp, bool DriveTemp, bool Ram, bool Status, string Hotkey, bool AlignRight);

/// <summary>Draws the overlay with sample values in the styles Card, Bar and Text only, with the dimensions of the design.
/// Colors and layout belong to the core's overlay (src/app/Overlay.cpp) and change only together with it.</summary>
public sealed class OverlayPreview : Decorator
{
    private static readonly Brush Back = Solid(0xFF, 0x1C, 0x1D, 0x20);
    private static readonly Brush Divider = Solid(0x24, 0xFF, 0xFF, 0xFF);
    private static readonly Brush FootLine = Solid(0x1F, 0xFF, 0xFF, 0xFF);
    private static readonly Brush Track = Solid(0x26, 0xFF, 0xFF, 0xFF);
    private static readonly Brush TextUnit = Solid(0xFF, 0xE2, 0xE2, 0xE4);  // units without a box: lighter

    private const int CpuLoad = 23, CpuDegrees = 58, GpuLoad = 71, GpuDegrees = 64, DriveDegrees = 41;
    private const double RamUsed = 12.3, RamTotal = 32;
    private const string ReplayTime = "4:12", ReplayLength = "/10:00";

    public void Show(OverlayView view)
    {
        FrameworkElement? content = view.Style switch
        {
            "bar" => Bar(view),
            "text" => TextOnly(view),
            _ => Card(view),
        };
        if (content != null)
        {
            TextElement.SetFontSize(content, view.Style == "text" ? 15 : 13);
            Typography.SetNumeralAlignment(content, FontNumeralAlignment.Tabular);
        }
        Child = content;  // without a single value the area stays empty, like the overlay itself
    }

    private static FrameworkElement? Bar(OverlayView v)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal };
        void Segment(params FrameworkElement?[] parts)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(13, 0, 13, 0) };
            foreach (var part in parts.OfType<FrameworkElement>())
            {
                part.VerticalAlignment = VerticalAlignment.Center;
                if (row.Children.Count > 0) part.Margin = new Thickness(8, 0, 0, 0);
                row.Children.Add(part);
            }
            if (row.Children.Count == 0) return;
            var cell = new Grid();
            if (line.Children.Count > 0)
                cell.Children.Add(new Rectangle { Width = 1, Fill = Divider, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 9, 0, 9) });
            cell.Children.Add(row);
            line.Children.Add(cell);
        }
        if (v.Cpu || v.CpuTemp) Segment(Label("CPU"), v.Cpu ? Value(CpuLoad, "%") : null, v.CpuTemp ? Value(CpuDegrees, "°C") : null);
        if (v.Gpu || v.GpuTemp) Segment(Label("GPU"), v.Gpu ? Value(GpuLoad, "%") : null, v.GpuTemp ? Value(GpuDegrees, "°C") : null);
        if (v.Ram) Segment(Label("RAM"), Value(RamUsed.ToString("0.0", Lang.Culture), $"/{RamTotal} GB"));
        if (v.DriveTemp) Segment(Label("SSD"), Value(DriveDegrees, "°C"));
        Segment(v.Status ? Dot() : null, v.Status ? Value(ReplayTime, ReplayLength) : null, v.Hotkey.Length > 0 ? Key(v.Hotkey) : null);
        return line.Children.Count == 0 ? null : new Border { Height = 34, CornerRadius = new CornerRadius(6), Background = Back, Child = line };
    }

    private static FrameworkElement? Card(OverlayView v)
    {
        var rows = new StackPanel();
        void Row(string name, int? load, FrameworkElement? first, FrameworkElement? second)
        {
            var grid = Columns(22, 32, 8, double.NaN, 8, 38, 8, 50);
            Place(grid, Label(name), 0);
            if (load is int percent)
            {
                var bar = new Grid { Height = 4 };
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(percent, GridUnitType.Star) });
                bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100 - percent, GridUnitType.Star) });
                var track = new Border { Background = Track, CornerRadius = new CornerRadius(2) };
                Grid.SetColumnSpan(track, 2);
                var fill = new Border { CornerRadius = new CornerRadius(2) };
                fill.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
                bar.Children.Add(track);
                bar.Children.Add(fill);
                Place(grid, bar, 2);
            }
            Place(grid, first, 4, HorizontalAlignment.Right);
            Place(grid, second, 6, HorizontalAlignment.Right);
            rows.Children.Add(grid);
        }
        if (v.Cpu || v.CpuTemp) Row("CPU", v.Cpu ? CpuLoad : null, v.Cpu ? Value(CpuLoad, "%") : null, v.CpuTemp ? Value(CpuDegrees, "°C") : null);
        if (v.Gpu || v.GpuTemp) Row("GPU", v.Gpu ? GpuLoad : null, v.Gpu ? Value(GpuLoad, "%") : null, v.GpuTemp ? Value(GpuDegrees, "°C") : null);
        if (v.Ram)
        {
            int percent = (int)Math.Round(RamUsed / RamTotal * 100);
            Row("RAM", percent, Value(percent, "%"), Value(RamUsed.ToString("0.0", Lang.Culture), "GB"));
        }
        if (v.DriveTemp) Row("SSD", null, null, Value(DriveDegrees, "°C"));

        bool foot = v.Status || v.Hotkey.Length > 0;
        if (!foot && rows.Children.Count == 0) return null;
        var card = new StackPanel();
        rows.Margin = new Thickness(14, 12, 14, foot ? rows.Children.Count > 0 ? 8 : 0 : 12);
        if (rows.Children.Count > 0) card.Children.Add(rows);
        if (foot)
        {
            var line = new DockPanel { Margin = new Thickness(14, 0, 14, 0), LastChildFill = false };
            void Add(FrameworkElement part, Dock dock = Dock.Left, double left = 7)
            {
                part.VerticalAlignment = VerticalAlignment.Center;
                part.Margin = new Thickness(line.Children.Count > 0 ? left : 0, 0, 0, 0);
                DockPanel.SetDock(part, dock);
                line.Children.Add(part);
            }
            if (v.Status)
            {
                Add(Dot());
                Add(Label("Replay"));
                Add(Value(ReplayTime, ReplayLength));
            }
            if (v.Hotkey.Length > 0) Add(Key(v.Hotkey), Dock.Right, 12);
            card.Children.Add(new Border
            {
                Height = 36, Child = line, BorderBrush = FootLine, BorderThickness = new Thickness(0, rows.Children.Count > 0 ? 1 : 0, 0, 0),
            });
        }
        // MinWidth instead of Width: a long key combination makes the card wider instead of being cut off
        return new Border { MinWidth = 236, CornerRadius = new CornerRadius(8), Background = Back, Child = card };
    }

    /// <summary>Columns name, load and temperature as wide as their content. On the right of the screen the numbers are
    /// right-aligned, on the left left-aligned.</summary>
    private static FrameworkElement? TextOnly(OverlayView v)
    {
        var grid = new Grid();
        bool temperatures = v.CpuTemp || v.GpuTemp || v.DriveTemp;
        foreach (var column in new[]
        {
            new ColumnDefinition { Width = GridLength.Auto, MinWidth = 46 }, new ColumnDefinition { Width = new GridLength(12) },
            new ColumnDefinition { Width = GridLength.Auto },
            new ColumnDefinition { Width = new GridLength(temperatures && (v.Cpu || v.Gpu || v.Ram) ? 12 : 0) },
            new ColumnDefinition { Width = GridLength.Auto },
        }) grid.ColumnDefinitions.Add(column);
        var side = v.AlignRight ? HorizontalAlignment.Right : HorizontalAlignment.Left;

        int AddRow()
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(23) });
            return grid.RowDefinitions.Count - 1;
        }
        void Cell(FrameworkElement? element, int row, int column, HorizontalAlignment align, int span = 1)
        {
            if (element == null) return;
            Grid.SetRow(element, row);
            Grid.SetColumnSpan(element, span);
            Place(grid, element, column, align);
        }
        int Row(string name)
        {
            int row = AddRow();
            var label = Label(name);
            label.FontWeight = FontWeights.SemiBold;
            // accent with 30 % white, follows the chosen color
            label.SetBinding(TextBlock.ForegroundProperty, new Binding(nameof(Accent.Base)) { Source = Accent.Instance, Converter = LightAccent.Instance });
            Cell(label, row, 0, HorizontalAlignment.Left);
            return row;
        }
        void Values(string name, FrameworkElement? first, FrameworkElement? second)
        {
            int row = Row(name);
            Cell(first, row, 2, side);
            Cell(second, row, 4, side);
        }
        if (v.Cpu || v.CpuTemp) Values("CPU", v.Cpu ? Value(CpuLoad, "%", TextUnit) : null, v.CpuTemp ? Value(CpuDegrees, "°C", TextUnit) : null);
        if (v.Gpu || v.GpuTemp) Values("GPU", v.Gpu ? Value(GpuLoad, "%", TextUnit) : null, v.GpuTemp ? Value(GpuDegrees, "°C", TextUnit) : null);
        if (v.Ram) Values("RAM", Value(RamUsed.ToString("0.0", Lang.Culture), "GB", TextUnit), null);
        if (v.DriveTemp) Values("SSD", null, Value(DriveDegrees, "°C", TextUnit));
        if (v.Status) Cell(Value(ReplayTime, ReplayLength, TextUnit), Row("Replay"), 2, side, 3);
        if (v.Hotkey.Length > 0)  // without a box
        {
            var key = new TextBlock { Text = v.Hotkey, FontSize = 12, Foreground = TextUnit };
            Cell(key, AddRow(), 0, side, 5);
        }
        if (grid.Children.Count == 0) return null;
        // soft dark halo as in the core: tight around the glyphs and wider below
        var tight = new Decorator { Child = grid, Effect = Halo(2, 1) };
        return new Decorator { Child = tight, Effect = Halo(8, 0) };
    }

    private static DropShadowEffect Halo(double blur, double depth) =>
        new() { Color = Colors.Black, BlurRadius = blur, ShadowDepth = depth, Direction = 270, Opacity = 1 };

    // ---------- Building blocks ----------

    private static Brush Solid(byte a, byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromArgb(a, r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>Row with fixed column widths; NaN = the rest.</summary>
    private static Grid Columns(double height, params double[] widths)
    {
        var grid = new Grid { Height = height };
        foreach (double width in widths)
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = double.IsNaN(width) ? new GridLength(1, GridUnitType.Star) : new GridLength(width) });
        return grid;
    }

    private static void Place(Grid grid, FrameworkElement? element, int column, HorizontalAlignment align = HorizontalAlignment.Stretch)
    {
        if (element == null) return;
        element.HorizontalAlignment = align;
        element.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(element, column);
        grid.Children.Add(element);
    }

    private static TextBlock Label(string text)
    {
        var block = new TextBlock { Text = text };
        block.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        return block;
    }

    private static TextBlock Value(int number, string unit, Brush? unitBrush = null) => Value(number.ToString(), unit, unitBrush);

    /// <summary>Number semibold, unit with a hair space, smaller and toned down.</summary>
    private static TextBlock Value(string number, string unit, Brush? unitBrush = null)
    {
        var block = new TextBlock();
        block.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        block.Inlines.Add(new Run(number) { FontWeight = FontWeights.SemiBold });
        var small = new Run("\u200A" + unit) { FontWeight = FontWeights.Normal };
        if (unitBrush != null) small.Foreground = unitBrush;
        else small.SetResourceReference(TextElement.ForegroundProperty, "MutedBrush");
        // 80 % of the row font
        small.SetBinding(TextElement.FontSizeProperty, new Binding("FontSize") { Source = block, Converter = Smaller.Instance });
        block.Inlines.Add(small);
        return block;
    }

    private static Ellipse Dot()
    {
        var dot = new Ellipse { Width = 8, Height = 8 };
        dot.SetResourceReference(Shape.FillProperty, "RecBrush");
        return dot;
    }

    private static Border Key(string text)
    {
        var label = new TextBlock { Text = text, FontSize = 11, FontWeight = FontWeights.SemiBold };
        label.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var key = new Border { Child = label, CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 2, 6, 3), BorderThickness = new Thickness(1) };
        key.SetResourceReference(Border.BackgroundProperty, "ControlBrush");
        key.SetResourceReference(Border.BorderBrushProperty, "ControlStrokeBrush");
        return key;
    }

    private sealed class LightAccent : IValueConverter
    {
        public static readonly LightAccent Instance = new();
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            var c = (Color)value;
            byte Mix(byte v) => (byte)Math.Round(v + (255 - v) * 0.3);
            return new SolidColorBrush(Color.FromRgb(Mix(c.R), Mix(c.G), Mix(c.B)));
        }
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }

    private sealed class Smaller : IValueConverter
    {
        public static readonly Smaller Instance = new();
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => (double)value * 0.8;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
