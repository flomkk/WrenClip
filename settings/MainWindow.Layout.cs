// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace WrenClip.Settings;

// Gallery layout (selectable) and scaling along in a large window.
//   standard   = only the clips, day by day
//   highlights = newest clip at full format, next to it the four (two in a narrower window) before it
//   split      = newest clip and the ones before it fixed on the left, clips scroll on the right
public partial class MainWindow
{
    private const double GrowFrom = 1600;        // from this window width on everything scales along continuously
    private const double HeroHeight = 352, ColumnWidth = 300, HeroGap = 14;
    private static readonly Transform SmallPlay = new ScaleTransform(0.68, 0.68);
    private double _zoom = 1;
    private List<RecordingRow> _news = [];       // Highlights: the clips next to the newest one
    private int _newsCount;                      // how many of them fit into the window
    private double _newsText = 1.3;              // size of the text on those tiles
    private DateTime _layoutMenuClosed;

    private string GalleryLayout => _playerState.GalleryLayout is "highlights" or "split" ? _playerState.GalleryLayout : "standard";

    /// <summary>Split, and the header is there (not for favorites and search results).</summary>
    private bool SplitShown => SplitHost.Child != null && HeroRow.Visibility == Visibility.Visible;

    /// <summary>Once, in the constructor.</summary>
    private void WireLayout()
    {
        NewsList.ItemTemplate = RecordingList.ItemTemplate;  // the same tiles as in the list
        foreach (var tile in LayoutTiles)
        {
            tile.IsChecked = (string)tile.Tag == GalleryLayout;
            tile.Checked += (s, _) => ChooseLayout((string)((FrameworkElement)s).Tag);
            tile.PreviewMouseLeftButtonUp += (_, _) => Dispatcher.BeginInvoke(() => LayoutMenu.IsOpen = false);
            tile.PreviewKeyDown += (_, e) =>
            {
                if (e.Key is not (Key.Enter or Key.Space or Key.Escape)) return;
                e.Handled = true;
                LayoutMenu.IsOpen = false;
                LayoutButton.Focus();
            };
        }
        LayoutMenu.Opened += (_, _) => LayoutTiles.First(t => t.IsChecked == true).Focus();
        LayoutMenu.Closed += (_, _) =>
        {
            _cardPressed = false;  // the release after closing is not a click on the tile below
            _layoutMenuClosed = DateTime.UtcNow;
        };
        WirePageHead();
        RecordingList.GotKeyboardFocus += (_, e) => ClearOfListHead(e.NewFocus as FrameworkElement);
        ArrangeHero();
        RootGrid.SizeChanged += (_, _) => UpdateSizes();
        DpiChanged += (_, _) => UpdateCardCache();
        // Next to the centered settings and over the fixed column the mouse wheel still scrolls the page
        RootGrid.MouseWheel += (_, e) =>
        {
            if (e.Handled || TitleBar.IsMouseOver || AppDialog.IsOpen) return;
            var page = SettingsRoot.IsVisible && !SettingsRoot.IsMouseOver ? Tabs.Template.FindName("PageScroll", Tabs) as ScrollViewer
                : LibraryView.IsVisible && SplitHost.IsMouseOver ? LibraryScroll : null;
            if (page == null) return;
            e.Handled = true;
            foreach (var wheel in new[] { PreviewMouseWheelEvent, MouseWheelEvent })
            {
                var again = new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = wheel };
                page.RaiseEvent(again);
                if (again.Handled) return;
            }
        };
    }

    private RadioButton[] LayoutTiles => [LayoutStandard, LayoutHighlights, LayoutSplit];

    private void OnLayoutMenu(object sender, RoutedEventArgs e)
    {
        // The click on the button has already closed the open menu: do not reopen it right away
        if (DateTime.UtcNow - _layoutMenuClosed > TimeSpan.FromMilliseconds(250)) LayoutMenu.IsOpen = true;
    }

    private void ChooseLayout(string layout)
    {
        if (layout == GalleryLayout) return;
        _playerState.GalleryLayout = layout;
        _playerState.Save();
        DebugLog.Write("ACTION", $"Gallery layout: {layout}");
        StopPreview();
        ArrangeHero();
        UpdateSizes();
        ApplyGalleryFilter();
        LibraryScroll.ScrollToTop();
        Motion.Enter(LibraryView, 12, 260);
    }

    /// <summary>Puts the newest clip in its place: above the list or fixed beside it.</summary>
    private void ArrangeHero()
    {
        bool split = GalleryLayout == "split";
        LayoutIcon.Kind = GalleryLayout;
        if (split == (SplitHost.Child != null)) return;
        HeroRow.RowDefinitions.Clear();
        if (split)
        {
            GalleryPage.Children.Remove(HeroRow);
            SplitHost.Child = HeroRow;
            HeroRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            HeroRow.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }
        else
        {
            SplitHost.Child = null;
            GalleryPage.Children.Insert(1, HeroRow);  // below the list header
            HeroRow.Width = HeroCard.Height = NewsBox.Width = double.NaN;
            HeroCard.Visibility = Visibility.Visible;
        }
        HeroRow.Margin = new Thickness(0, 0, 0, split ? 0 : 18);
        _newsCount = -1;
        Grid.SetColumnSpan(HeroCard, split ? 2 : 1);
        Grid.SetColumn(NewsBox, split ? 0 : 1);
        Grid.SetColumnSpan(NewsBox, split ? 2 : 1);
        Grid.SetRow(NewsBox, split ? 1 : 0);
        NewsBox.Margin = split ? new Thickness(0, HeroGap, 0, 0) : new Thickness(HeroGap, 0, 0, 0);
        NewsBox.VerticalAlignment = split ? VerticalAlignment.Top : VerticalAlignment.Stretch;
        // One card at most beside the other: the column is as wide as a tile of the list or a little wider
        if (split) NewsColumns = 1;
        // Beside the large picture the tiles are shrunk, their text is set larger in return. In the column they have their real size
        _newsText = split ? 1 : 1.3;
        NewsList.Resources["CardText"] = new ScaleTransform(_newsText, _newsText);
        HeroPlay.LayoutTransform = Transform.Identity;
        HeroPlay.Visibility = Visibility.Visible;
    }

    private void UpdateSizes()
    {
        double width = RootGrid.ActualWidth, height = RootGrid.ActualHeight;
        if (width <= 0) return;
        // Steps of 1 %: imperceptibly fine, yet dragging the edge does not recompute all fonts at every pixel
        double zoom = Math.Round(Math.Clamp(Math.Min(1 + (width - GrowFrom) / 960 * 0.35, height / 900), 1, 1.6), 2);
        if (zoom != _zoom)
        {
            _zoom = zoom;
            var scale = Scale(zoom);
            foreach (var page in new FrameworkElement[] { GalleryPage, SplitHost, ScreenshotsPage, UploadsPage }) page.LayoutTransform = scale;
            SettingsRoot.LayoutTransform = Scale(1 + (zoom - 1) * 0.6);
            UpdateFestive();
        }
        UpdateCardCache();
        LayoutHero();

        static Transform Scale(double by)
        {
            if (by == 1) return Transform.Identity;
            var scale = new ScaleTransform(by, by);
            scale.Freeze();
            return scale;
        }
    }

    /// <summary>The pre-rendered parts of the cards exactly as fine as they appear on screen.</summary>
    private void UpdateCardCache()
    {
        double fine = _zoom * VisualTreeHelper.GetDpi(this).DpiScaleX;
        if (fine == _cardFine) return;
        _cardFine = fine;
        var cache = new BitmapCache(fine) { SnapsToDevicePixels = true };
        cache.Freeze();
        Resources["CardCache"] = cache;
    }

    private double _cardFine;

    /// <summary>Distributes the clips between header and list. slide: tiles glide into place.</summary>
    private void FillGallery(bool slide)
    {
        var newest = NewestRow();
        bool hero = HeroRow.Visibility == Visibility.Visible;
        bool split = SplitShown;
        SplitHost.Visibility = split ? Visibility.Visible : Visibility.Collapsed;
        GalleryPage.Margin = new Thickness(20, 0, 20, GalleryBottom);
        UpdateListHead();

        // With only a few clips the list below would stay empty: then the space beside it is dropped
        var news = hero && _newsCount > 0 && newest != null && (split || _allRecordings.Count > _newsCount + 1)
            ? _allRecordings.Where(r => r != newest && r.Modified <= newest.Modified).OrderByDescending(r => r.Modified).Take(_newsCount).ToList() : [];
        // Sorted by date, a heading stands above each day
        bool days = SortBox.SelectedIndex <= 1;
        foreach (var row in _viewRows) row.DayShown = days;
        foreach (var row in news) row.DayShown = false;
        foreach (var row in _allRecordings) row.Brief = news.Contains(row);
        RecordingList.Tag = days;
        TileMotion.Sync(NewsList, news, slide);
        _news = news;
        NewsBox.Visibility = news.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

        // Without filter and sorting the same clips would otherwise appear twice
        bool plain = SortBox.SelectedIndex <= 0 && _tagFilter.Count == 0 && _gameFilter == null && DateBox.SelectedIndex <= 0;
        TileMotion.Sync(RecordingList, news.Count > 0 && plain ? _viewRows.Where(r => r != newest && !news.Contains(r)).ToList() : _viewRows, slide);
        LayoutHero();
    }

    private void LayoutHero()
    {
        double inner = (RootGrid.ActualWidth - SideWidth - 40) / _zoom, view = (RootGrid.ActualHeight - TitleBar.ActualHeight) / _zoom;
        if (inner <= 0 || view <= 0 || GalleryLayout == "standard") return;
        if (GalleryLayout == "split")
        {
            double column = Math.Clamp(Math.Round(inner * 0.32), ColumnWidth, 560), clip = Math.Round(column * 9 / 16);
            HeroRow.Width = NewsBox.Width = column;
            HeroRow.Height = NewsBox.Height = double.NaN;
            HeroCard.Height = clip;
            HeroPlay.LayoutTransform = clip < 230 ? SmallPlay : Transform.Identity;  // in a flat picture the icon would otherwise lie on the title
            // Below it as many of the clips before as fit completely
            double tileNow = Math.Max(160, GalleryMetrics.Instance.TileWidth), each = (tileNow * 9 / 16 + 60) * column / tileNow + HeroGap;
            int below = Math.Clamp((int)Math.Floor((view - 32 - clip) / each), 0, 4);
            if (below == _newsCount) return;
            _newsCount = below;
            FillGallery(slide: false);
            return;
        }

        double height = Math.Clamp(Math.Min(HeroHeight + (_zoom - 1) * 250, view * 0.42), HeroHeight, 440);
        int count = 0;
        if (GalleryLayout == "highlights")
        {
            // Height such that the newest clip is 16:9 and the tiles beside it are exactly as tall. If the width is not enough
            // for four, it is two stacked, very narrow none.
            double tile = GalleryMetrics.TileFor(inner + GalleryMetrics.Gap), block = 2 * (tile * 9 / 16 + 60 * 1.3) + GalleryMetrics.GapBelow;
            foreach (int columns in new[] { 2, 1 })
            {
                double ratio = (columns * tile + (columns - 1) * GalleryMetrics.Gap) / block, free = inner - HeroGap;
                double tall = Math.Clamp(free / (16.0 / 9 + ratio), HeroHeight, Math.Max(HeroHeight, view * 0.52));
                if (free - ratio * tall < 1.3 * tall) continue;
                (count, height) = (2 * columns, tall);
                NewsColumns = columns;
                break;
            }
            if (count > 0 && _allRecordings.Count <= count + 1) height = HeroHeight;
        }
        HeroRow.Height = Math.Round(height);
        NewsBox.Height = HeroRow.Height;
        if (count == _newsCount) return;
        _newsCount = count;
        FillGallery(slide: false);
    }

    // ------------------------------------------------------------------ main area and headers that scroll along

    /// <summary>The light area is dropped in full screen (only the picture counts) and in the edit view (the panels lie on the frame).</summary>
    private void UpdateSheet()
    {
        bool flat = _fullscreen || _shotFull || (Editing && PlayerView.Visibility == Visibility.Visible);
        ShowSideBar();
        Sheet.Opacity = flat ? 0 : 1;
        SheetCorners.Visibility = flat ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// The list header (type, tags, sorting) scrolls along until it reaches the top, and stays there. It is only shifted for that,
    /// the layout of the list does not change.
    /// </summary>
    private void UpdateListHead()
    {
        double top = GalleryPage.Margin.Top + VisualTreeHelper.GetOffset(ListHead).Y * _zoom, over = LibraryScroll.VerticalOffset - top;
        bool stuck = over > 0 && ListHead.IsVisible;
        if (stuck)
        {
            if (ListHead.RenderTransform is TranslateTransform { IsFrozen: false } move) move.Y = over / _zoom;
            else ListHead.RenderTransform = new TranslateTransform(0, over / _zoom);
        }
        else if (ListHead.RenderTransform != Transform.Identity) ListHead.RenderTransform = Transform.Identity;
        ListHeadBack.Amount = stuck ? over / 24 : 0;
        ListHeadCorner.Opacity = ListHeadBack.Amount;
        ListHeadCorner.Height = ListHead.ActualHeight * _zoom;
        // The scroll bar then starts below the header
        if (LibraryScroll.Template?.FindName("PART_VerticalScrollBar", LibraryScroll) is FrameworkElement bar)
        {
            double inset = Math.Round(ListHeadCorner.Height * ListHeadBack.Amount);
            if (Math.Abs(bar.Margin.Top - inset) > 0.5) bar.Margin = new Thickness(0, inset, 0, 0);
        }
    }

    /// <summary>Moving up with the arrow keys: the selected card must not lie under the stuck list header.</summary>
    private void ClearOfListHead(FrameworkElement? card)
    {
        if (card == null) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (!card.IsVisible || !LibraryScroll.IsAncestorOf(card)) return;
            double hidden = ListHead.ActualHeight * _zoom + 8 - card.TranslatePoint(new Point(0, 0), LibraryScroll).Y;
            if (ListHeadBack.Amount > 0 && hidden > 0 && KeyboardInUse) LibraryScroll.ScrollToVerticalOffset(LibraryScroll.VerticalOffset - hidden);
        }, System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>The button on the right of the page header moves with its height.</summary>
    private void WirePageHead()
    {
        Tabs.ApplyTemplate();
        if (Tabs.Template.FindName("PageHead", Tabs) is not PageHead head) return;
        void Place() => PageTools.RenderTransform = new TranslateTransform(0, 34 - 22 * head.Amount);
        head.Moved += Place;
        Place();
    }

    private int NewsColumns
    {
        set
        {
            NewsList.ApplyTemplate();
            NewsList.Tag = value;  // the UniformGrid is bound to it
        }
    }
}
