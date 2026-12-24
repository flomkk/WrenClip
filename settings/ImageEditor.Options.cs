// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace WrenClip.Settings;

/// <summary>Last used tool and options per tool (in the database under "annotation"). Never image content or texts.</summary>
internal sealed class AnnotationOptions
{
    public AnnotationTool Tool { get; set; } = AnnotationTool.Rectangle;
    public Dictionary<AnnotationTool, AnnotationStyle> Styles { get; set; } = [];

    private static readonly JsonSerializerOptions Json = new()
    {
        Converters = { new JsonStringEnumConverter(), new ColorText() },
    };

    private sealed class ColorText : JsonConverter<Color>
    {
        public override Color Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) =>
            ColorConverter.ConvertFromString(reader.GetString()) is Color c ? c : Colors.Transparent;

        public override void Write(Utf8JsonWriter writer, Color value, JsonSerializerOptions options) =>
            writer.WriteStringValue($"#{value.A:X2}{value.R:X2}{value.G:X2}{value.B:X2}");
    }

    public AnnotationStyle Style(AnnotationTool tool) =>
        Styles.TryGetValue(tool, out var s) && s != null ? s : AnnotationStyle.Default(tool);

    public static AnnotationOptions Load()
    {
        try
        {
            if (Db.Get("annotation") is { Length: < 100_000 } text && JsonSerializer.Deserialize<AnnotationOptions>(text, Json) is { } o)
            {
                o.Styles = (o.Styles ?? []).Where(p => p.Value != null).ToDictionary(p => p.Key, p => p.Value.Sane(p.Key));
                if (!Enum.IsDefined(o.Tool)) o.Tool = AnnotationTool.Rectangle;
                return o;
            }
        }
        catch (Exception e)  // damaged: defaults
        {
            DebugLog.Write("EDITOR", "Editor options not readable, using defaults: " + e.Message);
        }
        return new AnnotationOptions();
    }

    public void Save()
    {
        try
        {
            Db.Set("annotation", JsonSerializer.Serialize(this, Json), durable: false);
        }
        catch (DbException e)
        {
            DebugLog.Write("EDITOR", "Editor options not saved: " + e.Message);
        }
    }
}

/// <summary>Clipboard with retries; another application can briefly lock it.</summary>
internal static class ImageClipboard
{
    // replaceable so that the check does not touch the user's clipboard
    internal static Func<BitmapSource?> ReadImage = () => FromData(Clipboard.GetDataObject());
    internal static Func<string> ReadText = () => Clipboard.ContainsText() ? Clipboard.GetText() : "";
    internal static Action<BitmapSource> WriteImage = ImageOps.ToClipboard;

    /// <summary>Image from the clipboard: PNG first (real transparency). Some sources deliver a bitmap with alpha 0 everywhere, it then counts as opaque.</summary>
    internal static BitmapSource? FromData(IDataObject? data)
    {
        if (data == null) return null;
        BitmapSource? image = null;
        if (data.GetDataPresent("PNG") && data.GetData("PNG") is MemoryStream png)
        {
            try
            {
                png.Position = 0;
                image = BitmapDecoder.Create(png, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad).Frames[0];
            }
            catch (Exception e)
            {
                DebugLog.Write("EDITOR", "Clipboard PNG not readable: " + e.Message);
            }
        }
        image ??= data.GetData(DataFormats.Bitmap, true) as BitmapSource;
        if (image == null) return null;
        image = ImagePixels.Normalize(image);
        var pixels = ImagePixels.Read(image, new Int32Rect(0, 0, image.PixelWidth, image.PixelHeight));
        for (int i = 3; i < pixels.Length; i += 4)
            if (pixels[i] != 0) return image;
        ImagePixels.Opaque(pixels);
        return ImagePixels.Make(pixels, image.PixelWidth, image.PixelHeight);
    }

    private static T? Try<T>(Func<T> action, string what)
    {
        for (int i = 0; ; i++)
        {
            try
            {
                return action();
            }
            catch (Exception e)
            {
                if (i < 4) { Thread.Sleep(40); continue; }
                DebugLog.Write("EDITOR", $"Clipboard {what} failed: {e.Message}");
                return default;
            }
        }
    }

    public static BitmapSource? Image() => Try(() => ReadImage(), "read");

    public static string Text() => Try(() => ReadText(), "read") ?? "";

    public static bool Copy(BitmapSource image) => Try(() => { WriteImage(image); return true; }, "write");
}
