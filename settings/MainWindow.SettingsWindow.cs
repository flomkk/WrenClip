// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace WrenClip.Settings;

// The settings are a window over the current view: gallery, screenshots or uploads stay visible behind it, dimmed
public partial class MainWindow
{
    private const double SettingsWidth = 1020, SettingsTallest = 860;
    private RadioButton? _viewTab;  // what lies behind the settings

    private bool SettingsOpen => SettingsRoot.Visibility == Visibility.Visible;

    /// <summary>The gallery is open and nothing lies in front of it.</summary>
    private bool GalleryInFront => GalleryRoot.Visibility == Visibility.Visible && !SettingsOpen;

    /// <summary>The gallery is on screen without the player in front of it.</summary>
    private bool GalleryFree => LibraryView.IsVisible && PlayerView.Visibility != Visibility.Visible;

    /// <summary>Reports whenever GalleryFree may have changed.</summary>
    private void WatchGallery(Action changed)
    {
        LibraryView.IsVisibleChanged += (_, _) => changed();
        PlayerView.IsVisibleChanged += (_, _) => changed();
    }

    private (string Name, TabItem[] Pages)[] SettingsGroups =>
    [
        (L.T("Aufnehmen"), [RecordingTab, AudioTab, ReplayTab]),
        (L.T("Speichern und teilen"), [StorageTab, ScreenshotsTab, YouTubeTab]),
        (L.T("Im Spiel"), [OverlayTab, HotkeysTab]),
        (L.T("Programm"), [LookTab, AppTab, HelpTab, UpdatesTab]),
    ];

    /// <summary>Once, in the constructor.</summary>
    private void WireSettingsWindow()
    {
        ShowGroups();
        // Not in the preview: open menus, lists and boxes get Esc first
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.Handled || e.IsRepeat || !SettingsOpen || AppDialog.IsOpen || _saving || _loadingScreen.IsOpen) return;
            e.Handled = true;
            Leave(CloseSettings);
        };
        Tabs.SelectionChanged += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, Tabs)) ShowNoticeStage();
        };
        SettingsRoot.IsVisibleChanged += (_, _) => ShowNoticeStage();
    }

    /// <summary>The name of a group stands above its first page that the search has left.</summary>
    private void ShowGroups()
    {
        foreach (var (name, pages) in SettingsGroups)
        {
            var first = pages.FirstOrDefault(p => p.Visibility == Visibility.Visible);
            foreach (var page in pages) TabDot.SetGroup(page, page == first ? name : "");
        }
    }

    /// <summary>Opens over the current view. What is playing there stops.</summary>
    private void OpenSettings()
    {
        bool was = SettingsOpen;
        if (!was)
        {
            CloseShot();
            ShowLibrary();  // End playback and release the file (otherwise WrenClip cannot replace it)
            StopPreview();
            ClearPicks();
            SettingsSearch.Clear();
            SettingsRoot.Visibility = Visibility.Visible;
            Motion.Enter(SettingsRoot, 0, 160);
            Motion.Enter(SettingsBox, 10, 200);
            // Otherwise the keys would still belong to the view behind
            Dispatcher.BeginInvoke(() => { if (SettingsOpen && !SettingsRoot.IsKeyboardFocusWithin) (Tabs.SelectedItem as TabItem)?.Focus(); }, DispatcherPriority.Input);
        }
        ShowUpdateHint();
        DebugLog.Write("VIEW", "Settings");
        if (!was) Dispatcher.BeginInvoke(() => DebugLog.DumpLayout("View Settings", this, 5, 80), DispatcherPriority.ApplicationIdle);
    }

    /// <summary>Back to the view behind it, which has stayed as it was.</summary>
    private void CloseSettings()
    {
        if (!SettingsOpen) return;
        bool keyboard = SettingsRoot.IsKeyboardFocusWithin;
        SettingsRoot.Visibility = Visibility.Collapsed;
        ShowUpdateHint();
        if (keyboard) NavSettings.Focus();
        if (GalleryRoot.Visibility == Visibility.Visible) _ = RefreshRecordingsAsync(slide: false);  // the folder may be a different one now
        else if (UploadsView.Visibility == Visibility.Visible) RefreshUploads();
        else if (ScreenshotsView.Visibility == Visibility.Visible) ShowScreenshots();
        DebugLog.Write("VIEW", (_viewTab ?? NavGallery).Name);
    }

    private void OnCloseSettings(object sender, RoutedEventArgs e) => Leave(CloseSettings);

    private void OnSettingsShade(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        Leave(CloseSettings);
    }

    /// <summary>At the designed size a wide margin around it, in a small window hardly any.</summary>
    private void SizeSettings(double width, double height, double scale)
    {
        width /= scale;
        height /= scale;
        SettingsBox.Width = Math.Min(SettingsWidth, width - 48);
        SettingsBox.Height = Math.Round(Math.Min(Math.Min(SettingsTallest, height * 0.8675), height - 106));  // the buttons of the title bar stay free
    }

    /// <summary>The save bar in the window ends this far above the edge of the main window.</summary>
    private double SaveBarBottom => Math.Max(24, (RootGrid.ActualHeight - SettingsBox.ActualHeight * SettingsBox.LayoutTransform.Value.M22) / 2 + 92);

    private ImageBrush? _noticePicture;

    /// <summary>Page "App behavior": the sample notification over a game picture, loaded small and only with the page.</summary>
    private void ShowNoticeStage()
    {
        if (!SettingsRoot.IsVisible || !ReferenceEquals(Tabs.SelectedItem, AppTab)) return;
        NoticeSample.Text = "Call of Duty, " + (_replaySeconds == 60 ? L.T("letzte Minute") : L.F("letzte {0}", SpanText(_replaySeconds)));
        if (_noticePicture != null) return;
        try
        {
            using var stream = Application.GetResourceStream(new Uri("OverlayScenes/5.jpg", UriKind.Relative)).Stream;
            var picture = new BitmapImage();
            picture.BeginInit();
            picture.CacheOption = BitmapCacheOption.OnLoad;
            picture.DecodePixelWidth = 1200;
            picture.StreamSource = stream;
            picture.EndInit();
            picture.Freeze();
            NoticeStage.Background = _noticePicture = new ImageBrush(picture) { Stretch = Stretch.UniformToFill, AlignmentY = AlignmentY.Center };
        }
        catch (Exception ex)
        {
            DebugLog.Write("ERROR", "Picture of the sample notification could not be loaded: " + DebugLog.Msg(ex));  // the dark area remains
        }
    }
}
