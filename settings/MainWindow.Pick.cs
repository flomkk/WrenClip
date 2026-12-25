// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace WrenClip.Settings;

// Select several clips in the gallery and delete them together. The bar for it is the one of the settings (SaveBar) with other buttons.
public partial class MainWindow
{
    private readonly HashSet<RecordingRow> _picked = [];
    private RecordingRow? _lastPicked;  // Start of the range for Shift + click
    private bool _pickBarShown;

    private bool Picking => _picked.Count > 0;

    /// <summary>Once, in the constructor.</summary>
    private void WirePick()
    {
        LibraryView.IsVisibleChanged += (_, _) => { if (!LibraryView.IsVisible) ClearPicks(); };
        RecordingList.AddHandler(DayPanel.PickDayEvent, new RoutedEventHandler((_, e) => OnPickDay(((DayPanel.PickDayEventArgs)e).Items)));
    }

    /// <summary>Everything currently in the gallery, in on-screen order.</summary>
    private List<RecordingRow> ShownRows()
    {
        var list = RecordingList.Items.OfType<RecordingRow>().ToList();
        var head = new List<RecordingRow>();
        if (HeroRow.Visibility == Visibility.Visible && HeroCard.DataContext is RecordingRow newest) head.Add(newest);
        head.AddRange(_news);
        return [.. head.Except(list), .. list];
    }

    private void Pick(RecordingRow row, bool range)
    {
        var shown = ShownRows();
        int from = _lastPicked == null ? -1 : shown.IndexOf(_lastPicked), to = shown.IndexOf(row);
        if (range && from >= 0 && to >= 0) _picked.UnionWith(shown.GetRange(Math.Min(from, to), Math.Abs(to - from) + 1));
        else if (!_picked.Remove(row)) _picked.Add(row);
        _lastPicked = row;
        ShowPicks();
    }

    private void ClearPicks()
    {
        if (!Picking) return;
        _picked.Clear();
        ShowPicks();
    }

    /// <summary>After search, filter or reload: what is no longer visible should not be deleted along unnoticed either.</summary>
    private void KeepShownPicks()
    {
        if (!Picking) return;
        _picked.IntersectWith(ShownRows());
        ShowPicks();
    }

    private void PickAll()
    {
        var rows = _viewRows.ToList();
        if (rows.Count == 0) return;
        bool all = rows.All(_picked.Contains);
        _picked.Clear();
        if (!all) _picked.UnionWith(rows);
        ShowPicks();
    }

    /// <summary>"Select all" next to the heading of a day.</summary>
    private void OnPickDay(IReadOnlyList<IDayItem> day)
    {
        var rows = day.OfType<RecordingRow>().ToList();
        if (rows.All(_picked.Contains)) _picked.ExceptWith(rows);
        else _picked.UnionWith(rows);
        ShowPicks();
    }

    private void ShowPicks()
    {
        foreach (var row in _allRecordings) row.IsPicked = _picked.Contains(row);
        if (!Picking) _lastPicked = null;
        ClipPicker.Instance.IsActive = Picking;
        DayPanel.Repaint(RecordingList);
        if (Picking)
        {
            StopPreview();
            var rows = _picked.ToList();
            PickedText.Inlines.Clear();
            PickedText.Inlines.Add(new Run(L.T("Ausgewählt:") + " "));
            PickedText.Inlines.Add(new Run(PickedCount(rows) + ", " + RecordingRow.TextOf(rows.Sum(r => r.Size))) { FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("TextBrush") });
            PickAllButton.Content = _viewRows.All(_picked.Contains) ? L.T("Keine auswählen") : L.T("Alle auswählen");
        }
        if (Picking == _pickBarShown) return;
        _pickBarShown = Picking;
        PickBar.IsHitTestVisible = Picking;
        if (Picking) Motion.RiseIn(PickBar, 80);
        else Motion.SinkOut(PickBar, 80);
        GalleryPage.Margin = new Thickness(GalleryPage.Margin.Left, GalleryPage.Margin.Top, GalleryPage.Margin.Right, GalleryBottom);
        LibraryFade.IsTall = Picking;
        if (Picking && !_noticeStays) HideNotice();
        NoticeHost.Margin = new Thickness(0, 0, 0, NoticeBottom);
    }

    /// <summary>Room at the end of the gallery so the bar never covers the last row.</summary>
    private double GalleryBottom => _pickBarShown ? PageBottomWithBar : 28;

    /// <summary>Short notifications sit above the bar that is currently floating at the bottom.</summary>
    private double NoticeBottom => SettingsRoot.IsVisible && _saveBarShown || LibraryView.IsVisible && _pickBarShown ? 92 : 24;

    // ------------------------------------------------------------------ operation

    private void OnPickDot(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (RowOf(sender) is not { } row) return;
        Pick(row, Keyboard.Modifiers.HasFlag(ModifierKeys.Shift));
        FocusCard(sender as DependencyObject);
    }

    /// <summary>Click on the tile itself. true = it was selected or deselected instead of opening the clip.</summary>
    private bool PickByClick(object sender, RecordingRow row)
    {
        bool range = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        if (!Picking && !range && !Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) return false;
        Pick(row, range);
        FocusCard(sender as DependencyObject);
        return true;
    }

    /// <summary>Away from the search box, otherwise Del and Ctrl + A would land there.</summary>
    private static void FocusCard(DependencyObject? node)
    {
        while (node != null && node is not Border { Focusable: true }) node = VisualTreeHelper.GetParent(node);
        (node as Border)?.Focus();
    }

    /// <summary>Del, Ctrl + A and Esc in the gallery. true if the key was handled.</summary>
    private bool HandlePickKey(KeyEventArgs e)
    {
        if (!LibraryView.IsVisible || Keyboard.FocusedElement is TextBox { Text.Length: > 0 }) return false;
        if (e.Key == Key.A && Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (!e.IsRepeat) PickAll();
            return true;
        }
        if (!Picking || Keyboard.Modifiers != ModifierKeys.None) return false;
        if (e.Key == Key.Escape) ClearPicks();
        else if (e.Key == Key.Delete && !e.IsRepeat) _ = DeletePickedAsync();
        else return false;
        return true;
    }

    /// <summary>"3 Clips"; lower case in the English sentence.</summary>
    private static string PickedCount(List<RecordingRow> rows) => Lang.IsGerman ? rows[0].CountText(rows) : rows[0].CountText(rows).ToLowerInvariant();

    private void OnPickCancel(object sender, RoutedEventArgs e) => ClearPicks();

    private void OnPickAll(object sender, RoutedEventArgs e) => PickAll();

    private async void OnPickDelete(object sender, RoutedEventArgs e) => await DeletePickedAsync();

    private void OnCardPick(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) Pick(row, false);
    }

    /// <summary>Menu of a tile before opening: if it belongs to a selection, it applies to all of them together.</summary>
    private void PrepareCardMenu(ContextMenu menu, RecordingRow row)
    {
        bool many = _picked.Count > 1 && _picked.Contains(row);
        var rows = _picked.ToList();
        foreach (var item in menu.Items.OfType<FrameworkElement>())
        {
            item.Visibility = !many || item.Uid.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (item is MenuItem { Uid: "pick" } pick) pick.Header = _picked.Contains(row) ? L.T("Abwählen") : L.T("Auswählen");
            if (item is MenuItem { Uid: "game" } game) game.Header = many || row.Game == null ? L.T("Spiel zuordnen …") : L.T("Spiel ändern …");
            if (item is MenuItem { Uid: "delete" } delete) delete.Header = many ? L.F("{0} löschen", PickedCount(rows)) : L.T("Löschen (Papierkorb)");
        }
    }

    // ------------------------------------------------------------------ deleting

    private async Task DeletePickedAsync()
    {
        var rows = ShownRows().Where(_picked.Contains).ToList();
        if (rows.Count == 0) return;
        if (rows.Count == 1)
        {
            await DeleteRowAsync(rows[0]);
            KeepShownPicks();
            return;
        }
        string count = PickedCount(rows), size = RecordingRow.TextOf(rows.Sum(r => r.Size));
        DebugLog.Write("ACTION", $"Delete requested: {rows.Count} files, {rows.Sum(r => r.Size) / 1048576.0:0.##} MB");
        bool hasRecycleBin = rows.All(r => HasRecycleBin(r.FilePath));
        bool confirmed = hasRecycleBin
            ? AppDialog.Confirm(this, L.F("{0} löschen?", count), L.F("Zusammen {0}. Sie werden in den Papierkorb verschoben.", size), L.T("In den Papierkorb"),
                                danger: true, detail: L.T("Du kannst sie dort jederzeit wiederherstellen."), extra: PickedNames(rows))
            : AppDialog.Confirm(this, L.F("{0} endgültig löschen?", count), L.F("Zusammen {0}. Sie werden endgültig gelöscht.", size), L.T("Endgültig löschen"),
                                danger: true, detail: L.T("Auf diesem Laufwerk gibt es keinen Papierkorb. Das lässt sich nicht rückgängig machen."), extra: PickedNames(rows));
        if (!confirmed) return;

        StopPreview();
        var holds = new List<Released>();
        foreach (var row in rows)
        {
            holds.Add(ReleaseHolds(row.FilePath));
            StopReaders(row.FilePath);
        }
        var recycled = rows.Select(r => RecycleAsync(r.FilePath)).ToList();
        string? problem = null;
        int failed = 0;
        try
        {
            await Task.WhenAll(rows.SelectMany(r => new[] { NewsList, RecordingList }.Select(list => TileMotion.VanishAsync(list, r))));
            var gone = rows.ToHashSet();
            _allRecordings = _allRecordings.Where(r => !gone.Contains(r)).ToList();
            ApplyGalleryFilter(slide: true);  // also removes them from the selection
            for (int i = 0; i < rows.Count; i++)
            {
                try
                {
                    await recycled[i];
                    Library.Deleted(rows[i].FilePath, rows[i].Size, rows[i].Modified.ToFileTimeUtc(), recoverable: hasRecycleBin);
                }
                catch (Exception ex)
                {
                    failed++;
                    problem ??= ex.Message;
                    DebugLog.Write("WARN", $"Not deleted: {rows[i].FilePath}: {DebugLog.Msg(ex)}");
                }
            }
        }
        finally
        {
            foreach (var held in holds) held.Dispose();  // only if the file is still there is it opened again
        }
        if (failed > 0)
        {
            _ = RefreshRecordingsAsync();  // these tiles come back
            Fail(L.F("{0} von {1} konnten nicht gelöscht werden: {2}", failed, rows.Count, problem));
            return;
        }
        ReportNameSaveError();
        RecordingsInfo.Text = FreeSpaceText() ?? "";
        Okay(hasRecycleBin ? L.F("{0} in den Papierkorb verschoben", count) : L.F("{0} gelöscht", count));
    }

    /// <summary>The names for the confirmation, favorites first: those are the most likely to be deleted by mistake.</summary>
    private Border PickedNames(List<RecordingRow> rows)
    {
        var lines = new StackPanel();
        var sorted = rows.OrderByDescending(r => r.IsFavorite).ToList();
        int shown = rows.Count > 6 ? 5 : rows.Count;
        foreach (var row in sorted.Take(shown))
        {
            var size = new TextBlock { Text = row.SizeText, FontSize = 13, Foreground = (Brush)FindResource("MutedBrush"), Margin = new Thickness(16, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            var star = new TextBlock { Text = row.IsFavorite ? "\uE735" : "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 12, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            star.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
            var name = new TextBlock { Text = row.DisplayTitle, TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 280 };
            DockPanel.SetDock(size, Dock.Right);
            DockPanel.SetDock(name, Dock.Left);
            lines.Children.Add(new DockPanel { Margin = new Thickness(0, 3, 0, 3), Children = { size, name, star } });
        }
        if (shown < rows.Count) lines.Children.Add(new TextBlock { Text = L.F("und {0} weitere", rows.Count - shown), Margin = new Thickness(0, 3, 0, 3), Foreground = (Brush)FindResource("MutedBrush") });
        return new Border { Background = (Brush)FindResource("InnerBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 8, 14, 8), Margin = new Thickness(0, 8, 0, 4), Child = lines };
    }
}
