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
public sealed record OverlayView(string Style, bool Cpu, bool CpuTemp, bool Gpu, bool GpuTemp, bool DriveTemp, bool Ram, bool History, bool Status, string Hotkey, bool AlignRight);

/// <summary>Draws the overlay with sample values in the styles Card, Bar and Text only, with the dimensions of the design.
/// Colors and layout belong to the core's overlay (src/app/Overlay.cpp) and change only together with it.</summary>
public sealed class OverlayPreview : Decorator
{
    private static readonly Brush Back = Solid(0xFF, 0x10, 0x10, 0x10);
    private static readonly Brush Track = Solid(0x29, 0xFF, 0xFF, 0xFF);
    private static readonly Brush TextUnit = Solid(0xFF, 0xE2, 0xE2, 0xE4);  // units without a box: lighter

    private const int CpuLoad = 23, CpuDegrees = 58, GpuLoad = 71, GpuDegrees = 64, DriveDegrees = 41;
    private const double RamUsed = 12.3;
    private const int RamLoad = 38;
    private const string ReplayTime = "4:12", ReplayLength = " / 10:00";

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
            TextElement.SetFontSize(content, view.Style == "text" ? 15 : 14);
            Typography.SetNumeralAlignment(content, FontNumeralAlignment.Tabular);
        }
        Child = content;  // without a single value the area stays empty, like the overlay itself
    }

    private static FrameworkElement? Bar(OverlayView v)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(13, 0, 13, 0) };
        void Group(params FrameworkElement?[] parts)
        {
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(line.Children.Count > 0 ? 18 : 0, 0, 0, 0) };
            foreach (var part in parts.OfType<FrameworkElement>())
            {
                part.VerticalAlignment = VerticalAlignment.Center;
                if (row.Children.Count > 0) part.Margin = new Thickness(8, 0, 0, 0);
                row.Children.Add(part);
            }
            if (row.Children.Count > 0) line.Children.Add(row);
        }
        if (v.Cpu || v.CpuTemp) Group(Title("CPU"), v.Cpu && v.History ? Curve(CpuLoad, 48, true) : null, v.Cpu ? Value(CpuLoad, "%") : null, v.CpuTemp ? Value(CpuDegrees, "°C") : null);
        if (v.Gpu || v.GpuTemp) Group(Title("GPU"), v.Gpu && v.History ? Curve(GpuLoad, 48, true) : null, v.Gpu ? Value(GpuLoad, "%") : null, v.GpuTemp ? Value(GpuDegrees, "°C") : null);
        if (v.Ram) Group(Title("RAM"), Value(RamUsed.ToString("0.0", Lang.Culture), "GB"));
        if (v.DriveTemp) Group(Title("SSD"), Value(DriveDegrees, "°C"));
        if (v.Status) Group(Dot(), Value(ReplayTime, ReplayLength));
        if (v.Hotkey.Length > 0) Group(Key(v.Hotkey));
        return line.Children.Count == 0 ? null : new Border { Height = 32, CornerRadius = new CornerRadius(5), Background = Back, Child = line };
    }

    private static FrameworkElement? Card(OverlayView v)
    {
        var card = new StackPanel { Margin = new Thickness(13, 9, 13, 9) };
        void Row(string name, int? load, FrameworkElement? first, FrameworkElement? second)
        {
            var grid = Columns(22, 34, 8, double.NaN, 8, 36, 8, 52);
            Place(grid, Title(name), 0);
            if (load is int percent) Place(grid, v.History ? Curve(percent, 84, true) : Meter(percent), 2);
            Place(grid, first, 4, HorizontalAlignment.Right);
            Place(grid, second, 6, HorizontalAlignment.Right);
            card.Children.Add(grid);
        }
        if (v.Cpu || v.CpuTemp) Row("CPU", v.Cpu ? CpuLoad : null, v.Cpu ? Value(CpuLoad, "%") : null, v.CpuTemp ? Value(CpuDegrees, "°C") : null);
        if (v.Gpu || v.GpuTemp) Row("GPU", v.Gpu ? GpuLoad : null, v.Gpu ? Value(GpuLoad, "%") : null, v.GpuTemp ? Value(GpuDegrees, "°C") : null);
        if (v.Ram) Row("RAM", RamLoad, Value(RamLoad, "%"), Value(RamUsed.ToString("0.0", Lang.Culture), "GB"));
        if (v.DriveTemp) Row("SSD", null, null, Value(DriveDegrees, "°C"));

        if (v.Status || v.Hotkey.Length > 0)
        {
            var line = new DockPanel { Height = 22, Margin = new Thickness(0, card.Children.Count > 0 ? 5 : 0, 0, 0), LastChildFill = false };
            void Add(FrameworkElement part, double left, Dock dock = Dock.Left)
            {
                part.VerticalAlignment = VerticalAlignment.Center;
                part.Margin = new Thickness(line.Children.Count > 0 ? left : 0, 0, 0, 0);
                DockPanel.SetDock(part, dock);
                line.Children.Add(part);
            }
            if (v.Status)
            {
                Add(Dot(), 0);
                var replay = new TextBlock { Text = "Replay" };
                replay.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
                Add(replay, 7);
                Add(Value(ReplayTime, ReplayLength), 6);
            }
            if (v.Hotkey.Length > 0) Add(Key(v.Hotkey), 18, Dock.Right);
            card.Children.Add(line);
        }
        if (card.Children.Count == 0) return null;
        // MinWidth instead of Width: a long key combination makes the card wider instead of being cut off
        return new Border { MinWidth = 256, CornerRadius = new CornerRadius(5), Background = Back, Child = card };
    }

    /// <summary>Columns name, load and temperature as wide as their content. On the right of the screen the numbers are
    /// right-aligned, on the left left-aligned.</summary>
    private static FrameworkElement? TextOnly(OverlayView v)
    {
        var grid = new Grid();
        bool curves = v.History && (v.Cpu || v.Gpu || v.Ram), second = v.CpuTemp || v.GpuTemp || v.DriveTemp || v.Ram;
        foreach (var column in new[]
        {
            new ColumnDefinition { Width = GridLength.Auto, MinWidth = 46 }, new ColumnDefinition { Width = new GridLength(12) },
            new ColumnDefinition { Width = new GridLength(curves ? 76 : 0) }, new ColumnDefinition { Width = new GridLength(curves ? 12 : 0) },
            new ColumnDefinition { Width = GridLength.Auto },
            new ColumnDefinition { Width = new GridLength(second && (v.Cpu || v.Gpu || v.Ram) ? 12 : 0) },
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
            Cell(Title(name), row, 0, HorizontalAlignment.Left);
            return row;
        }
        void Values(string name, int? load, FrameworkElement? first, FrameworkElement? second)
        {
            int row = Row(name);
            if (v.History && load is int percent) Cell(Curve(percent, 76, false), row, 2, HorizontalAlignment.Left);
            Cell(first, row, 4, side);
            Cell(second, row, 6, side);
        }
        if (v.Cpu || v.CpuTemp) Values("CPU", v.Cpu ? CpuLoad : null, v.Cpu ? Value(CpuLoad, "%", TextUnit) : null, v.CpuTemp ? Value(CpuDegrees, "°C", TextUnit) : null);
        if (v.Gpu || v.GpuTemp) Values("GPU", v.Gpu ? GpuLoad : null, v.Gpu ? Value(GpuLoad, "%", TextUnit) : null, v.GpuTemp ? Value(GpuDegrees, "°C", TextUnit) : null);
        if (v.Ram) Values("RAM", RamLoad, Value(RamLoad, "%", TextUnit), Value(RamUsed.ToString("0.0", Lang.Culture), "GB", TextUnit));
        if (v.DriveTemp) Values("SSD", null, null, Value(DriveDegrees, "°C", TextUnit));
        if (v.Status) Cell(Value(ReplayTime, ReplayLength, TextUnit), Row("Replay"), 2, side, 5);
        if (v.Hotkey.Length > 0)
        {
            var key = Key(v.Hotkey);
            key.Foreground = TextUnit;
            Cell(key, AddRow(), 0, side, 7);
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

    private static TextBlock Title(string text)
    {
        var block = new TextBlock { Text = text, FontWeight = FontWeights.SemiBold };
        block.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        return block;
    }

    private static FrameworkElement Meter(int percent)
    {
        var bar = new Grid { Height = 4, Background = Track };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(percent, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100 - percent, GridUnitType.Star) });
        var fill = new Rectangle();
        fill.SetResourceReference(Shape.FillProperty, "AccentBrush");
        bar.Children.Add(fill);
        return bar;
    }

    /// <summary>Invented last minute that ends with the sample value.</summary>
    private static FrameworkElement Curve(int percent, double width, bool filled)
    {
        const double height = 17;
        var line = new PointCollection();
        for (int i = 0; i <= 60; i++)
        {
            double waves = percent == RamLoad ? 0 : (Math.Sin(i * 0.9) + Math.Sin(i * 2.3)) * 2;
            double load = i == 60 ? percent : percent == CpuLoad && i is > 17 and < 22 ? 62 : percent == GpuLoad && i < 10 ? 35 + waves : percent - 2 + waves;
            line.Add(new Point(i * width / 60, height - 1 - load / 100 * (height - 2)));
        }
        line.Freeze();
        var canvas = new Canvas { Width = width, Height = height, ClipToBounds = true };
        if (filled)
        {
            var ground = new Polygon { Points = new PointCollection(line.Append(new Point(width, height)).Append(new Point(0, height))), Opacity = 0.22 };
            ground.SetResourceReference(Shape.FillProperty, "AccentBrush");
            canvas.Children.Add(ground);
        }
        var stroke = new Polyline { Points = line, StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round };
        stroke.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
        canvas.Children.Add(stroke);
        return canvas;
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

    private static TextBlock Key(string text)
    {
        var key = new TextBlock { Text = text, FontSize = 12 };
        key.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        return key;
    }

    private sealed class Smaller : IValueConverter
    {
        public static readonly Smaller Instance = new();
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => (double)value * 0.8;
        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
    }
}
