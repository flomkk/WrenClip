// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Player functions: previous/next, seeking, speed, frame capture, full screen, favorites, copy. Editing: MainWindow.Editor.cs
public partial class MainWindow
{
    private bool _fullscreen;
    private WindowState _savedState;
    private WindowStyle _savedStyle;
    private ResizeMode _savedResize;
    private Thickness _savedMargin;
    private WindowChrome? _savedChrome;
    private readonly DispatcherTimer _toastTimer = new() { Interval = TimeSpan.FromSeconds(3.5) };
    private bool _toastWired;

    // ------------------------------------------------------------------ hotkeys

    /// <summary>Hotkeys of the player view. Returns true if the key was handled.</summary>
    private bool HandlePlayerKey(KeyEventArgs e)
    {
        if (PlayerView == null || PlayerView.Visibility != Visibility.Visible) return false;
        if (Editing) return HandleEditKey(e);
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0) return false;  // e.g. do not intercept Ctrl+C
        bool shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;
        ShowPlayerBar();  // for Tab, M and L too: otherwise something changes that you cannot see
        switch (e.Key)
        {
            case Key.Escape:
                if (_fullscreen) SetFullscreen(false);
                else ShowLibrary();
                return true;
            case Key.Space: OnPlayPause(this, e); return true;
            case Key.Left: SeekRelative(TimeSpan.FromSeconds(shift ? -1 : -5)); return true;
            case Key.Right: SeekRelative(TimeSpan.FromSeconds(shift ? 1 : 5)); return true;
            case Key.Up: ChangeVolume(0.05); return true;
            case Key.Down: ChangeVolume(-0.05); return true;
            case Key.Home: SeekRelative(-Player.Position); return true;
            case Key.M:
                MuteToggle.IsChecked = MuteToggle.IsChecked != true;
                ShowVolumeOsd();
                return true;
            case Key.L:
                LoopToggle.IsChecked = LoopToggle.IsChecked != true;
                ShowOsd("\uE8EE", LoopToggle.IsChecked == true ? L.T("Wiederholen an") : L.T("Wiederholen aus"));
                return true;
            case Key.N: if (!_fullscreen) ListToggle.IsChecked = ListToggle.IsChecked != true; return true;
            case Key.F:
            case Key.F11: SetFullscreen(!_fullscreen); return true;
            case Key.E: EditToggle.IsChecked = true; return true;
            case Key.T: OnPlayerTags(PlayerTagBtn, e); return true;  // Open the popup at the tag button
            case Key.PageUp: GoRelative(-1); return true;
            case Key.PageDown: GoRelative(1); return true;
            default: return false;
        }
    }

    // ------------------------------------------------------------------ control bar in the picture

    private readonly DispatcherTimer _osdTimer = new() { Interval = TimeSpan.FromMilliseconds(1300) };
    private readonly DispatcherTimer _barTimer = new() { Interval = TimeSpan.FromSeconds(2.5) };
    private Point _lastMouse;
    private BitmapImage? _previewStrip;
    private string? _previewPath;  // Clip for which the preview images are loaded or loading
    private bool _videoPressed;    // Mouse button was pressed on the picture
    private int _videoClicks;      // Consecutive clicks on the picture; on release WPF always reports only 1

    /// <summary>Once at startup: fade in on mouse movement, rounded corners of the video, remembered settings.</summary>
    private void WirePlayer()
    {
        Grid.SetRow(_loadingScreen, 1);  // below the title bar: minimize and close keep working
        Grid.SetRowSpan(_loadingScreen, 2);
        Panel.SetZIndex(_loadingScreen, 900);
        RootGrid.Children.Add(_loadingScreen);
        VolumeBar.Value = _playerState.Volume;
        ListToggle.IsChecked = _playerState.ShowList;
        VideoSlot.SizeChanged += (_, _) => FitVideo();
        // The running time gets the width of the total duration: nothing shifts from 9:59 to 10:00
        DurationText.SizeChanged += (_, _) => ReserveTimeWidth();
        _barTimer.Tick += (_, _) => HidePlayerBar();
        _osdTimer.Tick += (_, _) => { _osdTimer.Stop(); Osd.Opacity = 0; };
        VideoFrame.MouseMove += (_, e) =>
        {
            Point at = e.GetPosition(VideoFrame);
            if (at == _lastMouse) return;  // WPF also reports a movement when only the layout changes
            _lastMouse = at;
            ShowPlayerBar();
        };
        VideoFrame.MouseLeftButtonDown += (_, e) =>
        {
            _videoClicks = e.ClickCount == 1 ? 1 : _videoClicks > 0 ? e.ClickCount : 0;
            _videoPressed = _videoClicks > 0;
        };
        SeekBar.LostMouseCapture += (_, _) => _dragging = false;  // e.g. Alt+Tab while dragging
        VideoContent.SizeChanged += (_, _) => UpdateVideoCorners();
    }

    private void ReserveTimeWidth()
    {
        if (_duration is not { } duration) return;
        var probe = new TextBlock { Text = FormatTime(duration), FontFamily = TimeText.FontFamily, FontSize = TimeText.FontSize, FontWeight = TimeText.FontWeight };
        System.Windows.Documents.Typography.SetNumeralAlignment(probe, FontNumeralAlignment.Tabular);
        probe.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        TimeText.MinWidth = probe.DesiredSize.Width;
    }

    private void ShowPlayerBar()
    {
        _barTimer.Stop();
        VideoFrame.Cursor = null;  // in the edit view too, otherwise the mouse pointer would stay invisible there
        if (Editing) return;
        if (_isPlaying && _fullscreen) _barTimer.Start();
        if (PlayerBar.IsHitTestVisible) return;  // is already there or is fading in
        PlayerBar.IsHitTestVisible = true;
        FadeBar(1, 120);
    }

    /// <summary>Only in full screen while playing and when the control panel is not in use.</summary>
    private void HidePlayerBar()
    {
        if (_fullscreen && (_dragging || PlayerBar.IsMouseOver || SpeedBox.IsDropDownOpen)) return;  // the timer asks again
        _barTimer.Stop();
        if (!_fullscreen) return;
        PlayerBar.IsHitTestVisible = false;
        FadeBar(0, 250);
        VideoFrame.Cursor = Cursors.None;
    }

    private void FadeBar(double opacity, int milliseconds)
    {
        if (!Motion.Enabled)  // "Show animations" off: immediately
        {
            foreach (var part in new FrameworkElement[] { PlayerBar, FullTitle })
            {
                part.BeginAnimation(OpacityProperty, null);
                part.Opacity = opacity;
            }
            return;
        }
        var fade = new DoubleAnimation(opacity, TimeSpan.FromMilliseconds(milliseconds));
        PlayerBar.BeginAnimation(OpacityProperty, fade);
        FullTitle.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>Large "watch again" button as soon as the clip has ended. On pause the picture stays clear.</summary>
    private void UpdateBigPlay()
    {
        if (_isPlaying) _ended = false;
        BigPlay.Visibility = _ended && !Editing && PlayerMessage.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ building the view: stage, picture size, list

    private readonly PlayerState _playerState = PlayerState.Load();
    private RecordingRow? _backdropRow;
    private bool _posterShown;  // Thumbnail still lies over the video
    private bool _ended;        // Clip has played to the end

    /// <summary>Arranges the parts for window, full screen or edit view.</summary>
    private void LayoutPlayer()
    {
        bool window = !Editing && !_fullscreen;
        PlayerStage.Visibility = window ? Visibility.Visible : Visibility.Collapsed;
        PlayerSide.Visibility = window && ListToggle.IsChecked == true && _viewRows.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
        FullTitle.Visibility = _fullscreen ? Visibility.Visible : Visibility.Collapsed;
        ListToggle.Visibility = _fullscreen ? Visibility.Collapsed : Visibility.Visible;
        // In a window below the video, in full screen floating inside it and a bit larger
        Grid.SetRow(PlayerBar, _fullscreen ? 1 : 2);
        PlayerBar.VerticalAlignment = _fullscreen ? VerticalAlignment.Bottom : VerticalAlignment.Stretch;
        PlayerBar.Margin = _fullscreen ? new Thickness(36, 0, 36, 32) : new Thickness(0, 12, 0, 0);
        // Only in full screen is there a dark area behind strip and buttons
        BarSurface.Visibility = _fullscreen ? Visibility.Visible : Visibility.Collapsed;
        BarContent.Margin = _fullscreen ? new Thickness(16, 14, 16, 8) : new Thickness(0);
        PlayerBar.Height = _fullscreen ? 138 : 116;
        PlayerBar.MaxWidth = _fullscreen ? 1300 : double.PositiveInfinity;
        PlayerBar.LayoutTransform = _fullscreen ? new ScaleTransform(1.15, 1.15) : Transform.Identity;
        FitVideo();
    }

    /// <summary>In a window the video gets exactly its aspect ratio: no black bars, the stage is visible behind it.</summary>
    private void FitVideo()
    {
        double width = VideoSlot.ActualWidth, height = VideoSlot.ActualHeight;
        if (Editing || _fullscreen || width < 1 || height < 1)
        {
            VideoFrame.Width = VideoFrame.Height = double.NaN;
            return;
        }
        double aspect = Player.NaturalVideoHeight > 0 ? (double)Player.NaturalVideoWidth / Player.NaturalVideoHeight
            : PlayerPoster.Source is BitmapSource { PixelHeight: > 0 } poster ? (double)poster.PixelWidth / poster.PixelHeight : 16 / 9.0;
        VideoFrame.Width = Math.Floor(Math.Min(width, height * aspect));
        VideoFrame.Height = Math.Floor(Math.Min(height, width / aspect));
    }

    /// <summary>Short fade-in when opening from the gallery.</summary>
    private void EnterPlayer()
    {
        PlayerView.Visibility = Visibility.Visible;
        if (!Motion.Enabled) return;
        var time = TimeSpan.FromMilliseconds(200);
        var scale = new ScaleTransform(1, 1);
        var grow = new DoubleAnimation(0.97, 1, time) { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut } };
        VideoFrame.RenderTransformOrigin = new Point(0.5, 0.5);
        VideoFrame.RenderTransform = scale;
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        PlayerView.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, time) { FillBehavior = FillBehavior.Stop });
    }

    /// <summary>Show the clip's thumbnail right away: sharp in the video's place, blurred as the stage behind it.</summary>
    private void ShowBackdrop(RecordingRow row)
    {
        if (_backdropRow != null) _backdropRow.PropertyChanged -= OnBackdropRowChanged;
        _backdropRow = row;
        row.PropertyChanged += OnBackdropRowChanged;  // the gallery may still be loading its images
        _posterShown = true;
        PlayerPoster.BeginAnimation(OpacityProperty, null);
        SetBackdrop(row.Thumbnail);
    }

    private void OnBackdropRowChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(RecordingRow.Thumbnail) && sender is RecordingRow row && row == _backdropRow) SetBackdrop(row.Thumbnail);
    }

    private void SetBackdrop(BitmapSource? image)
    {
        PlayerPoster.Source = _posterShown ? image : null;
        FitVideo();
    }

    private void HidePoster()
    {
        if (!_posterShown) return;
        _posterShown = false;
        if (!Motion.Enabled)
        {
            PlayerPoster.BeginAnimation(OpacityProperty, null);
            PlayerPoster.Opacity = 0;
            return;
        }
        PlayerPoster.BeginAnimation(OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(180)));
    }

    /// <summary>Remembers the volume. Deliberately not the position: every clip starts from the beginning when opened.</summary>
    private void LeaveClip()
    {
        if (Math.Abs(VolumeBar.Value - _playerState.Volume) <= 0.001) return;
        _playerState.Volume = VolumeBar.Value;
        _playerState.Save();
    }

    /// <summary>"More clips" list: the same selection and order as in the gallery.</summary>
    private void UpdatePlayerList()
    {
        int index = CurrentIndex();
        int before = PlayerList.SelectedIndex;
        if (!ReferenceEquals(PlayerList.ItemsSource, _viewRows)) PlayerList.ItemsSource = _viewRows;
        PlayerList.SelectedIndex = index;
        GlidePlayerMark(before, index);
        PlayerListCount.Text = index >= 0 ? L.F("{0} von {1}", index + 1, _viewRows.Count) : "";
        if (index < 0) return;
        var (rows, current) = (_viewRows, _viewRows[index]);
        Dispatcher.BeginInvoke(() =>
        {
            PlayerList.ScrollIntoView(rows[Math.Min(index + 3, rows.Count - 1)]);  // the next clips should be visible too
            PlayerList.ScrollIntoView(current);
        }, DispatcherPriority.Background);
    }

    /// <summary>The marking in "More clips" glides from the previous to the new entry.</summary>
    private void GlidePlayerMark(int before, int now)
    {
        if (before < 0 || now < 0 || before == now || !Motion.Enabled || !PlayerList.IsVisible) return;
        PlayerList.UpdateLayout();
        if (PlayerList.ItemContainerGenerator.ContainerFromIndex(before) is not ListBoxItem from || PlayerList.ItemContainerGenerator.ContainerFromIndex(now) is not ListBoxItem to) return;
        Motion.Glide(to.Template.FindName("Back", to) as FrameworkElement, from, to, PlayerList, false, 0, 200);
    }

    /// <summary>
    /// A click on an entry opens the clip directly. Cause of the earlier bug: the entries were not focusable, but a ListBoxItem
    /// only selects itself on click if it gets the focus – the selection (and with it the switch) did not happen.
    /// </summary>
    private void OnPlayerListClick(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || ItemRowOf(e.OriginalSource as DependencyObject) is not { } row) return;
        OpenPlayerFromList(row);
    }

    /// <summary>
    /// Keyboard in the list: Up/Down, Home/End, PgUp/PgDn only move the marking (the ListBox does that itself; OnWindowKeyDown passes these
    /// keys through for it), Enter or Space opens the clip and keeps the focus in the list. On the clip currently playing, Space toggles play/pause.
    /// </summary>
    private void OnPlayerListKey(object sender, KeyEventArgs e)
    {
        if (e.Key is not (Key.Enter or Key.Space) || ItemRowOf(e.OriginalSource as DependencyObject) is not { } row) return;
        e.Handled = true;
        if (row.FilePath == _currentRow?.FilePath)
        {
            if (e.Key == Key.Space) OnPlayPause(this, e);
            return;
        }
        OpenPlayer(row);
        // OpenPlayer moves the focus into the player; when browsing with the keyboard it should stay in the list
        Dispatcher.BeginInvoke(() => (PlayerList.ItemContainerGenerator.ContainerFromItem(row) as ListBoxItem)?.Focus(), DispatcherPriority.Background);
    }

    private static RecordingRow? ItemRowOf(DependencyObject? node)
    {
        while (node != null && node is not ListBoxItem) node = node is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(node) : LogicalTreeHelper.GetParent(node);
        return (node as ListBoxItem)?.DataContext as RecordingRow;
    }

    private void OpenPlayerFromList(RecordingRow row)
    {
        if (row.FilePath != _currentRow?.FilePath) OpenPlayer(row);
    }

    private void OnListToggled(object sender, RoutedEventArgs e)
    {
        if (DialogHost == null) return;  // Events while the XAML loads
        LayoutPlayer();
        bool show = ListToggle.IsChecked == true;
        if (_playerState.ShowList == show) return;
        _playerState.ShowList = show;
        _playerState.Save();
    }

    private void OnPlayerMore(object sender, RoutedEventArgs e)
    {
        var menu = MoreButton.ContextMenu;
        menu.DataContext = _currentRow;  // for "Name clip …" or "Change name …"
        menu.PlacementTarget = MoreButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    // ------------------------------------------------------------------ short on-screen display

    /// <summary>Icon and value briefly in the picture; "side" sets whether left, right or center.</summary>
    private void ShowOsd(string glyph, string text = "", double? level = null, HorizontalAlignment side = HorizontalAlignment.Center)
    {
        if (Editing || PlayerView.Visibility != Visibility.Visible) return;
        OsdGlyph.Text = glyph;
        OsdText.Text = text;
        OsdText.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        OsdLevel.Visibility = level != null ? Visibility.Visible : Visibility.Collapsed;
        OsdLevelFill.Width = OsdLevel.Width * Math.Clamp(level ?? 0, 0, 1);
        Osd.HorizontalAlignment = side;
        double inset = side == HorizontalAlignment.Center ? 0 : VideoContent.ActualWidth * 0.12;
        Osd.Margin = new Thickness(inset, 0, inset, 0);
        if (!Motion.Enabled)  // without animations: visible immediately, gone immediately after 1.3 s (one-shot timer)
        {
            Osd.BeginAnimation(OpacityProperty, null);
            Osd.Opacity = 1;
            _osdTimer.Stop();
            _osdTimer.Start();
            return;
        }
        Osd.BeginAnimation(OpacityProperty, new DoubleAnimationUsingKeyFrames
        {
            KeyFrames =
            {
                new DiscreteDoubleKeyFrame(1, TimeSpan.Zero),
                new LinearDoubleKeyFrame(1, TimeSpan.FromMilliseconds(500)),
                new LinearDoubleKeyFrame(0, TimeSpan.FromMilliseconds(800)),
            },
        });
    }

    private void ShowVolumeOsd()
    {
        bool muted = MuteToggle.IsChecked == true;
        ShowOsd(muted ? "\uE74F" : "\uE767", muted ? L.T("Stumm") : $"{VolumeBar.Value * 100:0} %", muted ? 0 : VolumeBar.Value);
    }

    private void UpdateVideoCorners()
    {
        double radius = _fullscreen || Editing ? 0 : 12;
        VideoEdge.Visibility = radius > 0 ? Visibility.Visible : Visibility.Collapsed;
        VideoContent.Clip = new RectangleGeometry(new Rect(VideoContent.RenderSize), radius, radius);
    }

    private void OnSeekHover(object sender, MouseEventArgs e) => ShowSeekPreview(e.GetPosition(SeekBar).X);

    private void ShowSeekPreview(double x)
    {
        if (_duration is not { TotalSeconds: > 0 } duration || SeekBar.ActualWidth < 20 || !SeekBar.IsEnabled) return;
        // The thumb is 14 wide, so its center runs from 7 to width − 7
        double part = Math.Clamp((x - 7) / (SeekBar.ActualWidth - 14), 0, 1);
        if (_dragging)
        {
            SeekBar.Value = duration.TotalSeconds * part;
            LeaveEnd();
            Scrub.Show(SeekBar.Value);
        }
        else
        {
            OpenScrub();
        }
        LoadSeekPreview();
        SeekPreviewTime.Text = FormatTime(duration * part);
        if (_previewStrip is { } strip)
        {
            int width = strip.PixelWidth / StripCount, index = Math.Min(StripCount - 1, (int)(part * StripCount));
            SeekPreviewImage.Source = new CroppedBitmap(strip, new Int32Rect(index * width, 0, width, strip.PixelHeight));
        }
        else
        {
            SeekPreviewImage.Source = null;
        }
        SeekPreviewImage.Visibility = _previewStrip != null ? Visibility.Visible : Visibility.Collapsed;
        SeekPreview.Visibility = Visibility.Visible;
        SeekPreview.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        double half = SeekPreview.DesiredSize.Width / 2;
        Canvas.SetLeft(SeekPreview, Math.Clamp(7 + part * (SeekBar.ActualWidth - 14) - half, 0, Math.Max(0, SeekBar.ActualWidth - 2 * half)));
    }

    private void OnSeekLeave(object sender, MouseEventArgs e) => SeekPreview.Visibility = Visibility.Collapsed;

    private void ResetSeekPreview()
    {
        _previewStrip = null;
        _previewPath = null;
        SeekFilm.SetStrip(null, 0);
        SeekPreview.Visibility = Visibility.Collapsed;
    }

    /// <summary>Only once the clip has been running briefly: fast browsing should not create a filmstrip for each one.</summary>
    private async void LoadFilmLater()
    {
        string? path = _currentPath;
        await Task.Delay(250);
        if (_currentPath == path && !Editing) LoadSeekPreview();
    }

    /// <summary>Frames for filmstrip and preview; created the first time, then from the cache.</summary>
    private async void LoadSeekPreview()
    {
        if (_currentPath is not { } path || _previewPath == path) return;
        _previewPath = path;
        _previewStrip = null;
        try
        {
            Show(await FilmstripAsync(path, Show));
        }
        catch (Exception ex)
        {
            DebugLog.Write("ERROR", "Frame preview: " + DebugLog.Msg(ex));  // then the preview shows only the time
        }

        void Show(BitmapImage? strip)
        {
            if (_previewPath != path) return;  // meanwhile another clip or player closed
            _previewStrip = strip;
            SeekFilm.SetStrip(strip, StripCount);
            if (strip != null && _posterShown && PlayerPoster.Source == null)  // Windows had no thumbnail
                SetBackdrop(new CroppedBitmap(strip, new Int32Rect(StripCount / 2 * (strip.PixelWidth / StripCount), 0, strip.PixelWidth / StripCount, strip.PixelHeight)));
            if (SeekPreview.Visibility == Visibility.Visible) ShowSeekPreview(Mouse.GetPosition(SeekBar).X);  // resting mouse
        }
    }

    // ------------------------------------------------------------------ seeking, speed, audio

    private void SeekRelative(TimeSpan delta)
    {
        if (Player.Source == null) return;
        var target = Player.Position + delta;
        if (target < TimeSpan.Zero) target = TimeSpan.Zero;
        if (_duration is { } duration && target > duration) target = duration;
        ShowSkip(delta);
        LeaveEnd();
        Player.Position = target;
        UpdateTimeText(target);
        if (SeekBar.IsEnabled) SeekBar.Value = Math.Min(target.TotalSeconds, SeekBar.Maximum);
    }

    private double _skipped;       // Sum of the jumps in the same direction while the display is still up
    private DateTime _skippedAt;

    private void ShowSkip(TimeSpan delta)
    {
        double seconds = delta.TotalSeconds;
        bool back = seconds <= 0;
        bool same = DateTime.UtcNow - _skippedAt < TimeSpan.FromMilliseconds(800) && Math.Sign(seconds) == Math.Sign(_skipped);
        _skipped = same ? _skipped + seconds : seconds;
        _skippedAt = DateTime.UtcNow;
        ShowOsd(back ? "\uEB9E" : "\uEB9D", $"{(back ? "−" : "+")}{Math.Abs(_skipped):0} s", side: back ? HorizontalAlignment.Left : HorizontalAlignment.Right);
    }

    private void LeaveEnd()
    {
        if (!_ended) return;
        _ended = false;
        UpdateBigPlay();
    }

    /// <summary>Changes the volume by delta (0…1) and briefly shows the new value in the picture.</summary>
    private void ChangeVolume(double delta)
    {
        VolumeBar.Value = Math.Clamp(VolumeBar.Value + delta, 0, 1);
        if (MuteToggle.IsChecked == true) MuteToggle.IsChecked = false;  // Louder/quieter lifts "Mute"
        ShowVolumeOsd();
    }

    /// <summary>Mouse wheel over the video or the volume slider: louder/quieter.</summary>
    private void OnVolumeWheel(object sender, MouseWheelEventArgs e)
    {
        ChangeVolume(e.Delta > 0 ? 0.05 : -0.05);
        e.Handled = true;
    }

    private void OnSkipBack(object sender, RoutedEventArgs e) => SeekRelative(TimeSpan.FromSeconds(-5));
    private void OnSkipForward(object sender, RoutedEventArgs e) => SeekRelative(TimeSpan.FromSeconds(5));

    private double CurrentSpeed() =>
        SpeedBox?.SelectedItem is ComboBoxItem { Tag: string tag } &&
        double.TryParse(tag, NumberStyles.Float, CultureInfo.InvariantCulture, out double value) ? value : 1.0;

    private void OnSpeedChanged(object sender, SelectionChangedEventArgs e)
    {
        e.Handled = true;
        if (Player != null) Player.SpeedRatio = CurrentSpeed();
    }

    private void OnMuteToggled(object sender, RoutedEventArgs e)
    {
        if (Player == null || MuteToggle == null) return;
        bool muted = MuteToggle.IsChecked == true;
        Player.IsMuted = muted;
        MuteToggle.Content = muted ? "\uE74F" : "\uE767";  // crossed-out or normal speaker
    }

    // ------------------------------------------------------------------ previous / next in the gallery

    private int CurrentIndex()
    {
        var current = _currentRow;
        return current == null ? -1 : _viewRows.FindIndex(r => r.FilePath == current.FilePath);
    }

    private void GoRelative(int delta)
    {
        int index = CurrentIndex();
        int target = index + delta;
        if (index < 0 || target < 0 || target >= _viewRows.Count) return;
        OpenPlayer(_viewRows[target]);
    }

    private void OnPrevClip(object sender, RoutedEventArgs e) => GoRelative(-1);
    private void OnNextClip(object sender, RoutedEventArgs e) => GoRelative(1);

    private void UpdateNavButtons()
    {
        int index = CurrentIndex();
        PrevButton.IsEnabled = index > 0;
        NextButton.IsEnabled = index >= 0 && index < _viewRows.Count - 1;
        UpdatePlayerList();
    }

    // ------------------------------------------------------------------ favorites, rename, delete, copy

    private void ToggleFavorite(RecordingRow row) => row.IsFavorite = _favorites.Toggle(row.FilePath);

    private void UpdateFavoriteButton()
    {
        bool favorite = _currentRow?.IsFavorite == true;
        FavButton.Content = favorite ? "\uE735" : "\uE734";  // filled or empty star
        FavButton.SetResourceReference(ForegroundProperty, favorite ? "AccentBrush" : "TextBrush");
    }

    private void OnPlayerFavorite(object sender, RoutedEventArgs e)
    {
        if (_currentRow is not { } row) return;
        ToggleFavorite(row);
        UpdateFavoriteButton();
        Motion.Bump(FavButton);  // small pop
    }

    private void OnCardFavorite(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        ToggleFavorite(row);
        if (NavFavorites.IsChecked == true) ApplyGalleryFilter(slide: true);  // under "Favorites" the tile disappears immediately
    }

    /// <summary>Star at the top right of the tile.</summary>
    private void OnTileStar(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        OnCardFavorite(sender, e);
        if (NavFavorites.IsChecked != true) Motion.Bump(sender as FrameworkElement);
    }

    // From the player: first back to the gallery (releases the file), then the action
    private async void OnPlayerRename(object sender, RoutedEventArgs e)
    {
        if (_currentRow is not { } row) return;
        ShowLibrary();
        await RenameRowAsync(row);
    }

    private async void OnPlayerDelete(object sender, RoutedEventArgs e)
    {
        if (_currentRow is not { } row) return;
        ShowLibrary();
        await DeleteRowAsync(row);
    }

    // ---- quick actions (tile) and share menu

    /// <summary>Edit = player with the edit view open.</summary>
    private void OnCardEdit(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        OpenPlayer(row);
        EditToggle.IsChecked = true;  // after OpenPlayer, which resets the switch
    }

    private void OnCardShare(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row && sender is FrameworkElement target) OpenShareMenu(target, row);
    }

    private void OnPlayerShare(object sender, RoutedEventArgs e)
    {
        if (_currentRow is { } row) OpenShareMenu(ShareButton, row);
    }

    /// <summary>Opens the shared share menu under the trigger; the entries work with the clip of the menu's DataContext.</summary>
    private void OpenShareMenu(FrameworkElement target, RecordingRow row)
    {
        var menu = (System.Windows.Controls.ContextMenu)FindResource("ShareMenu");
        menu.DataContext = row;
        menu.PlacementTarget = target;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private void OnCardCopyFile(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) CopyFile(row.FilePath);
    }

    private void CopyPath(string path)
    {
        try
        {
            Clipboard.SetText(path);
            Notify(L.T("Dateipfad kopiert."));
        }
        catch (Exception ex)
        {
            Fail(L.F("Zwischenablage nicht verfügbar: {0}", ex.Message));
        }
    }

    /// <summary>Puts the file itself on the clipboard – Ctrl+V in Discord, WhatsApp etc. pastes it.</summary>
    private void CopyFile(string path)
    {
        try
        {
            Clipboard.SetFileDropList(new System.Collections.Specialized.StringCollection { path });
            Notify(L.T("Datei kopiert – mit Strg+V z. B. in Discord einfügen."));
        }
        catch (Exception ex)
        {
            Fail(L.F("Zwischenablage nicht verfügbar: {0}", ex.Message));
        }
    }

    /// <summary>Short feedback: in the player as a notification in the picture, in the gallery in the info line.</summary>
    private void Notify(string text)
    {
        if (PlayerView.Visibility == Visibility.Visible) ShowToast(text, done: true);
        else RecordingsInfo.Text = text;
    }

    /// <summary>done: something is saved or finished (accent color with check mark), otherwise a note.</summary>
    private void ShowToast(string text, bool done = false)
    {
        if (!_toastWired)
        {
            _toastTimer.Tick += (_, _) =>
            {
                _toastTimer.Stop();
                Toast.Visibility = Visibility.Collapsed;
            };
            _toastWired = true;
        }
        ToastText.Text = text;
        ToastGlyph.Text = done ? "\uE73E" : "\uE946";
        ToastGlyph.SetResourceReference(TextBlock.ForegroundProperty, done ? "OnAccentBrush" : "AccentBrush");
        ToastField.SetResourceReference(Border.BackgroundProperty, done ? "AccentBrush" : "ControlBrush");
        Toast.Visibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Start();
    }

    // ------------------------------------------------------------------ frame capture

    private void OnScreenshot(object sender, RoutedEventArgs e)
    {
        if (_currentRow is not { } row || Player.Source == null || Player.ActualWidth < 1 || Player.ActualHeight < 1) return;
        try
        {
            // Render at native screen resolution, then cut off the black borders (letterbox)
            var dpi = VisualTreeHelper.GetDpi(Player);
            int pixelWidth = (int)Math.Ceiling(Player.ActualWidth * dpi.DpiScaleX);
            int pixelHeight = (int)Math.Ceiling(Player.ActualHeight * dpi.DpiScaleY);
            var rendered = new RenderTargetBitmap(pixelWidth, pixelHeight, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
            rendered.Render(Player);

            BitmapSource result = rendered;
            int videoWidth = Player.NaturalVideoWidth, videoHeight = Player.NaturalVideoHeight;
            if (videoWidth > 0 && videoHeight > 0)
            {
                double scale = Math.Min((double)pixelWidth / videoWidth, (double)pixelHeight / videoHeight);
                int width = (int)Math.Round(videoWidth * scale), height = (int)Math.Round(videoHeight * scale);
                int x = Math.Max(0, (pixelWidth - width) / 2), y = Math.Max(0, (pixelHeight - height) / 2);
                width = Math.Min(width, pixelWidth - x);
                height = Math.Min(height, pixelHeight - y);
                if (width > 0 && height > 0) result = new CroppedBitmap(rendered, new Int32Rect(x, y, width, height));
            }

            string folder = Core.ScreenshotDir;
            Directory.CreateDirectory(folder);
            string target = UniquePath(folder, row.Title + " - " + FormatTime(Player.Position).Replace(':', '-'), ".png");
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(result));
            using (var stream = File.Create(target)) encoder.Save(stream);
            DebugLog.Write("ACTION", $"Still saved: {target}");
            ShowToast(L.T("Standbild unter Bilder\\WrenClip gespeichert"), done: true);
        }
        catch (Exception ex)
        {
            Fail(L.F("Standbild konnte nicht gespeichert werden: {0}", ex.Message));
        }
    }

    private static string UniquePath(string folder, string baseName, string extension)
    {
        string path = Path.Combine(folder, baseName + extension);
        for (int i = 2; File.Exists(path); i++) path = Path.Combine(folder, $"{baseName} ({i}){extension}");
        return path;
    }

    // ------------------------------------------------------------------ full screen

    private void OnFullscreen(object sender, RoutedEventArgs e) => SetFullscreen(!_fullscreen);

    private void SetFullscreen(bool on)
    {
        // _shotFull: the large view of a screenshot holds full screen, then the player stays untouched
        if (on == _fullscreen || _shotFull || DialogHost == null || (on && Editing)) return;
        if (on) _savedMargin = PlayerView.Margin;
        SwitchWindowFullscreen(on);
        if (on)
        {
            PlayerHeader.Visibility = Visibility.Collapsed;
            PlayerView.Margin = new Thickness(0);
            VideoFrame.CornerRadius = new CornerRadius(0);
        }
        else
        {
            PlayerHeader.Visibility = Visibility.Visible;
            PlayerView.Margin = _savedMargin;
            VideoFrame.ClearValue(Border.CornerRadiusProperty);
        }
        LayoutPlayer();
        UpdateVideoCorners();
        ShowPlayerBar();
        OnWindowStateChanged(this, EventArgs.Empty);
        FullscreenButton.Content = on ? "\uE73F" : "\uE740";  // "Exit full screen" or "Full screen"
        FullscreenButton.ToolTip = on ? L.T("Vollbild beenden (Esc)") : L.T("Vollbild (F)");
    }

    /// <summary>Window filling the screen without frame and title bar, and back. Player and screenshots share this.</summary>
    private void SwitchWindowFullscreen(bool on)
    {
        _fullscreen = on;
        UpdateSheet();
        if (on)
        {
            _savedChrome = WindowChrome.GetWindowChrome(this);
            WindowChrome.SetWindowChrome(this, null);
            _savedState = WindowState;
            _savedStyle = WindowStyle;
            _savedResize = ResizeMode;
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;  // otherwise the taskbar stays visible
            WindowStyle = WindowStyle.None;
            ResizeMode = ResizeMode.NoResize;
            WindowState = WindowState.Maximized;
            TitleBar.Visibility = Visibility.Collapsed;
        }
        else
        {
            WindowStyle = _savedStyle;
            ResizeMode = _savedResize;
            WindowState = _savedState;
            WindowChrome.SetWindowChrome(this, _savedChrome);
            TitleBar.Visibility = Visibility.Visible;
        }
    }
}
