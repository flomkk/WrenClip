// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WrenClip.Settings;

// "Screenshots" tab: tiles as in the gallery and a large view. The source is the folder Pictures\WrenClip.
public partial class MainWindow
{
    private List<RecordingRow> _shots = [];
    private RecordingRow? _shot;          // Image in the large view
    private int _shotsVersion, _shotVersion;
    private UIElement? _shotFocus;        // tile opened by keyboard
    private FileSystemWatcher? _shotWatcher;
    private readonly DispatcherTimer _shotTimer = new() { Interval = TimeSpan.FromMilliseconds(600) };  // combines file events

    private void OnNavScreenshots(object sender, RoutedEventArgs e)
    {
        if (!IgnoreNav) Leave(() => ShowView(false, NavScreenshots));
    }

    private void ShowScreenshots()
    {
        string key = HotkeyBox.Display(HkScreenshot.Value);
        ShotsHead.Text = key.Length > 0 ? L.F("Mit {0} aufgenommene Bilder, dazu Standbilder und GIFs aus deinen Clips.", key) : L.T("Aufgenommene Bilder, dazu Standbilder und GIFs aus deinen Clips.");
        ShotsEmptyHint.Text = key.Length > 0 ? L.F("Noch keine Screenshots.\nDrück {0}, um den Bildschirm festzuhalten.", key)
            : L.T("Noch keine Screenshots.\nLeg in den Einstellungen unter „Hotkeys“ eine Taste für Screenshots fest.");
        ScreenshotsScroll.ScrollToTop();
        WatchScreenshots();
        _ = RefreshScreenshotsAsync();
    }

    private void WatchScreenshots()
    {
        if (_shotWatcher != null || !Directory.Exists(Core.ScreenshotDir)) return;
        try
        {
            var watcher = new FileSystemWatcher(Core.ScreenshotDir) { NotifyFilter = NotifyFilters.FileName };
            void Changed(object _, FileSystemEventArgs e) => Dispatcher.BeginInvoke(() =>
            {
                _shotTimer.Stop();
                _shotTimer.Start();
            });
            watcher.Created += Changed;
            watcher.Deleted += Changed;
            watcher.Renamed += (s, e) => Changed(s, e);
            _shotTimer.Tick += (_, _) =>
            {
                _shotTimer.Stop();
                if (ScreenshotsView.Visibility == Visibility.Visible) _ = RefreshScreenshotsAsync();
            };
            watcher.EnableRaisingEvents = true;
            _shotWatcher = watcher;
        }
        catch (Exception ex) when (ex is IOException or ArgumentException or UnauthorizedAccessException)
        {
            DebugLog.Write("FILE", "Screenshot folder cannot be watched: " + DebugLog.Msg(ex));
        }
    }

    private static List<RecordingRow> ListScreenshots()
    {
        var folder = new DirectoryInfo(Core.ScreenshotDir);
        if (!folder.Exists) return [];
        return folder.EnumerateFiles()
            .Where(f => f.Extension.ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".gif" && !f.Name.Contains(".shot-tmp", StringComparison.OrdinalIgnoreCase))
            .Select(f => new RecordingRow(f.Name, f.FullName, f.LastWriteTime, f.Length))
            .OrderByDescending(r => r.Modified).ToList();
    }

    private async Task RefreshScreenshotsAsync()
    {
        int version = ++_shotsVersion;
        var started = DateTime.UtcNow;
        List<RecordingRow> rows;
        try
        {
            rows = await Task.Run(ListScreenshots);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (version == _shotsVersion) Fail(L.F("Ordner nicht lesbar: {0}", ex.Message));
            return;
        }
        if (version != _shotsVersion) return;
        DebugLog.Write("GALLERY", $"{rows.Count} screenshots read in {Core.ScreenshotDir}");
        _shots = rows = Reuse(_shots, WithoutDeleted(rows, started));
        foreach (var row in rows) row.DayShown = true;
        ShotList.Tag = true;
        TileMotion.Sync(ShotList, rows, slide: true);
        ShotsEmpty.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        WatchScreenshots();
        if (_shot != null)  // large view open: stay on the same image
        {
            _shot = rows.FirstOrDefault(r => r.FilePath == _shot.FilePath);
            if (_shot == null) CloseShot();
            else UpdateShotHeader();
        }
        foreach (var row in rows)
        {
            if (row.Thumbnail != null) continue;
            string path = row.FilePath, key = $"{path}|{row.Modified.Ticks}|{row.Size}";
            if (!_thumbCache.TryGetValue(key, out var image))
            {
                image = await Task.Run(() => LoadImage(path, 480));
                if (image != null) _thumbCache[key] = image;
            }
            if (version != _shotsVersion) return;
            if (image != null) row.Thumbnail = image;
        }
    }

    /// <summary>Reads an image completely without holding on to the file. width 0 = full size, null = not readable.</summary>
    private static BitmapSource? LoadImage(string path, int width)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var image = new BitmapImage();
            image.BeginInit();
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.StreamSource = stream;
            // Only shrink: scaling up would turn 8 × 6000 into a preview of 480 × 360000
            var size = ReadSize(path);
            if (width > 0 && size?.Width > width) image.DecodePixelWidth = width;
            image.EndInit();
            image.Freeze();
            // If an image does not fit into memory, WPF returns 1 × 1 without an error
            if (width == 0 && image is { PixelWidth: 1, PixelHeight: 1 } && size is var (w, h) && (long)w * h > 1)
            {
                DebugLog.Write("FILE", $"Picture too large to decode: {path}: {w} x {h}");
                return null;
            }
            return image;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException or System.Runtime.InteropServices.COMException
                                      or OutOfMemoryException or OverflowException)
        {
            DebugLog.Write("FILE", $"Picture not readable: {path}: {DebugLog.Msg(ex)}");
            return null;
        }
    }

    private void OnShotListSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) GalleryMetrics.Screenshots.Update(ShotList.ActualWidth);
    }

    // ------------------------------------------------------------------ large view

    private void OnShotClick(object sender, MouseButtonEventArgs e)
    {
        if (!_cardPressed || IsInContextMenu(e.OriginalSource as DependencyObject)) return;
        if (RowOf(sender) is { } row) OpenShot(row);
    }

    private void OnShotKeyDown(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource != sender || Keyboard.Modifiers != ModifierKeys.None || RowOf(sender) is not { } row) return;
        if (MoveCardFocus((FrameworkElement)sender, e.Key)) e.Handled = true;
        else if (!e.IsRepeat && e.Key is Key.Enter or Key.Space)
        {
            e.Handled = true;
            _shotFocus = sender as UIElement;
            OpenShot(row);
        }
        else if (!e.IsRepeat && e.Key == Key.Delete)
        {
            e.Handled = true;
            DeleteShot(row);
        }
    }

    private void OnShotOpen(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) OpenShot(row);
    }

    private async void OpenShot(RecordingRow row)
    {
        _shot = row;
        int version = ++_shotVersion;
        UpdateShotHeader();
        // Show the preview at the size of the full image right away, so nothing jumps when it loads
        if (ReadSize(row.FilePath) is var (width, height)) ShotZoom.Show(row.Thumbnail, width, height);
        else ShotZoom.Clear();
        ShotFailed.Visibility = Visibility.Collapsed;
        if (ShotView.Visibility != Visibility.Visible)
        {
            ShotView.Visibility = Visibility.Visible;
            ScreenshotsScroll.Visibility = Visibility.Collapsed;
            Motion.Enter(ShotView, 0, 180);
        }
        ShotView.Focus();
        _gif?.Stop();
        _gif = null;
        ShotEditButton.IsEnabled = !IsGif(row);
        BitmapSource? image = await Task.Run(() => LoadImage(row.FilePath, 0));
        if (version != _shotVersion || _shot == null) return;
        if (image != null && GifPlayer.Open(row.FilePath) is { } gif)
        {
            _gif = gif;
            image = gif.Picture;
        }
        if (image == null) ShotZoom.Clear();
        else if (ShotZoom.HasImage) ShotZoom.Replace(image);
        else ShotZoom.Show(image, image.PixelWidth, image.PixelHeight);
        ShotFailed.Visibility = image == null ? Visibility.Visible : Visibility.Collapsed;
        ShotInfo.Text = image == null ? row.SubText : row.SubText + $", {image.PixelWidth} × {image.PixelHeight}";
    }

    /// <summary>Size in pixels from the file header, without decoding the image. null = not readable.</summary>
    private static (int Width, int Height)? ReadSize(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var frame = BitmapDecoder.Create(stream, BitmapCreateOptions.DelayCreation, BitmapCacheOption.None).Frames[0];
            return (frame.PixelWidth, frame.PixelHeight);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or FileFormatException or ArgumentException or System.Runtime.InteropServices.COMException)
        {
            return null;  // LoadImage reports the reason
        }
    }

    private void UpdateShotHeader()
    {
        if (_shot == null) return;
        ShotView.DataContext = _shot;
        int index = _shots.FindIndex(r => r.FilePath == _shot.FilePath);
        ShotTitle.Text = _shot.DisplayTitle;
        if (ShotInfo.Text.Length == 0 || !ShotInfo.Text.StartsWith(_shot.SubText, StringComparison.Ordinal)) ShotInfo.Text = _shot.SubText;
        ShotCount.Text = L.F("{0} von {1}", index + 1, _shots.Count);
        ShotPrevious.IsEnabled = index > 0;
        ShotNext.IsEnabled = index >= 0 && index < _shots.Count - 1;
    }

    private void StepShot(int step)
    {
        if (_shot == null) return;
        int index = _shots.FindIndex(r => r.FilePath == _shot.FilePath) + step;
        if (index >= 0 && index < _shots.Count) OpenShot(_shots[index]);
    }

    private GifPlayer? _gif;  // runs only in the large view

    private static bool IsGif(RecordingRow row) => row.FilePath.EndsWith(".gif", StringComparison.OrdinalIgnoreCase);

    private void CloseShot()
    {
        ++_shotVersion;
        _gif?.Stop();
        _gif = null;
        _shot = null;
        SetShotFullscreen(false);
        if (ShotView.Visibility != Visibility.Visible) return;
        ShotView.Visibility = Visibility.Collapsed;
        ShotView.DataContext = null;
        ShotZoom.Clear();  // a full image quickly takes 15 MB
        ScreenshotsScroll.Visibility = Visibility.Visible;
        if (KeyboardInUse) _shotFocus?.Focus();
        _shotFocus = null;
    }

    private void OnShotBack(object sender, RoutedEventArgs e) => CloseShot();

    private void OnShotPrevious(object sender, RoutedEventArgs e) => StepShot(-1);

    private void OnShotNext(object sender, RoutedEventArgs e) => StepShot(1);

    /// <summary>Keys of the large view. true = handled.</summary>
    private bool HandleShotKey(KeyEventArgs e)
    {
        if (_shot == null || ScreenshotsView.Visibility != Visibility.Visible) return false;
        ModifierKeys modifiers = Keyboard.Modifiers;
        if (modifiers == ModifierKeys.Control && e.Key == Key.C)
        {
            CopyShot(_shot);
            return true;
        }
        // Zoom; with Shift for keyboards where plus sits on top of it
        if ((modifiers & ~ModifierKeys.Shift) == ModifierKeys.Control) return HandleShotZoomKey(e.Key);
        if (modifiers != ModifierKeys.None) return false;
        switch (e.Key)
        {
            case Key.Escape:
                if (_shotFull) SetShotFullscreen(false);
                else CloseShot();
                return true;
            case Key.F:
            case Key.F11: if (!e.IsRepeat) SetShotFullscreen(!_shotFull); return true;
            case Key.Left: StepShot(-1); return true;
            case Key.Right: StepShot(1); return true;
            case Key.Delete: if (!e.IsRepeat) DeleteShot(_shot); return true;
            default: return false;
        }
    }

    // ------------------------------------------------------------------ zoom and full view (ZoomView.cs)

    private bool _shotFull;  // Full screen currently belongs to the large view

    private bool HandleShotZoomKey(Key key)
    {
        switch (key)
        {
            case Key.OemPlus or Key.Add: ShotZoom.ZoomStep(1); return true;
            case Key.OemMinus or Key.Subtract: ShotZoom.ZoomStep(-1); return true;
            case Key.D0 or Key.NumPad0: ShotZoom.Fit(); return true;
            case Key.D1 or Key.NumPad1: ShotZoom.ZoomTo(1); return true;
            default: return false;
        }
    }

    private void OnShotZoomChanged()
    {
        ShotZoomText.Text = ShotZoom.HasImage ? L.F("{0:0} %", ShotZoom.Zoom * 100) : "";
        ShotZoomOut.IsEnabled = ShotZoom.CanZoomOut;
        ShotZoomIn.IsEnabled = ShotZoom.CanZoomIn;
        ShotZoomFit.IsEnabled = ShotZoom.HasImage && !ShotZoom.IsFit;
    }

    private void OnShotZoomOut(object sender, RoutedEventArgs e) => ShotZoom.ZoomStep(-1);

    private void OnShotZoomIn(object sender, RoutedEventArgs e) => ShotZoom.ZoomStep(1);

    private void OnShotZoomFit(object sender, RoutedEventArgs e) => ShotZoom.Fit();

    private void OnShotFullscreen(object sender, RoutedEventArgs e) => SetShotFullscreen(!_shotFull);

    private void SetShotFullscreen(bool on)
    {
        if (on == _shotFull || (on && (_fullscreen || _shot == null))) return;
        _shotFull = on;
        SwitchWindowFullscreen(on);
        ShotBar.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        LayoutShotStage(on);
        ShotFullButton.Content = on ? "\uE73F" : "\uE740";
        ShotFullButton.ToolTip = on ? L.T("Großansicht beenden (Esc)") : L.T("Großansicht (F11)");
        OnWindowStateChanged(this, EventArgs.Empty);
        if (on) ShotView.Focus();
    }

    // In the full view the image fills the whole screen, arrows and bar lie over it and go away after a short rest
    private void LayoutShotStage(bool full)
    {
        ShotStage.Margin = full ? new Thickness(0) : new Thickness(20, 0, 20, 12);
        // Full screen: borderless, without work area, outline and shadow
        ShotWork.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
        ShotZoom.Framed = !full;
        ShotZoom.Inset = full ? new Thickness(0) : new Thickness(68, 18, 68, 18);
        RoundClip.SetRadius(ShotZoom, full ? 0 : 12);
        Grid.SetColumn(ShotZoom, 0);
        Grid.SetColumnSpan(ShotZoom, 3);  // when zoomed, the arrows lie over the image
        Grid.SetRowSpan(ShotZoom, full ? 2 : 1);
        ShotZoomBar.Margin = full ? new Thickness(0, 0, 0, 24) : new Thickness(0, 14, 0, 0);
        ShotZoomBar.Padding = full ? new Thickness(16, 4, 8, 4) : new Thickness(0);
        if (full)
        {
            ShotZoomBar.SetResourceReference(Border.BackgroundProperty, "PanelBrush");
            foreach (var arrow in new[] { ShotPrevious, ShotNext })
            {
                arrow.SetResourceReference(BackgroundProperty, "ControlBrush");
                arrow.Margin = new Thickness(16);
            }
        }
        else
        {
            ShotZoomBar.ClearValue(Border.BackgroundProperty);
            foreach (var arrow in new[] { ShotPrevious, ShotNext })
            {
                arrow.ClearValue(BackgroundProperty);
                arrow.ClearValue(MarginProperty);
            }
        }
        ShowShotControls();
    }

    private readonly DispatcherTimer _shotIdleTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private bool _shotIdleWired;
    private Point _shotMouse;

    private void ShowShotControls()
    {
        if (!_shotIdleWired)
        {
            _shotIdleTimer.Tick += (_, _) => HideShotControls();
            _shotIdleWired = true;
        }
        ShotZoomBar.Visibility = ShotPrevious.Visibility = ShotNext.Visibility = Visibility.Visible;
        _shotIdleTimer.Stop();
        if (_shotFull) _shotIdleTimer.Start();
    }

    private void HideShotControls()
    {
        if (ShotZoomBar.IsMouseOver || ShotPrevious.IsMouseOver || ShotNext.IsMouseOver) return;  // the timer asks again
        _shotIdleTimer.Stop();
        if (_shotFull) ShotZoomBar.Visibility = ShotPrevious.Visibility = ShotNext.Visibility = Visibility.Hidden;
    }

    private void OnShotMouseMove(object sender, MouseEventArgs e)
    {
        var position = e.GetPosition(ShotView);
        if (!_shotFull || position == _shotMouse) return;  // Rebuilding the view also reports without movement
        _shotMouse = position;
        ShowShotControls();
    }

    // ------------------------------------------------------------------ copy and delete

    private void OnShotCopy(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) CopyShot(row);
    }

    /// <summary>Puts the image itself on the clipboard, Ctrl+V pastes it into Discord, Word etc.</summary>
    private async void CopyShot(RecordingRow row)
    {
        if (IsGif(row))  // as an image the motion would be lost: copy the file itself
        {
            CopyFile(row.FilePath);
            return;
        }
        BitmapSource? image = await Task.Run(() => LoadImage(row.FilePath, 0));
        if (image == null)
        {
            Fail(L.T("Das Bild lässt sich nicht lesen."));
            return;
        }
        try
        {
            Clipboard.SetImage(image);
            ShotsInfo.Text = ShotCopied.Text = L.T("Bild kopiert");
            await Task.Delay(2500);
            ShotsInfo.Text = ShotCopied.Text = "";
        }
        catch (Exception ex)
        {
            Fail(L.F("Zwischenablage nicht verfügbar: {0}", ex.Message));  // e.g. locked by another program
        }
    }

    private void OnShotDelete(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) DeleteShot(row);
    }

    private async void DeleteShot(RecordingRow row)
    {
        bool recycle = HasRecycleBin(row.FilePath);
        bool confirmed = recycle
            ? AppDialog.Confirm(this, L.T("Screenshot löschen?"), L.F("„{0}“ wird in den Papierkorb verschoben.", row.DisplayTitle), L.T("In den Papierkorb"),
                                danger: true, detail: L.T("Du kannst das Bild dort jederzeit wiederherstellen."))
            : AppDialog.Confirm(this, L.T("Screenshot endgültig löschen?"), L.F("„{0}“ wird endgültig gelöscht.", row.DisplayTitle), L.T("Endgültig löschen"),
                                danger: true, detail: L.T("Auf diesem Laufwerk gibt es keinen Papierkorb. Das lässt sich nicht rückgängig machen."));
        if (!confirmed) return;
        int index = _shots.FindIndex(r => r.FilePath == row.FilePath);
        bool open = _shot != null;
        DebugLog.Write("ACTION", $"Delete screenshot: {row.FilePath}");
        var recycled = RecycleAsync(row.FilePath);
        ++_shotsVersion;  // a running load still knows the image
        if (!open) await TileMotion.VanishAsync(ShotList, row);
        var left = _shots.Where(r => r.FilePath != row.FilePath).ToList();
        _shots = left;
        TileMotion.Sync(ShotList, left, slide: true);
        ShotsEmpty.Visibility = left.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (open && left.Count > 0)  // in the large view it continues with the next image
        {
            OpenShot(left[Math.Clamp(index, 0, left.Count - 1)]);
        }
        else CloseShot();
        try
        {
            await recycled;
        }
        catch (Exception ex)
        {
            Fail(L.F("Löschen nicht möglich: {0}", ex.Message));
        }
        await RefreshScreenshotsAsync();
    }
}
