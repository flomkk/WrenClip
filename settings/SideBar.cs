// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.ComponentModel;
using System.Windows;

namespace WrenClip.Settings;

/// <summary>Extras for the entries of the side bar and the filters above the gallery (styles SideTab, FilterCombo, FilterButton).</summary>
public static class Side
{
    public static readonly DependencyProperty IconProperty = DependencyProperty.RegisterAttached("Icon", typeof(string), typeof(Side), new PropertyMetadata(""));
    /// <summary>The filter limits the list right now: shown in the accent color.</summary>
    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.RegisterAttached("IsActive", typeof(bool), typeof(Side), new PropertyMetadata(false));
    /// <summary>Little room: only the icon, unless the filter is active.</summary>
    /// <summary>The menu of this button is open: same area as an open list.</summary>
    public static readonly DependencyProperty IsOpenProperty = DependencyProperty.RegisterAttached("IsOpen", typeof(bool), typeof(Side), new PropertyMetadata(false));
    public static readonly DependencyProperty CompactProperty = DependencyProperty.RegisterAttached("Compact", typeof(bool), typeof(Side), new PropertyMetadata(false));

    public static string GetIcon(DependencyObject d) => (string)d.GetValue(IconProperty);
    public static void SetIcon(DependencyObject d, string value) => d.SetValue(IconProperty, value);
    public static bool GetIsActive(DependencyObject d) => (bool)d.GetValue(IsActiveProperty);
    public static void SetIsActive(DependencyObject d, bool value) => d.SetValue(IsActiveProperty, value);
    public static bool GetIsOpen(DependencyObject d) => (bool)d.GetValue(IsOpenProperty);
    public static void SetIsOpen(DependencyObject d, bool value) => d.SetValue(IsOpenProperty, value);
    public static bool GetCompact(DependencyObject d) => (bool)d.GetValue(CompactProperty);
    public static void SetCompact(DependencyObject d, bool value) => d.SetValue(CompactProperty, value);
}

/// <summary>A game or a tag in the side bar.</summary>
internal sealed class SideEntry(string key, string name, GameInfo? game, ClipTag? tag) : INotifyPropertyChanged
{
    private string _count = "";
    private bool _on;

    public string Key { get; } = key;
    public string Name { get; } = name;
    public GameInfo? Game { get; } = game;
    public ClipTag? Tag { get; } = tag;

    public string Count { get => _count; set { if (_count != value) { _count = value; Report(nameof(Count)); } } }
    public bool On { get => _on; set { if (_on != value) { _on = value; Report(nameof(On)); } } }

    /// <summary>Same look, so the entry (and the keyboard focus on it) can stay.</summary>
    public bool Matches(SideEntry other) => Key == other.Key && Name == other.Name && Game == other.Game && Equals(Tag?.Color, other.Tag?.Color);

    private void Report(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    public event PropertyChangedEventHandler? PropertyChanged;
}
