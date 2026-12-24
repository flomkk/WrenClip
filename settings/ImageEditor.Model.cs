// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WrenClip.Settings;

internal enum AnnotationTool { Region, Select, Rectangle, Ellipse, Line, Arrow, Freehand, Text, Balloon, Step, Image, Clone, Emoji, Cursor, Highlight, Eraser, Blur, Pixelate, Magnify, Spotlight, Crop, CutOut }

internal enum ArrowHeads { End, Both, Start, Open }

/// <summary>Look of an object or the last used options of a tool. Immutable, changes with "with".</summary>
internal sealed record AnnotationStyle
{
    public Color Color { get; init; } = Color.FromRgb(0xE5, 0x48, 0x4D);   // border/stroke, for text the outline
    public Color Fill { get; init; } = Colors.Transparent;                 // fill, for text and speech bubble the background
    public Color TextColor { get; init; } = Colors.White;
    public double Size { get; init; } = 4;            // stroke width, for text the outline
    public double Radius { get; init; }               // corner radius
    public bool Shadow { get; init; } = true;
    public ArrowHeads Heads { get; init; } = ArrowHeads.End;
    public string Font { get; init; } = "Segoe UI";
    public double FontSize { get; init; } = 28;
    public bool Bold { get; init; }
    public bool Italic { get; init; }
    public double Strength { get; init; } = 14;       // Blur: radius, pixelate: block size, magnifier: factor, spotlight: dimming in %
    public bool Round { get; init; }                  // magnifier/spotlight round
    public bool Box { get; init; }                    // marker as a rectangle instead of freehand
    public string Emoji { get; init; } = "😀";

    public static AnnotationStyle Default(AnnotationTool tool)
    {
        var s = new AnnotationStyle();
        return tool switch
        {
            AnnotationTool.Text => s with { Color = Colors.Black, Size = 4, Bold = true, FontSize = 32, Shadow = false },
            AnnotationTool.Balloon => s with { Color = Color.FromRgb(0x22, 0x22, 0x26), Fill = Colors.White, TextColor = Color.FromRgb(0x17, 0x17, 0x1A), Size = 3, Radius = 10, FontSize = 22 },
            AnnotationTool.Step => s with { Color = Colors.White, Fill = Color.FromRgb(0xE5, 0x48, 0x4D), Size = 2, FontSize = 18, Bold = true },
            AnnotationTool.Highlight => s with { Color = Color.FromRgb(0xFF, 0xEB, 0x3B), Size = 24, Shadow = false },
            AnnotationTool.Eraser => s with { Size = 24, Shadow = false },
            AnnotationTool.Blur => s with { Strength = 14, Shadow = false },
            AnnotationTool.Pixelate => s with { Strength = 12, Shadow = false },
            AnnotationTool.Magnify => s with { Color = Colors.White, Size = 3, Strength = 2, Round = true },
            AnnotationTool.Spotlight => s with { Strength = 60, Size = 0, Shadow = false },
            AnnotationTool.Image or AnnotationTool.Clone or AnnotationTool.Emoji => s with { Size = 0, Shadow = false, FontSize = 64 },
            AnnotationTool.Cursor => s with { Size = 0, Shadow = false, FontSize = 32 },
            _ => s,
        };
    }

    /// <summary>Bring values from annotation.json within sensible limits (the file can be damaged).</summary>
    public AnnotationStyle Sane(AnnotationTool tool)
    {
        static double In(double v, double min, double max, double d) => double.IsFinite(v) ? Math.Clamp(v, min, max) : d;
        var d = Default(tool);
        var (min, max) = StrengthRange(tool);
        return this with
        {
            Size = In(Size, 0, 100, d.Size), Radius = In(Radius, 0, 100, d.Radius), FontSize = In(FontSize, 8, 300, d.FontSize),
            Strength = In(Strength, min, max, d.Strength), Font = string.IsNullOrWhiteSpace(Font) ? d.Font : Font,
            Emoji = string.IsNullOrEmpty(Emoji) ? d.Emoji : Emoji, Heads = Enum.IsDefined(Heads) ? Heads : d.Heads,
        };
    }

    /// <summary>The lower limits are intentional: any weaker and redaction would only be for show.</summary>
    public static (double Min, double Max) StrengthRange(AnnotationTool tool) => tool switch
    {
        AnnotationTool.Blur => (6, 60),
        AnnotationTool.Pixelate => (6, 80),
        AnnotationTool.Magnify => (1.25, 8),
        AnnotationTool.Spotlight => (10, 90),
        _ => (0, 100),
    };
}

/// <summary>Cached result of an effect: image and where it lies (image pixels).</summary>
internal sealed record EffectCache(string Key, BitmapSource Image, Int32Rect At);

/// <summary>A drawn object. Coordinates are image pixels.</summary>
internal sealed class Annotation
{
    private static long _counter;

    public long Id { get; private set; } = ++_counter;
    public long Rev { get; private set; } = ++_counter;
    public required AnnotationTool Kind { get; init; }
    public AnnotationStyle Style = new();
    public Rect R;                 // area of all rectangular objects
    public Point A, B;             // line, arrow: start and end
    public Point C;                // line, arrow: point on the bend; speech bubble: tip
    public bool Bent;
    public List<Point> Points = [];
    public string Text = "";
    public bool FixedWidth;        // text with a dragged width wraps
    public int Number;
    public BitmapSource? Picture;
    public Rect Source;            // clone: the region that is shown
    public Color Sample;           // eraser
    public EffectCache? Cache;

    public void Touch() => Rev = ++_counter;

    public Annotation Clone(bool newId = false)
    {
        var c = (Annotation)MemberwiseClone();
        c.Points = [.. Points];
        c.Cache = null;
        if (newId)
        {
            c.Id = ++_counter;
            c.Touch();
        }
        return c;
    }

    public bool IsLine => Kind is AnnotationTool.Line or AnnotationTool.Arrow;
    public bool IsStroke => Kind is AnnotationTool.Freehand or AnnotationTool.Eraser || Kind == AnnotationTool.Highlight && !Style.Box;
    public bool IsRedaction => Kind is AnnotationTool.Blur or AnnotationTool.Pixelate;
    public bool IsEffect => Kind is AnnotationTool.Blur or AnnotationTool.Pixelate or AnnotationTool.Magnify or AnnotationTool.Clone
                            || Kind == AnnotationTool.Highlight;
    public bool HasText => Kind is AnnotationTool.Text or AnnotationTool.Balloon;

    public void Move(Vector d)
    {
        R.Offset(d);
        A += d;
        B += d;
        C += d;
        for (int i = 0; i < Points.Count; i++) Points[i] += d;
        Touch();
    }

    /// <summary>Everything the object paints on, rounded generously.</summary>
    public Rect Bounds
    {
        get
        {
            Rect r;
            if (IsLine)
            {
                r = new Rect(A, B);
                if (Bent) r.Union(C);
                double head = Kind == AnnotationTool.Arrow ? HeadLength : 0;
                r.Inflate(Style.Size / 2 + head + 6, Style.Size / 2 + head + 6);
                return r;
            }
            if (IsStroke)
            {
                if (Points.Count == 0) return new Rect(0, 0, 0, 0);
                r = new Rect(Points[0], Points[0]);
                foreach (var p in Points) r.Union(p);
                r.Inflate(Style.Size / 2 + 6, Style.Size / 2 + 6);
                return r;
            }
            r = R;
            if (Kind == AnnotationTool.Balloon) r.Union(C);
            r.Inflate(Style.Size + 6, Style.Size + 6);
            return r;
        }
    }

    public double HeadLength => Math.Max(14, Style.Size * 4);

    /// <summary>Control point of the quadratic curve so that it passes through C.</summary>
    public Point Control => new(2 * C.X - (A.X + B.X) / 2, 2 * C.Y - (A.Y + B.Y) / 2);
}
