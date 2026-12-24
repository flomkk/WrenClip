// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.ComponentModel;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace WrenClip.Settings;

public enum Season { None, Christmas, NewYear }

/// <summary>
/// Festive decoration around the turn of the year: which one is due today and whether it may move (general.festive, general.festiveMotion).
/// The dates also exist in the core for the notifications (src/app/Festive.h).
/// </summary>
public sealed class Festive : INotifyPropertyChanged
{
    public static Festive Instance { get; } = new();

    /// <summary>The preview was drawn 1800 wide for a window of 1360: all shapes keep those units and are scaled by this.</summary>
    internal const double Unit = 1360 / 1800.0;

    private bool _on, _moves = true;
    private Season? _test;

    private Festive() { }

    public Season Season { get; private set; }
    public bool Moves => _moves && Motion.Enabled;

    /// <summary>From the "Testing" page: this one instead of the one due today. null = by date.</summary>
    internal Season? Test
    {
        get => _test;
        set
        {
            _test = value;
            Refresh();
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public static Season ByDate(DateTime day) => (day.Month, day.Day) switch
    {
        (12, <= 26) => Season.Christmas,
        (12, _) or (1, 1) => Season.NewYear,
        _ => Season.None,
    };

    public void Set(bool on, bool moves)
    {
        bool changed = moves != _moves;
        (_on, _moves) = (on, moves);
        if (!Refresh() && changed) PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Moves)));
    }

    /// <summary>Once a second from the window: the season also changes while the program is running.</summary>
    /// <returns>true: a different one than before.</returns>
    public bool Refresh()
    {
        Season now = !_on ? Season.None : _test ?? ByDate(DateTime.Now);
        if (now == Season) return false;
        Season = now;
        FestiveEdge.SeasonStarts();
        DebugLog.Write("VIEW", $"Festive decoration: {now}");
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null));
        return true;
    }

    // ------------------------------------------------------------------ shared tools for drawing

    internal static readonly Color Red = Color.FromRgb(0xE5, 0x38, 0x3B), Cream = Color.FromRgb(0xFF, 0xF1, 0xCF), Violet = Color.FromRgb(0xA7, 0x8B, 0xFA),
        Green = Color.FromRgb(0x3F, 0xB5, 0x6C), Snow = Color.FromRgb(0xF6, 0xF9, 0xFE), SnowShade = Color.FromRgb(0xB9, 0xCB, 0xE4);

    internal static SolidColorBrush Ink(Color color, double alpha = 1)
    {
        var brush = new SolidColorBrush(Color.FromArgb((byte)Math.Round(Math.Clamp(alpha, 0, 1) * 255), color.R, color.G, color.B));
        brush.Freeze();
        return brush;
    }

    internal static Pen Line(Color color, double width, double alpha = 1)
    {
        var pen = new Pen(Ink(color, alpha), width) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round };
        pen.Freeze();
        return pen;
    }

    internal static StreamGeometry Shape(Action<StreamGeometryContext> draw)
    {
        var shape = new StreamGeometry { FillRule = FillRule.Nonzero };
        using (var c = shape.Open()) draw(c);
        shape.Freeze();
        return shape;
    }

    internal static double Out(double t) => 1 - Math.Pow(1 - Math.Clamp(t, 0, 1), 3);
}

/// <summary>What lies on the upper edge of a card or a button: snow at Christmas, confetti on New Year's Eve. Takes no space and no clicks.</summary>
public sealed class FestiveEdge : FrameworkElement
{
    public static readonly DependencyProperty SeasonProperty = DependencyProperty.Register(nameof(Season), typeof(Season), typeof(FestiveEdge),
        new FrameworkPropertyMetadata(Season.None, FrameworkPropertyMetadataOptions.AffectsRender, (d, _) => ((FestiveEdge)d).OnSeason()));

    public Season Season { get => (Season)GetValue(SeasonProperty); set => SetValue(SeasonProperty, value); }
    public double Radius { get; set; } = 12;
    /// <summary>How high the snow lies, in units of the preview.</summary>
    public double Depth { get; set; } = 17;

    /// <summary>All that are part of the window right now; falling flakes settle on them (FestiveSky).</summary>
    internal static readonly HashSet<FestiveEdge> All = [];

    /// <summary>Until then new edges snow in slowly, later ones (scrolling, search) have their snow right away.</summary>
    private static long _growUntil, _growFrom;
    private const double GrowTime = 4.5;
    private static int _count;
    private static readonly Dictionary<(Season, int, int, double, double, Color), Drawing> Known = [];

    private readonly int _own = _count++ % 5 + 1;
    private int _seed = 1;

    /// <summary>
    /// Which of the five shapes the snow has. On the card of a clip or screenshot it depends on the file: the cards are created anew when the
    /// filter changes, and the same clip must not come back with different snow.
    /// </summary>
    private int Seed()
    {
        string? file = TemplatedParent == null ? null : (DataContext as IDayItem)?.FilePath;
        return file == null ? _own : (int)(file.Aggregate(17u, (sum, c) => sum * 31 + c) % 5) + 1;
    }

    /// <summary>A season begins or ends, or the program has just started: only then the snow grows.</summary>
    internal static void SeasonStarts() => (_growUntil, _growFrom) = (Environment.TickCount64 + 2500, 0);

    public FestiveEdge()
    {
        IsHitTestVisible = false;
        Accent.Watch(this);
        SetBinding(SeasonProperty, new Binding(nameof(Festive.Season)) { Source = Festive.Instance, Mode = BindingMode.OneWay });
        Loaded += (_, _) =>
        {
            All.Add(this);
            if (Environment.TickCount64 < Math.Max(_growUntil, _growFrom + GrowTime * 1000)) GrowAlong();
        };
        Unloaded += (_, _) => All.Remove(this);
        DataContextChanged += (_, _) =>
        {
            if (Seed() != _seed) InvalidateVisual();
        };
    }

    private void OnSeason()
    {
        if (IsLoaded) GrowAlong();
    }

    /// <summary>All edges grow by the same clock: a card created anew in the meantime continues where its predecessor was.</summary>
    private void GrowAlong()
    {
        long now = Environment.TickCount64;
        if (_growFrom == 0) _growFrom = now;
        Grow(GrowTime, (_growFrom - now) / 1000.0);
    }

    /// <summary>The snow rises from the edge.</summary>
    internal void Grow(double seconds, double delay = 0)
    {
        if (Season != Season.Christmas || !Festive.Instance.Moves)
        {
            Settle();
            return;
        }
        // Snapped to whole pixels the ready-made picture would tremble up and down while it is being stretched
        if (CacheMode is BitmapCache { SnapsToDevicePixels: true } snapped) CacheMode = new BitmapCache(snapped.RenderAtScale);
        var scale = new ScaleTransform(1, 0);
        RenderTransform = scale;
        var grow = new DoubleAnimation(0, 1, TimeSpan.FromSeconds(seconds)) { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = Motion.Out };
        grow.Completed += (_, _) =>
        {
            if (ReferenceEquals(RenderTransform, scale)) Settle();
        };
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
    }

    /// <summary>Fully grown: from now on in step with the picture of the card again.</summary>
    private void Settle()
    {
        RenderTransform = Transform.Identity;
        if (CacheMode is BitmapCache { SnapsToDevicePixels: false }) SetResourceReference(CacheModeProperty, "CardCache");
    }

    protected override void OnRender(DrawingContext dc)
    {
        int width = (int)Math.Round(ActualWidth);
        if (Season == Season.None || width < 40) return;
        _seed = Seed();
        var key = (Season, width, _seed, Radius, Depth, Accent.Instance.Base);
        if (!Known.TryGetValue(key, out var picture))
        {
            if (Known.Count > 40) Known.Clear();  // while resizing the window every width comes up once
            Known[key] = picture = Draw(width / Festive.Unit);
        }
        // Whole numbers as the outline: the ready-made picture (CardCache) then moves in step with that of the card instead of a pixel off
        dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, -20, width, 60));
        dc.DrawDrawing(picture);
    }

    private Drawing Draw(double width)
    {
        var group = new DrawingGroup { Transform = new ScaleTransform(Festive.Unit, Festive.Unit) };
        using (var dc = group.Open())
        {
            if (Season == Season.Christmas)
            {
                dc.DrawGeometry(Festive.Ink(Festive.SnowShade), null, Blanket(width, low: true));
                dc.DrawGeometry(Festive.Ink(Festive.Snow), null, Blanket(width, low: false));
            }
            else Litter(dc, width);
        }
        group.Freeze();
        return group;
    }

    /// <summary>How far the edge is below its top at this distance from the corner.</summary>
    private double Corner(double distance)
    {
        double r = Radius / Festive.Unit;
        return distance >= r ? 0 : r - Math.Sqrt(Math.Max(0, r * r - (r - distance) * (r - distance)));
    }

    private static double Noise(double x, double seed) =>
        0.5 + 0.5 * (Math.Sin(x * 1.7 + seed * 3.1) * 0.5 + Math.Sin(x * 3.9 + seed * 7.7) * 0.3 + Math.Sin(x * 7.3 + seed * 1.3) * 0.2);

    private StreamGeometry Blanket(double width, bool low)
    {
        double from = 3, to = width - 3;
        // Counted from the left in fixed steps: the snow keeps its shape while the card gets wider
        int n = Math.Max(1, (int)Math.Ceiling((to - from) / 13));
        var top = new List<Point>();
        var bottom = new List<Point>();
        for (int i = 0; i <= n; i++)
        {
            double x = Math.Min(to, from + 13 * i), d = Math.Min(x, width - x), edge = Corner(d), thin = Math.Min(1, Math.Pow(d / 46, 0.55));
            top.Add(new Point(x, edge - Depth * thin * (0.5 + 0.5 * Noise(x / 62, _seed))));
            double drip = Math.Max(0, Noise(x / 19, _seed + 4) - 0.42) * 1.75;
            bottom.Add(new Point(x, edge + thin * (2 + Depth * 0.62 * drip) - (low ? 0 : Depth * 0.17)));
        }
        bottom.Reverse();
        return Festive.Shape(c =>
        {
            c.BeginFigure(top[0], true, true);
            Run(top);
            c.LineTo(bottom[0], false, true);
            Run(bottom);

            void Run(List<Point> points)
            {
                for (int i = 1; i < points.Count; i++) c.QuadraticBezierTo(points[i - 1], points[i - 1] + (points[i] - points[i - 1]) / 2, false, true);
                c.LineTo(points[^1], false, true);
            }
        });
    }

    /// <summary>Short paper strips that gather toward the corners.</summary>
    private void Litter(DrawingContext dc, double width)
    {
        var random = new Random(_seed * 977);
        Color accent = Accent.Instance.Base;
        Color[] paper = [accent, accent, Festive.Cream, Festive.Red, Festive.Violet, Festive.Green];
        for (int i = 0; i < width / 17; i++)
        {
            double u = random.NextDouble(), x = 8 + (width - 16) * (random.NextDouble() < 0.5 ? u * u * 0.5 : 1 - u * u * 0.5), d = Math.Min(x, width - x);
            double y = Corner(d) - 1 - random.NextDouble() * Math.Clamp(1 - d / 170, 0, 1) * 9;
            double turn = random.NextDouble() < 0.75 ? (random.NextDouble() - 0.5) * 0.7 : random.NextDouble() * 3, half = 2.2 + random.NextDouble() * 3.5;
            var along = new Vector(Math.Cos(turn), Math.Sin(turn)) * half;
            dc.DrawLine(Festive.Line(paper[random.Next(paper.Length)], 3.6), new Point(x, y) - along, new Point(x, y) + along);
        }
    }
}

/// <summary>The bird in the title bar gets a hat. Same units as the logo (64 x 64, see LogoMark in App.xaml).</summary>
public sealed class FestiveHat : FrameworkElement
{
    private static readonly (string Shape, Color? Color)[] Santa =
    [
        ("M38.4,13.5C39.5,-1 47,-10 56,-8.5C64,-7 67.5,0 67,7L61.5,7.5C61,4 59.6,3.4 59,5.5L59.3,14Z", Festive.Red),
        ("M58.8,6C59.4,2.6 57.5,-1 54,-2.6C57.4,1 57,8 57.4,13L59.4,13.6Z", Color.FromRgb(0xB3, 0x26, 0x2B)),
        ("M39,10.6H58.4A3.1,3.1 0 0 1 58.4,16.8H39A3.1,3.1 0 0 1 39,10.6Z", Festive.Snow),
        ("M64.3,5.2A4.3,4.3 0 1 1 64.2,5.2Z", Festive.Snow),
    ];
    private static readonly (string Shape, Color? Color)[] Party =
    [
        ("M40.3,13.6L51.5,-13L58.2,13.6A18,6 0 0 1 40.3,13.6Z", null),  // accent color
        ("M43.3,6.4L46,0L56.2,5.7L57.6,11.2Z", Festive.Red),
        ("M48.2,-5.2L50.3,-10.2L53.2,-6.4L54.4,-1.6Z", Festive.Red),
        ("M51.5,-13l-1,-7h2zM51.5,-13l4,-5.6l1.5,1.4zM51.5,-13l-4,-5.6l-1.5,1.4zM51.5,-13l6.6,-1.6l0,2.2zM51.5,-13l-6.6,-1.6l0,2.2z", Colors.White),
    ];

    public static readonly DependencyProperty SeasonProperty = DependencyProperty.Register(nameof(Season), typeof(Season), typeof(FestiveHat),
        new FrameworkPropertyMetadata(Season.None, FrameworkPropertyMetadataOptions.AffectsRender));

    public Season Season { get => (Season)GetValue(SeasonProperty); set => SetValue(SeasonProperty, value); }

    public FestiveHat()
    {
        IsHitTestVisible = false;
        Accent.Watch(this);
        SetBinding(SeasonProperty, new Binding(nameof(Festive.Season)) { Source = Festive.Instance, Mode = BindingMode.OneWay });
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (Season == Season.None) return;
        dc.PushTransform(new ScaleTransform(ActualWidth / 64, ActualHeight / 64));
        foreach (var (shape, color) in Season == Season.Christmas ? Santa : Party)
            dc.DrawGeometry(Festive.Ink(color ?? Accent.Instance.Base), null, Geometry.Parse(shape));
        dc.Pop();
    }
}
