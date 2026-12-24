// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// Draws the WrenClip icons (icons.txt) and writes them as the TrueType font "WrenClip Icons".
const int Em = 2048;
const double Grid = 22, Offset = 1;  // 22 of the 24 grid units fill the em square, as large as in Segoe Fluent Icons
const double Fine = 0.004;
var inv = CultureInfo.InvariantCulture;

var icons = new SortedDictionary<int, (string Name, Geometry Shape)>();
int code = 0;
string name = "";
Geometry shape = Geometry.Empty;
void Done() { if (code != 0) icons.Add(code, (name, shape)); }
foreach (string raw in File.ReadAllLines(args[0]))
{
    string line = raw.Trim();
    if (line.Length == 0 || line[0] == '#') continue;
    if (line[0] is not ('+' or '-'))
    {
        Done();
        string[] head = line.Split(' ', 2);
        (code, name, shape) = (Convert.ToInt32(head[0], 16), head[1], Geometry.Empty);
        continue;
    }
    int cut = line.IndexOf(' ');
    string kind = line[1..cut], rest = line[(cut + 1)..].Trim();
    Geometry part;
    if (kind is "o" or "r")
    {
        double[] v = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(x => double.Parse(x, inv)).ToArray();
        part = kind == "o" ? new EllipseGeometry(new Point(v[0], v[1]), v[2], v[2]) : new RectangleGeometry(new Rect(v[0], v[1], v[2], v[3]), v[4], v[4]);
    }
    else
    {
        part = Geometry.Parse("F1 " + rest);
        if (kind.Length > 0)
        {
            bool filled = kind[0] == 'f';
            var pen = new Pen(Brushes.Black, double.Parse(filled ? kind[1..] : kind, inv)) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round };
            Geometry line2 = part.GetWidenedPathGeometry(pen, Fine, ToleranceType.Absolute);
            part = filled ? Geometry.Combine(part, line2, GeometryCombineMode.Union, null, Fine, ToleranceType.Absolute) : line2;
        }
    }
    shape = Geometry.Combine(shape, part, line[0] == '+' ? GeometryCombineMode.Union : GeometryCombineMode.Exclude, null, Fine, ToleranceType.Absolute);
}
Done();

// ---------- outlines ----------
static double Area(List<(int X, int Y)> p) { double a = 0; for (int i = 0; i < p.Count; i++) { var (x, y) = p[i]; var (u, v) = p[(i + 1) % p.Count]; a += (double)x * v - (double)u * y; } return a / 2; }
static bool Inside(List<(int X, int Y)> p, double x, double y)
{
    bool inside = false;
    for (int i = 0, j = p.Count - 1; i < p.Count; j = i++)
        if (p[i].Y > y != p[j].Y > y && x < (double)(p[j].X - p[i].X) * (y - p[i].Y) / (p[j].Y - p[i].Y) + p[i].X) inside = !inside;
    return inside;
}
List<List<(int X, int Y)>> Outline(Geometry g)
{
    var result = new List<List<(int X, int Y)>>();
    foreach (PathFigure f in g.GetFlattenedPathGeometry(Fine, ToleranceType.Absolute).Figures)
    {
        var points = new List<(int X, int Y)>();
        void Add(Point q)
        {
            var t = ((int)Math.Round((q.X - Offset) / Grid * Em), (int)Math.Round(Em - (q.Y - Offset) / Grid * Em));
            if (points.Count == 0 || points[^1] != t) points.Add(t);
        }
        Add(f.StartPoint);
        foreach (PathSegment s in f.Segments)
            if (s is PolyLineSegment poly) foreach (Point q in poly.Points) Add(q);
            else if (s is LineSegment l) Add(l.Point);
        if (points.Count > 1 && points[0] == points[^1]) points.RemoveAt(points.Count - 1);
        if (points.Count > 2 && Math.Abs(Area(points)) > 60) result.Add(points);
    }
    // outer ones clockwise (area < 0), holes the other way: by nesting depth
    for (int i = 0; i < result.Count; i++)
    {
        var p = result[i];
        int depth = result.Where((q, k) => k != i && Math.Abs(Area(q)) > Math.Abs(Area(p)) && Inside(q, p[0].X + 0.01, p[0].Y + 0.013)).Count();
        if (Area(p) > 0 != (depth % 2 == 1)) p.Reverse();
    }
    return result;
}

// ---------- TrueType ----------
static byte[] Build(Action<BinaryWriter> write) { var m = new MemoryStream(); using (var w = new BinaryWriter(m)) write(w); return m.ToArray(); }
static void U16(BinaryWriter w, int v) { w.Write((byte)(v >> 8)); w.Write((byte)v); }
static void U32(BinaryWriter w, long v) { U16(w, (int)(v >> 16) & 0xFFFF); U16(w, (int)v & 0xFFFF); }

var glyphs = new List<(byte[] Data, int XMin, int YMin, int XMax, int YMax, int Points, int Contours)>();
void AddGlyph(List<List<(int X, int Y)>> c)
{
    if (c.Count == 0) { glyphs.Add((Array.Empty<byte>(), 0, 0, 0, 0, 0, 0)); return; }
    var all = c.SelectMany(p => p).ToList();
    int x0 = all.Min(p => p.X), y0 = all.Min(p => p.Y), x1 = all.Max(p => p.X), y1 = all.Max(p => p.Y);
    byte[] data = Build(w =>
    {
        U16(w, c.Count); U16(w, x0); U16(w, y0); U16(w, x1); U16(w, y1);
        int end = -1;
        foreach (var p in c) U16(w, end += p.Count);
        U16(w, 0);
        foreach (var _ in all) w.Write((byte)1);  // on-curve point, distances as 16 bit
        int last = 0;
        foreach (var p in all) { U16(w, p.X - last); last = p.X; }
        last = 0;
        foreach (var p in all) { U16(w, p.Y - last); last = p.Y; }
        while (w.BaseStream.Length % 4 != 0) w.Write((byte)0);
    });
    glyphs.Add((data, x0, y0, x1, y1, all.Count, c.Count));
}
AddGlyph([]);  // .notdef
AddGlyph([]);  // space
foreach (var (_, g) in icons.Values) AddGlyph(Outline(g));
var codes = new List<int> { 0x20 };
codes.AddRange(icons.Keys);
int count = glyphs.Count;
int minX = glyphs.Min(g => g.XMin), minY = glyphs.Min(g => g.YMin), maxX = glyphs.Max(g => g.XMax), maxY = glyphs.Max(g => g.YMax);

var tables = new SortedDictionary<string, byte[]>(StringComparer.Ordinal);
tables["head"] = Build(w =>
{
    U32(w, 0x10000); U32(w, 0x10000); U32(w, 0); U32(w, 0x5F0F3CF5); U16(w, 3); U16(w, Em);
    U32(w, 0); U32(w, 0xE0000000); U32(w, 0); U32(w, 0xE0000000);  // fixed point in time, so that the same content yields the same file
    U16(w, minX); U16(w, minY); U16(w, maxX); U16(w, maxY); U16(w, 0); U16(w, 8); U16(w, 2); U16(w, 1); U16(w, 0);
});
tables["hhea"] = Build(w =>
{
    U32(w, 0x10000); U16(w, Em); U16(w, 0); U16(w, 0); U16(w, Em); U16(w, minX); U16(w, Em - maxX); U16(w, maxX); U16(w, 1);
    for (int i = 0; i < 7; i++) U16(w, 0);
    U16(w, count);
});
tables["maxp"] = Build(w =>
{
    U32(w, 0x10000); U16(w, count); U16(w, glyphs.Max(g => g.Points)); U16(w, glyphs.Max(g => g.Contours)); U16(w, 0); U16(w, 0); U16(w, 2);
    for (int i = 0; i < 8; i++) U16(w, 0);
});
tables["hmtx"] = Build(w => { foreach (var g in glyphs) { U16(w, Em); U16(w, g.XMin); } });
tables["glyf"] = Build(w => { foreach (var g in glyphs) w.Write(g.Data); });
tables["loca"] = Build(w => { long at = 0; U32(w, 0); foreach (var g in glyphs) U32(w, at += g.Data.Length); });
tables["cmap"] = Build(w =>
{
    U16(w, 0); U16(w, 1); U16(w, 3); U16(w, 1); U32(w, 12);
    int seg = codes.Count + 1, log = (int)Math.Log2(seg), range = 2 << log;
    U16(w, 4); U16(w, 16 + seg * 8); U16(w, 0); U16(w, seg * 2); U16(w, range); U16(w, log); U16(w, seg * 2 - range);
    foreach (int c in codes) U16(w, c);
    U16(w, 0xFFFF); U16(w, 0);
    foreach (int c in codes) U16(w, c);
    U16(w, 0xFFFF);
    for (int i = 0; i < codes.Count; i++) U16(w, i + 1 - codes[i]);
    U16(w, 1);
    for (int i = 0; i < seg; i++) U16(w, 0);
});
tables["OS/2"] = Build(w =>
{
    U16(w, 4); U16(w, Em); U16(w, 400); U16(w, 5); U16(w, 0);
    foreach (int v in new[] { 1331, 1433, 0, 286, 1331, 1433, 0, 983, 102, 530, 0 }) U16(w, v);
    w.Write(new byte[10]);
    U32(w, 0); U32(w, 1L << 28); U32(w, 0); U32(w, 0);  // bit 60: private use area
    w.Write(Encoding.ASCII.GetBytes("LTCP"));
    U16(w, 0x40); U16(w, 0x20); U16(w, codes[^1]); U16(w, Em); U16(w, 0); U16(w, 0); U16(w, Em); U16(w, 0);
    U32(w, 1); U32(w, 0); U16(w, 1024); U16(w, 1434); U16(w, 0); U16(w, 0x20); U16(w, 1);
});
tables["name"] = Build(w =>
{
    var names = new (int Id, string Text)[] { (1, "WrenClip Icons"), (2, "Regular"), (3, "WrenClip Icons 1.0"), (4, "WrenClip Icons"), (5, "Version 1.0"), (6, "WrenClipIcons") };
    U16(w, 0); U16(w, names.Length); U16(w, 6 + names.Length * 12);
    int at = 0;
    foreach (var (id, text) in names) { U16(w, 3); U16(w, 1); U16(w, 0x409); U16(w, id); U16(w, text.Length * 2); U16(w, at); at += text.Length * 2; }
    foreach (var (_, text) in names) w.Write(Encoding.BigEndianUnicode.GetBytes(text));
});
tables["post"] = Build(w => { U32(w, 0x30000); U32(w, 0); U16(w, -100); U16(w, 100); U32(w, 1); for (int i = 0; i < 4; i++) U32(w, 0); });

static uint Sum(byte[] d) { uint s = 0; for (int i = 0; i < d.Length; i += 4) { uint v = 0; for (int k = 0; k < 4; k++) v = v << 8 | (i + k < d.Length ? d[i + k] : (uint)0); s += v; } return s; }
byte[] font = Build(w =>
{
    int n = tables.Count, log = (int)Math.Log2(n), range = 16 << log;
    U32(w, 0x10000); U16(w, n); U16(w, range); U16(w, log); U16(w, n * 16 - range);
    long at = 12 + n * 16;
    foreach (var (tag, d) in tables) { w.Write(Encoding.ASCII.GetBytes(tag)); U32(w, Sum(d)); U32(w, at); U32(w, d.Length); at += (d.Length + 3) & ~3; }
    foreach (byte[] d in tables.Values) { w.Write(d); while (w.BaseStream.Length % 4 != 0) w.Write((byte)0); }
});
uint adjust = 0xB1B0AFBA - Sum(font);
int headAt = 12 + tables.Count * 16 + tables.TakeWhile(t => t.Key != "head").Sum(t => (t.Value.Length + 3) & ~3);
for (int k = 0; k < 4; k++) font[headAt + 8 + k] = (byte)(adjust >> (24 - 8 * k));
File.WriteAllBytes(args[1], font);
Console.WriteLine($"{icons.Count} icons, {font.Length} bytes, {glyphs.Max(g => g.Points)} points at most");

// ---------- overview for viewing, typeset from the finished font ----------
if (args.Length > 2)
{
    string full = Path.GetFullPath(args[1]);
    var family = Fonts.GetFontFamilies(new Uri(Path.GetDirectoryName(full)! + "\\"), "./").First(f => f.Source.EndsWith("#WrenClip Icons"));
    var visual = new DrawingVisual();
    int columns = 9, i = 0;
    using (DrawingContext dc = visual.RenderOpen())
    {
        dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x18, 0x19, 0x1B)), null, new Rect(0, 0, columns * 130, (icons.Count + columns - 1) / columns * 100));
        foreach (var (c, icon) in icons)
        {
            double x = i % columns * 130 + 10, y = i / columns * 100 + 12;
            void Text(string t, FontFamily f, double size, double px, double py, Brush b) =>
                dc.DrawText(new FormattedText(t, inv, FlowDirection.LeftToRight, new Typeface(f, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal), size, b, 1), new Point(px, py));
            string s = ((char)c).ToString();
            Text(s, family, 48, x, y, Brushes.White);
            Text(s, family, 16, x + 58, y + 2, Brushes.Silver);
            Text(s, new FontFamily("Segoe Fluent Icons"), 16, x + 84, y + 2, Brushes.Gray);
            Text(s, family, 14, x + 58, y + 28, Brushes.Silver);
            Text($"{c:X} {icon.Name}", new FontFamily("Segoe UI"), 11, x, y + 58, Brushes.Gray);
            i++;
        }
    }
    var bitmap = new RenderTargetBitmap(columns * 130, (icons.Count + columns - 1) / columns * 100, 96, 96, PixelFormats.Pbgra32);
    bitmap.Render(visual);
    var png = new PngBitmapEncoder();
    png.Frames.Add(BitmapFrame.Create(bitmap));
    using var file = File.Create(args[2]);
    png.Save(file);
}
