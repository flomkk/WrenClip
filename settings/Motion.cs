// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace WrenClip.Settings;

/// <summary>
/// Small, short motions (120–250 ms, easing out softly) for the whole UI.
/// Principles: input stays possible immediately (nothing blocks), no endless loops or timers ever run,
/// and if "Show animations" is off in Windows (SystemParameters.ClientAreaAnimation), nothing happens at all, or everything at once.
/// The methods here change opacity and RenderTransform only briefly; afterwards both are back at their normal value.
/// </summary>
public static class Motion
{
    /// <summary>Animations wanted? (Windows setting)</summary>
    public static bool Enabled => !Disabled && SystemParameters.ClientAreaAnimation;

    /// <summary>For tests only: switches off all motion like turning off "Show animations".</summary>
    internal static bool Disabled { get; set; }

    private static Duration Ms(int ms) => new(Enabled ? TimeSpan.FromMilliseconds(ms) : TimeSpan.Zero);

    // For XAML (Duration="{x:Static local:Motion.Fast}"): zero when animations are off, so immediately
    public static Duration Fast => Ms(130);
    public static Duration Normal => Ms(180);
    public static Duration Slow => Ms(240);

    public static readonly IEasingFunction Out = Frozen(new CubicEase { EasingMode = EasingMode.EaseOut });
    public static readonly IEasingFunction In = Frozen(new CubicEase { EasingMode = EasingMode.EaseIn });
    public static readonly IEasingFunction OutStrong = Frozen(new QuinticEase { EasingMode = EasingMode.EaseOut });

    private static T Frozen<T>(T freezable) where T : Freezable
    {
        freezable.Freeze();
        return freezable;
    }

    // Running motion per element: number to detect outdated Completed events
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UIElement, object[]> Running = new();

    private static int NextRun(UIElement element)
    {
        object[] box = Running.GetValue(element, _ => new object[] { 0 });
        int next = (int)box[0] + 1;
        box[0] = next;
        return next;
    }

    private static bool IsCurrent(UIElement element, int run) => Running.TryGetValue(element, out var box) && (int)box[0] == run;

    /// <summary>
    /// Fades in an element and lets it glide up by <paramref name="rise"/> pixels. The element should have opacity 1
    /// and no RenderTransform of its own (otherwise the glide is skipped). <paramref name="delayMs"/>: delay for staggered lists.
    /// </summary>
    public static void Enter(UIElement? element, double rise = 10, int ms = 220, int delayMs = 0)
    {
        if (element == null || !Enabled) return;
        int run = NextRun(element);
        TranslateTransform? slide = null;
        if (rise != 0 && (element.RenderTransform is null || element.RenderTransform == Transform.Identity || element.RenderTransform is TranslateTransform { IsFrozen: false }))
        {
            slide = new TranslateTransform(0, rise);
            element.RenderTransform = slide;
        }
        var time = TimeSpan.FromMilliseconds(ms);
        var begin = TimeSpan.FromMilliseconds(delayMs);
        var fade = new DoubleAnimation(0, 1, time) { BeginTime = begin, EasingFunction = Out, FillBehavior = FillBehavior.HoldEnd };
        fade.Completed += (_, _) =>
        {
            if (!IsCurrent(element, run)) return;
            element.Opacity = 1;                        // commit the end value first, then release the animation: no flash
            element.BeginAnimation(UIElement.OpacityProperty, null);
            if (slide != null && ReferenceEquals(element.RenderTransform, slide)) element.ClearValue(UIElement.RenderTransformProperty);
        };
        element.Opacity = 0;  // Base value for the time before the start (delay)
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        slide?.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(rise, 0, time) { BeginTime = begin, EasingFunction = OutStrong, FillBehavior = FillBehavior.Stop });
    }

    /// <summary>The element is already at its new place and glides there from the old position (offset dx, dy).</summary>
    public static void Slide(UIElement element, double dx, double dy, int ms = 260)
    {
        if (!Enabled) return;
        int run = NextRun(element);
        var move = new TranslateTransform();
        element.RenderTransform = move;
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Opacity = 1;  // if it was still fading in, it is there now
        var time = TimeSpan.FromMilliseconds(ms);
        var x = new DoubleAnimation(dx, 0, time) { EasingFunction = Out };
        x.Completed += (_, _) =>
        {
            if (IsCurrent(element, run) && ReferenceEquals(element.RenderTransform, move)) element.ClearValue(UIElement.RenderTransformProperty);
        };
        move.BeginAnimation(TranslateTransform.XProperty, x);
        move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(dy, 0, time) { EasingFunction = Out });
    }

    /// <summary>Short fade-out before the element disappears.</summary>
    public static async Task LeaveAsync(UIElement element, int ms = 110)
    {
        if (!Enabled) return;
        NextRun(element);
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(ms)));
        await Task.Delay(ms);
    }

    /// <summary>
    /// Bars and notifications at the bottom edge: slides in by distance from below. The motion only starts once the element has finished
    /// drawing; otherwise it would be half over at the first frame and it would look as if it jumped in.
    /// </summary>
    public static void RiseIn(FrameworkElement element, double distance, int ms = 340)
    {
        int run = NextRun(element);
        element.BeginAnimation(UIElement.OpacityProperty, null);
        element.Visibility = Visibility.Visible;
        element.Opacity = 1;
        element.ClearValue(UIElement.RenderTransformProperty);
        if (!Enabled) return;
        var move = new TranslateTransform(0, distance);
        element.RenderTransform = move;
        element.Opacity = 0;
        element.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            if (!IsCurrent(element, run)) return;
            var rise = new DoubleAnimation(distance, 0, TimeSpan.FromMilliseconds(ms)) { EasingFunction = OutStrong };
            rise.Completed += (_, _) =>
            {
                if (!IsCurrent(element, run)) return;
                element.Opacity = 1;
                element.BeginAnimation(UIElement.OpacityProperty, null);
                element.ClearValue(UIElement.RenderTransformProperty);
            };
            element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ms / 2)));
            move.BeginAnimation(TranslateTransform.YProperty, rise);
        });
    }

    /// <summary>Counterpart to RiseIn: slides out downwards and is Collapsed afterwards.</summary>
    public static void SinkOut(FrameworkElement element, double distance, int ms = 200)
    {
        int run = NextRun(element);
        if (!Enabled || !element.IsVisible)
        {
            element.Visibility = Visibility.Collapsed;
            return;
        }
        var move = element.RenderTransform is TranslateTransform { IsFrozen: false } now ? now : new TranslateTransform();
        element.RenderTransform = move;
        var sink = new DoubleAnimation(distance, TimeSpan.FromMilliseconds(ms)) { EasingFunction = In };
        sink.Completed += (_, _) =>
        {
            if (!IsCurrent(element, run)) return;  // it came back meanwhile
            element.Visibility = Visibility.Collapsed;
            element.BeginAnimation(UIElement.OpacityProperty, null);
            element.ClearValue(UIElement.RenderTransformProperty);
        };
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, TimeSpan.FromMilliseconds(ms)) { EasingFunction = In });
        move.BeginAnimation(TranslateTransform.YProperty, sink);
    }

    /// <summary>Menus, dropdown lists, dialog cards: short fade-in with a slight scale-up (from <paramref name="from"/> to 1).</summary>
    public static void Pop(UIElement? element, double from = 0.97, int ms = 150)
    {
        if (element == null || !Enabled) return;
        int run = NextRun(element);
        var scale = new ScaleTransform(from, from);
        bool own = element.RenderTransform is null || element.RenderTransform == Transform.Identity;
        if (own)
        {
            element.RenderTransform = scale;
            if (element.RenderTransformOrigin == default) element.RenderTransformOrigin = new Point(0.5, 0.5);
        }
        var time = TimeSpan.FromMilliseconds(ms);
        var fade = new DoubleAnimation(0, 1, time) { EasingFunction = Out, FillBehavior = FillBehavior.Stop };
        fade.Completed += (_, _) =>
        {
            if (!IsCurrent(element, run)) return;
            if (own && ReferenceEquals(element.RenderTransform, scale)) element.ClearValue(UIElement.RenderTransformProperty);
        };
        element.BeginAnimation(UIElement.OpacityProperty, fade);
        if (own)
        {
            var grow = new DoubleAnimation(from, 1, time) { EasingFunction = OutStrong, FillBehavior = FillBehavior.Stop };
            scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
            scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow);
        }
    }

    /// <summary>
    /// Lets a bar (underline, selection pill) glide from the previous tab to the new one: the bar is at its final place from the start
    /// and only visually starts at the old position (RenderTransform), so the end position is always the real layout.
    /// </summary>
    /// <param name="bar">bar in the new tab</param>
    /// <param name="from">old tab</param>
    /// <param name="to">new tab</param>
    /// <param name="space">reference element for the positions</param>
    /// <param name="horizontal">true: horizontal (main tabs, with width adjustment), false: vertical (sidebar)</param>
    /// <param name="inset">spacing of the bar left+right or top+bottom to the tab (for the width adjustment)</param>
    public static void Glide(FrameworkElement? bar, FrameworkElement from, FrameworkElement to, Visual space, bool horizontal, double inset = 0, int ms = 260, FrameworkElement? colorTarget = null, DependencyProperty? colorProp = null)
    {
        if (bar == null || !Enabled) return;
        try
        {
            if (!from.IsVisible || !to.IsVisible || from.ActualWidth <= 0 || to.ActualWidth <= 0) return;
            Point a = from.TransformToAncestor(space).Transform(new Point(0, 0));
            Point b = to.TransformToAncestor(space).Transform(new Point(0, 0));
            double dx = horizontal ? a.X - b.X : 0, dy = horizontal ? 0 : a.Y - b.Y;
            double scale = horizontal ? Math.Max(0.1, (from.ActualWidth - inset) / Math.Max(1, to.ActualWidth - inset)) : 1;
            if (Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5 && Math.Abs(scale - 1) < 0.01) return;
            int run = NextRun(bar);
            var move = new TranslateTransform(dx, dy);
            var stretch = new ScaleTransform(scale, 1);
            var group = new TransformGroup();
            group.Children.Add(stretch);
            group.Children.Add(move);
            bar.RenderTransformOrigin = new Point(0, 0.5);
            bar.RenderTransform = group;
            var time = TimeSpan.FromMilliseconds(ms);
            move.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(dx, 0, time) { EasingFunction = OutStrong, FillBehavior = FillBehavior.Stop });
            move.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(dy, 0, time) { EasingFunction = OutStrong, FillBehavior = FillBehavior.Stop });
            stretch.BeginAnimation(ScaleTransform.ScaleXProperty, new DoubleAnimation(scale, 1, time) { EasingFunction = OutStrong, FillBehavior = FillBehavior.Stop });
            // Text/icon color: keep the old color briefly until the gliding pill is almost there (the end color is already set by trigger)
            if (colorTarget != null && colorProp != null && Application.Current.TryFindResource("MutedBrush") is Brush muted)
            {
                var keys = new ObjectAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(70), FillBehavior = FillBehavior.Stop };
                keys.KeyFrames.Add(new DiscreteObjectKeyFrame(muted, TimeSpan.Zero));
                colorTarget.BeginAnimation(colorProp, keys);
            }
            // Cleanup after the end: an additional animation without effect serves as a timer
            var cleanup = new DoubleAnimation(1, 1, time) { FillBehavior = FillBehavior.Stop };
            cleanup.Completed += (_, _) =>
            {
                if (IsCurrent(bar, run) && ReferenceEquals(bar.RenderTransform, group)) bar.ClearValue(UIElement.RenderTransformProperty);
            };
            stretch.BeginAnimation(ScaleTransform.ScaleYProperty, cleanup);
        }
        catch (InvalidOperationException)
        {
            // Tabs not (or no longer) in the same visual tree: then without the glide
        }
    }

    // ---------- segment selection (style Seg): yellow pill glides to the clicked option ----------
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<DependencyObject, RadioButton[]> LastSeg = new();
    private static bool _segWired;

    /// <summary>Once at startup: remembers the last selected option per group and lets the pill glide from there.</summary>
    public static void WireSegments()
    {
        if (_segWired) return;
        _segWired = true;
        // Remember the deselected option (it reports before the newly selected one)
        EventManager.RegisterClassHandler(typeof(RadioButton), System.Windows.Controls.Primitives.ToggleButton.UncheckedEvent, new RoutedEventHandler((s, _) =>
        {
            if (s is RadioButton old && VisualTreeHelper.GetParent(old) is Panel panel && old.Template?.FindName("Sel", old) != null) LastSeg.GetValue(panel, _ => new RadioButton[1])[0] = old;
        }));
        EventManager.RegisterClassHandler(typeof(RadioButton), System.Windows.Controls.Primitives.ToggleButton.CheckedEvent, new RoutedEventHandler((s, _) =>
        {
            if (s is not RadioButton now || VisualTreeHelper.GetParent(now) is not Panel panel) return;
            if (now.Template?.FindName("Sel", now) is not FrameworkElement sel) return;  // only radios in style Seg
            var box = LastSeg.GetValue(panel, _ => new RadioButton[1]);
            var previous = box[0];
            box[0] = null!;
            if (previous == null || ReferenceEquals(previous, now) || !Enabled) return;
            Glide(sel, previous, now, panel, true, 0, 200, now, Control.ForegroundProperty);
        }));
    }

    // ---------- little things: tooltips, empty states, star, colors, ring ----------
    private static bool _extrasWired;

    /// <summary>Once at startup: tooltips fade in briefly (the look stays up to the style).</summary>
    public static void WireExtras()
    {
        if (_extrasWired) return;
        _extrasWired = true;
        SmoothScroll.Wire();
        // The finger only where a click does something: not on what is already chosen. A pointer set on the element itself stays.
        var chosen = new QueryCursorEventHandler((s, e) =>
        {
            if (s is not (RadioButton { IsChecked: true } or ListBoxItem { IsSelected: true } and not ComboBoxItem)) return;
            if (((DependencyObject)s).ReadLocalValue(FrameworkElement.CursorProperty) != DependencyProperty.UnsetValue) return;
            e.Cursor = Cursors.Arrow;
            e.Handled = true;
        });
        EventManager.RegisterClassHandler(typeof(RadioButton), Mouse.QueryCursorEvent, chosen);
        EventManager.RegisterClassHandler(typeof(ListBoxItem), Mouse.QueryCursorEvent, chosen);
        EventManager.RegisterClassHandler(typeof(ToolTip), System.Windows.Controls.ToolTip.OpenedEvent, new RoutedEventHandler((s, _) =>
        {
            if (!Enabled || s is not ToolTip tip) return;
            tip.ApplyTemplate();
            if (VisualTreeHelper.GetChildrenCount(tip) > 0 && VisualTreeHelper.GetChild(tip, 0) is UIElement root) Enter(root, 4, 140);
        }));
    }

    /// <summary>Fade in briefly when becoming visible (empty states, hints).</summary>
    public static void FadeOnShow(params FrameworkElement[] elements)
    {
        foreach (var element in elements)
            element.IsVisibleChanged += (s, e) => { if ((bool)e.NewValue) Enter((UIElement)s, 8, 220); };
    }

    /// <summary>Small pop (favorite star): grows with a slight overshoot from 60 % to 100 %.</summary>
    public static void Bump(FrameworkElement? element)
    {
        if (element == null || !Enabled) return;
        int run = NextRun(element);
        var scale = new ScaleTransform(0.6, 0.6);
        element.RenderTransformOrigin = new Point(0.5, 0.5);
        element.RenderTransform = scale;
        var grow = new DoubleAnimation(0.6, 1, TimeSpan.FromMilliseconds(260)) { EasingFunction = new BackEase { EasingMode = EasingMode.EaseOut, Amplitude = 0.7 }, FillBehavior = FillBehavior.Stop };
        grow.Completed += (_, _) => { if (IsCurrent(element, run) && ReferenceEquals(element.RenderTransform, scale)) element.ClearValue(UIElement.RenderTransformProperty); };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, grow);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, grow.Clone());
    }

    /// <summary>Softly change the color of an own (not frozen) brush; immediately without animations.</summary>
    public static void SetColor(SolidColorBrush brush, Color color)
    {
        if (!Enabled)
        {
            brush.BeginAnimation(SolidColorBrush.ColorProperty, null);
            brush.Color = color;
            return;
        }
        brush.BeginAnimation(SolidColorBrush.ColorProperty, new ColorAnimation(color, TimeSpan.FromMilliseconds(250)) { EasingFunction = OutStrong });
    }

    /// <summary>Returns the brush of the property; if it is not one that can be animated, a new one is set.</summary>
    public static SolidColorBrush OwnBrush(DependencyObject target, DependencyProperty property, Color initial)
    {
        if (target.GetValue(property) is SolidColorBrush { IsFrozen: false } own) return own;
        var brush = new SolidColorBrush(initial);
        target.SetValue(property, brush);
        return brush;
    }

    /// <summary>Lets a numeric value (e.g. the fill level of the time ruler) glide to the new value.</summary>
    public static void SetValue(UIElement element, DependencyProperty property, double value, bool animate)
    {
        if (!Enabled || !animate)
        {
            element.BeginAnimation(property, null);
            element.SetValue(property, value);
            return;
        }
        element.BeginAnimation(property, new DoubleAnimation(value, TimeSpan.FromMilliseconds(600)) { EasingFunction = OutStrong });
    }

    // ---------- staggered fade-in of the gallery tiles ----------
    private static long _staggerUntil;
    private static int _staggerIndex;
    private static long _lastTile;
    private const int StaggerTiles = 12;

    /// <summary>The next tiles (within about 1.5 s) fade in staggered, at most the first twelve.</summary>
    public static void ArmStagger()
    {
        _staggerUntil = Environment.TickCount64 + 1500;
        _staggerIndex = 0;
    }

    /// <summary>For a freshly created tile: delay in ms, or -1 = do not animate.</summary>
    public static int NextStaggerDelay()
    {
        long now = Environment.TickCount64;
        if (!Enabled || now > _staggerUntil) return -1;
        if (now - _lastTile > 150) _staggerIndex = 0;  // new batch of tiles (e.g. list built twice): start over
        _lastTile = now;
        return _staggerIndex >= StaggerTiles ? -1 : 25 * _staggerIndex++;
    }

    // ---------- attached property: pop-in for popup contents (context menus, dropdown lists) ----------
    public static readonly DependencyProperty PopInProperty = DependencyProperty.RegisterAttached(
        "PopIn", typeof(bool), typeof(Motion), new PropertyMetadata(false, OnPopInChanged));

    public static bool GetPopIn(DependencyObject d) => (bool)d.GetValue(PopInProperty);
    public static void SetPopIn(DependencyObject d, bool value) => d.SetValue(PopInProperty, value);

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UIElement, object> PopPending = new();

    private static void OnPopInChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement element) return;
        element.IsVisibleChanged -= OnPopVisible;
        element.Loaded -= OnPopLoaded;
        if (!(bool)e.NewValue) return;
        element.IsVisibleChanged += OnPopVisible;
        element.Loaded += OnPopLoaded;  // on the very first opening some popup content only reports via Loaded
    }

    private static void OnPopLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is UIElement element && element.IsVisible) StartPop(element);
    }

    private static void OnPopVisible(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (sender is UIElement element && (bool)e.NewValue) StartPop(element);
    }

    private static void StartPop(UIElement element)
    {
        if (!Enabled || PopPending.TryGetValue(element, out _)) return;
        // The popup needs a moment to build; if the animation started right away, it would be half over before the first frame appears.
        // So: keep it invisible now and only start the motion once the popup has finished drawing.
        PopPending.Add(element, element);
        element.Opacity = 0;
        element.Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            PopPending.Remove(element);
            element.Opacity = 1;
            if (element.IsVisible) Pop(element, 0.97, 150);
        });
    }
}
