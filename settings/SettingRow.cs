// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>
/// Row of a settings card: title and explanation on the left, the control (content) on the right.
/// On the far left, in its own column, is the icon (Glyph or Icon) or a number. Lane is an area between text and control,
/// e.g. for a preview. A fine line lies between the rows of a card, the first row has none (IsFirst).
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

    public static readonly DependencyProperty GlyphProperty =
        DependencyProperty.Register(nameof(Glyph), typeof(string), typeof(SettingRow), new PropertyMetadata(""));
    public static readonly DependencyProperty IconProperty =
        DependencyProperty.Register(nameof(Icon), typeof(Geometry), typeof(SettingRow), new PropertyMetadata(null));
    public static readonly DependencyProperty NumberProperty =
        DependencyProperty.Register(nameof(Number), typeof(string), typeof(SettingRow), new PropertyMetadata(""));
    public static readonly DependencyProperty LaneProperty =
        DependencyProperty.Register(nameof(Lane), typeof(object), typeof(SettingRow), new PropertyMetadata(null, OnLaneChanged));
    public static readonly DependencyProperty IsSubProperty =
        DependencyProperty.Register(nameof(IsSub), typeof(bool), typeof(SettingRow), new PropertyMetadata(false));
    public static readonly DependencyProperty IsOffProperty =
        DependencyProperty.Register(nameof(IsOff), typeof(bool), typeof(SettingRow), new PropertyMetadata(false));

    /// <summary>Character from IconFont for the left column.</summary>
    public string Glyph { get => (string)GetValue(GlyphProperty); set => SetValue(GlyphProperty, value); }

    /// <summary>Instead of Glyph: one of the page icons (24 × 24).</summary>
    public Geometry? Icon { get => (Geometry?)GetValue(IconProperty); set => SetValue(IconProperty, value); }

    /// <summary>Instead of an icon: step number in the accent color.</summary>
    public string Number { get => (string)GetValue(NumberProperty); set => SetValue(NumberProperty, value); }

    /// <summary>Wide area between text and control.</summary>
    public object? Lane { get => GetValue(LaneProperty); set => SetValue(LaneProperty, value); }

    /// <summary>Sub-row of the row above: no icon, the line only starts at the text.</summary>
    public bool IsSub { get => (bool)GetValue(IsSubProperty); set => SetValue(IsSubProperty, value); }

    /// <summary>Switched off: only the icon gets fainter. With a single switch in the row this happens by itself.</summary>
    public bool IsOff { get => (bool)GetValue(IsOffProperty); set => SetValue(IsOffProperty, value); }

    private static void OnLaneChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is not null) ((SettingRow)d).RemoveLogicalChild(e.OldValue);
        if (e.NewValue is not null) ((SettingRow)d).AddLogicalChild(e.NewValue);
        ((SettingRow)d).SizeColumns();
    }

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        SizeColumns();
    }

    /// <summary>With Lane the text is in a fixed column and the area fills the rest.</summary>
    private void SizeColumns()
    {
        if (GetTemplateChild("TextColumn") is not ColumnDefinition text || GetTemplateChild("LaneColumn") is not ColumnDefinition lane) return;
        text.Width = Lane == null ? new GridLength(1, GridUnitType.Star) : new GridLength(210);
        lane.Width = Lane == null ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
    }

    protected override System.Collections.IEnumerator LogicalChildren =>
        new[] { Content, Lane }.Where(c => c is not null).ToList().GetEnumerator();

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

    /// <summary>First row of the card, hidden ones before it do not count.</summary>
    public void UpdateIsFirst()
    {
        if (Parent is not Panel { Parent: Border } panel) return;
        IsFirst = panel.Children.OfType<UIElement>().TakeWhile(c => !ReferenceEquals(c, this)).All(IsGone);
    }

    private static bool IsGone(UIElement element) => element.Visibility != Visibility.Visible || element switch
    {
        SettingRow row => row.IsFiltered,
        Panel panel => panel.Children.OfType<UIElement>().All(IsGone),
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
            FollowSwitch();
        };
    }

    private CheckBox? _switch;

    /// <summary>Exactly one switch in the row: it determines whether the icon is faint.</summary>
    private void FollowSwitch()
    {
        if (_switch != null || Number.Length > 0) return;
        var switches = Switches(Content as DependencyObject).ToList();
        if (switches.Count != 1 || System.Windows.Data.BindingOperations.IsDataBound(this, IsOffProperty)) return;
        _switch = switches[0];
        _switch.Checked += (_, _) => IsOff = false;
        _switch.Unchecked += (_, _) => IsOff = true;
        IsOff = _switch.IsChecked != true;
    }

    private static IEnumerable<CheckBox> Switches(DependencyObject? element) => element switch
    {
        CheckBox box => [box],
        Panel panel => panel.Children.OfType<DependencyObject>().SelectMany(Switches),
        Border border => Switches(border.Child),
        _ => [],
    };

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
