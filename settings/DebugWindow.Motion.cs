// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media.Animation;

namespace WrenClip.Settings;

/// <summary>
/// Motion in the debug window, as in the main window (building blocks in Motion.cs): window and cards fade in on opening,
/// new lines only when few arrive (with many lines per second no motion at all, so the window doesn't slow down),
/// filter and search changes briefly fade the list in. If "Show animations" is off, everything happens at once (Motion.Enabled).
/// </summary>
internal partial class DebugWindow
{
    private const int MaxAnimatedPerFlush = 3;   // more new lines at once: no motion
    private const int MaxAnimatedPerSecond = 12; // more lines per second: no motion
    private long _rateSecond;
    private int _rateCount;

    /// <summary>Once in the constructor.</summary>
    private void WireDebugMotion()
    {
        Motion.WireExtras();
        Motion.FadeOnShow(EmptyText);
        IsVisibleChanged += (_, e) =>
        {
            if ((bool)e.NewValue) AnimateIntro();
        };
    }

    /// <summary>On opening: the content fades in, toolbar, log and key figures rise in a staggered way.</summary>
    private void AnimateIntro()
    {
        if (!Motion.Enabled) return;
        Motion.Enter(Root, 0, 200);
        int delay = 0;
        foreach (UIElement child in LogContent.Children)
        {
            if (child is System.Windows.Controls.Primitives.UniformGrid cells)
            {
                foreach (UIElement cell in cells.Children) { Motion.Enter(cell, 8, 220, 40 + delay); delay += 30; }
            }
            else
            {
                Motion.Enter(child, 8, 220, 40 + delay);
                delay += 40;
            }
        }
    }

    /// <summary>New lines fade in discreetly (and rise slightly, which is also the smooth auto-scroll) – only if there are few.</summary>
    private void AnimateNewRows(int count)
    {
        if (!Motion.Enabled || !IsLoaded || count <= 0) return;
        long second = Environment.TickCount64 / 1000;
        if (second != _rateSecond) { _rateSecond = second; _rateCount = 0; }
        _rateCount += count;
        if (count > MaxAnimatedPerFlush || _rateCount > MaxAnimatedPerSecond) return;
        var fresh = _rows.Skip(Math.Max(0, _rows.Count - count)).ToList();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            foreach (var row in fresh)
                if (LogList.ItemContainerGenerator.ContainerFromItem(row) is UIElement container) Motion.Enter(container, 6, 180);
        });
    }

    /// <summary>Filter, search, clear: the list briefly fades in (without setting the opacity to zero, so typing doesn't flicker).</summary>
    private void AnimateListChange()
    {
        if (!Motion.Enabled || !IsLoaded) return;
        LogList.BeginAnimation(UIElement.OpacityProperty,
            new DoubleAnimation(0.3, 1, TimeSpan.FromMilliseconds(170)) { EasingFunction = Motion.Out, FillBehavior = FillBehavior.Stop });
    }
}
