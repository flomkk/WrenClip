// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace WrenClip.Settings;

/// <summary>
/// Running preview in the picture of a gallery card: video and audio button. The seek bar (Foot) goes into the card's footer,
/// so the picture stays free. Until the first frame
/// is there it stays transparent, the tile's thumbnail shows through meanwhile. Close() releases the file.
/// </summary>
internal sealed class ClipPreview : Grid
{
    private static readonly TimeSpan SeekInterval = TimeSpan.FromMilliseconds(90);  // while dragging, seek at most this often

    private readonly MediaElement _video;
    private readonly ScrubImage _scrub = new() { Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly string _path;
    private readonly Grid _controls = new() { Opacity = 0, IsHitTestVisible = false };
    private readonly Button _mute;
    private readonly Border _sound;       // dark field at the bottom left: audio button, the slider extends to the right
    private readonly Reveal _slider;
    private readonly Grid _volume;
    private readonly Border _level;
    private readonly Ellipse _grip;
    private const double VolumeWidth = 76;
    private readonly Grid _bar;
    private readonly Border _rail, _fill;
    private readonly Ellipse _knob;
    private readonly ScaleTransform _grow = new(1, 1);
    private readonly TextBlock _time, _total;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(50) };
    private TimeSpan _length;
    private double? _wanted;       // position wanted while dragging (0 to 1), not yet seeked to
    private DateTime _lastSeek;
    private bool _dragging, _shown, _closed;

    /// <summary>The video cannot be played (text: reason).</summary>
    public event Action<string>? Failed;
    public event Action<bool>? MutedChanged;
    public event Action<double>? VolumeChanged;  // after release

    /// <summary>Mouse button pressed on the bar: the release is not a click on the tile.</summary>
    public event Action? BarPressed;

    public bool Muted => _video.IsMuted;
    public TimeSpan Position => _video.Position;
    public TimeSpan Length => _length;

    public ClipPreview(string path, double volume, bool muted)
    {
        _path = path;
        Background = Brushes.Transparent;
        _video = new MediaElement
        {
            LoadedBehavior = MediaState.Manual, UnloadedBehavior = MediaState.Manual, ScrubbingEnabled = true,
            Stretch = Stretch.UniformToFill, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Opacity = 0, IsHitTestVisible = false, Volume = volume, IsMuted = muted,
        };
        _video.MediaOpened += (_, _) => OnOpened();
        _video.MediaEnded += (_, _) => { if (!_closed && !_dragging) Restart(); };
        _video.MediaFailed += (_, e) => Failed?.Invoke(e.ErrorException?.Message ?? "unknown error");

        _mute = new Button
        {
            Style = (Style)Application.Current.FindResource("PreviewMute"), Focusable = false,
        };
        _mute.Click += (_, e) =>
        {
            e.Handled = true;
            _video.IsMuted = !_video.IsMuted;
            if (!_video.IsMuted && _video.Volume < 0.01) { _video.Volume = 0.3; VolumeChanged?.Invoke(0.3); }  // otherwise it would stay silent despite "on"
            ShowSound();
            MutedChanged?.Invoke(_video.IsMuted);
        };
        _level = new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = Brushes.White, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        _grip = new Ellipse { Width = 12, Height = 12, Fill = Brushes.White, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left };
        _volume = new Grid
        {
            Width = VolumeWidth, Height = 32, Background = Brushes.Transparent, Cursor = Cursors.Hand, Margin = new Thickness(2, 0, 12, 0),
            Children = { new Border { Height = 4, CornerRadius = new CornerRadius(2), Background = new SolidColorBrush(Color.FromArgb(0x59, 255, 255, 255)), VerticalAlignment = VerticalAlignment.Center }, _level, _grip },
        };
        AutomationProperties.SetName(_volume, L.T("Lautstärke der Vorschau"));
        _volume.MouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            if (_volume.CaptureMouse()) SetVolume(e.GetPosition(_volume).X);
        };
        _volume.MouseMove += (_, e) => { if (_volume.IsMouseCaptured) SetVolume(e.GetPosition(_volume).X); };
        _volume.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            _volume.ReleaseMouseCapture();
        };
        _volume.LostMouseCapture += (_, _) =>
        {
            VolumeChanged?.Invoke(_video.Volume);
            _slider!.IsOpen = _sound!.IsMouseOver;
        };
        _slider = new Reveal { Child = _volume, IsOpen = false, FromLeft = true };
        _sound = new Border
        {
            CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(8),  // level with the time display on the right (Marks)
            Background = new SolidColorBrush(Color.FromArgb(0xE6, 12, 12, 13)), BorderBrush = new SolidColorBrush(Color.FromArgb(0x2E, 255, 255, 255)), BorderThickness = new Thickness(1),
            Child = new StackPanel { Orientation = Orientation.Horizontal, Children = { _mute, _slider } },
        };
        _sound.MouseEnter += (_, _) => _slider.IsOpen = true;
        _sound.MouseLeave += (_, _) => { if (!_volume.IsMouseCaptured) _slider.IsOpen = false; };
        _sound.PreviewMouseLeftButtonDown += (_, _) => BarPressed?.Invoke();

        var accent = (Brush)Application.Current.FindResource("AccentBrush");
        _rail = new Border { Height = 6, CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(Color.FromRgb(0x6A, 0x6C, 0x75)), VerticalAlignment = VerticalAlignment.Center };
        _fill = new Border { Height = 6, CornerRadius = new CornerRadius(3), Background = accent, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Left, Width = 0 };
        _knob = new Ellipse
        {
            Width = 14, Height = 14, Fill = Brushes.White, Stroke = new SolidColorBrush(Color.FromArgb(0x73, 0, 0, 0)), StrokeThickness = 1, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left, RenderTransformOrigin = new Point(0.5, 0.5), RenderTransform = _grow,
        };
        // The grab area is much taller than the visible bar
        _bar = new Grid { Height = 26, Background = Brushes.Transparent, Cursor = Cursors.Hand, Children = { _rail, _fill, _knob }, Margin = new Thickness(10, -2, 10, -2), VerticalAlignment = VerticalAlignment.Center };
        AutomationProperties.SetName(_bar, L.T("Abspielposition"));
        _bar.MouseEnter += (_, _) => { Thicken(true); OpenScrub(); };
        _bar.MouseLeave += (_, _) => Thicken(_dragging);
        _bar.MouseLeftButtonDown += OnBarDown;
        _bar.MouseMove += OnBarMove;
        _bar.MouseLeftButtonUp += OnBarUp;
        _bar.LostMouseCapture += (_, _) => EndDrag();
        _bar.SizeChanged += (_, _) => ShowPosition();

        _time = Clock(HorizontalAlignment.Left);
        _total = Clock(HorizontalAlignment.Right);
        Foot.Children.Add(_time);
        Foot.Children.Add(_bar);
        Foot.Children.Add(_total);
        Grid.SetColumn(_bar, 1);
        Grid.SetColumn(_total, 2);
        _controls.Children.Add(_sound);
        Picture.Children.Add(_video);
        Picture.Children.Add(_scrub);
        Children.Add(Picture);
        Children.Add(_controls);
        ShowSound();

        // Rounded at the top like the card, straight at the bottom
        SizeChanged += (_, e) => Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height + 12), 12, 12);
        _timer.Tick += (_, _) => Tick();
        _video.Source = new Uri(path);
        _video.Play();
    }

    /// <summary>Stops and releases the file.</summary>
    public void Close()
    {
        if (_closed) return;
        _closed = true;
        _timer.Stop();
        if (_bar.IsMouseCaptured) _bar.ReleaseMouseCapture();
        if (_volume.IsMouseCaptured) _volume.ReleaseMouseCapture();
        _scrub.Close();
        _video.Stop();
        _video.Close();
        _video.Source = null;
    }

    private void OnOpened()
    {
        if (_closed) return;
        _length = _video.NaturalDuration.HasTimeSpan ? _video.NaturalDuration.TimeSpan : TimeSpan.Zero;
        _controls.IsHitTestVisible = true;
        Fade(_controls);
        if (_length > TimeSpan.Zero)
        {
            _total.Text = Format(_length);
            // Fixed width: otherwise the bar would shift with every new digit
            _total.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _time.MinWidth = _total.DesiredSize.Width;
            Foot.IsHitTestVisible = true;
            Fade(Foot);
            FootShown?.Invoke();
        }
        _timer.Start();
        ShowPosition();
    }

    private void Restart()
    {
        _video.Position = TimeSpan.Zero;
        _video.Play();
    }

    private void Tick()
    {
        if (!_shown && _video.Position > TimeSpan.Zero)
        {
            _shown = true;
            Fade(_video);
        }
        if (_wanted is { } wanted && !_scrub.IsReady && DateTime.UtcNow - _lastSeek >= SeekInterval) SeekTo(wanted);
        ShowPosition();
    }

    private static void Fade(UIElement element)
    {
        if (Motion.Enabled) element.BeginAnimation(OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(140)));
        else element.Opacity = 1;
    }

    internal void SetVolume(double x)
    {
        double value = Math.Clamp(x / VolumeWidth, 0, 1);
        _video.Volume = value;
        bool muted = value < 0.01;  // far left is muted, dragging back up makes it audible again
        if (muted != _video.IsMuted)
        {
            _video.IsMuted = muted;
            MutedChanged?.Invoke(muted);
        }
        ShowSound();
    }

    private void ShowSound()
    {
        double at = _video.IsMuted ? 0 : _video.Volume * VolumeWidth;
        _level.Width = at;
        _grip.Margin = new Thickness(Math.Clamp(at - 6, 0, VolumeWidth - 12), 0, 0, 0);
        // Muted stands out: the icon is then in the accent color
        _mute.Foreground = _video.IsMuted ? (Brush)Application.Current.FindResource("AccentBrush") : Brushes.White;
        _mute.Content = _video.IsMuted ? "\uE74F" : "\uE767";
        string text = _video.IsMuted ? L.T("Ton einschalten") : L.T("Ton ausschalten");
        _mute.ToolTip = text;
        AutomationProperties.SetName(_mute, text);
    }

    // ------------------------------------------------------------------ Bar

    private double _shownAt;  // while dragging: position under the mouse

    private void ShowPosition()
    {
        if (_length <= TimeSpan.Zero) return;
        double at = _dragging ? _shownAt : Math.Clamp(_video.Position / _length, 0, 1);
        double x = at * _bar.ActualWidth;
        _fill.Width = x;
        _knob.Margin = new Thickness(Math.Clamp(x - _knob.Width / 2, 0, Math.Max(0, _bar.ActualWidth - _knob.Width)), 0, 0, 0);
        _time.Text = Format(_length * at);
    }

    private static TextBlock Clock(HorizontalAlignment side)
    {
        var text = new TextBlock { FontSize = 12.5, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, IsHitTestVisible = false, HorizontalAlignment = side, VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Documents.Typography.SetNumeralAlignment(text, FontNumeralAlignment.Tabular);
        return text;
    }

    private static string Format(TimeSpan t) => t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";

    private void Thicken(bool on)
    {
        _rail.Height = _fill.Height = on ? 8 : 6;
        _rail.CornerRadius = _fill.CornerRadius = new CornerRadius(on ? 4 : 3);
        double size = on ? 1.25 : 1;
        if (!Motion.Enabled)
        {
            _grow.ScaleX = _grow.ScaleY = size;
            return;
        }
        var grow = new DoubleAnimation(size, Motion.Fast) { EasingFunction = Motion.Out };
        _grow.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        _grow.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
    }

    private void OnBarDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        BarPressed?.Invoke();
        if (_length <= TimeSpan.Zero || !_bar.CaptureMouse()) return;
        BeginDrag(e.GetPosition(_bar).X);
    }

    private void OnBarMove(object sender, MouseEventArgs e)
    {
        if (_dragging) DragTo(e.GetPosition(_bar).X);
    }

    private void OnBarUp(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        _bar.ReleaseMouseCapture();  // triggers EndDrag
    }

    internal void BeginDrag(double x)
    {
        _dragging = true;
        OpenScrub();
        _video.Pause();  // while dragging, frame by frame and without scraps of sound
        DragTo(x);
    }

    internal void DragTo(double x)
    {
        _shownAt = _bar.ActualWidth > 0 ? Math.Clamp(x / _bar.ActualWidth, 0, 1) : 0;
        _wanted = _shownAt;
        _scrub.Show(_length.TotalSeconds * _shownAt);
        ShowPosition();
    }

    internal void EndDrag()
    {
        if (!_dragging) return;
        _dragging = false;
        if (_closed) return;
        if (_wanted is { } wanted) SeekTo(wanted);
        _video.Play();
        var target = _length * _shownAt;
        _scrub.Release(() => _video.Position > target + TimeSpan.FromMilliseconds(60) || _video.Position < target - TimeSpan.FromSeconds(1));
        Thicken(_bar.IsMouseOver);
    }

    /// <summary>Frame reader for seeking, as soon as the mouse reaches the bar.</summary>
    private void OpenScrub()
    {
        if (!_closed && _length > TimeSpan.Zero) _scrub.Open(_path, _video.NaturalVideoWidth, _video.NaturalVideoHeight, 640);
    }

    private void SeekTo(double at)
    {
        _wanted = null;
        _lastSeek = DateTime.UtcNow;
        _video.Position = _length * Math.Min(at, 0.999);  // at the very end there would be no frame left
    }

    /// <summary>Time, bar and length for the card's footer; transparent until the video is open (FootShown).</summary>
    internal Grid Foot { get; } = new()
    {
        Opacity = 0, IsHitTestVisible = false,
        ColumnDefinitions = { new ColumnDefinition { Width = GridLength.Auto }, new ColumnDefinition(), new ColumnDefinition { Width = GridLength.Auto } },
    };
    public event Action? FootShown;

    /// <summary>The picture without the controls on top.</summary>
    internal Grid Picture { get; } = new() { IsHitTestVisible = false };
    internal double BarWidth => _bar.ActualWidth;
    internal Button MuteButton => _mute;
}
