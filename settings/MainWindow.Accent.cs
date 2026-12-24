// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Settings: choosing the accent color (the save bar is in MainWindow.Changes.cs)
public partial class MainWindow
{
    private readonly DispatcherTimer _changeTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private RadioButton? _ownAccent;
    private Popup? _colorPopup;

    /// <summary>Once, in the constructor.</summary>
    private void WireAccent()
    {
        (string Name, string Color)[] choices =
        [
            (L.T("Gelb"), Accent.Default), (L.T("Mint"), "#3DDCB0"), (L.T("Eisblau"), "#6CC5FF"),
            (L.T("Limette"), "#C6F24E"), (L.T("Koralle"), "#FF7A59"), (L.T("Lila"), "#A98BFF"),
        ];
        foreach (var (name, color) in choices)
        {
            var swatch = new RadioButton { Style = (Style)FindResource("AccentSwatch"), GroupName = "accent", ToolTip = name, Tag = color, Background = new SolidColorBrush(Accent.Parse(color)!.Value) };
            swatch.Checked += (_, _) => ShowAccent(color);  // Checked instead of Click: also applies to screen readers and accessibility tools
            AccentChoices.Children.Add(swatch);
        }
        _ownAccent = new RadioButton { Style = (Style)FindResource("AccentSwatch"), GroupName = "accent", ToolTip = L.T("Eigene Farbe"), Content = "\uE790", Cursor = Cursors.Hand /* also when chosen: opens the color field */, Background = Rainbow(), Margin = new Thickness(6, 0, -5, 0) };
        _ownAccent.Click += (_, _) => PickAccent();
        AccentChoices.Children.Add(_ownAccent);

        _changeTimer.Tick += (_, _) => UpdateSaveBar();
        SettingsRoot.IsVisibleChanged += (_, _) =>
        {
            UpdateSaveBar();  // otherwise the old bar flashes up again on the next opening
            WatchChanges();
        };
        // In the background (game in front) nothing is compared
        Activated += (_, _) => WatchChanges();
        Deactivated += (_, _) => WatchChanges();
        void WatchChanges() => _changeTimer.IsEnabled = SettingsRoot.IsVisible && IsActive;
    }

    /// <summary>Applies the accent color everywhere right away and marks the matching swatch. It is only saved with the other settings.</summary>
    private void ShowAccent(string? hex)
    {
        string color = Accent.Instance.Set(hex);
        var known = AccentChoices.Children.OfType<RadioButton>().FirstOrDefault(b => string.Equals(b.Tag as string, color, StringComparison.OrdinalIgnoreCase));
        if (_ownAccent == null) return;
        (known ?? _ownAccent).IsChecked = true;
        _ownAccent.Background = known != null ? Rainbow() : new SolidColorBrush(Accent.Instance.Base);
    }

    private void PickAccent()
    {
        ShowAccent(Accent.Hex(Accent.Instance.Base));  // the ring stays on the current swatch until another color is actually chosen
        var picker = new ColorPicker(Accent.Instance.Base);
        picker.Picked += color => ShowAccent(Accent.Hex(color));
        _colorPopup = new Popup
        {
            Child = SoftShadow.Under(picker, Elevation.Menu), PlacementTarget = _ownAccent,
            AllowsTransparency = true, StaysOpen = false, PopupAnimation = PopupAnimation.Fade,
        };
        DropDown.SetPlace(_colorPopup, "BelowRight");
        picker.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != System.Windows.Input.Key.Escape) return;
            e.Handled = true;
            _colorPopup.IsOpen = false;
            _ownAccent?.Focus();
        };
        // Open only after the click, otherwise its mouse release closes it again right away
        Dispatcher.BeginInvoke(() =>
        {
            _colorPopup.IsOpen = true;
            picker.FocusValue();
        }, DispatcherPriority.Background);
    }

    private static Brush Rainbow()
    {
        var brush = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        string[] colors = ["#FF5F54", "#FCAF17", "#C6F24E", "#3DDCB0", "#6CC5FF", "#A98BFF"];
        for (int i = 0; i < colors.Length; i++) brush.GradientStops.Add(new GradientStop(Accent.Parse(colors[i])!.Value, i / (colors.Length - 1.0)));
        brush.Freeze();
        return brush;
    }
}
