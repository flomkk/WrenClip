// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WrenClip.Settings;

/// <summary>
/// Color emoji and the Windows mouse pointer. WPF draws emoji fonts only in one color; here the color layers from the
/// COLR (version 0) and CPAL tables of Segoe UI Emoji are stacked by hand. If something is missing, it stays one color.
/// </summary>
internal static class EmojiArt
{
    public static readonly string[] Choices =
    [
        "😀", "😂", "🤣", "😊", "😉", "😍", "😎", "🤔", "😐", "🙄", "😴", "😢", "😭", "😡", "🤯", "🥳",
        "👍", "👎", "👌", "👏", "🙏", "👀", "💪", "👉", "👈", "👆", "👇", "✋", "🤝", "💀", "🤡", "👻",
        "❤", "💔", "🔥", "⭐", "✨", "💯", "🎉", "🎯", "🏆", "💡", "📌", "🔒", "🔑", "⚡", "💣", "🚀",
        "✅", "❌", "❓", "❗", "⚠", "⛔", "➡", "⬅", "⬆", "⬇", "🔴", "🟢", "🟡", "🔵", "💬", "💩",
    ];

    private sealed record Font(GlyphTypeface Face, Dictionary<ushort, (ushort Glyph, int Color)[]> Layers, Color[] Palette);

    private static readonly Lazy<Font?> Emoji = new(Load);

    private static Font? Load()
    {
        try
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), "seguiemj.ttf");
            var face = new GlyphTypeface(new Uri(path));
            byte[] d = File.ReadAllBytes(path);
            int U16(int at) => d[at] << 8 | d[at + 1];
            int U32(int at) => U16(at) << 16 | U16(at + 2);
            int colr = 0, cpal = 0;
            for (int i = 0; i < U16(4); i++)
            {
                string tag = System.Text.Encoding.ASCII.GetString(d, 12 + i * 16, 4);
                if (tag == "COLR") colr = U32(12 + i * 16 + 8);
                if (tag == "CPAL") cpal = U32(12 + i * 16 + 8);
            }
            var layers = new Dictionary<ushort, (ushort, int)[]>();
            var palette = Array.Empty<Color>();
            if (colr > 0 && cpal > 0)
            {
                int bases = colr + U32(colr + 4), records = colr + U32(colr + 8);
                for (int i = 0; i < U16(colr + 2); i++)
                {
                    int b = bases + i * 6, first = U16(b + 2);
                    var list = new (ushort, int)[U16(b + 4)];
                    for (int k = 0; k < list.Length; k++) list[k] = ((ushort)U16(records + (first + k) * 4), U16(records + (first + k) * 4 + 2));
                    layers[(ushort)U16(b)] = list;
                }
                palette = new Color[U16(cpal + 2)];
                int colors = cpal + U32(cpal + 8) + U16(cpal + 12) * 4;
                for (int i = 0; i < palette.Length; i++)
                    palette[i] = Color.FromArgb(d[colors + i * 4 + 3], d[colors + i * 4 + 2], d[colors + i * 4 + 1], d[colors + i * 4]);
            }
            return new Font(face, layers, palette);
        }
        catch (Exception e)
        {
            DebugLog.Write("EDITOR", "Emoji font not usable: " + e.Message);
            return null;
        }
    }

    /// <summary>Draws the first character of emoji centered and as large as possible in box.</summary>
    public static void Draw(DrawingContext dc, string emoji, Rect box)
    {
        if (box.Width < 1 || box.Height < 1 || string.IsNullOrEmpty(emoji)) return;
        if (char.IsSurrogate(emoji[0]) && !(emoji.Length > 1 && char.IsSurrogatePair(emoji, 0))) return;  // half a character from annotation.json
        var group = new DrawingGroup();
        using (var g = group.Open()) Layers(g, emoji);
        Rect ink = group.Bounds;
        if (ink.IsEmpty || ink.Width <= 0 || ink.Height <= 0) return;
        double f = Math.Min(box.Width / ink.Width, box.Height / ink.Height);
        dc.PushTransform(new MatrixTransform(f, 0, 0, f, box.X + box.Width / 2 - (ink.X + ink.Width / 2) * f, box.Y + box.Height / 2 - (ink.Y + ink.Height / 2) * f));
        dc.DrawDrawing(group);
        dc.Pop();
    }

    private static void Layers(DrawingContext dc, string emoji)
    {
        const double em = 100;
        if (Emoji.Value is { } font && font.Face.CharacterToGlyphMap.TryGetValue(char.ConvertToUtf32(emoji, 0), out ushort glyph))
        {
            if (font.Layers.TryGetValue(glyph, out var layers))
                foreach (var (g, color) in layers)
                    dc.DrawGeometry(new SolidColorBrush(color < font.Palette.Length ? font.Palette[color] : Colors.Black), null, font.Face.GetGlyphOutline(g, em, em));
            else
                dc.DrawGeometry(Brushes.Black, null, font.Face.GetGlyphOutline(glyph, em, em));
            return;
        }
        var text = new FormattedText(emoji, Lang.Culture, FlowDirection.LeftToRight, new Typeface("Segoe UI Emoji"), em, Brushes.Black, 1);
        dc.DrawGeometry(Brushes.Black, null, text.BuildGeometry(new Point()));
    }

    /// <summary>The arrow pointer of the current Windows scheme in the wanted size.</summary>
    public static BitmapSource? Cursor(int size)
    {
        try
        {
            IntPtr handle = LoadImage(IntPtr.Zero, 32512 /* IDC_ARROW */, 2 /* IMAGE_CURSOR */, size, size, 0);
            if (handle == IntPtr.Zero) return null;
            try
            {
                var image = Imaging.CreateBitmapSourceFromHIcon(handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                image.Freeze();
                return image;
            }
            finally
            {
                DestroyCursor(handle);
            }
        }
        catch (Exception e)
        {
            DebugLog.Write("EDITOR", "Cursor image not available: " + e.Message);
            return null;
        }
    }

    [DllImport("user32.dll", EntryPoint = "LoadImageW")]
    private static extern IntPtr LoadImage(IntPtr instance, IntPtr name, uint type, int cx, int cy, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyCursor(IntPtr cursor);
}
