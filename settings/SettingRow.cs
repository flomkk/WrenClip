// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>
/// Row of a settings card: title and explanation on the left, the control (content) on the right.
/// A fine line lies between the rows of a card, the first row and one below a stage have none (IsFirst).
/// </summary>
public sealed class SettingRow : ContentControl
{
    public static readonly DependencyProperty TitleProperty =
        DependencyProperty.Register(nameof(Title), typeof(string), typeof(SettingRow), new PropertyMetadata(""));
    public static readonly DependencyProperty AlertProperty =
        DependencyProperty.Register(nameof(Alert), typeof(string), typeof(SettingRow), new PropertyMetadata(""));
    public static readonly DependencyProperty HintProperty =
        DependencyProperty.Register(nameof(Hint), typeof(string), typeof(SettingRow), new PropertyMetadata("", (d, _) => ((SettingRow)d).NameControls()));
    public static readonly DependencyProperty ErrorProperty =
        DependencyProperty.Register(nameof(Error), typeof(string), typeof(SettingRow), new PropertyMetadata(""));
    public static readonly DependencyProperty IsLitProperty =
        DependencyProperty.Register(nameof(IsLit), typeof(bool), typeof(SettingRow), new PropertyMetadata(false));
    public static readonly DependencyProperty IsFirstProperty =
        DependencyProperty.Register(nameof(IsFirst), typeof(bool), typeof(SettingRow), new PropertyMetadata(false));

    public static readonly DependencyProperty IsFilteredProperty =
        DependencyProperty.Register(nameof(IsFiltered), typeof(bool), typeof(SettingRow), new PropertyMetadata(false));
    /// <summary>Additional search words for the settings search, also on cards and other elements.</summary>
    public static readonly DependencyProperty KeywordsProperty =
        DependencyProperty.RegisterAttached("Keywords", typeof(string), typeof(SettingRow), new PropertyMetadata(""));

    public static string GetKeywords(DependencyObject element) => (string)element.GetValue(KeywordsProperty);
    public static void SetKeywords(DependencyObject element, string value) => element.SetValue(KeywordsProperty, value);

    public string Title
    {
        get => (string)GetValue(TitleProperty);
        set => SetValue(TitleProperty, value);
    }

    /// <summary>Red addition after the title, only for danger.</summary>
    public string Alert
    {
        get => (string)GetValue(AlertProperty);
        set => SetValue(AlertProperty, value);
    }

    public string Hint
    {
        get => (string)GetValue(HintProperty);
        set => SetValue(HintProperty, value);
    }

    /// <summary>Message directly below the row: why the value cannot be saved like this.</summary>
    public string Error
    {
        get => (string)GetValue(ErrorProperty);
        set => SetValue(ErrorProperty, value);
    }

    /// <summary>Lights up in the accent color, e.g. while testing the hotkey.</summary>
    public bool IsLit
    {
        get => (bool)GetValue(IsLitProperty);
        set => SetValue(IsLitProperty, value);
    }

    public bool IsFirst
    {
        get => (bool)GetValue(IsFirstProperty);
        private set => SetValue(IsFirstProperty, value);
    }

    /// <summary>Hidden by the search. Separate from Visibility, which depends on other settings (e.g. bitrate/quality).</summary>
    public bool IsFiltered
    {
        get => (bool)GetValue(IsFilteredProperty);
        set => SetValue(IsFilteredProperty, value);
    }

    /// <summary>First row of the card. Hidden ones and a stage (preview, timeline) before it do not count.</summary>
    public void UpdateIsFirst()
    {
        if (Parent is not Panel { Parent: Border } panel) return;
        IsFirst = panel.Children.OfType<UIElement>().TakeWhile(c => !ReferenceEquals(c, this)).All(IsGone);
    }

    private static bool IsGone(UIElement element) => element.Visibility != Visibility.Visible || element switch
    {
        SettingRow row => row.IsFiltered,
        Panel panel => panel.Children.OfType<UIElement>().All(IsGone),
        Border { Style: not null } => true,  // the stage has one
        _ => false,
    };

    public SettingRow()
    {
        Focusable = false;
        IsTabStop = false;
        Loaded += (_, _) =>
        {
            UpdateIsFirst();
            NameControls();
        };
    }

    /// <summary>Switches and sliders have no label of their own: screen readers get the row title, the explanation as help text.</summary>
    private void NameControls()
    {
        if (Content is DependencyObject content) ApplyName(content, inside: false);
    }

    private void ApplyName(DependencyObject element, bool inside)
    {
        switch (element)
        {
            case Panel panel:
                foreach (var child in panel.Children.OfType<UIElement>()) ApplyName(child, inside: true);
                return;
            case Border { Child: { } child }:
                ApplyName(child, inside: true);
                return;
        }
        // in a group, buttons and segments keep their own labels, text blocks are readable themselves
        if (element is Button or RadioButton || (inside && element is TextBlock)) return;
        if (string.IsNullOrEmpty(AutomationProperties.GetName(element))) AutomationProperties.SetName(element, Title);
        AutomationProperties.SetHelpText(element, Hint);
    }
}
