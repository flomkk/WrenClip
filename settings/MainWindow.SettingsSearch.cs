// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace WrenClip.Settings;

// Search box above the settings sidebar: leaves only matching rows and pages
public partial class MainWindow
{
    // Elements hidden by the filter with their previous visibility. Setting rows are not among them (SettingRow.IsFiltered).
    private readonly Dictionary<FrameworkElement, Visibility> _searchHidden = new();
    private Style? _hintStyle, _stageStyle;
    private bool? _advancedBefore;

    private void OnSettingsSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (DialogHost == null) return;
        ApplySettingsSearch(SettingsSearch.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries));
    }

    private void OnSettingsSearchKey(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && SettingsSearch.Text.Length > 0) SettingsSearch.Clear();
        else if (e.Key == Key.Down && Tabs.SelectedItem is TabItem { IsVisible: true } page) page.Focus();
        else if (e.Key != Key.Enter) return;  // Enter would otherwise trigger the default button "Save"
        e.Handled = true;
    }

    private void OnClearSettingsSearch(object sender, RoutedEventArgs e)
    {
        SettingsSearch.Clear();
        SettingsSearch.Focus();
    }

    private void ApplySettingsSearch(string[] words)
    {
        foreach (var (element, visibility) in _searchHidden) element.Visibility = visibility;
        _searchHidden.Clear();
        _hintStyle ??= (Style)FindResource("Hint");
        _stageStyle ??= (Style)FindResource("SettingStage");
        // Matches under "Advanced" should be visible; afterwards as before again
        if (words.Length > 0) _advancedBefore ??= AdvancedPanel.Visibility == Visibility.Visible;
        ShowAdvanced(words.Length > 0 || (_advancedBefore ?? AdvancedPanel.Visibility == Visibility.Visible));
        if (words.Length == 0) _advancedBefore = null;

        var pages = Tabs.Items.OfType<TabItem>().Where(page => page != DebugTab && page != TestTab).ToList();  // those two are not in the list
        var hits = pages.Where(page => page.Content is Panel content && FilterPage(content, page.Header + "", words)).ToList();
        foreach (var page in pages) page.Visibility = hits.Contains(page) ? Visibility.Visible : Visibility.Collapsed;
        if (hits.Count > 0 && !hits.Contains(Tabs.SelectedItem) && (words.Length > 0 || (Tabs.SelectedItem != DebugTab && Tabs.SelectedItem != TestTab))) Tabs.SelectedItem = hits[0];

        if (Tabs.Template.FindName("PageScroll", Tabs) is ScrollViewer scroll)
        {
            scroll.Visibility = hits.Count > 0 ? Visibility.Visible : Visibility.Hidden;
            scroll.ScrollToTop();
            if (Tabs.Template.FindName("PageHead", Tabs) is UIElement head) head.Visibility = scroll.Visibility;
        }
        SettingsNoHits.Visibility = hits.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
        ClearSettingsSearch.Visibility = words.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        UpdateResetButton();
    }

    /// <summary>The header (first element) stays on every page with matches.</summary>
    private bool FilterPage(Panel content, string pageName, string[] words)
    {
        string scope = Both(pageName) + " " + Both((content.Children[0] as BannerHead)?.Title ?? "");
        return FilterChildren(content, 1, scope, words);
    }

    /// <summary>Hides everything without a match. scope = text that counts for all children (page, card heading).</summary>
    private bool FilterChildren(Panel panel, int first, string scope, string[] words)
    {
        bool any = false, rowHit = false;
        TextBlock? heading = null;
        Border? above = null;
        for (int i = first; i < panel.Children.Count; i++)
        {
            if (panel.Children[i] is not FrameworkElement child) continue;
            string ownScope = scope + " " + Both(SettingRow.GetKeywords(child));
            bool hit;
            switch (child)
            {
                case Border stage when stage.Style == _stageStyle && stage.Child != SourceStage:  // Preview or log: stays as long as the card below has matches; the source selection is itself a setting
                    above = stage;
                    continue;
                case SettingRow row:
                    rowHit = hit = Matches($"{ownScope} {Both(row.Title)} {row.Hint} {Texts(row.Content)}", words);
                    row.IsFiltered = !hit;
                    break;
                case Panel { Tag: "row" }:  // Addition under a row (links, what's new)
                case WrapPanel:  // A quick choice under a row belongs to that row
                    hit = rowHit;
                    if (!hit) HideForSearch(child);
                    break;
                case Border { Child: Panel inner } when HasRows(inner):
                    hit = FilterChildren(inner, 0, ownScope + " " + Both(heading?.Text ?? ""), words);
                    if (!hit) HideForSearch(child);
                    if (!hit && heading != null) HideForSearch(heading);
                    if (!hit && above != null) HideForSearch(above);
                    above = null;
                    break;
                case Panel inner when HasRows(inner):  // only hidden rows: collapses by itself
                    hit = FilterChildren(inner, 0, ownScope, words);
                    break;
                case TextBlock text when text.Style != _hintStyle:
                    heading = text;  // Heading of the next card
                    continue;
                default:
                    hit = Matches(ownScope + " " + Texts(child), words);
                    if (!hit) HideForSearch(child);
                    break;
            }
            heading = null;
            any |= hit && (child is not (SettingRow or Panel) || child.Visibility == Visibility.Visible);
        }
        foreach (var row in panel.Children.OfType<SettingRow>()) row.UpdateIsFirst();
        return any;
    }

    /// <summary>Text plus its version in the other language: "Opacity" also finds "Deckkraft" in German, and vice versa.</summary>
    private static string Both(string text) => text + " " + Lang.Other(text);

    private static bool HasRows(Panel panel) =>
        panel.Children.OfType<object>().Any(c => c is SettingRow || c is Panel p && HasRows(p) || c is Border { Child: Panel b } && HasRows(b));

    private void HideForSearch(FrameworkElement element)
    {
        if (_searchHidden.TryAdd(element, element.Visibility)) element.Visibility = Visibility.Collapsed;
    }

    /// <summary>All fixed labels of a control (choices, buttons), not the entered values.</summary>
    private static string Texts(object? element) => element switch
    {
        string text => text,
        TextBlock block => block.Text,
        Border border => Texts(border.Child),
        Panel panel => string.Join(' ', panel.Children.OfType<object>().Select(Texts)),
        ComboBox { ItemsSource: null } box => string.Join(' ', box.Items.OfType<ComboBoxItem>().Select(Texts)),
        ContentControl control => Texts(control.Content),
        _ => "",
    };

    /// <summary>Every word must occur. Case and umlaut dots do not matter ("lautstarke" finds "Lautstärke").</summary>
    private static bool Matches(string text, string[] words) =>
        words.All(word => CultureInfo.CurrentCulture.CompareInfo.IndexOf(text, word, CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace) >= 0);
}
