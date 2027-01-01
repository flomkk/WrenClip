// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;

namespace WrenClip.Settings;

/// <summary>
/// Motion in the main window (building blocks in Motion.cs): tab switching, settings pages, gallery tiles.
/// Everything is short, never blocks and always ends in the normal state (opacity 1, no offset).
/// </summary>
public partial class MainWindow
{
    private RadioButton? _lastNavTab;

    /// <summary>The selection pill glides from the previous to the new main tab.</summary>
    private void GlideNavTab(RadioButton tab)
    {
        RadioButton? previous = _lastNavTab;
        _lastNavTab = tab;
        if (previous == null || ReferenceEquals(previous, tab) || !Motion.Enabled || !SideBar.IsVisible || !ReferenceEquals(previous.Parent, tab.Parent)) return;
        tab.ApplyTemplate();
        Motion.Glide(tab.Template.FindName("Bar", tab) as FrameworkElement, previous, tab, SideBar, false);
    }

    /// <summary>Page switch within the settings: selection pill glides, the content fades in and rises slightly.</summary>
    private void AnimateSettingsPage(SelectionChangedEventArgs e)
    {
        if (!Motion.Enabled || SettingsRoot.Visibility != Visibility.Visible) return;  // when opening the settings, ShowView animates the whole view
        if (e.RemovedItems.Count > 0 && e.RemovedItems[0] is TabItem previous && Tabs.SelectedItem is TabItem now)
            Motion.Glide(now.Template.FindName("Bar", now) as FrameworkElement, previous, now, Tabs, false, 0, 200, now.Template.FindName("Glyph", now) as FrameworkElement, TextBlock.ForegroundProperty);
        Motion.Enter(Tabs.Template.FindName("PART_SelectedContentHost", Tabs) as UIElement, 8, 200);
    }

    /// <summary>Once, in the constructor: tooltips, empty states.</summary>
    private void WireMotion()
    {
        Motion.WireExtras();
        Motion.FadeOnShow(EmptyPanel, HeroEmpty, UploadsEmpty, SettingsNoHits);
    }

    /// <summary>New tile in the gallery: the first ones fade in staggered, all later ones (search, filter) right away.</summary>
    private void OnCardLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement tile) return;
        int delay = Motion.NextStaggerDelay();
        if (delay >= 0) Motion.Enter(tile, 10, 220, delay);
    }
}
