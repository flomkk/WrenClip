// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.ComponentModel;
using System.Globalization;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>
/// The program's accent color (general.accentColor, set under Settings > General).
/// Set() replaces the accent brushes from App.xaml with new, frozen ones and so recolors all open windows at once. A shared brush
/// whose color changes is taboo: on the render thread WPF notifies everyone using it, including one already freed (crash in wpfgfx).
/// </summary>
public sealed class Accent : INotifyPropertyChanged
{
    public const string Default = "#FCAF17";

    public static Accent Instance { get; } = new();

    private static readonly Color Ground = Color.FromRgb(0x1C, 0x1D, 0x20);

    private Accent() { }

    public Color Base { get; private set; } = Color.FromRgb(0xFC, 0xAF, 0x17);
    /// <summary>Lighter: hover, colored text.</summary>
    public Color Hover => Mix(Base, Colors.White, 0.18);
    public Color Pressed => Mix(Base, Colors.Black, 0.12);
    public Color Border => WithAlpha(0xB3);
    public Color Soft => WithAlpha(0x24);
    public Color Selected => WithAlpha(0x40);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Apply()
    {
        if (System.Windows.Application.Current is not { } app) return;
        // Between BeginInit and EndInit WPF reports the eight new brushes only once
        app.Resources.BeginInit();
        try
        {
            void Put(string key, Color color)
            {
                var brush = new SolidColorBrush(color);
                brush.Freeze();
                app.Resources[key] = brush;
            }
            Put("AccentBrush", Base);
            Put("AccentHoverBrush", Hover);
            Put("AccentBorderBrush", Border);
            Put("AccentSoftBrush", Soft);
            Put("AccentSelectedBrush", Selected);
            Put("AccentFillColorDefaultBrush", Base);
            Put("AccentFillColorSecondaryBrush", Hover);
            Put("AccentFillColorTertiaryBrush", Pressed);
        }
        finally
        {
            app.Resources.EndInit();
        }
    }

    /// <summary>
    /// For custom-drawn elements that fetch the accent brush only when drawing: Watch(this) makes them redraw after a color change,
    /// even if they are inside a closed tab at that moment.
    /// </summary>
    internal static void Watch(System.Windows.FrameworkElement element) => element.SetResourceReference(InkProperty, "AccentBrush");

    private static readonly System.Windows.DependencyProperty InkProperty = System.Windows.DependencyProperty.RegisterAttached("Ink", typeof(Brush), typeof(Accent),
        new System.Windows.FrameworkPropertyMetadata(null, System.Windows.FrameworkPropertyMetadataOptions.AffectsRender,
                                                     (d, _) => (d as EditTimeline)?.Redraw()));

    /// <summary>Sets the color ("#RRGGBB"); anything invalid gives the default color, too dark ones are lightened. Returns the color in effect.</summary>
    public string Set(string? hex)
    {
        Color color = Readable(Parse(hex) ?? Parse(Default)!.Value);
        if (color != Base)
        {
            Base = color;
            Apply();
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));  // null: all properties
        }
        return Hex(color);
    }

    public static string Hex(Color c) => $"#{c.R:X2}{c.G:X2}{c.B:X2}";

    public static Color? Parse(string? hex)
    {
        string text = (hex ?? "").Trim().TrimStart('#');
        if (text.Length != 6 || !int.TryParse(text, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int rgb)) return null;
        return Color.FromRgb((byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb);
    }

    /// <summary>Lightens until the color has at least 4.5:1 contrast on the dark background (dark text on it stays readable too).</summary>
    public static Color Readable(Color c)
    {
        double ground = Luminance(Ground) + 0.05;
        for (int i = 0; i < 30 && (Luminance(c) + 0.05) / ground < 4.5; i++) c = Mix(c, Colors.White, 0.1);
        return c;
    }

    private static double Luminance(Color c)
    {
        static double Linear(byte v)
        {
            double x = v / 255.0;
            return x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Linear(c.R) + 0.7152 * Linear(c.G) + 0.0722 * Linear(c.B);
    }

    private Color WithAlpha(byte alpha) => Color.FromArgb(alpha, Base.R, Base.G, Base.B);

    private static Color Mix(Color a, Color b, double part) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * part), (byte)Math.Round(a.G + (b.G - a.G) * part), (byte)Math.Round(a.B + (b.B - a.B) * part));
}
