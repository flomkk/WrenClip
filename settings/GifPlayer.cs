// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WrenClip.Settings;

/// <summary>Plays an animated GIF: by itself WPF shows only the first frame. The frames are only unpacked during playback.</summary>
internal sealed class GifPlayer
{
    private const long MaxBytes = 300L << 20;

    private readonly GifBitmapDecoder _decoder;
    private readonly byte[] _canvas, _before;  // finished image (BGRA) and the state before the current frame patch
    private readonly int _stride;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Render);
    private Int32Rect _last;
    private int _disposal, _index = -1;

    public WriteableBitmap Picture { get; }

    private GifPlayer(GifBitmapDecoder decoder, int width, int height)
    {
        _decoder = decoder;
        _stride = width * 4;
        _canvas = new byte[_stride * height];
        _before = new byte[_canvas.Length];
        Picture = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgra32, null);
        _timer.Tick += (_, _) => Next();
    }

    /// <summary>null: not a GIF, only one frame or not readable. Then the normal display is enough.</summary>
    public static GifPlayer? Open(string path)
    {
        try
        {
            if (!path.EndsWith(".gif", StringComparison.OrdinalIgnoreCase) || new FileInfo(path).Length > MaxBytes) return null;
            var data = new MemoryStream();  // must be allowed to grow: Windows reads past the end when counting the frames
            data.Write(File.ReadAllBytes(path));
            data.Position = 0;
            var decoder = new GifBitmapDecoder(data, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.None);  // otherwise WPF keeps every unpacked frame
            if (decoder.Frames.Count < 2) return null;
            int width = Number(decoder.Metadata, "/logscrdesc/Width", decoder.Frames[0].PixelWidth), height = Number(decoder.Metadata, "/logscrdesc/Height", decoder.Frames[0].PixelHeight);
            if (width < 1 || height < 1 || (long)width * height > 40_000_000) return null;
            var player = new GifPlayer(decoder, width, height);
            player.Next();
            return player;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException or OutOfMemoryException or OverflowException
                                      or InvalidOperationException or System.Runtime.InteropServices.COMException)
        {
            DebugLog.Write("FILE", $"GIF not playable: {path}: {DebugLog.Msg(ex)}");
            return null;
        }
    }

    public void Stop() => _timer.Stop();

    private static int Number(ImageMetadata? metadata, string query, int fallback)
    {
        try { return (metadata as BitmapMetadata)?.GetQuery(query) is { } value ? Convert.ToInt32(value) : fallback; }
        catch (Exception ex) when (ex is NotSupportedException or ArgumentException or InvalidOperationException or IOException) { return fallback; }
    }

    private void Next()
    {
        try
        {
            _index = (_index + 1) % _decoder.Frames.Count;
            if (_index == 0) Array.Clear(_canvas);
            else if (_disposal == 2) Clear(_last);
            else if (_disposal == 3) Array.Copy(_before, _canvas, _canvas.Length);
            var frame = _decoder.Frames[_index];
            var metadata = frame.Metadata;
            _disposal = Number(metadata, "/grctlext/Disposal", 0);
            if (_disposal == 3) Array.Copy(_canvas, _before, _canvas.Length);
            Draw(frame, Number(metadata, "/imgdesc/Left", 0), Number(metadata, "/imgdesc/Top", 0));
            Picture.WritePixels(new Int32Rect(0, 0, Picture.PixelWidth, Picture.PixelHeight), _canvas, _stride, 0);
            int delay = Number(metadata, "/grctlext/Delay", 10);
            _timer.Interval = TimeSpan.FromMilliseconds(delay < 2 ? 100 : delay * 10);  // as in the browser: 0 and 0.01 s count as 0.1 s
            _timer.Start();
        }
        catch (Exception ex)  // damaged frame patch: the last image stays
        {
            _timer.Stop();
            DebugLog.Write("FILE", "GIF stopped: " + DebugLog.Msg(ex));
            if (_index <= 0) throw;
        }
    }

    private void Draw(BitmapSource frame, int left, int top)
    {
        var pixels = new FormatConvertedBitmap(frame, PixelFormats.Bgra32, null, 0);
        int width = Math.Min(pixels.PixelWidth, Picture.PixelWidth - left), height = Math.Min(pixels.PixelHeight, Picture.PixelHeight - top);
        if (left < 0 || top < 0 || width <= 0 || height <= 0) return;
        var part = new byte[width * 4 * height];
        pixels.CopyPixels(new Int32Rect(0, 0, width, height), part, width * 4, 0);
        for (int y = 0; y < height; y++)
            for (int x = 0, from = y * width * 4, to = (top + y) * _stride + left * 4; x < width; x++, from += 4, to += 4)
                if (part[from + 3] != 0) Buffer.BlockCopy(part, from, _canvas, to, 4);
        _last = new Int32Rect(left, top, width, height);
    }

    private void Clear(Int32Rect area)
    {
        for (int y = 0; y < area.Height; y++) Array.Clear(_canvas, (area.Y + y) * _stride + area.X * 4, area.Width * 4);
    }
}
