// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Own tags: popup for assigning and managing, filter row of the gallery, display in the player. Data: Tags.cs
public partial class MainWindow
{
    private readonly TagStore _tags = new(Library);
    private readonly HashSet<string> _tagFilter = new();  // IDs; all must match
    private Popup? _tagPopup;
    private bool _tagBarExpanded;
    private readonly HashSet<string> _chipsShown = new();  // Chips that have been in the filter row before (only new ones fade in)
    private string _tagBarKey = "";  // State the filter row was built with
    private bool _cardPressed;       // Mouse button was pressed in the gallery (and not to close the popup)
    private bool _tagsDirty;         // changed in the player: filter the gallery again when going back

    /// <summary>While the popup is open, the keys belong to it (otherwise Esc would also close the player right away).</summary>
    private bool TagPickerOpen => _tagPopup?.IsOpen == true;

    /// <summary>Once at startup.</summary>
    private void WireTags()
    {
        _tags.IsPresent = path => _allRecordings.Any(r => string.Equals(r.FilePath, path, StringComparison.OrdinalIgnoreCase));
        LibraryView.PreviewMouseLeftButtonDown += (_, _) => _cardPressed = true;
        ScreenshotsView.PreviewMouseLeftButtonDown += (_, _) => _cardPressed = true;
        // Consumed after release: otherwise a click that only closes a context menu opens the tile below
        ScreenshotsView.AddHandler(UIElement.MouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) => _cardPressed = false), true);
        LibraryView.AddHandler(UIElement.MouseLeftButtonUpEvent, new MouseButtonEventHandler((_, _) => _cardPressed = false), true);
        WatchGallery(() =>
        {
            if (!GalleryFree || !_tagsDirty) return;
            _tagsDirty = false;
            Dispatcher.BeginInvoke(ApplyGalleryFilter);
        });
        TagFilters.ShowHidden = hidden => _moreTags.Content = _tagBarExpanded ? L.T("Weniger anzeigen") : L.F("+{0} weitere", hidden);
        // Every opened clip (previous/next too) sets the title: then show the chips of the new clip
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TextBlock.TextProperty, typeof(TextBlock)).AddValueChanged(NowPlayingTitle, (_, _) => UpdatePlayerTags());
        _moreTags.Click += (_, _) =>
        {
            _tagBarExpanded = !_tagBarExpanded;
            _tagBarKey = "";
            UpdateTagBar();
        };
    }

    // ------------------------------------------------------------------ popup

    private void OnCardTags(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        if (sender is MenuItem item)
        {
            // From the context menu: open where the click was, with the keyboard at the tile
            var card = (ItemsControl.ItemsControlFromItemContainer(item) as ContextMenu)?.PlacementTarget as FrameworkElement;
            Rect? at = KeyboardInUse ? null : new Rect(Mouse.GetPosition(RootGrid), new Size(1, 1));
            // Only once the menu is closed: on closing it releases the mouse, and that would close the popup again right away
            Dispatcher.BeginInvoke(() => OpenTagPicker(row, card, at), DispatcherPriority.Background);
            return;
        }
        OpenTagPicker(row, sender as FrameworkElement);
    }

    private void OnPlayerTags(object sender, RoutedEventArgs e)
    {
        if (_currentRow is { } row) OpenTagPicker(row, sender as FrameworkElement);
    }

    private void OnManageTags(object sender, RoutedEventArgs e)
    {
        if (!TagsMenu.IsOpen)
        {
            OpenTagPicker(null, sender as FrameworkElement);
            return;
        }
        TagsMenu.IsOpen = false;
        // Only once the menu is closed: on closing it releases the mouse, and that would close the popup again right away
        Dispatcher.BeginInvoke(() => OpenTagPicker(null, TagsButton), DispatcherPriority.Background);
    }

    /// <summary>Opens the popup under the element or at the position "at". Without a video: manage only.</summary>
    private void OpenTagPicker(RecordingRow? row, FrameworkElement? anchor, Rect? at = null)
    {
        if (_tagPopup != null) _tagPopup.IsOpen = false;
        IInputElement? before = Keyboard.FocusedElement;
        var picker = new TagPicker(_tags, row?.FilePath, row?.DisplayTitle);
        bool changed = false;
        Rect target = at ?? (anchor is { IsVisible: true } ? anchor.TransformToVisual(RootGrid).TransformBounds(new Rect(anchor.RenderSize)) : new Rect(RootGrid.RenderSize));
        Point place = PlaceInWindow(picker, target);
        // PlacementTarget is deliberately the whole window: events from the popup travel on through this element,
        // so at a tile a click in the popup would open the clip
        var popup = new Popup
        {
            Child = picker,
            PlacementTarget = RootGrid,
            Placement = PlacementMode.Relative,
            HorizontalOffset = place.X,
            VerticalOffset = place.Y,
            AllowsTransparency = true,
            PopupAnimation = PopupAnimation.Fade,
            StaysOpen = false,
        };
        picker.Changed += () =>
        {
            changed = true;
            ShowTagsOnRows(row);
        };
        picker.CloseRequested += () => popup.IsOpen = false;
        popup.Opened += (_, _) =>
        {
            picker.FocusInput();
            DropDown.CutShadow(popup, picker);
        };
        picker.SizeChanged += (_, _) => DropDown.CutShadow(popup, picker);
        popup.Closed += (_, _) =>
        {
            _cardPressed = false;  // the mouse release after closing is not a click on the tile below
            if (_tagPopup == popup) _tagPopup = null;
            if (before is UIElement { IsVisible: true } element) element.Focus();
            else if (PlayerView.IsVisible) PlayerView.Focus();
            if (changed) TagsChanged();
        };
        _tagPopup = popup;
        popup.IsOpen = true;
    }

    /// <summary>Under the element, above it if there is no room below; always fully inside the window.</summary>
    private Point PlaceInWindow(FrameworkElement popup, Rect target)
    {
        const double edge = 12, room = 270;  // room: this is how tall the pages for creating and editing get
        popup.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var rim = SoftShadow.RoomOf(Elevation.Menu);  // only the card counts, its shadow may lie over the edge
        double width = popup.DesiredSize.Width - rim.Left - rim.Right, height = Math.Max(popup.DesiredSize.Height - rim.Top - rim.Bottom, room);
        double y = target.Bottom + DropDown.Gap;
        if (y + height > RootGrid.ActualHeight - edge) y = target.Top - DropDown.Gap - height >= edge ? target.Top - DropDown.Gap - height : RootGrid.ActualHeight - edge - height;
        return new Point(Math.Clamp(target.Left, edge, Math.Max(edge, RootGrid.ActualWidth - edge - width)) - rim.Left, Math.Max(edge, y) - rim.Top);
    }

    /// <summary>Tiles and player show changes right away, while the popup is still open.</summary>
    private void ShowTagsOnRows(RecordingRow? opened = null)
    {
        foreach (var row in _allRecordings) row.Tags = _tags.For(row.FilePath);
        if (opened != null) opened.Tags = _tags.For(opened.FilePath);  // the list may have been reloaded meanwhile
        if (_currentRow != null) UpdatePlayerTags();
        UpdateSideBar();
    }

    private void TagsChanged()
    {
        int filters = _tagFilter.Count;
        _tagFilter.RemoveWhere(id => _tags.ById(id) == null);
        UpdateTagBar();
        UpdateSideBar();
        bool refilter = filters > 0 || SearchBox.Text.Trim().Length > 0;
        if (refilter && PlayerView.IsVisible) _tagsDirty = true;  // Previous/next in the player keeps its order
        else if (refilter) ApplyGalleryFilter();
        if (_tags.SaveError is { } error) Fail(L.F("Die Tags konnten nicht gespeichert werden: {0}", error));
    }

    // ------------------------------------------------------------------ player

    /// <summary>Chips of the current clip; empty if it has no tags.</summary>
    private void UpdatePlayerTags()
    {
        // TagStrip shows "+n" for chips that no longer fit into the row
        PlayerTags.Tags = _currentRow?.Tags.ToList();
    }

    // ------------------------------------------------------------------ files

    /// <summary>After reading the folder: tags onto the tiles.</summary>
    private void LoadTags()
    {
        ShowTagsOnRows();
        UpdateTagBar();
    }

    /// <summary>An exported clip takes over the tags of the original. Call before reloading the gallery.</summary>
    private void InheritTags(string sourcePath, string targetPath) => _tags.Copy(sourcePath, targetPath);

    // ------------------------------------------------------------------ filter row

    private readonly Button _moreTags = new();  // "+5 more" or "Show less", always the last element of the row

    private void OnTagFilter(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton { DataContext: ClipTag tag } chip) return;
        if (chip.IsChecked == true) _tagFilter.Add(tag.Id);
        else _tagFilter.Remove(tag.Id);
        ClearTagFilter.Visibility = _tagFilter.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ApplyGalleryFilter();
    }

    private void OnClearTagFilter(object sender, RoutedEventArgs e)
    {
        _tagFilter.Clear();
        UpdateTagBar();
        ApplyGalleryFilter();
    }

    /// <summary>Rebuilds the filter row if tags or counts have changed.</summary>
    private void UpdateTagBar()
    {
        var all = _tags.All;
        NoTagsText.Visibility = all.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        ClearTagFilter.Visibility = _tagFilter.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        var counts = _allRecordings.SelectMany(r => r.Tags).GroupBy(t => t.Id).ToDictionary(g => g.Key, g => g.Count());
        string key = string.Join('|', all.Select(t => $"{t.Id}/{t.Name}/{t.Color}/{counts.GetValueOrDefault(t.Id)}/{_tagFilter.Contains(t.Id)}"));
        if (key == _tagBarKey) return;
        _tagBarKey = key;

        TagFilters.Children.Clear();
        TagFilters.MaxRows = _tagBarExpanded ? int.MaxValue : 8;
        TagFilters.KeepRest = _tagBarExpanded;
        // When collapsed, selected ones are in front, otherwise they might not be visible
        foreach (var tag in _tagBarExpanded ? all : all.OrderByDescending(t => _tagFilter.Contains(t.Id)).ToList())
        {
            int count = counts.GetValueOrDefault(tag.Id);
            var chip = new ToggleButton
            {
                Style = (Style)TagFilters.FindResource("TagFilter"),
                DataContext = tag,
                Tag = count.ToString(Lang.Culture),
                IsChecked = _tagFilter.Contains(tag.Id),
            };
            chip.Click += OnTagFilter;
            TagFilters.Children.Add(chip);
            if (_chipsShown.Add(tag.Id) && IsLoaded) Motion.Enter(chip, 4, 180);  // only newly appearing chips
        }
        _moreTags.Style = (Style)TagFilters.FindResource("TagMore");
        TagFilters.Children.Add(_moreTags);
    }
}
