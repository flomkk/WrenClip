// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WrenClip.Settings;

/// <summary>
/// The moving part of the festive decoration, over the whole window: string of lights and falling snow, or streamers and fireworks built
/// from the ticks of the Replay ruler. Lets every click through. The clock only runs while Running is set (window in front, a view
/// with cards open); otherwise the picture stands still and costs nothing. What moves is drawn from small ready-made pictures and few,
/// combined shapes, so a frame takes well below a millisecond.
/// </summary>
public sealed class FestiveSky : FrameworkElement
{
    private const double Unit = Festive.Unit;
    private const double MinGap = 9.5;      // ms, at most about 100 frames per second
    private const double Swag = 221 * Unit, SagBy = 15 * Unit, TrimTop = 55.5, Side = 12;

    private readonly ContainerVisual _trim = new();   // scrolls away with the page
    private readonly DrawingVisual _still = new(), _glow = new(), _air = new(), _night = new();
    private readonly DrawingVisual _digit = new();  // big shapes that stand still most of the time
    private readonly Random _random = new();
    private bool _running;
    private TimeSpan _last;
    private double _now, _born, _wave = -9, _glowed, _scroll, _left = Side;

    public FestiveSky()
    {
        IsHitTestVisible = false;
        ClipToBounds = true;
        _trim.Children.Add(_still);
        _trim.Children.Add(_glow);
        foreach (Visual v in Layers) AddVisualChild(v);
        System.ComponentModel.PropertyChangedEventManager.AddHandler(Accent.Instance, (_, _) =>
        {
            DrawTrim();
            DrawGlow();
        }, "");
    }

    private Visual[] Layers => [_trim, _air, _night, _digit];
    protected override int VisualChildrenCount => 4;
    protected override Visual GetVisualChild(int index) => Layers[index];

    private Season _season;

    /// <summary>Which decoration, and whether it moves right now. A new season starts from the beginning.</summary>
    public void Show(Season season, bool moves, bool running)
    {
        bool fresh = season != _season || moves != _moves;
        _season = season;
        _moves = moves;
        if (fresh) Restart();
        running &= moves && season != Season.None;
        if (running == _running) return;
        _running = running;
        _last = default;
        if (running)
        {
            CompositionTarget.Rendering += OnRendering;
            return;
        }
        CompositionTarget.Rendering -= OnRendering;
        _trim.Opacity = _fade = 1;
        if (!IsMidnight) return;  // everything else simply stands still, but the dark window must not stay
        ClearNight();
    }

    private bool _moves;

    private void Restart()
    {
        _born = _now;
        _flakes.Clear();
        _lumps.Clear();
        _rockets.Clear();
        _bursts.Clear();
        _midnight = -1;
        _nextRocket = _now + 0.8;
        using (_air.RenderOpen()) { }
        ClearNight();
        DrawTrim();
        DrawGlow();
    }

    /// <summary>The trimming hangs on the page: it moves away with it, below the title bar.</summary>
    public void Scroll(double offset)
    {
        offset = Math.Min(offset, 80);
        if (offset == _scroll) return;
        _scroll = offset;
        _still.Offset = _glow.Offset = new Vector(0, -offset);
    }

    /// <summary>Where the trimming begins: at the edge of the page, in the settings that is to the right of the page list.</summary>
    public void Hang(double left)
    {
        if (left == _left) return;
        _left = left;
        DrawTrim();
        DrawGlow();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        Spread(info.PreviousSize);
        var below = new RectangleGeometry(new Rect(0, 46, Math.Max(0, ActualWidth), Math.Max(0, ActualHeight - 46)));
        below.Freeze();
        _trim.Clip = below;
        DrawTrim();
        DrawGlow();
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        TimeSpan time = ((RenderingEventArgs)e).RenderingTime;
        double gap = (time - _last).TotalMilliseconds;
        if (_last != default && gap < MinGap) return;
        double dt = _last == default ? 0.016 : Math.Min(0.05, gap / 1000);
        _last = time;
        Step(dt);
    }

    internal void Step(double dt)
    {
        _now += dt;
        if (ActualWidth < 1 || ActualHeight < 1) return;
        if (_fade < 1) _trim.Opacity = _fade = Math.Min(1, _fade + dt / 0.3);
        // Twinkling is slow, a third of the frames is enough; only the light that runs through needs all of them
        if (_season == Season.Christmas && (_now - _wave < 2 || _now - _born < 3 || _now - _glowed > 0.045)) DrawGlow();
        using (var dc = _air.RenderOpen())
        {
            if (_season == Season.Christmas)
            {
                Slide(dc, dt);
                Fall(dc, dt);
            }
            else if (_midnight < 0)
            {
                if (_now > _nextRocket)
                {
                    _nextRocket = _now + Between(1.1, 2.3);
                    double x = ActualWidth * Between(0.08, 0.92), y = ActualHeight * (_random.NextDouble() < 0.3 ? Between(0.65, 0.8) : Between(0.15, 0.4));
                    Launch(new Point(x + Between(-45, 45), ActualHeight), new Point(x, y), Between(60, 140) * Unit, 1.05);
                }
                Works(dc, dt);
            }
        }
        if (_midnight >= 0) Midnight(dt);
    }

    private double Between(double a, double b) => a + _random.NextDouble() * (b - a);

    // ------------------------------------------------------------------ what hangs below the title bar

    private (Point At, Color Color, double Phase)[] _lamps = [];
    private (Season, double, int) _hung;
    private double _fade = 1;

    /// <summary>Another number of arcs or curls, or another place: everything moves at once then, so it fades in instead of jumping.</summary>
    private void Hung(int parts)
    {
        var now = (_season, _left, parts);
        if (now == _hung) return;
        bool jump = _running && _hung.Item1 == _season;
        _hung = now;
        if (jump) _trim.Opacity = _fade = 0;
    }

    private void DrawTrim()
    {
        using var dc = _still.RenderOpen();
        _lamps = [];
        if (ActualWidth < 200) return;
        if (_season == Season.Christmas) DrawLights(dc);
        if (_season != Season.NewYear) return;
        Color accent = Accent.Instance.Base;
        double first = _left + 284 * Unit;
        double wide = Math.Min(first + 460 * Unit, ActualWidth - 430 * Unit) - first;
        Hung(Curls(wide));
        Streamer(dc, first, Math.Min(first + 460 * Unit, ActualWidth - 430 * Unit), Festive.Violet, 0);
        Streamer(dc, ActualWidth - 408 * Unit, ActualWidth - 8 * Unit, accent, 2);
    }

    private void DrawLights(DrawingContext dc)
    {
        double width = ActualWidth - _left - Side;
        int swags = Math.Max(2, (int)Math.Round(width / Swag));
        double step = width / swags;
        Hung(swags);
        var wire = Color.FromRgb(0x0A, 0x2A, 0x1E);
        dc.DrawGeometry(null, Festive.Line(wire, 2), Festive.Shape(c =>
        {
            for (int s = 0; s < swags; s++)
            {
                c.BeginFigure(new Point(_left + s * step, TrimTop), false, false);
                c.QuadraticBezierTo(new Point(_left + (s + 0.5) * step, TrimTop + 2 * SagBy), new Point(_left + (s + 1) * step, TrimTop), true, false);
            }
        }));
        Color[] colors = [Accent.Instance.Base, Festive.Red, Festive.Cream, Festive.Green];
        var bulb = Geometry.Parse("M-4,4C-7,10 -4,17 0,18C4,17 7,10 4,4Z");
        var lamps = new List<(Point, Color, double)>();
        for (int i = 0; i < swags * 6; i++)
        {
            double t = (i % 6 + 0.5) / 6;
            var at = new Point(_left + (i / 6 + t) * step, TrimTop + SagBy * 4 * t * (1 - t));
            var turn = Matrix.Identity;
            turn.Scale(Unit, Unit);
            turn.Rotate((i % 6 - 2.5) * -5);
            turn.Translate(at.X, at.Y);
            dc.PushTransform(new MatrixTransform(turn));
            dc.DrawGeometry(Festive.Ink(colors[i % 4]), null, bulb);
            dc.DrawRoundedRectangle(Festive.Ink(wire), null, new Rect(-3, -2, 6, 6), 1.5, 1.5);
            dc.Pop();
            lamps.Add((at, colors[i % 4], i * 1.9));
        }
        _lamps = [.. lamps];
    }

    /// <summary>The lamps twinkle a little. After saving a clip a light runs back through the string, like the Replay.</summary>
    private void DrawGlow()
    {
        _glowed = _now;
        using var dc = _glow.RenderOpen();
        foreach (var (at, color, phase) in _lamps)
        {
            double lit = _moves ? 0.72 + 0.28 * Math.Sin(_now * 1.5 + phase) : 0.9;
            if (_moves) lit *= Math.Clamp((_now - _born) * 1.1 - at.X / ActualWidth * 1.6, 0, 1);  // they come on from left to right
            double hit = Math.Max(0, 1 - Math.Abs((_now - _wave) * 1.2 - (1 - at.X / ActualWidth)) / 0.12);
            double size = (26 + hit * 24) * Unit;
            dc.DrawImage(Glow(color, 0.5 * lit + 0.5 * hit), new Rect(at.X - size, at.Y + 9 * Unit - size, size * 2, size * 2));
            if (hit > 0.1) dc.DrawEllipse(Festive.Ink(Colors.White, hit), null, at + new Vector(0, 11 * Unit), 4.4 * Unit, 6.6 * Unit);
        }
    }

    private static int Curls(double length) => Math.Max(3, (int)Math.Round(length / (11 * Unit * 2.5)));

    /// <summary>A paper streamer: a curl that rolls along, with a darker back.</summary>
    private static void Streamer(DrawingContext dc, double from, double to, Color color, double phase)
    {
        double curl = 11 * Unit, y = 53;
        int turns = Curls(to - from), n = turns * 26;
        Point At(int i)
        {
            double t = (double)i / n, a = t * turns * Math.Tau + phase, k = 0.55 + 0.45 * Math.Sin(t * Math.PI);
            return new Point(from + (to - from) * t + Math.Sin(a) * curl * 1.05 * k, y + Math.Sin(t * Math.PI) * 10 + (1 - Math.Cos(a)) * curl * 0.62 * k);
        }
        var dark = Color.FromRgb((byte)(color.R * 0.66), (byte)(color.G * 0.62), (byte)(color.B * 0.78));
        foreach (bool back in new[] { true, false })
            dc.DrawGeometry(null, Festive.Line(back ? dark : color, 5 * Unit), Festive.Shape(c =>
            {
                bool open = false;
                for (int i = 1; i <= n; i++)
                {
                    bool here = Math.Cos(i / 26.0 * Math.Tau + phase) < 0 == back;
                    if (here && !open) c.BeginFigure(At(i - 1), false, false);
                    if (here) c.LineTo(At(i), true, true);
                    open = here;
                }
            }));
    }

    // ------------------------------------------------------------------ small pictures

    private const int Levels = 40;  // so fine that a slow change of brightness shows no steps
    private static readonly Dictionary<Color, BitmapSource?[]> Glows = [], Bars = [];
    private static readonly Dictionary<(bool Star, int Size, int Level), BitmapSource> Flakes = [];
    private static readonly int[] Sizes = [8, 12, 16, 24, 32, 48];

    /// <summary>Every step is only drawn when it is needed for the first time: all at once would be a noticeable hitch.</summary>
    private static BitmapSource Step(Dictionary<Color, BitmapSource?[]> known, Color color, double strength, Func<double, BitmapSource> draw)
    {
        if (!known.TryGetValue(color, out var steps))
        {
            if (known.Count > 24) known.Clear();  // trying out accent colors
            known[color] = steps = new BitmapSource?[Levels + 1];
        }
        int level = (int)Math.Round(Math.Clamp(strength, 0, 1) * Levels);
        return steps[level] ??= draw((double)level / Levels);
    }

    /// <summary>A soft light spot. The brightness comes from ready-made steps: an opacity per lamp would cost an extra drawing layer each.</summary>
    private static BitmapSource Glow(Color color, double strength) => Step(Glows, color, strength, a => Picture(64, dc =>
    {
        var light = new RadialGradientBrush();
        foreach (var (at, part) in new[] { (0.0, 1.0), (0.25, 0.62), (0.5, 0.27), (0.75, 0.07), (1.0, 0.0) })
            light.GradientStops.Add(new GradientStop(Color.FromArgb((byte)(255 * a * part), color.R, color.G, color.B), at));
        dc.DrawRectangle(light, null, new Rect(0, 0, 64, 64));
    }));

    /// <summary>One tick of a firework, lying. Up to a thousand are in the air at midnight: as lines each would be computed anew for every frame.</summary>
    private static BitmapSource Tick(Color color, double strength) =>
        Step(Bars, color, strength, a => Picture(64, 8, dc => dc.DrawLine(Festive.Line(color, 7, a), new Point(4, 4), new Point(60, 4))));

    /// <summary>
    /// A flake, crystal or round. There is a picture for every size: shrinking one big picture would leave out pixels, and small flakes
    /// would flicker while they drift. The clear margin keeps the edge soft wherever between two pixels it lies.
    /// </summary>
    private void Flurry(DrawingContext dc, bool star, Point at, double radius, double turn, double alpha)
    {
        double wanted = (radius + 1.5) * 2 * _dpi;
        int size = Sizes[^1], level = (int)Math.Round(Math.Clamp(alpha, 0, 1) * Levels);
        if (level == 0) return;
        foreach (int s in Sizes)
            if (s >= wanted)
            {
                size = s;
                break;
            }
        double half = size / 2.0, full = half - 1.5;  // radius in the picture
        if (!Flakes.TryGetValue((star, size, level), out var picture))
            Flakes[(star, size, level)] = picture = Picture(size, dc =>
            {
                var mid = new Point(half, half);
                double a = (double)level / Levels;
                if (star) dc.DrawGeometry(null, Festive.Line(Colors.White, full * 0.16, a), Crystal(mid, full * 0.92));
                else dc.DrawEllipse(Festive.Ink(Colors.White, a), null, mid, full, full);
            });
        double scale = radius / full;
        if (star)
        {
            double cos = Math.Cos(turn) * scale, sin = Math.Sin(turn) * scale;
            dc.PushTransform(new MatrixTransform(cos, sin, -sin, cos, at.X, at.Y));
            dc.DrawImage(picture, new Rect(-half, -half, size, size));
            dc.Pop();
        }
        else dc.DrawImage(picture, new Rect(at.X - half * scale, at.Y - half * scale, size * scale, size * scale));
    }

    private double _dpi = 1;

    private static StreamGeometry Crystal(Point mid, double r) => Festive.Shape(c =>
    {
        for (int i = 0; i < 6; i++)
        {
            double a = i * Math.Tau / 6;
            var arm = new Vector(Math.Cos(a), Math.Sin(a)) * r;
            Stroke(mid, mid + arm);
            foreach (int s in new[] { -1, 1 }) Stroke(mid + arm * 0.55, mid + arm * 0.55 + new Vector(Math.Cos(a + s * 0.95), Math.Sin(a + s * 0.95)) * r * 0.4);
        }
        void Stroke(Point a, Point b)
        {
            c.BeginFigure(a, false, false);
            c.LineTo(b, true, true);
        }
    });

    private static BitmapSource Picture(int size, Action<DrawingContext> draw) => Picture(size, size, draw);

    private static BitmapSource Picture(int width, int height, Action<DrawingContext> draw)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen()) draw(dc);
        var picture = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        picture.Render(visual);
        picture.Freeze();
        return picture;
    }

    // ------------------------------------------------------------------ falling snow

    private sealed class Flake
    {
        public double X, Y, Near, Size, Speed, Sway, Phase, Turn, Rest, Shown = 1;
        public FestiveEdge? On;  // lies there and goes along with it; X and Y are then relative to it
    }

    private readonly List<Flake> _flakes = [];
    private readonly Dictionary<FestiveEdge, Rect> _grounds = [];
    private double _missing;

    private Flake Renew(Flake f, double y)
    {
        double near = _random.NextDouble();
        (f.X, f.Y, f.Near, f.Size, f.Speed) = (Between(-30, ActualWidth + 30), y, near, (1.6 + near * near * 7) * Unit, (26 + near * 58) * Unit);
        (f.Sway, f.Phase, f.Turn, f.Rest, f.On, f.Shown) = (Between(0.4, 1.3), Between(0, Math.Tau), Between(0, 6), 0, null, 1);
        return f;
    }

    private int Wanted => (int)Math.Clamp(ActualWidth * ActualHeight / 8900, 60, 220);  // the same density in every window

    /// <summary>The window got bigger: the new part gets its flakes right away, they fade in. Otherwise it would stay empty for seconds.</summary>
    private void Spread(Size before)
    {
        double more = ActualWidth * ActualHeight - before.Width * before.Height;
        if (_flakes.Count == 0 || more <= 0 || before.Width < 1 || before.Height < 1 || _now - _born < 3) return;
        for (_missing += _flakes.Count * more / (before.Width * before.Height); _missing >= 1 && _flakes.Count < 500; _missing--)
        {
            var f = Renew(new Flake { }, 0);
            for (int i = 0; i < 40 && (i == 0 || f.X < before.Width && f.Y < before.Height); i++) (f.X, f.Y) = (Between(0, ActualWidth), Between(0, ActualHeight));
            f.Shown = 0;
            _flakes.Add(f);
        }
        _missing = Math.Min(_missing, 1);
    }

    private void Fall(DrawingContext dc, double dt)
    {
        _dpi = VisualTreeHelper.GetDpi(this).DpiScaleX;
        while (_flakes.Count < Wanted) _flakes.Add(Renew(new Flake(), Between(-ActualHeight, 0)));
        int spare = _flakes.Count - Wanted;  // the window got smaller: whoever is down does not come back
        FindGrounds();
        for (int n = _flakes.Count - 1; n >= 0; n--)
        {
            var f = _flakes[n];
            double alpha = 0.5 + 0.45 * f.Near;
            bool gone = false;
            var at = new Point(f.X, f.Y);
            f.Shown = Math.Min(1, f.Shown + dt / 0.9);
            if (f.On != null)
            {
                f.Rest += dt / 1.4;
                gone = f.Rest >= 1 || !_grounds.TryGetValue(f.On, out var ground);  // melted, or the page is no longer there
                if (!gone) at = _grounds[f.On].TopLeft + new Vector(f.X, f.Y);
                alpha *= 1 - f.Rest;
            }
            else
            {
                double before = f.Y;
                f.Y += f.Speed * dt;
                f.X += Math.Sin(_now * f.Sway + f.Phase) * 12 * dt * (1 + f.Near);
                f.Turn += dt * 0.35;
                at = new Point(f.X, f.Y);
                foreach (var (edge, g) in _grounds)
                    if (before < g.Y && f.Y >= g.Y && f.X > g.X + 8 && f.X < g.Right - 8 && _random.NextDouble() < 0.4)
                    {
                        (f.On, f.X, f.Y) = (edge, f.X - g.X, f.Y - g.Y);
                        break;
                    }
                gone = at.Y > ActualHeight + 11;
            }
            if (gone)
            {
                if (spare-- > 0) _flakes.RemoveAt(n);
                else Renew(f, Between(-70, -10));
                continue;
            }
            bool star = f.Size >= 4.4 * Unit;
            Flurry(dc, star, at, f.Size * (star ? 1.35 : 1), f.Turn, alpha * f.Shown);
        }
    }

    /// <summary>Upper edges in view on which a flake can settle. Every frame anew, since they move along when scrolling.</summary>
    private void FindGrounds()
    {
        _grounds.Clear();
        double top = _scroll > 0 ? 100 : 46;  // when scrolled, the heading of the list covers the cards
        foreach (var edge in FestiveEdge.All)
        {
            if (!edge.IsVisible || edge.ActualWidth < 40 || PlaceOf(edge) is not { } place) continue;
            if ((place.Y > top || place.Y is > 0 and < 30) && place.Y < ActualHeight) _grounds[edge] = place with { Y = place.Y - 5 };
        }
    }

    private Rect? PlaceOf(FrameworkElement element)
    {
        try
        {
            return element.TransformToVisual(this).TransformBounds(new Rect(element.RenderSize));
        }
        catch (InvalidOperationException)
        {
            return null;  // no longer in the window
        }
    }

    // ------------------------------------------------------------------ saving a clip

    private sealed class Lump
    {
        public double X, Y, Size, Seed, Vx, Vy, Wait, Turn, Spin;
    }

    private readonly List<Lump> _lumps = [];

    /// <summary>Christmas: the snow slides off the button and a light runs through the string.</summary>
    public void Shed(FestiveEdge edge)
    {
        if (!_running || _season != Season.Christmas) return;
        _wave = _now;
        if (!edge.IsVisible || _lumps.Count > 0 || edge.RenderTransform != Transform.Identity || PlaceOf(edge) is not { } place) return;
        for (double x = place.X + 12; x < place.Right - 8; x += Between(11, 23))
            _lumps.Add(new Lump { X = x, Seed = x, Y = place.Y - 2, Size = Between(6, 13) * Unit, Vx = Between(-14, 14), Vy = Between(-38, -8), Wait = Between(0, 0.22), Turn = Between(0, 3), Spin = Between(-2, 2) });
        for (int i = 0; i < 46; i++)
            _lumps.Add(new Lump { X = Between(place.X + 6, place.Right - 6), Y = place.Y - 3, Size = Between(1.4, 3.6) * Unit, Vx = Between(-45, 45), Vy = Between(-68, -8), Wait = Between(0, 0.25) });
        _slideEnd = place.Y + 240;
        edge.Grow(2.6, delay: 1.3);
    }

    private double _slideEnd;

    private void Slide(DrawingContext dc, double dt)
    {
        if (_lumps.Count == 0) return;
        foreach (var l in _lumps)
        {
            if ((l.Wait -= dt) < 0)
            {
                l.Vy += 470 * dt;
                l.X += l.Vx * dt;
                l.Y += l.Vy * dt;
                l.Turn += l.Spin * dt;
            }
            double alpha = Math.Clamp((_slideEnd - l.Y) / 100, 0, 1);
            var at = new Point(l.X, l.Y);
            if (l.Seed == 0)
            {
                dc.DrawEllipse(Festive.Ink(Festive.Snow, alpha), null, at, l.Size, l.Size);
                continue;
            }
            foreach (var (color, down) in new[] { (Festive.SnowShade, 1.5), (Festive.Snow, 0.0) })  // a crumbly lump of different lobes
            {
                var ink = Festive.Ink(color, alpha);
                dc.DrawEllipse(ink, null, at + new Vector(0, down), l.Size * 0.5, l.Size * 0.45);
                for (int i = 0; i < 5; i++)
                {
                    double a = i * 1.26 + l.Turn, r = l.Size * (0.34 + 0.26 * Math.Abs(Math.Sin(i * 2.7 + l.Seed)));
                    dc.DrawEllipse(ink, null, at + new Vector(Math.Cos(a) * l.Size * 0.69, Math.Sin(a) * l.Size * 0.39 + down), r, r);
                }
            }
        }
        _lumps.RemoveAll(l => l.Y > _slideEnd);
    }

    /// <summary>New Year's Eve: the red mark for "now" takes off from the ruler as a rocket.</summary>
    public void LaunchFrom(FrameworkElement ruler)
    {
        if (!_running || _season != Season.NewYear || _midnight >= 0) return;
        Point from = ruler.IsVisible && PlaceOf(ruler) is { } place ? new Point(place.Right - 1, place.Y + place.Height / 2) : new Point(ActualWidth * 0.8, ActualHeight);
        Launch(from, new Point(ActualWidth * 0.48, ActualHeight * 0.27), 250 * Unit, 1, [Accent.Instance.Base, Festive.Cream]);
    }

    // ------------------------------------------------------------------ fireworks

    private sealed class Rocket
    {
        public Point From, To;
        public double Radius, Time, Seconds;
        public Color[] Colors = [];
    }

    private sealed class Burst
    {
        public Point At;
        public double Radius, Time, Seconds, Turn;
        public Color[] Colors = [];
        public int Ticks;
    }

    private readonly List<Rocket> _rockets = [];
    private readonly List<Burst> _bursts = [];
    private double _nextRocket;

    private void Launch(Point from, Point to, double radius, double seconds, Color[]? colors = null)
    {
        Color accent = Accent.Instance.Base, coral = Color.FromRgb(0xFF, 0x7A, 0x6B);
        Color[][] mixes = [[accent, Festive.Cream], [accent, Festive.Red], [Festive.Cream, Festive.Violet], [coral, accent], [Color.FromRgb(0x7F, 0xD8, 0xFF), Colors.White], [Festive.Violet, accent]];
        _rockets.Add(new Rocket { From = from, To = to, Radius = radius, Seconds = seconds, Colors = colors ?? mixes[_random.Next(mixes.Length)] });
    }

    private void Works(DrawingContext dc, double dt)
    {
        foreach (var r in _rockets)
        {
            r.Time += dt / r.Seconds;
            Point At(double t)
            {
                double e = 1 - Math.Pow(1 - Math.Clamp(t, 0, 1), 2.1), dx = r.To.X - r.From.X;
                return new Point(r.From.X + dx * e - Math.Sin(e * 3.1) * dx * 0.12, r.From.Y + (r.To.Y - r.From.Y) * e);
            }
            for (int i = 8; i >= 0; i--)
                dc.DrawLine(Festive.Line(i == 0 ? Color.FromRgb(0xFF, 0x5F, 0x54) : r.Colors[0], (i == 0 ? 7 : 5 - i * 0.42) * Unit, (1 - i / 9.0) * 0.9), At(r.Time - i * 0.032 - 0.034), At(r.Time - i * 0.032));
            if (r.Time >= 1) _bursts.Add(new Burst { At = r.To, Radius = r.Radius, Seconds = 1.5 + r.Radius / 160, Colors = r.Colors, Ticks = r.Radius > 128 ? 72 : 48, Turn = _random.NextDouble() });
        }
        _rockets.RemoveAll(r => r.Time >= 1);

        foreach (var b in _bursts)
        {
            b.Time += dt / b.Seconds;
            double t = Math.Clamp(b.Time, 0, 1), e = Festive.Out(t * 1.25), fall = b.Radius * 0.42 * t * t, fade = t < 0.55 ? 1 : 1 - (t - 0.55) / 0.45;
            if (t < 0.22)
            {
                double flash = b.Radius * 1.5;
                dc.DrawImage(Glow(b.Colors[0], (1 - t / 0.22) * 0.6), new Rect(b.At.X - flash, b.At.Y - flash, flash * 2, flash * 2));
            }
            // The ticks of the Replay ruler bent into a circle, every sixth one longer. Three groups glitter in turn
            for (int group = 0; group < 6; group++)
            {
                bool tall = group >= 3;
                double glitter = t > 0.55 ? Math.Abs(0.45 + 0.55 * Math.Sin(_now * 26 + group * 2.1)) : 1;
                double outer = b.Radius * e * (tall ? 1.18 : 0.94), inner = Math.Max(0, outer - b.Radius * (tall ? 0.46 : 0.27) * (t < 0.3 ? t / 0.3 : 1 - (t - 0.3) * 0.92));
                double half = Math.Max(1.2, b.Radius * 0.024) * (1 - t * 0.35) / 2;
                var tick = Tick(b.Colors[tall ? 1 : 0], fade * (0.35 + 0.65 * glitter));
                for (int i = 0; i < b.Ticks; i++)
                {
                    if (i % 6 == 0 != tall || (tall ? i / 6 : i) % 3 != group % 3) continue;
                    double a = b.Turn + i * Math.Tau / b.Ticks, cos = Math.Cos(a), sin = Math.Sin(a);
                    dc.PushTransform(new MatrixTransform(cos, sin, -sin, cos, b.At.X, b.At.Y + fall * 0.9));
                    dc.DrawImage(tick, new Rect(inner - half, -half, outer - inner + 2 * half, 2 * half));
                    dc.Pop();
                }
            }
        }
        _bursts.RemoveAll(b => b.Time >= 1);
    }

    // ------------------------------------------------------------------ midnight

    private const double NightLength = 11;
    private double _midnight = -1;  // when the countdown began on the own clock, -1 = not now
    private int _year;
    private readonly Dictionary<string, (double X, double From, double To)[]> _digits = [];

    public bool IsMidnight => _midnight >= 0;

    /// <summary>Three, two, one, then the new year out of ruler ticks. secondsLeft: until midnight, at most three.</summary>
    public void StartMidnight(int year, double secondsLeft)
    {
        if (!_running || _season != Season.NewYear || IsMidnight) return;
        _rockets.Clear();
        _bursts.Clear();
        _year = year;
        _midnight = _now - (3 - Math.Clamp(secondsLeft, 0, 3));
        _drawn = "";
        _digit.CacheMode = new BitmapCache(VisualTreeHelper.GetDpi(this).DpiScaleX);
        _nextRocket = _now;
    }

    /// <summary>A click ends it early, so it never gets in anyone's way.</summary>
    public void EndMidnight()
    {
        if (IsMidnight) _midnight = Math.Min(_midnight, _now - NightLength);
    }

    private void Midnight(double dt)
    {
        double t = _now - _midnight, leave = Math.Clamp((t - NightLength) / 0.7, 0, 1);
        if (leave >= 1)
        {
            ClearNight();
            _nextRocket = _now + 1;
            return;
        }
        using var dc = _night.RenderOpen();
        double width = ActualWidth, height = ActualHeight, scale = Math.Min(width / 1800, height / 1125);
        dc.DrawRectangle(Festive.Ink(Color.FromRgb(0x0A, 0x0C, 0x1F), 0.86 * Math.Min(1, t / 0.35) * (1 - leave)), null, new Rect(0, 0, width, height));
        if (t is > 3 and < 9.6 && _now > _nextRocket)
        {
            _nextRocket = _now + Between(0.16, 0.42);
            double x = width * Between(0.07, 0.93);
            Launch(new Point(x + Between(-68, 68), height), new Point(x, height * Between(0.1, 0.57)), Between(90, 230) * scale, Between(0.55, 0.8));
        }
        Works(dc, dt);
        DrawDigits(t, leave, new MatrixTransform(scale, 0, 0, scale, width / 2, height / 2 - 12 * scale));
    }

    private string _drawn = "";

    private void ClearNight()
    {
        _midnight = -1;
        using (_night.RenderOpen()) { }
        using (_digit.RenderOpen()) { }
        _digit.CacheMode = null;  // gives the memory back
    }

    /// <summary>Drawn anew only while the ticks grow, after that just faded as a finished picture.</summary>
    private void DrawDigits(double t, double leave, Transform place)
    {
        bool counting = t < 3;
        string text = (counting ? 3 - (int)t : _year).ToString(CultureInfo.InvariantCulture);
        double own = counting ? t % 1 : t - 3, wished = counting ? 0 : Math.Clamp((t - 3.8) / 0.6, 0, 1);
        _digit.Opacity = Festive.Out(own / 0.45) * (counting ? 1 - Math.Clamp((own - 0.75) / 0.25, 0, 1) : 1 - leave);
        string state = $"{text} {Math.Min(own, 0.75):0.000} {wished:0.00} {place.Value}";
        if (state == _drawn) return;
        _drawn = state;
        using var dc = _digit.RenderOpen();
        dc.PushTransform(place);
        Ticks(dc, text, own);
        if (wished > 0)
        {
            var wish = Text(L.T("Frohes neues Jahr"), 62, FontWeights.SemiBold, Festive.Ink(Colors.White, wished));
            dc.DrawText(wish, new Point(-wish.Width / 2, 300));
        }
        dc.Pop();
    }

    private static FormattedText Text(string text, double size, FontWeight weight, Brush ink) =>
        new(text, Lang.Culture, FlowDirection.LeftToRight, new Typeface((FontFamily)Application.Current.FindResource("DisplayFont"), FontStyles.Normal, weight, FontStretches.Normal), size, ink, 1);

    private void Ticks(DrawingContext dc, string text, double t)
    {
        if (!_digits.TryGetValue(text, out var ticks)) _digits[text] = ticks = Slice(text);
        foreach (bool bright in new[] { false, true })
            dc.DrawGeometry(null, Festive.Line(bright ? Festive.Cream : Accent.Instance.Base, 7), Festive.Shape(c =>
            {
                foreach (var (x, from, to) in ticks)
                {
                    if ((int)Math.Round((x + 894) / 13) % 6 == 0 != bright) continue;
                    double mid = (from + to) / 2, half = Math.Max(1, (to - from) / 2 - 3) * Festive.Out(t / 0.55 - (x + 900) / 1800 * 0.25 + 0.12);
                    c.BeginFigure(new Point(x, mid - half), false, false);
                    c.LineTo(new Point(x, mid + half), true, false);
                }
            }));
    }

    /// <summary>The digits cut into upright ticks, relative to their middle.</summary>
    private static (double, double, double)[] Slice(string text)
    {
        const int width = 1800, height = 640;
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            var shape = Text(text, 500, FontWeights.ExtraBold, Brushes.White).BuildGeometry(new Point());
            Rect box = shape.Bounds;
            dc.PushTransform(new TranslateTransform(width / 2.0 - box.X - box.Width / 2, height / 2.0 - box.Y - box.Height / 2));
            dc.DrawGeometry(Brushes.White, null, shape);
        }
        var picture = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        picture.Render(visual);
        var pixels = new uint[width * height];
        picture.CopyPixels(pixels, width * 4, 0);
        var ticks = new List<(double, double, double)>();
        for (int x = 6; x < width; x += 13)
        {
            int start = -1;
            for (int y = 0; y <= height; y++)
            {
                bool on = y < height && pixels[y * width + x] >> 24 > 120;
                if (on && start < 0) start = y;
                if (on || start < 0) continue;
                if (y - start > 5) ticks.Add((x - width / 2.0, start - height / 2.0, y - height / 2.0));
                start = -1;
            }
        }
        return [.. ticks];
    }
}
