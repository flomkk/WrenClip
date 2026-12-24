// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media.Imaging;

namespace WrenClip.Settings;

/// <summary>
/// Gets the thumbnail of a video file from Windows Explorer (the same cache that
/// Explorer uses too). No own decoder needed; without a thumbnail provider (e.g. some
/// MKV files) null comes back and the gallery shows a placeholder.
/// </summary>
internal static class ShellThumbnail
{
    private const int ThumbnailOnly = 0x8;  // SIIGBF_THUMBNAILONLY: no icon as a substitute
    private const int BiggerSizeOk = 0x1;   // SIIGBF_BIGGERSIZEOK

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeSize
    {
        public int Width;
        public int Height;
    }

    [ComImport, Guid("bcc18b79-ba16-442f-80c4-8a59c30c463b"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellItemImageFactory
    {
        [PreserveSig]
        int GetImage(NativeSize size, int flags, out IntPtr bitmap);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void SHCreateItemFromParsingName(
        string path, IntPtr bindContext, [In] ref Guid riid,
        [MarshalAs(UnmanagedType.Interface)] out IShellItemImageFactory item);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr handle);

    /// <summary>Also runs on a background thread; the result is frozen (usable across threads).</summary>
    public static BitmapSource? TryGet(string path, int width, int height)
    {
        IntPtr hbitmap = IntPtr.Zero;
        try
        {
            Guid iid = typeof(IShellItemImageFactory).GUID;
            SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out var factory);
            try
            {
                int hr = factory.GetImage(new NativeSize { Width = width, Height = height }, ThumbnailOnly | BiggerSizeOk, out hbitmap);
                if (hr != 0 || hbitmap == IntPtr.Zero) return null;
                var source = Imaging.CreateBitmapSourceFromHBitmap(hbitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                source.Freeze();
                return source;
            }
            finally
            {
                Marshal.ReleaseComObject(factory);
            }
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hbitmap != IntPtr.Zero) DeleteObject(hbitmap);
        }
    }
}
