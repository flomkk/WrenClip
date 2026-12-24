// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WrenClip.Settings;

/// <summary>Stage of the overlay preview: a section of a 2560 × 1440 point screen around the chosen corner, slightly magnified.
/// Game picture and overlay have the same scale and lie on top of each other exactly as in the game. The game pictures
/// (OverlayScenes) change like a slideshow, but only while the page is visible, the window active and the overlay on.
/// The child is the OverlayPreview.</summary>
public sealed class OverlayScene : Decorator
{
    private const double ScreenWidth = 2560, ScreenHeight = 1440;
    private const double Magnify = 1.25;  // magnification as long as the overlay fits; the image files are this large too (3200 × 1800)
    private const double Gap = 16;        // distance to the screen edge at 100 %, as in Overlay.cpp
    private const int SceneCount = 8;
    private static readonly TimeSpan Hold = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan Fade = TimeSpan.FromMilliseconds(900);

    private readonly Image _back = Layer(), _front = Layer();  // the shown picture is in front, the previous one behind during the change
    private readonly ScaleTransform _zoom = new();
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Background) { Interval = Hold };
    private Window? _window;
    private string _position = "top-right";
    private double _scale = 1;
    private bool _on = true, _loading;
    private int _scene = -1;

    public OverlayScene()
    {
        ClipToBounds = true;
        AddVisualChild(_back);
        AddVisualChild(_front);
        _timer.Tick += (_, _) => Next();
        IsVisibleChanged += (_, _) => Refresh();
        Loaded += (_, _) =>
        {
            if (_window != null) return;
            _window = Window.GetWindow(this);
            if (_window == null) return;
            _window.Activated += OnWindowChanged;
            _window.Deactivated += OnWindowChanged;
            _window.StateChanged += OnWindowChanged;
            Refresh();
        };
        Unloaded += (_, _) =>
        {
            _timer.Stop();
            if (_window == null) return;
            _window.Activated -= OnWindowChanged;
            _window.Deactivated -= OnWindowChanged;
            _window.StateChanged -= OnWindowChanged;
            _window = null;
        };
    }

    /// <summary>Number of the shown picture, -1 = none yet.</summary>
    internal int Scene => _scene;

    /// <summary>Corner ("top-right" …), size (1 = 100 %) and whether the overlay is on. Off: the picture recedes and stands still.</summary>
    public void Show(string position, double scale, bool on)
    {
        _position = position;
        _scale = scale;
        _on = on;
        Opacity = on ? 1 : 0.15;
        if (Child != null) Child.Visibility = on ? Visibility.Visible : Visibility.Hidden;
        InvalidateArrange();
        Refresh();
    }

    // ---------- Slideshow ----------

    private void OnWindowChanged(object? sender, EventArgs e) => Refresh();

    private void Refresh()
    {
        if (!IsVisible)
        {
            // release the pictures, they take 23 MB each
            _timer.Stop();
            _front.BeginAnimation(OpacityProperty, null);
            _back.Source = _front.Source = null;
            return;
        }
        if (_front.Source == null) Load(Math.Max(_scene, 0));
        bool run = _on && _window is { IsActive: true, WindowState: not WindowState.Minimized };
        if (run == _timer.IsEnabled) return;
        if (run) _timer.Start();
        else _timer.Stop();
    }

    internal void Next() => Load((_scene + 1) % SceneCount);

    private async void Load(int scene)
    {
        if (_loading) return;
        _loading = true;
        try
        {
            var picture = await Task.Run(() => Read(scene));
            if (!IsVisible) return;
            bool fade = _front.Source != null && Motion.Enabled;
            _back.Source = fade ? _front.Source : null;
            _front.Source = picture;
            _scene = scene;
            if (!fade)
            {
                _front.BeginAnimation(OpacityProperty, null);
                return;
            }
            var show = new DoubleAnimation(0, 1, Fade) { EasingFunction = Motion.Out, FillBehavior = FillBehavior.Stop };
            show.Completed += (_, _) => { if (ReferenceEquals(_front.Source, picture)) _back.Source = null; };
            _front.BeginAnimation(OpacityProperty, show);
        }
        catch (Exception ex)
        {
            _timer.Stop();  // without a picture the dark area remains, the overlay is still visible
            DebugLog.Write("ERROR", $"Overlay preview: picture {scene + 1} could not be loaded: {ex.Message}");
        }
        finally
        {
            _loading = false;
        }
    }

    private static BitmapSource Read(int scene)
    {
        var info = Application.GetResourceStream(new Uri($"OverlayScenes/{scene + 1}.jpg", UriKind.Relative));
        using var stream = info.Stream;
        var picture = new BitmapImage();
        picture.BeginInit();
        picture.CacheOption = BitmapCacheOption.OnLoad;
        picture.StreamSource = stream;
        picture.EndInit();
        picture.Freeze();
        return picture;
    }

    private static Image Layer()
    {
        var image = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        return image;
    }

    // ---------- Layout ----------

    protected override int VisualChildrenCount => Child == null ? 2 : 3;

    protected override Visual GetVisualChild(int index) => index switch { 0 => _back, 1 => _front, _ => Child! };

    protected override Size MeasureOverride(Size available)
    {
        var overlay = Child;
        if (overlay != null)
        {
            if (!ReferenceEquals(overlay.RenderTransform, _zoom)) overlay.RenderTransform = _zoom;
            overlay.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }
        return new Size(double.IsInfinity(available.Width) ? 0 : available.Width, double.IsInfinity(available.Height) ? 0 : available.Height);
    }

    protected override Size ArrangeOverride(Size size)
    {
        var overlay = Child?.DesiredSize ?? default;
        // If the overlay including margin is larger than the stage, both shrink: the section then shows more of the screen.
        double fit = Math.Min(size.Width / ((overlay.Width + 2 * Gap) * _scale), size.Height / ((overlay.Height + 2 * Gap) * _scale));
        double zoom = Math.Max(Math.Min(Magnify, fit), Math.Max(size.Width / ScreenWidth, size.Height / ScreenHeight));  // never beyond the picture
        double gap = Gap * _scale * zoom, width = overlay.Width * _scale * zoom, height = overlay.Height * _scale * zoom;
        double sceneWidth = ScreenWidth * zoom, sceneHeight = ScreenHeight * zoom;
        bool left = _position.EndsWith("left"), center = _position.EndsWith("center"), bottom = _position.StartsWith("bottom");

        double sceneX = left ? 0 : center ? (size.Width - sceneWidth) / 2 : size.Width - sceneWidth;
        // whole pixels: at normal magnification the picture then appears 1:1 and stays sharp
        var screen = new Rect(Math.Round(sceneX), bottom ? Math.Round(size.Height - sceneHeight) : 0, Math.Round(sceneWidth), Math.Round(sceneHeight));
        foreach (var layer in new[] { _back, _front })
        {
            layer.Measure(screen.Size);
            layer.Arrange(screen);
        }
        if (Child != null)
        {
            _zoom.ScaleX = _zoom.ScaleY = _scale * zoom;
            double x = left ? gap : center ? (size.Width - width) / 2 : size.Width - gap - width;
            double y = bottom ? size.Height - gap - height : gap;
            Child.Arrange(new Rect(new Point(x, y), overlay));
        }
        return size;
    }
}
