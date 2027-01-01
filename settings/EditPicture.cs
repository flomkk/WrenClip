// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WrenClip.Settings;

/// <summary>Something on the second picture track: a picture, a video or a shape. Lies over the finished picture, below the texts.</summary>
public sealed class EditPicture : EditBar
{
    /// <summary>Picture or video file; empty for a shape.</summary>
    public string File { get; set; } = "";
    /// <summary>arrow | circle | frame | line | star | cross; empty for a file.</summary>
    public string Shape { get; set; } = "";
    /// <summary>Width divided by height, as the file is or as the user wants the shape.</summary>
    public double Aspect { get; set; } = 1;
    public double X { get; set; } = 0.5;       // center as a fraction of the picture
    public double Y { get; set; } = 0.5;
    public double W { get; set; } = 0.3;       // width as a fraction of the picture width
    public double Rotation { get; set; }       // degrees
    public double Opacity { get; set; } = 1;
    /// <summary>"" = with corners, round = slightly rounded, circle.</summary>
    public string Form { get; set; } = "";
    public int Frame { get; set; }             // 0 none, 1 thin, 2 thick
    public string Color { get; set; } = "#FFFFFF";  // of the frame or the shape
    public double Thickness { get; set; } = 0.1;    // of the lines of a shape
    public double FadeIn { get; set; }
    public double FadeOut { get; set; }
    public bool Smooth { get; set; } = true;
    /// <summary>Time = seconds since the start of the bar, PosX/PosY = center, Scale = width.</summary>
    public List<EditKey> Keys { get; set; } = [];

    public static readonly string[] VideoFiles = [".mp4", ".mkv", ".mov", ".webm", ".avi", ".m4v", ".wmv", ".ts"];
    public static readonly string[] PictureFiles = [".png", ".jpg", ".jpeg", ".webp", ".bmp", ".gif", ".tif", ".tiff"];
    public static bool IsVideoFile(string file) => VideoFiles.Contains(Path.GetExtension(file).ToLowerInvariant());

    [JsonIgnore] public bool IsVideo => IsVideoFile(File);
    [JsonIgnore] public string Name => Shape != "" ? NameOf(Shape) : Path.GetFileName(File);
    /// <summary>Width by height as it is shown: a circle is as wide as it is high.</summary>
    [JsonIgnore] public double ShownAspect => Form == "circle" && Shape == "" ? 1 : Math.Clamp(Aspect, 0.05, 20);

    /// <summary>Another form at the same height: a wide video does not become a huge circle.</summary>
    public void SetForm(string form)
    {
        double before = ShownAspect;
        Form = form;
        W *= ShownAspect / before;
        foreach (var k in Keys) k.Scale *= ShownAspect / before;
    }

    public static (string Id, string Name)[] Shapes =>
        [("arrow", L.T("Pfeil")), ("circle", L.T("Kreis")), ("frame", L.T("Rahmen")), ("line", L.T("Linie")), ("star", L.T("Stern")), ("cross", L.T("Kreuz"))];
    public static string NameOf(string shape) => Shapes.FirstOrDefault(s => s.Id == shape).Name ?? shape;

    /// <summary>Place this many seconds after the start (PlaceAt in src/output/PictureLayers.cpp does the same).</summary>
    public EditKey PlaceAt(double time)
    {
        if (Keys.Count == 0) return new EditKey { Time = time, PosX = X, PosY = Y, Scale = W, Rotation = Rotation, Opacity = Opacity };
        for (int i = 0; i < Keys.Count; i++)
        {
            var b = Keys[i];
            if (time >= b.Time) continue;
            if (i == 0) return b;
            var a = Keys[i - 1];
            double f = b.Time > a.Time ? (time - a.Time) / (b.Time - a.Time) : 1;
            if (Smooth) f = f * f * (3 - 2 * f);
            double Mix(double from, double to) => from + (to - from) * f;
            return new EditKey { Time = time, PosX = Mix(a.PosX, b.PosX), PosY = Mix(a.PosY, b.PosY), Scale = Mix(a.Scale, b.Scale), Rotation = Mix(a.Rotation, b.Rotation), Opacity = Mix(a.Opacity, b.Opacity) };
        }
        return Keys[^1];
    }

    public double FadeAt(double sequence) => Math.Min(FadeIn > 0 ? Math.Clamp((sequence - Start) / FadeIn, 0, 1) : 1, FadeOut > 0 ? Math.Clamp((End - sequence) / FadeOut, 0, 1) : 1);

    /// <summary>Job for the core: the picture is drawn here and handed over as pixels, so the finished clip looks like the preview.</summary>
    public JsonObject ToSpec(double shift, string folder, int index, double width)
    {
        double widest = Math.Max(0.02, Keys.Count > 0 ? Keys.Max(k => k.Scale) : W) * width;
        int w = (int)Math.Clamp(Math.Round(widest), 8, 3840), h = (int)Math.Clamp(Math.Round(w / ShownAspect), 8, 4320);
        string file = Path.Combine(folder, $"fx-layer-{Environment.ProcessId}-{index}");
        var spec = new JsonObject
        {
            ["start"] = Start - shift, ["end"] = End - shift, ["fadeIn"] = FadeIn, ["fadeOut"] = FadeOut, ["image"] = file + ".bgra", ["imageW"] = w, ["imageH"] = h,
            ["x"] = X, ["y"] = Y, ["w"] = W, ["rotation"] = Rotation, ["opacity"] = Opacity, ["smooth"] = Smooth,
        };
        Save(file + ".bgra", w, h, dc => PictureArt.Draw(dc, this, new Rect(0, 0, w, h), IsVideo ? null : PictureArt.Load(File)));
        if (IsVideo)
        {
            Save(file + ".mask", w, h, dc => dc.DrawGeometry(Brushes.White, null, PictureArt.FormOf(this, new Rect(0, 0, w, h))));
            (spec["video"], spec["mask"]) = (File, file + ".mask");
        }
        if (Keys.Count > 0)
            spec["keys"] = new JsonArray(Keys.Select(k => (JsonNode)new JsonObject { ["t"] = k.Time, ["x"] = k.PosX, ["y"] = k.PosY, ["w"] = k.Scale, ["rotation"] = k.Rotation, ["opacity"] = k.Opacity }).ToArray());
        return spec;
    }

    private static void Save(string file, int w, int h, Action<DrawingContext> draw)
    {
        var visual = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(visual, BitmapScalingMode.HighQuality);
        using (var dc = visual.RenderOpen()) draw(dc);
        var picture = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        picture.Render(visual);
        var pixels = new byte[w * h * 4];
        picture.CopyPixels(pixels, w * 4, 0);
        System.IO.File.WriteAllBytes(file, pixels);
    }
}

/// <summary>Draws what lies on the second picture track: in the preview, on the tiles and for the export.</summary>
internal static class PictureArt
{
    private static readonly Dictionary<string, (DateTime Changed, BitmapSource? Picture)> Loaded = [];

    /// <summary>The picture of a file, kept for the next time; null if it is missing or cannot be read.</summary>
    public static BitmapSource? Load(string file)
    {
        if (file == "") return null;  // a shape
        try
        {
            DateTime changed = File.GetLastWriteTimeUtc(file);
            if (Loaded.TryGetValue(file, out var known) && known.Changed == changed) return known.Picture;
            BitmapSource? picture = null;
            if (File.Exists(file))
            {
                using var stream = File.OpenRead(file);
                var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
                picture = Math.Max(frame.PixelWidth, frame.PixelHeight) > 3840 ? new CachedBitmap(new TransformedBitmap(frame, new ScaleTransform(3840.0 / Math.Max(frame.PixelWidth, frame.PixelHeight), 3840.0 / Math.Max(frame.PixelWidth, frame.PixelHeight))), BitmapCreateOptions.None, BitmapCacheOption.OnLoad) : frame;
                picture.Freeze();
            }
            if (Loaded.Count > 40) Loaded.Clear();
            Loaded[file] = (changed, picture);
            return picture;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException or System.Runtime.InteropServices.COMException or OverflowException)
        {
            DebugLog.Write("WARN", "Picture not readable: " + DebugLog.Msg(ex));
            return null;
        }
    }

    public static Geometry FormOf(EditPicture p, Rect box)
    {
        if (p.Form == "circle") return new EllipseGeometry(box);
        double round = p.Form == "round" ? Math.Min(box.Width, box.Height) * 0.09 : 0;
        return new RectangleGeometry(box, round, round);
    }

    /// <summary>picture or video: what lies inside the form; without both only the frame is drawn.</summary>
    public static void Draw(DrawingContext dc, EditPicture p, Rect box, BitmapSource? picture, MediaPlayer? video = null)
    {
        if (box.Width < 1 || box.Height < 1) return;
        if (p.Shape != "")
        {
            DrawShape(dc, p, box);
            return;
        }
        var form = FormOf(p, box);
        double aspect = picture != null ? (double)picture.PixelWidth / Math.Max(1, picture.PixelHeight) : p.Aspect;
        double w = Math.Max(box.Width, box.Height * aspect), h = w / aspect;  // fills the form, what is too much is cut off
        var full = new Rect(box.X + (box.Width - w) / 2, box.Y + (box.Height - h) / 2, w, h);
        dc.PushClip(form);
        if (picture != null) dc.DrawImage(picture, full);
        else if (video != null) dc.DrawVideo(video, full);
        dc.Pop();
        if (p.Frame == 0) return;
        double line = Math.Min(box.Width, box.Height) * (p.Frame == 1 ? 0.02 : 0.05);
        dc.PushClip(form);  // the line lies inside
        dc.DrawGeometry(null, new Pen(new SolidColorBrush(MainWindow.Rgb(p.Color, 1)), line * 2), form);
        dc.Pop();
    }

    private static void DrawShape(DrawingContext dc, EditPicture p, Rect box)
    {
        double line = Math.Max(1, Math.Min(box.Width, box.Height) * p.Thickness);
        var pen = new Pen(new SolidColorBrush(MainWindow.Rgb(p.Color, 1)), line) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
        box.Inflate(-Math.Min(line / 2 + 0.5, box.Width / 2 - 0.1), -Math.Min(line / 2 + 0.5, box.Height / 2 - 0.1));
        Point At(double x, double y) => new(box.X + box.Width * x, box.Y + box.Height * y);
        switch (p.Shape)
        {
            case "circle":
                dc.DrawEllipse(null, pen, At(0.5, 0.5), box.Width / 2, box.Height / 2);
                break;
            case "frame":
                dc.DrawRectangle(null, pen, box);
                break;
            case "line":
                dc.DrawLine(pen, At(0, 0.5), At(1, 0.5));
                break;
            case "cross":
                dc.DrawLine(pen, At(0, 0), At(1, 1));
                dc.DrawLine(pen, At(1, 0), At(0, 1));
                break;
            case "arrow":
                double head = Math.Min(box.Height / 2, box.Width * 0.45);
                dc.DrawLine(pen, At(0, 0.5), At(1, 0.5));
                dc.DrawLine(pen, At(1, 0.5), new Point(box.Right - head, box.Y + box.Height / 2 - head));
                dc.DrawLine(pen, At(1, 0.5), new Point(box.Right - head, box.Y + box.Height / 2 + head));
                break;
            default:
                var star = new StreamGeometry();
                using (var c = star.Open())
                {
                    Point Tip(int i) { double a = Math.PI * i / 5, r = i % 2 == 0 ? 0.5 : 0.21; return At(0.5 + Math.Sin(a) * r, 0.5 - Math.Cos(a) * r); }
                    c.BeginFigure(Tip(0), false, true);
                    for (int i = 1; i < 10; i++) c.LineTo(Tip(i), true, true);
                }
                star.Freeze();
                dc.DrawGeometry(null, pen, star);
                break;
        }
    }
}
