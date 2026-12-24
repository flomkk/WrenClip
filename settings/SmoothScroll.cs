// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>
/// Smooth scrolling with the mouse wheel, for every scroll area of the program. The wheel only sets a target, the view follows
/// it: off at once, there after about 0.2 s. Turning further moves the target without the motion starting over.
/// </summary>
public static class SmoothScroll
{
    private const double Glide = 0.055;     // time constant in seconds: after three times that, 95 % is done
    private const double PixelsPerLine = 32;  // three lines per notch (Windows default) = 96 px

    private sealed class Run
    {
        public required Func<double> Get;
        public required Action<double> Set;
        public required Func<double> Max;
        public double PixelsPerUnit, Position, Target;
    }

    private static readonly Dictionary<object, Run> Runs = [];
    private static bool _wired;
    private static TimeSpan _last;

    /// <summary>Once at startup.</summary>
    public static void Wire()
    {
        if (_wired) return;
        _wired = true;
        EventManager.RegisterClassHandler(typeof(ScrollViewer), UIElement.MouseWheelEvent, new MouseWheelEventHandler(OnWheel));
    }

    private static void OnWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled || !Motion.Enabled || Keyboard.Modifiers != ModifierKeys.None || sender is not ScrollViewer view) return;
        if (view.TemplatedParent is TextBoxBase || view.ScrollableHeight <= 0) return;
        // lists that count in items instead of pixels keep scrolling the way Windows intends
        if (view.CanContentScroll && ItemsControl.GetItemsOwner(FindPanel(view)) is { } list && VirtualizingPanel.GetScrollUnit(list) == ScrollUnit.Item) return;
        e.Handled = true;
        int lines = SystemParameters.WheelScrollLines;
        double step = lines < 0 ? view.ViewportHeight * 0.9 : Math.Min(lines * PixelsPerLine, view.ViewportHeight * 0.9);
        By(view, -e.Delta / 120.0 * step, () => view.VerticalOffset, view.ScrollToVerticalOffset, () => view.ScrollableHeight);
    }

    private static DependencyObject? FindPanel(DependencyObject root)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            DependencyObject child = VisualTreeHelper.GetChild(root, i);
            if (child is Panel { IsItemsHost: true }) return child;
            if (FindPanel(child) is { } found) return found;
        }
        return null;
    }

    /// <summary>Moves smoothly by delta. Units are free (pixels, seconds), pixelsPerUnit converts them to pixels.</summary>
    public static void By(object key, double delta, Func<double> get, Action<double> set, Func<double> max, double pixelsPerUnit = 1)
    {
        if (!Motion.Enabled)
        {
            set(Math.Clamp(get() + delta, 0, Math.Max(0, max())));
            return;
        }
        if (!Runs.TryGetValue(key, out Run? run))
        {
            double now = get();
            run = new Run { Get = get, Set = set, Max = max, Position = now, Target = now };
            if (Runs.Count == 0)
            {
                _last = TimeSpan.Zero;
                CompositionTarget.Rendering += OnFrame;
            }
            Runs[key] = run;
        }
        else if (Math.Sign(run.Target - run.Position) == -Math.Sign(delta)) run.Target = run.Position;  // change of direction: reverse immediately
        run.PixelsPerUnit = pixelsPerUnit;
        run.Target = Math.Clamp(run.Target + delta, 0, Math.Max(0, max()));
    }

    private static void OnFrame(object? sender, EventArgs e)
    {
        TimeSpan now = ((RenderingEventArgs)e).RenderingTime;
        if (now == _last) return;  // WPF reports some frames twice
        double seconds = _last == TimeSpan.Zero ? 1 / 60.0 : Math.Min(0.05, (now - _last).TotalSeconds);
        _last = now;
        foreach (var (key, run) in Runs.ToArray())
            if (!Step(run, seconds)) Runs.Remove(key);
        if (Runs.Count == 0) CompositionTarget.Rendering -= OnFrame;
    }

    /// <summary>One frame further; false once the target is reached or someone else has moved the view.</summary>
    private static bool Step(Run run, double seconds)
    {
        double actual = run.Get(), max = Math.Max(0, run.Max());
        double drift = (actual - run.Position) * run.PixelsPerUnit;
        if (Math.Abs(drift) > 1.5)
        {
            // small deviation: the list recalculated row heights, the target moves along. Large: scroll bar dragged or jumped to
            if (Math.Abs(drift) > 60 || Mouse.LeftButton == MouseButtonState.Pressed) return false;
            run.Target += actual - run.Position;
            run.Position = actual;
        }
        run.Target = Math.Clamp(run.Target, 0, max);
        run.Position += (run.Target - run.Position) * (1 - Math.Exp(-seconds / Glide));
        bool done = Math.Abs(run.Target - run.Position) * run.PixelsPerUnit < 0.5;
        if (done) run.Position = run.Target;
        // to whole pixels, otherwise text gets blurry on the way
        run.Set(Math.Clamp(Math.Round(run.Position * run.PixelsPerUnit) / run.PixelsPerUnit, 0, max));
        return !done;
    }
}
