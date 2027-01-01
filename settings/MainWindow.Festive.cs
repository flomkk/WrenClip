// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace WrenClip.Settings;

// Festive decoration (Festive.cs, FestiveSky.cs): when it is shown and when it moves, the countdown to the new year, the page "Testing".
// It lies over the views with cards and the settings, never over the player, the editor or an opened screenshot.
public partial class MainWindow
{
    private long _celebrated = -10_000;
    private readonly System.Windows.Threading.DispatcherTimer _nextSecond = new();  // the status timer alone would skip a second now and then

    /// <summary>Once, in the constructor.</summary>
    private void WireFestive()
    {
        Festive.Instance.PropertyChanged += (_, _) =>
        {
            UpdateFestive();
            UpdateCountdown();
        };
        Activated += (_, _) => UpdateFestive();
        Deactivated += (_, _) => UpdateFestive();
        StateChanged += (_, _) => UpdateFestive();
        foreach (var view in new FrameworkElement[] { LibraryView, ScreenshotsView, UploadsView, SettingsRoot, ShotView, DialogHost }) view.IsVisibleChanged += (_, _) => UpdateFestive();
        foreach (var page in new[] { ScreenshotsScroll, UploadsScroll }) page.ScrollChanged += (_, _) => ScrollFestive();
        PreviewMouseDown += (_, _) => Sky.EndMidnight();
        PreviewKeyDown += (_, _) => Sky.EndMidnight();
        _nextSecond.Tick += (_, _) => UpdateCountdown();
        Closed += (_, _) => _nextSecond.Stop();
        CountdownHost.SizeChanged += (_, _) => UpdateCountdown();
        FestiveOn.Checked += OnFestiveSwitch;
        FestiveOn.Unchecked += OnFestiveSwitch;
        FestiveMoves.Checked += OnFestiveSwitch;
        FestiveMoves.Unchecked += OnFestiveSwitch;
        _statusTimer.Tick += (_, _) =>
        {
            Festive.Instance.Refresh();
            UpdateCountdown();
        };
    }

    /// <summary>Visible right away like the accent color, saved with the other settings.</summary>
    private void OnFestiveSwitch(object sender, RoutedEventArgs e)
    {
        FestiveMoves.IsEnabled = FestiveOn.IsChecked == true;
        if (!_loading) ShowFestive();
    }

    private void ShowFestive() => Festive.Instance.Set(FestiveOn.IsChecked == true, FestiveMoves.IsChecked == true);

    private void UpdateFestive()
    {
        bool open = LibraryView.IsVisible || SettingsRoot.IsVisible || UploadsView.IsVisible || (ScreenshotsView.IsVisible && !ShotView.IsVisible);
        Sky.Visibility = open && Festive.Instance.Season != Season.None ? Visibility.Visible : Visibility.Hidden;  // not collapsed: it needs its size for drawing
        Sky.Show(Festive.Instance.Season, Festive.Instance.Moves, open && IsActive && WindowState != WindowState.Minimized && !DialogHost.IsVisible);
        Sky.Hang(SettingsRoot.IsVisible ? SideWidth + 236 * SettingsRoot.LayoutTransform.Value.M11 + 2 : SideWidth);  // width of the page list (style SettingsTabs)
        ScrollFestive();
    }

    /// <summary>The page heading of the settings stays in place, so the trimming does too.</summary>
    private void ScrollFestive() =>
        Sky.Scroll(SettingsRoot.IsVisible ? 0 : UploadsView.IsVisible ? UploadsScroll.VerticalOffset : ScreenshotsView.IsVisible ? ScreenshotsScroll.VerticalOffset : LibraryScroll.VerticalOffset);

    /// <summary>A clip is being saved, by the button or by the hotkey.</summary>
    private void Celebrate()
    {
        if (Environment.TickCount64 - _celebrated < 3000) return;  // the button and the status report the same clip
        _celebrated = Environment.TickCount64;
        Sky.Shed(SaveEdge);
        Sky.LaunchFrom(MeterBar);
    }

    // ------------------------------------------------------------------ countdown in the title bar

    private void UpdateCountdown()
    {
        _nextSecond.Stop();
        if (Festive.Instance.Season != Season.NewYear)
        {
            Countdown.Visibility = Visibility.Collapsed;
            return;
        }
        DateTime now = DateTime.Now;
        int year = now.Month == 1 && now.Day == 1 ? now.Year : now.Year + 1;
        TimeSpan left = new DateTime(year, 1, 1) - now;
        if (left > TimeSpan.Zero && left.TotalDays < 1 && WindowState != WindowState.Minimized)
        {
            _nextSecond.Interval = TimeSpan.FromMilliseconds(left.Milliseconds + 5);
            _nextSecond.Start();
        }
        // From the page "Testing" the decoration may also be on at another time of the year
        string text = left <= TimeSpan.Zero ? L.F("Willkommen in {0}", year)
            : left.TotalDays >= 2 ? L.F("{0} in {1} Tagen und {2} Std.", year, left.Days, left.Hours)
            : left.TotalDays >= 1 ? L.F("{0} in 1 Tag und {1} Std.", year, left.Hours)
            : L.F("{0} in {1}", year, left.ToString(@"hh\:mm\:ss"));
        string brief = left.TotalDays >= 2 ? L.F("{0} in {1} Tagen", year, left.Days) : left.TotalDays >= 1 ? L.F("{0} in 1 Tag", year) : text;
        // Next to the tabs there is not always room for all of it, in a narrow window for none
        double room = CountdownHost.ActualWidth;
        string shown = Room(text) <= room ? text : Room(brief) <= room ? brief : "";
        CountdownText.Text = shown;
        Countdown.Visibility = shown.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (left > TimeSpan.Zero && left <= TimeSpan.FromSeconds(3)) Sky.StartMidnight(year, left.TotalSeconds);

        double Room(string s) => new FormattedText(s, Lang.Culture, FlowDirection.LeftToRight,
            new Typeface(CountdownText.FontFamily, CountdownText.FontStyle, CountdownText.FontWeight, CountdownText.FontStretch), CountdownText.FontSize, Brushes.White, 1).Width + 48;
    }

    // ------------------------------------------------------------------ page "Testing"

    private void OnTestFestive(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized) return;
        Festive.Instance.Test = (TestFestiveBox.SelectedItem as ComboBoxItem)?.Tag switch { "christmas" => Season.Christmas, "newyear" => Season.NewYear, _ => null };
    }

    private void OnTestMidnight(object sender, RoutedEventArgs e)
    {
        Festive.Instance.Set(true, true);  // even if it is switched off; the switches themselves stay as they are
        TestFestiveBox.SelectedIndex = 2;
        Leave(() =>
        {
            ShowView(false);
            Dispatcher.BeginInvoke(() => Sky.StartMidnight(DateTime.Now.Year + 1, 3), System.Windows.Threading.DispatcherPriority.Background);
        });
    }
}
