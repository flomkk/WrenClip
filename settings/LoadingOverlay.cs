// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;

namespace WrenClip.Settings;

/// <summary>
/// Loading screen over the program: dimmed area with a loading ring, the current step and progress in steps.
/// From Open() on the area catches all mouse clicks; the main window blocks the keys as long as IsOpen holds. It only becomes
/// visible after a short time and then stays for a minimum duration: that way nothing flashes on fast loads.
/// </summary>
public sealed class LoadingOverlay : Grid
{
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(150), MinimumTime = TimeSpan.FromMilliseconds(500);

    private readonly TextBlock _step = new() { FontSize = 18, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center };
    private readonly TextBlock _detail = new() { FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 6, 0, 0) };
    private readonly TextBlock _hint = new() { FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 0) };
    private readonly StackPanel _bars = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 18, 0, 0) };
    private readonly RotateTransform _turn = new();
    private readonly Grid _content = new() { Opacity = 0, Background = new SolidColorBrush(Color.FromArgb(0xD9, 0x10, 0x10, 0x12)) };
    private int _run;  // invalidates older calls that are still waiting
    private bool _shown;
    private DateTime _shownAt;
    private Action? _cancel;

    private static TimeSpan Fade => TimeSpan.FromMilliseconds(SystemParameters.ClientAreaAnimation ? 160 : 0);

    /// <summary>Blocked, even if the area cannot be seen yet.</summary>
    public bool IsOpen { get; private set; }

    public LoadingOverlay()
    {
        Visibility = Visibility.Collapsed;
        Background = Brushes.Transparent;  // catches the mouse even before fading in
        Cursor = Cursors.Wait;
        Children.Add(_content);

        var ring = new Grid { Width = 72, Height = 72, Margin = new Thickness(0, 0, 0, 22) };
        ring.Children.Add(new Ellipse { Stroke = new SolidColorBrush(Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF)), StrokeThickness = 4 });
        var arc = new Path
        {
            Data = Geometry.Parse("M36,2 A34,34 0 0 1 70,36"),  // Quarter circle on the track
            StrokeThickness = 4,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            RenderTransform = _turn,
            RenderTransformOrigin = new Point(0.5, 0.5),
        };
        arc.SetResourceReference(Shape.StrokeProperty, "AccentBrush");
        ring.Children.Add(arc);

        var stack = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, MaxWidth = 560, Margin = new Thickness(24) };
        foreach (UIElement part in new UIElement[] { ring, _step, _detail, _bars, _hint }) stack.Children.Add(part);
        _content.Children.Add(stack);
        _step.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        _detail.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        _step.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
        _hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        AutomationProperties.SetLiveSetting(_step, AutomationLiveSetting.Polite);
    }

    /// <summary>Blocks immediately and fades in after a short time. "cancel" runs on Esc; without it there is no way to cancel.</summary>
    public async void Open(string text, string detail = "", int steps = 0, Action? cancel = null)
    {
        int run = ++_run;
        IsOpen = true;
        _cancel = cancel;
        _detail.Text = detail;
        _detail.Visibility = detail.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _hint.Text = cancel != null ? L.T("Esc bricht ab") : "";
        _hint.Visibility = cancel != null ? Visibility.Visible : Visibility.Collapsed;
        _bars.Children.Clear();
        for (int i = 0; i < steps; i++) _bars.Children.Add(new Border { Width = 34, Height = 4, CornerRadius = new CornerRadius(2), Margin = new Thickness(3, 0, 3, 0) });
        Step(text, 0);
        Visibility = Visibility.Visible;
        IsHitTestVisible = true;
        if (_shown)  // reopened right away, before the old area was gone
        {
            _content.BeginAnimation(OpacityProperty, new DoubleAnimation(1, Fade));
            return;
        }
        await Task.Delay(Delay);
        if (run != _run || !IsOpen) return;
        _shown = true;
        _shownAt = DateTime.UtcNow;
        _content.BeginAnimation(OpacityProperty, new DoubleAnimation(1, Fade));
        _turn.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(0.95)) { RepeatBehavior = RepeatBehavior.Forever });
    }

    /// <summary>Next step; index counts from 0.</summary>
    public void Step(string text, int index)
    {
        _step.Text = text;
        for (int i = 0; i < _bars.Children.Count; i++)
            ((Border)_bars.Children[i]).SetResourceReference(Border.BackgroundProperty, i <= index ? "AccentBrush" : "SurfaceRaisedBrush");
    }

    /// <summary>Waits out the minimum duration, releases the program and fades out. On a cancel (immediately) right away.</summary>
    public async Task CloseAsync(bool immediately = false)
    {
        if (!IsOpen) return;
        int run = _run;
        if (_shown && !immediately && MinimumTime - (DateTime.UtcNow - _shownAt) is { Ticks: > 0 } rest)
        {
            await Task.Delay(rest);
            if (run != _run || !IsOpen) return;
        }
        run = ++_run;
        IsOpen = false;
        _cancel = null;
        if (_shown)
        {
            IsHitTestVisible = false;
            _content.BeginAnimation(OpacityProperty, new DoubleAnimation(0, Fade));
            await Task.Delay(Fade);
            if (run != _run) return;  // reopened in the meantime
        }
        _shown = false;
        _content.BeginAnimation(OpacityProperty, null);
        _turn.BeginAnimation(RotateTransform.AngleProperty, null);  // does not keep spinning invisibly
        Visibility = Visibility.Collapsed;
    }

    /// <summary>All keys are blocked; Esc cancels, Alt+F4 still closes the program.</summary>
    public void HandleKey(KeyEventArgs e)
    {
        if (e.Key == Key.System && e.SystemKey == Key.F4) return;
        e.Handled = true;
        if (e.Key == Key.Escape && !e.IsRepeat) _cancel?.Invoke();
    }
}
