// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WrenClip.Settings;

/// <summary>
/// Lies over the video and, while scrubbing, immediately shows the frame under the mouse. The MediaElement of Windows manages only
/// about six frames per second when dragging; here a helper process (WrenClipEncoder.exe --scrub) delivers scaled-down single frames.
/// Flow: Open (process starts), Show per mouse move, Release after letting go, Close frees the file.
/// If the helper process is not running, the image stays invisible and the caller scrubs the video as before (IsReady).
/// </summary>
internal sealed class ScrubImage : Image
{
    private const uint Magic = 0x4653434C;
    private const int HeaderSize = 24;

    private Session? _session;
    private Func<bool>? _arrived;       // after letting go: the video shows the position
    private DateTime _releasedAt;
    private readonly DispatcherTimer _hide = new(DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(30) };

    public ScrubImage()
    {
        Stretch = Stretch.Uniform;
        IsHitTestVisible = false;
        Visibility = Visibility.Hidden;
        RenderOptions.SetBitmapScalingMode(this, BitmapScalingMode.Linear);
        _hide.Tick += (_, _) =>
        {
            double since = (DateTime.UtcNow - _releasedAt).TotalMilliseconds;
            if (since < 1500 && (since < 120 || _arrived?.Invoke() != true)) return;
            Hide();
        };
    }

    public string? FilePath => _session?.FilePath;
    /// <summary>The helper process is running and can deliver frames.</summary>
    public bool IsReady => _session is { Broken: false };
    /// <summary>For measuring: frames shown so far.</summary>
    internal int Shown { get; private set; }

    /// <summary>Starts the helper process for this video if it is not already running.</summary>
    public void Open(string path, int videoWidth, int videoHeight, int maxWidth)
    {
        if (videoWidth < 2 || videoHeight < 2) return;
        if (_session is { } old && old.FilePath == path) return;  // a failed attempt is not repeated either
        Close();
        double scale = Math.Min(1, Math.Min((double)maxWidth / videoWidth, (double)maxWidth / videoHeight));
        int width = Math.Max(16, (int)(videoWidth * scale) & ~1), height = Math.Max(16, (int)(videoHeight * scale) & ~1);
        try
        {
            _session = new Session(this, path, width, height);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            DebugLog.Write("WARN", "Scrub helper: " + DebugLog.Msg(ex));
        }
    }

    /// <summary>Show the frame at this position (seconds in the original). Outdated requests are dropped.</summary>
    public void Show(double seconds)
    {
        _hide.Stop();
        _session?.Request(seconds);
    }

    /// <summary>Released: the image stays until the video shows the position (arrived), at most 1.5 seconds.</summary>
    public void Release(Func<bool> arrived)
    {
        _arrived = arrived;
        _releasedAt = DateTime.UtcNow;
        _session?.Finish();
        _hide.Start();
    }

    public void Hide()
    {
        _hide.Stop();
        _session?.Finish();
        Visibility = Visibility.Hidden;
    }

    /// <summary>Terminates the helper process and frees the file.</summary>
    public void Close()
    {
        Hide();
        _session?.Dispose();
        _session = null;
        Source = null;
    }

    private void Present(Session session, byte[] data, int id)
    {
        if (!ReferenceEquals(session, _session) || id < session.FirstWanted) return;
        if (Source is not WriteableBitmap bitmap || bitmap.PixelWidth != session.Width || bitmap.PixelHeight != session.Height)
            Source = bitmap = new WriteableBitmap(session.Width, session.Height, 96, 96, PixelFormats.Bgr32, null);
        bitmap.WritePixels(new Int32Rect(0, 0, session.Width, session.Height), data, session.Width * 4, HeaderSize);
        Visibility = Visibility.Visible;
        Shown++;
    }

    private sealed class Session : IDisposable
    {
        private readonly ScrubImage _owner;
        private readonly Process _process;
        private int _id;
        private bool _active;

        public string FilePath { get; }
        public int Width { get; }
        public int Height { get; }
        public bool Broken { get; private set; }
        /// <summary>Older frames belong to an earlier drag and no longer appear.</summary>
        public int FirstWanted { get; private set; }

        public Session(ScrubImage owner, string path, int width, int height)
        {
            (_owner, FilePath, Width, Height) = (owner, path, width, height);
            _process = MainWindow.StartCore(["--scrub", path, $"{width}", $"{height}"], input: true);
            MainWindow.CoreReaders[_process] = path;  // renaming and deleting terminate it
            new Thread(Read) { IsBackground = true, Name = "Scrub frames" }.Start();
        }

        public void Request(double seconds)
        {
            if (Broken) return;
            _id++;
            if (!_active) (_active, FirstWanted) = (true, _id);
            try
            {
                _process.StandardInput.Write(string.Create(CultureInfo.InvariantCulture, $"{_id} {seconds:0.####}\n"));
                _process.StandardInput.Flush();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
            {
                Broken = true;
            }
        }

        /// <summary>Drag over: only the frame for the last request still counts.</summary>
        public void Finish()
        {
            if (!_active) return;
            _active = false;
            FirstWanted = _id;
        }

        private void Read()
        {
            // two buffers in turn: one is being filled, the other one is being shown
            int size = HeaderSize + Width * Height * 4;
            byte[][] buffers = [new byte[size], new byte[size]];
            // do not free: the last frame may still be in the UI's queue when this side is already done
            var free = new SemaphoreSlim(1);
            try
            {
                var stream = _process.StandardOutput.BaseStream;
                for (int turn = 0; ; turn ^= 1)
                {
                    byte[] buffer = buffers[turn];
                    if (stream.ReadAtLeast(buffer, size, throwOnEndOfStream: false) < size) break;  // process terminated, the usual way out
                    if (BinaryPrimitives.ReadUInt32LittleEndian(buffer) != Magic) throw new InvalidDataException("unexpected data");
                    int id = BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(4));
                    free.Wait();
                    _owner.Dispatcher.BeginInvoke(DispatcherPriority.Render, () =>
                    {
                        try { _owner.Present(this, buffer, id); }
                        finally { free.Release(); }
                    });
                }
                Broken = true;
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or ObjectDisposedException or TaskCanceledException)
            {
                Broken = true;  // process terminated: by Dispose, renaming or an error
            }
        }

        public void Dispose()
        {
            Broken = true;
            MainWindow.CoreReaders.Remove(_process);
            try
            {
                if (!_process.HasExited) _process.Kill();  // immediately, so the file is free right away
                _process.WaitForExit(1000);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                // already terminated
            }
            _process.Dispose();
        }
    }
}
