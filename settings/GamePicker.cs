// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace WrenClip.Settings;

/// <summary>Content of the dialog "Assign game": search field and the games of the list, at the top "No game".</summary>
internal sealed class GamePicker : StackPanel, IDialogPanel
{
    private static readonly GameInfo None = new("", "", [], []);

    private readonly IReadOnlyList<GameInfo> _games;
    private readonly TextBox _search;
    private readonly ListBox _list;
    private readonly CheckBox? _always;

    public FrameworkElement First => _search;
    public bool IsReady => _list.SelectedItem != null;
    public event Action? ReadyChanged, Accepted;

    /// <summary>Key of the chosen game, "" = no game.</summary>
    public string Chosen => (_list.SelectedItem as GameInfo)?.Key ?? "";

    public bool Always => _always?.IsChecked == true;

    /// <param name="current">Key of the current game, "" = no game, null = several different ones</param>
    /// <param name="always">Checkbox "always for this program" with this state; null: the program is not known</param>
    public GamePicker(IReadOnlyList<GameInfo> games, string? current, bool? always)
    {
        _games = games;
        Margin = new Thickness(0, 16, 0, 0);
        var hint = new TextBlock { Text = L.T("Spiel suchen"), Margin = new Thickness(13, 0, 13, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
        hint.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        _search = new TextBox { Style = (Style)Application.Current.FindResource("Input") };
        System.Windows.Automation.AutomationProperties.SetName(_search, L.T("Spiel suchen"));
        var field = new Grid();
        field.Children.Add(_search);
        field.Children.Add(hint);
        Children.Add(field);

        _list = new ListBox
        {
            Height = 272,
            Margin = new Thickness(0, 10, 0, 0),
            Background = System.Windows.Media.Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            ItemContainerStyle = (Style)Application.Current.FindResource("WindowItem"),
            ItemTemplate = Row(),
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(_list, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetScrollUnit(_list, ScrollUnit.Pixel);
        KeyboardNavigation.SetTabNavigation(_list, KeyboardNavigationMode.Once);
        System.Windows.Automation.AutomationProperties.SetName(_list, L.T("Spiele"));
        Children.Add(_list);

        if (always is { } state)
        {
            _always = new CheckBox { Style = (Style)Application.Current.FindResource("Check"), Content = L.T("Für dieses Programm immer so machen"), IsChecked = state, Margin = new Thickness(0, 14, 0, 0) };
            Children.Add(_always);
        }

        Fill(current == null ? null : _games.FirstOrDefault(g => g.Key == current) ?? None);
        _list.SelectionChanged += (_, _) => ReadyChanged?.Invoke();
        _list.MouseDoubleClick += (_, e) => { if (IsReady && ItemsControl.ContainerFromElement(_list, (DependencyObject)e.OriginalSource) != null) Accepted?.Invoke(); };
        _search.TextChanged += (_, _) =>
        {
            hint.Visibility = _search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            Fill(_search.Text.Trim().Length > 0 ? null : _list.SelectedItem as GameInfo);
        };
        // Arrow keys move through the list while typing continues in the field
        _search.PreviewKeyDown += (_, e) =>
        {
            int step = e.Key switch { Key.Down => 1, Key.Up => -1, _ => 0 };
            if (step == 0 || _list.Items.Count == 0) return;
            _list.SelectedIndex = Math.Clamp(_list.SelectedIndex + step, 0, _list.Items.Count - 1);
            _list.ScrollIntoView(_list.SelectedItem);
            e.Handled = true;
        };
    }

    /// <summary>selected null: while searching the first match, otherwise nothing.</summary>
    private void Fill(GameInfo? selected)
    {
        string query = _search.Text.Trim();
        var found = query.Length == 0 ? [None, .. _games]
            : _games.Where(g => g.Matches(query)).OrderByDescending(g => g.Name.StartsWith(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
        _list.ItemsSource = found;
        _list.SelectedItem = selected != null && found.Contains(selected) ? selected : query.Length > 0 ? found.FirstOrDefault() : null;
        if (_list.SelectedItem != null) _list.Dispatcher.BeginInvoke(() => { if (_list.SelectedItem is { } item) _list.ScrollIntoView(item); });
        ReadyChanged?.Invoke();
    }

    private static DataTemplate Row()
    {
        var logo = new FrameworkElementFactory(typeof(GameLogo));
        logo.SetValue(DockPanel.DockProperty, Dock.Left);
        logo.SetBinding(GameLogo.SourceProperty, new Binding(nameof(GameInfo.Logo)));
        logo.SetBinding(GameLogo.LettersProperty, new Binding(nameof(GameInfo.Name)));
        var name = new FrameworkElementFactory(typeof(TextBlock));
        name.SetBinding(TextBlock.TextProperty, new Binding(nameof(GameInfo.Name)) { Converter = new NameOrNone() });
        name.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        name.SetValue(VerticalAlignmentProperty, VerticalAlignment.Center);
        var row = new FrameworkElementFactory(typeof(DockPanel));
        row.AppendChild(logo);
        row.AppendChild(name);
        return new DataTemplate { VisualTree = row };
    }

    private sealed class NameOrNone : IValueConverter
    {
        public object Convert(object value, Type type, object parameter, System.Globalization.CultureInfo culture) => value is string { Length: > 0 } name ? name : L.T("Kein Spiel");
        public object ConvertBack(object value, Type type, object parameter, System.Globalization.CultureInfo culture) => throw new NotSupportedException();
    }
}
