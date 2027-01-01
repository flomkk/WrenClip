// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Side bar (views, games, tags, storage), the filters above the gallery and how title bar and filters adapt to the width.
public partial class MainWindow
{
    private const double SideWidth = 236;
    private int _sideVersion;
    private readonly Dictionary<Popup, DateTime> _menuClosed = [];

    /// <summary>Once, in the constructor.</summary>
    private void WireSideBar()
    {
        TitleBar.SizeChanged += (_, _) => LayoutHeader();
        DiskBar.SizeChanged += (_, _) => ShowDisk();
        foreach (var menu in new[] { TagsMenu, ReplayMenu })
        {
            menu.Closed += (_, _) =>
            {
                _menuClosed[menu] = DateTime.UtcNow;
                _cardPressed = false;  // the release after closing is not a click on the tile below
            };
            menu.Child.PreviewKeyDown += (_, e) =>
            {
                if (e.Key != Key.Escape) return;
                e.Handled = true;
                menu.IsOpen = false;
                (menu.PlacementTarget as UIElement)?.Focus();
            };
        }
    }

    /// <summary>Full screen and the setup have the whole window for themselves.</summary>
    private void ShowSideBar() =>
        SideBar.Visibility = _fullscreen || _shotFull || _setupOpen ? Visibility.Collapsed : Visibility.Visible;

    /// <summary>Clips and recordings: views of the same gallery.</summary>
    private void OnNavView(object sender, RoutedEventArgs e)
    {
        if (!IgnoreNav && sender is RadioButton tab) Leave(() => ShowView(false, tab));
    }

    /// <summary>"CLIP", "AUFNAHME" or null = both.</summary>
    private string? WantedKind => NavClips.IsChecked == true ? "CLIP" : NavRecordings.IsChecked == true ? "AUFNAHME"
        : NavFavorites.IsChecked != true ? null : KindBox.SelectedIndex switch { 1 => "CLIP", 2 => "AUFNAHME", _ => null };

    private string ViewName => NavClips.IsChecked == true ? "Clips" : NavRecordings.IsChecked == true ? L.T("Aufnahmen") : NavFavorites.IsChecked == true ? L.T("Favoriten") : L.T("Alle Videos");

    private bool InDateFilter(RecordingRow row)
    {
        DateTime day = row.Modified.Date, today = DateTime.Today;
        return DateBox.SelectedIndex switch
        {
            1 => day == today,
            2 => day == today.AddDays(-1),
            3 => day > today.AddDays(-7),
            4 => day > today.AddDays(-30),
            5 => day <= today.AddDays(-30),
            _ => true,
        };
    }

    private void OnDateFilter(object sender, SelectionChangedEventArgs e) => OnGalleryFilterChanged(sender, e);
    private void OnKindFilter(object sender, SelectionChangedEventArgs e) => OnGalleryFilterChanged(sender, e);
    private void OnSortChanged(object sender, SelectionChangedEventArgs e) => OnGalleryFilterChanged(sender, e);

    // ------------------------------------------------------------------ entries and counts

    /// <summary>Counts of the whole library, independent of search and filters.</summary>
    private void UpdateSideBar()
    {
        NavGallery.Tag = Number(_allRecordings.Count);
        NavClips.Tag = Number(_allRecordings.Count(r => r.Kind == "CLIP"));
        NavRecordings.Tag = Number(_allRecordings.Count(r => r.Kind == "AUFNAHME"));
        NavFavorites.Tag = Number(_allRecordings.Count(r => r.IsFavorite));

        var games = _allRecordings.Where(r => r.Game != null).GroupBy(r => r.Game!).OrderByDescending(g => g.Count()).ThenBy(g => g.Key.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => new SideEntry(g.Key.Key, g.Key.Name, g.Key, null) { Count = Number(g.Count()), On = _gameFilter == g.Key.Key }).ToList();
        SideGamesBox.Visibility = games.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Fill(SideGames, games);
        var counts = _allRecordings.SelectMany(r => r.Tags).GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.Count());
        Fill(SideTags, _tags.All.Select(t => new SideEntry(t.Id, t.Name, null, t) { Count = Number(counts.GetValueOrDefault(t.Id)), On = _tagFilter.Contains(t.Id) }).ToList());

        static string Number(int n) => n.ToString(Lang.Culture);

        static void Fill(ItemsControl list, List<SideEntry> now)
        {
            if (list.ItemsSource is not List<SideEntry> before || before.Count != now.Count || !before.Zip(now).All(p => p.First.Matches(p.Second)))
            {
                list.ItemsSource = now;
                return;
            }
            for (int i = 0; i < now.Count; i++) (before[i].Count, before[i].On) = (now[i].Count, now[i].On);
        }
    }

    /// <summary>The screenshots are only read when their view opens, their number is shown before.</summary>
    private async void CountScreenshots()
    {
        int version = ++_sideVersion;
        try
        {
            int count = await Task.Run(() => ListScreenshots().Count);
            if (version == _sideVersion) NavScreenshots.Tag = count.ToString(Lang.Culture);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            DebugLog.Write("FILE", "Screenshots not counted: " + DebugLog.Msg(ex));
        }
    }

    private void OnSideGame(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SideEntry entry) return;
        InGallery(() => _gameFilter = _gameFilter == entry.Key ? null : entry.Key);
    }

    private void OnSideTag(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not SideEntry entry) return;
        InGallery(() =>
        {
            if (!_tagFilter.Remove(entry.Key)) _tagFilter.Add(entry.Key);
        });
    }

    /// <summary>Games and tags of the side bar lead into the gallery from every view.</summary>
    private void InGallery(Action change)
    {
        bool open = GalleryInFront;
        if (open) Apply();
        else Leave(() =>
        {
            Apply();
            ShowView(false);
        }, UpdateSideBar);

        void Apply()
        {
            change();
            UpdateTagBar();
            ApplyGalleryFilter();
            if (open) Motion.Enter(RecordingList, 6, 180);
        }
    }

    // ------------------------------------------------------------------ storage

    private void ShowDisk()
    {
        if (DialogHost == null) return;
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(EffectiveOutputFolder()));
            if (!string.IsNullOrEmpty(root) && new DriveInfo(root) is { TotalSize: > 0 } drive)
            {
                RecordingsInfo.Text = L.F("{0:0} GB frei", drive.AvailableFreeSpace / (double)(1L << 30));
                DiskFill.Width = DiskBar.ActualWidth * Math.Clamp(1 - drive.AvailableFreeSpace / (double)drive.TotalSize, 0, 1);
                DiskBox.Visibility = Visibility.Visible;
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // e.g. network path
        }
        DiskBox.Visibility = Visibility.Collapsed;
    }

    // ------------------------------------------------------------------ filters above the gallery

    private void OnTagsMenu(object sender, RoutedEventArgs e) => OpenMenu(TagsMenu);

    private void OnReplayMore(object sender, RoutedEventArgs e) => OpenMenu(ReplayMenu);

    /// <summary>The click on its own button has already closed the open menu: do not reopen it right away.</summary>
    private void OpenMenu(Popup menu)
    {
        if (DateTime.UtcNow - _menuClosed.GetValueOrDefault(menu) > TimeSpan.FromMilliseconds(250)) menu.IsOpen = true;
    }

    private void OnReplaySettings(object sender, RoutedEventArgs e)
    {
        ReplayMenu.IsOpen = false;
        Leave(() =>
        {
            Tabs.SelectedItem = ReplayTab;
            ShowView(true);
        });
    }

    /// <summary>A filter that is on shows its choice instead of its name.</summary>
    private void UpdateFilterNames()
    {
        KindBox.Visibility = NavFavorites.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        Show(GameBox, _gameFilter != null, L.T("Spiel"), (GameBox.SelectedItem as GameChoice)?.Name);
        Show(DateBox, DateBox.SelectedIndex > 0, L.T("Datum"), (DateBox.SelectedItem as ComboBoxItem)?.Content as string);
        Show(KindBox, KindBox.SelectedIndex > 0, L.T("Art"), (KindBox.SelectedItem as ComboBoxItem)?.Content as string);
        SortBox.Tag = SortBox.SelectedIndex switch { 1 => L.T("Älteste"), 2 => L.T("Größte"), 3 => L.T("Name"), _ => L.T("Neueste") };
        Side.SetIsActive(TagsButton, _tagFilter.Count > 0);
        TagsButton.Content = _tagFilter.Count == 0 ? "Tags" : _tagFilter.Count == 1 ? _tags.ById(_tagFilter.First())?.Name ?? "Tags" : L.F("{0} Tags", _tagFilter.Count);
        FitListTools();

        static void Show(ComboBox box, bool on, string name, string? chosen)
        {
            Side.SetIsActive(box, on);
            box.Tag = on ? chosen ?? name : name;
        }
    }

    private void OnListToolsSize(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged) FitListTools();
    }

    /// <summary>With little room first the sorting, then the filters shrink to their icons, and finally the search gets shorter.</summary>
    private void FitListTools()
    {
        if (DialogHost == null || ListTools.ActualWidth <= 0 || SearchHost.Parent is not FrameworkElement right) return;
        var free = new Size(double.PositiveInfinity, double.PositiveInfinity);
        for (int step = 0; step <= 3; step++)
        {
            Side.SetCompact(SortBox, step >= 1);
            foreach (var filter in new DependencyObject[] { GameBox, TagsButton, DateBox, KindBox }) Side.SetCompact(filter, step >= 2);
            SearchHost.Width = step >= 3 ? 130 : 176;
            FilterRow.Measure(free);
            right.Measure(free);
            if (FilterRow.DesiredSize.Width + right.DesiredSize.Width + 8 <= ListTools.ActualWidth) break;
        }
        ListTools.InvalidateMeasure();
    }

    // ------------------------------------------------------------------ title bar

    /// <summary>In a narrow window the buffer bar goes first (its numbers are also in the menu beside the switch), then the hotkey.</summary>
    private void LayoutHeader()
    {
        if (DialogHost == null || TitleBar.ActualWidth <= 0 || _setupOpen) return;
        double room = TitleBar.ActualWidth - SideWidth - 3 * 46 - 12;
        bool key = SaveClipKey.Text.Length > 0;
        var free = new Size(double.PositiveInfinity, double.PositiveInfinity);
        for (int step = 0; step <= 2; step++)
        {
            BufferMeter.Visibility = step >= 1 ? Visibility.Collapsed : Visibility.Visible;
            SaveClipKeyRoom.Visibility = key && step < 2 ? Visibility.Visible : Visibility.Collapsed;
            SaveClipChip.Visibility = _status.Running && !_status.Saving ? SaveClipKeyRoom.Visibility : Visibility.Collapsed;
            RecordTools.Measure(free);
            if (RecordTools.DesiredSize.Width <= room) break;
        }
    }
}
