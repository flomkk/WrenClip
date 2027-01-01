// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>Something the library offers: a filter, a transition, an effect.</summary>
internal sealed record EditOffer(string Id, string Name, string Group);

// Left side of the edit view: clips, text, filters, transitions and what else can be put into the video. Each page is built on first
// showing. The tiles show the picture at the playhead, so you see what a filter does to your own clip.
public partial class MainWindow
{
    private const int TileColumns = 4;
    private readonly HashSet<string> _libraryBuilt = [];
    private readonly Dictionary<string, Action> _libraryRefresh = [];  // page -> mark what is in use, renew the pictures
    private HashSet<string>? _favouriteOffers;                         // "filter/cinema"
    private string _libraryPage = "";

    private RadioButton[] LibraryTabList => [LibClips, LibMusic, LibText, LibPictures, LibEffects, LibFilters, LibTransitions];
    private StackPanel[] LibraryPageList => [PageClips, PageMusic, PageText, PagePictures, PageEffects, PageFilters, PageTransitions];

    private void OnLibraryTab(object sender, RoutedEventArgs e)
    {
        if (ExportRoot == null) return;  // the window is still being built
        int at = Array.IndexOf(LibraryTabList, sender);
        for (int i = 0; i < LibraryPageList.Length; i++) LibraryPageList[i].Visibility = i == at ? Visibility.Visible : Visibility.Collapsed;
        ShowLibrary(LibraryTabList[at].Name[3..]);
    }

    private void ShowLibrary(string page)
    {
        _libraryPage = page;
        if (_libraryBuilt.Add(page))
        {
            switch (page)
            {
                case "Clips": BuildClipsPage(); break;
                case "Music": BuildMusicPage(); break;
                case "Text": BuildTextPage(); break;
                case "Pictures": BuildPicturesPage(); break;
                case "Effects": BuildEffectsPage(); break;
                case "Filters": BuildFiltersPage(); break;
                case "Transitions": BuildTransitionsPage(); break;
            }
        }
        RefreshLibrary();
    }

    private void RefreshLibrary()
    {
        if (_edit != null && Editing && _libraryRefresh.TryGetValue(_libraryPage, out var refresh)) refresh();
    }

    private void OnLibraryResize(object sender, DragDeltaEventArgs e)
    {
        EditLibrary.Width = Math.Clamp(EditLibrary.ActualWidth + e.HorizontalChange, 300, 520);
    }

    // ------------------------------------------------------------------ parts of a page

    private StackPanel ChipRow(Panel page, IEnumerable<(string Id, string Name)> chips, Action<string> chosen)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 10, 0, 10) };
        string group = "chip" + Guid.NewGuid().ToString("N");
        foreach (var (id, name) in chips)
        {
            var chip = new RadioButton { GroupName = group, Style = Res("EdChip"), Content = name, Tag = id, IsChecked = row.Children.Count == 0 };
            chip.Checked += (_, _) => chosen(id);
            row.Children.Add(chip);
        }
        page.Children.Add(row);
        return row;
    }

    /// <summary>The rest of a page below the chips; scrolls if it does not fit.</summary>
    private static ScrollViewer Scrolling(FrameworkElement content, FrameworkElement host, double taken)
    {
        var scroll = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false, Content = content };
        void Fit() => scroll.MaxHeight = Math.Max(60, host.ActualHeight - taken);
        host.SizeChanged += (_, _) => Fit();
        scroll.Loaded += (_, _) => Fit();
        return scroll;
    }

    private ToggleButton Tile(string name, FrameworkElement picture, Action click)
    {
        var tile = new ToggleButton { Style = Res("EdTile"), Tag = name, Content = picture };
        System.Windows.Automation.AutomationProperties.SetName(tile, name);
        tile.Click += (_, _) => { click(); RefreshLibrary(); };
        return tile;
    }

    /// <summary>Tiles with chips above: all, favourites and the groups. A right click makes a favourite.</summary>
    private void Catalogue(StackPanel page, string key, EditOffer[] offers, (string Id, string Name)[] groups, Func<EditOffer, EditThumb> picture, Func<EditOffer, bool> used, Func<EditOffer, bool> allowed, Action<EditOffer> apply)
    {
        string filter = "";
        var tiles = new List<(EditOffer Offer, ToggleButton Tile, EditThumb Thumb)>();
        var grid = new UniformGrid { Columns = TileColumns, Margin = new Thickness(2, 2, 4, 0), VerticalAlignment = VerticalAlignment.Top };
        var none = new TextBlock { Style = Res("EdHint"), Text = L.T("Noch kein Favorit. Mach mit der rechten Maustaste etwas zum Favoriten."), Visibility = Visibility.Collapsed, Margin = new Thickness(0, 4, 12, 0) };
        void Show()
        {
            grid.Children.Clear();
            foreach (var t in tiles)
                if (filter.Length == 0 || t.Offer.Group == filter || filter == "favourites" && FavouriteOffers.Contains(key + "/" + t.Offer.Id)) grid.Children.Add(t.Tile);
            none.Visibility = grid.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }
        foreach (var offer in offers)
        {
            var thumb = picture(offer);
            var tile = Tile(offer.Name, thumb, () => apply(offer));
            tile.ContextMenuOpening += (_, _) => tile.ContextMenu = FavouriteMenu(key + "/" + offer.Id, Show);
            tile.ContextMenu = new ContextMenu();
            tiles.Add((offer, tile, thumb));
        }
        ChipRow(page, [("", L.T("Alle")), ("favourites", L.T("Favoriten")), .. groups], id => { filter = id; Show(); });
        var content = new StackPanel();
        content.Children.Add(none);
        content.Children.Add(grid);
        page.Children.Add(Scrolling(content, LibraryPages, 46));
        Show();
        _libraryRefresh[_libraryPage] = () =>
        {
            var (before, now) = (Timeline.PictureBefore(), Timeline.PictureNow());
            foreach (var (offer, tile, thumb) in tiles)
            {
                thumb.Show(before, now);
                tile.IsChecked = used(offer);
                tile.IsEnabled = allowed(offer);
            }
        };
    }

    private ContextMenu FavouriteMenu(string id, Action changed)
    {
        bool on = FavouriteOffers.Contains(id);
        var item = new MenuItem { Header = on ? L.T("Aus den Favoriten entfernen") : L.T("Zu den Favoriten"), Tag = on ? "\uE735" : "\uE734" };
        item.Click += (_, _) =>
        {
            if (!FavouriteOffers.Remove(id)) FavouriteOffers.Add(id);
            Db.Set("editorFavourites", JsonSerializer.Serialize(FavouriteOffers.Order()), durable: false);
            changed();
        };
        var menu = new ContextMenu();
        menu.Items.Add(item);
        return menu;
    }

    private HashSet<string> FavouriteOffers
    {
        get
        {
            if (_favouriteOffers != null) return _favouriteOffers;
            try { _favouriteOffers = Db.Get("editorFavourites") is { } text ? JsonSerializer.Deserialize<HashSet<string>>(text) : null; }
            catch (Exception ex) when (ex is JsonException or DbException) { DebugLog.Write("WARN", "Editor favourites: " + DebugLog.Msg(ex)); }
            return _favouriteOffers ??= [];
        }
    }

    // ------------------------------------------------------------------ clips

    private string _clipFilter = "";

    private void BuildClipsPage()
    {
        var rows = new ItemsControl { Focusable = false, ItemTemplate = (DataTemplate)FindResource("EdClipRow"), ItemsPanel = (ItemsPanelTemplate)FindResource("EdClipRows"), Template = (ControlTemplate)FindResource("EdClipScroll") };
        VirtualizingPanel.SetIsVirtualizing(rows, true);
        VirtualizingPanel.SetVirtualizationMode(rows, VirtualizationMode.Recycling);
        VirtualizingPanel.SetScrollUnit(rows, ScrollUnit.Pixel);
        rows.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, e) =>
        {
            if (e.OriginalSource is not ToggleButton { DataContext: RecordingRow row } tile) return;
            tile.SetCurrentValue(ToggleButton.IsCheckedProperty, row.InEdit);  // the click only asks for it
            AddClip(row.FilePath);
        }));
        rows.ContextMenu = new ContextMenu();
        rows.ContextMenuOpening += (_, e) =>
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is RecordingRow row) rows.ContextMenu = ClipMenu(row);
            else e.Handled = true;
        };
        void Fit() => rows.Height = Math.Max(60, LibraryPages.ActualHeight - 90);
        LibraryPages.SizeChanged += (_, _) => Fit();
        Fit();
        ChipRow(PageClips, [("", L.T("Alle")), ("clips", L.T("Clips")), ("recordings", L.T("Aufnahmen")), ("favourites", L.T("Favoriten"))], id => { _clipFilter = id; RefreshLibrary(); });
        PageClips.Children.Add(rows);
        var fromPc = FxButton(L.T("Datei vom PC hinzufügen"), (_, _) => PickClips());
        fromPc.Margin = new Thickness(2, 10, 4, 0);
        PageClips.Children.Add(fromPc);
        List<RecordingRow> shown = [];
        _libraryRefresh["Clips"] = () =>
        {
            var list = _allRecordings.Where(r => _clipFilter switch { "clips" => r.Kind != "AUFNAHME", "recordings" => r.Kind == "AUFNAHME", "favourites" => r.IsFavorite, _ => true }).OrderByDescending(r => r.Modified).ToList();
            if (!list.SequenceEqual(shown) || rows.ItemsSource == null)
            {
                shown = list;
                rows.ItemsSource = list.Chunk(3).ToList();
            }
            foreach (var r in list) r.InEdit = InVideo(r.FilePath);
        };
    }

    /// <summary>Leaves this video and opens another clip.</summary>
    private void OpenInEditor(RecordingRow row)
    {
        if (_export != null)
        {
            ShowToast(L.T("Während des Exports lässt sich kein anderer Clip öffnen."));
            return;
        }
        if (!LeaveEditor()) return;
        OpenPlayer(row);
        EditToggle.IsChecked = true;
    }

    // ------------------------------------------------------------------ filters, transitions

    private void BuildFiltersPage()
    {
        var looks = EditColor.Looks;
        Catalogue(PageFilters, "filter", [.. looks.Select(l => new EditOffer(l.Id, l.Name, l.Film ? "film" : "colour"))], [("colour", L.T("Farbe")), ("film", L.T("Film"))],
            o => new EditThumb { Look = looks.First(l => l.Id == o.Id).Values },
            o => _edit!.Color.Active && _edit.Color.Look == o.Id, _ => true,
            o =>
            {
                var values = looks.First(l => l.Id == o.Id).Values;
                // a second click takes the filter off again
                Change(p => { if (p.Color.Active && p.Color.Look == o.Id) p.Color.Reset(); else { p.Color.CopyFrom(values); p.Color.Look = o.Id; } return true; });
                TabColor.IsChecked = true;
            });
    }

    private static EditOffer[] TransitionOffers =>
    [
        new("", L.T("Kein"), ""), new("dissolve", L.T("Überblenden"), "simple"), new("dipBlack", L.T("Schwarz"), "simple"), new("dipWhite", L.T("Weiß"), "simple"),
        new("push", L.T("Schieben"), "motion"), new("wipe", L.T("Wischen"), "simple"), new("zoom", L.T("Zoom##Übergang"), "motion"), new("spin", L.T("Drehen"), "motion"),
        new("whip", L.T("Reißschwenk"), "motion"), new("glitch", "Glitch", "motion"), new("circle", L.T("Kreis"), "simple"), new("flash", L.T("Blitz"), "simple"),
        new("blur", L.T("Verwischen"), "simple"), new("stripes", L.T("Streifen"), "motion"),
    ];

    private void BuildTransitionsPage() =>
        Catalogue(PageTransitions, "transition", TransitionOffers, [("simple", L.T("Einfach")), ("motion", L.T("Bewegung"))],
            o => new EditThumb { Transition = o.Id },
            o => (FxSegment?.Transition ?? "") == o.Id, _ => FxSegment != null,
            o =>
            {
                if (FxSegment is { } s) Change(p => { SetTransition(p, s, o.Id); return true; });
                TabPicture.IsChecked = true;
            });
}
