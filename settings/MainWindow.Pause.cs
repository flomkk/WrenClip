// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Recording page and first setup: the live previews pause as soon as another program is in front. The last image stays, blurred and
// dimmed; the screens are not read at all meanwhile. Recording and Replay run in the core and notice nothing of this.
public partial class MainWindow
{
    // Only when the page opens: the window may just be on its way to the front. A click elsewhere pauses at once
    private readonly DispatcherTimer _pauseDelay = new() { Interval = TimeSpan.FromMilliseconds(400) };
    private bool _sourcePaused, _pauseShown;
    private WindowEntry? _pausedWindow;  // open window whose preview is paused
    private const double PauseBlur = 14;
    internal const double PauseDim = 0.45;

    private void WirePause()
    {
        _pauseDelay.Tick += (_, _) =>
        {
            _pauseDelay.Stop();
            if (!OwnWindowActive()) PausePreview(true);
        };
        // The application's events instead of the window's: the debug log or a file dialog of WrenClip is not "tabbed out"
        EventHandler left = (_, _) =>
        {
            _pauseDelay.Stop();
            PausePreview(true);
        }, back = (_, _) =>
        {
            _pauseDelay.Stop();
            PausePreview(false);
        };
        Application.Current.Deactivated += left;
        Application.Current.Activated += back;
        Closed += (_, _) =>
        {
            _pauseDelay.Stop();
            Application.Current.Deactivated -= left;
            Application.Current.Activated -= back;
        };
    }

    private static bool OwnWindowActive() => Application.Current.Windows.OfType<Window>().Any(w => w.IsActive);

    private void PausePreview(bool on)
    {
        Setup.Pause(on);
        if (_sourcePaused == on) return;
        _sourcePaused = on;
        if (_sourceTimer.IsEnabled) DebugLog.Write("SCREEN", on ? "Preview paused, another program is in front" : "Preview resumed");
        RunScreens();
        if (SrcWindow.IsChecked == true) FillWindowList();
    }

    /// <summary>Brings tiles and notes in line with the state. Only the change itself fades, everything else is set at once.</summary>
    private void ShowPause()
    {
        bool animate = _pauseShown != _sourcePaused && _sourceTimer.IsEnabled;
        _pauseShown = _sourcePaused;
        foreach (var tile in _tiles) Dim(tile, animate);
        if (animate || PauseNote.Opacity is 0 or 1) Fade(PauseNote, _sourcePaused ? 1 : 0, animate);
        WindowPause.Visibility = _sourcePaused && _pausedWindow != null ? Visibility.Visible : Visibility.Collapsed;
        WindowPauseIcon.Source = _pausedWindow?.Icon;
        WindowPauseIcon.Visibility = _pausedWindow?.Icon == null ? Visibility.Collapsed : Visibility.Visible;
        PlacePauseNote();
        PauseNote.Visibility = SrcMonitor.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        UpdatePauseHint();
    }

    /// <summary>On the chosen screen; in the middle of the panel if that one is too small or not connected.</summary>
    private void PlacePauseNote()
    {
        PauseNote.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var need = PauseNote.DesiredSize;
        var tile = _tiles.FirstOrDefault(t => t.Button.IsChecked == true);
        bool fits = tile != null && tile.Button.Width >= need.Width + 24 && tile.Button.Height >= need.Height + 24;
        PauseNote.RenderTransform = !fits ? Transform.Identity : new TranslateTransform(
            Math.Round(Canvas.GetLeft(tile!.Button) + tile.Button.Width / 2 - ScreenMap.ActualWidth / 2),
            Math.Round(Canvas.GetTop(tile.Button) + tile.Button.Height / 2 - ScreenMap.ActualHeight / 2));
    }

    private void Dim(ScreenTile tile, bool animate)
    {
        tile.Button.ApplyTemplate();
        if (tile.Button.Template.FindName("Veil", tile.Button) is not Border veil || tile.Button.Template.FindName("Picture", tile.Button) is not Border picture) return;
        Fade(veil, _sourcePaused ? PauseDim : 0, animate);
        Haze(picture, () => _sourcePaused, animate);
    }

    /// <summary>Blurs the last picture or makes it sharp again. paused is asked again at the end: it may have changed meanwhile.</summary>
    internal static void Haze(Border picture, Func<bool> paused, bool animate, double radius = PauseBlur)
    {
        bool on = paused();
        if (animate && Motion.Enabled)
        {
            var blur = picture.Effect as BlurEffect ?? new BlurEffect { Radius = 0 };
            picture.Effect = blur;
            var glide = new DoubleAnimation(on ? radius : 0, Motion.Fast) { EasingFunction = Motion.Out };
            glide.Completed += (_, _) =>
            {
                if (!paused()) picture.Effect = null;  // the live preview should not pay for an effect
            };
            blur.BeginAnimation(BlurEffect.RadiusProperty, glide);
        }
        else if (animate || !on && picture.Effect is BlurEffect { HasAnimatedProperties: false } || on && picture.Effect == null)
            picture.Effect = on ? new BlurEffect { Radius = radius } : null;
    }

    internal static void Fade(UIElement element, double to, bool animate)
    {
        if (animate && Motion.Enabled) element.BeginAnimation(OpacityProperty, new DoubleAnimation(to, Motion.Fast) { EasingFunction = Motion.Out });
        else if (!animate && element.HasAnimatedProperties && Motion.Enabled) return;  // fade still running towards the same value
        else
        {
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = to;
        }
    }

    /// <summary>Only promises what is really running.</summary>
    private void UpdatePauseHint()
    {
        string text = _status.Recording && _status.Replay ? L.T("Aufnahme und Replay laufen weiter")
            : _status.Recording ? L.T("Aufnahme läuft weiter") : _status.Replay ? L.T("Replay läuft weiter") : "";
        foreach (var hint in new[] { PauseHint, WindowPauseHint })
        {
            hint.Text = text;
            hint.Visibility = text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }
}
