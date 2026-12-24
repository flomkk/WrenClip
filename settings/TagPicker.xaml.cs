// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>
/// Content of the "Tags" popup: assign, create, rename, recolor, delete. Without a file it only serves for managing.
/// Keyboard focus stays in the input field: typing filters, arrows select a row, Enter assigns or creates,
/// F2 edits, Del deletes, Esc goes back one step.
/// </summary>
internal sealed partial class TagPicker : UserControl
{
    private readonly TagStore _store;
    private readonly string? _file;
    private readonly List<(ToggleButton Row, ClipTag? Tag)> _rows = new();  // visible rows; tag null = "create"
    private int _active = -1;
    private ClipTag? _editing;

    /// <summary>After every change to tags or assignment.</summary>
    public event Action? Changed;
    public event Action? CloseRequested;

    public TagPicker(TagStore store, string? file, string? title)
    {
        InitializeComponent();
        _store = store;
        _file = file;
        Heading.Text = file == null ? L.T("Tags verwalten") : "Tags";
        ClipTitle.Text = title ?? "";
        ClipTitle.Visibility = string.IsNullOrEmpty(title) ? Visibility.Collapsed : Visibility.Visible;
        Keys.Text = file == null ? L.T("Enter bearbeiten, Entf löschen, Esc schließen") : L.T("Enter zuweisen, F2 bearbeiten, Esc schließen");
        FillColors(NewColors, store.NextColor());
        Refresh();
    }

    public void FocusInput() => Keyboard.Focus(Query);

    // ------------------------------------------------------------------ List

    private void OnQueryChanged(object sender, TextChangedEventArgs e)
    {
        if (_store == null) return;  // while loading the XAML
        Placeholder.Visibility = Query.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Refresh();
        string name = TagStore.CleanName(Query.Text);
        // Enter takes the tag of the same name, else the first match starting like that, and otherwise creates a new tag
        int exact = _rows.FindIndex(r => string.Equals(r.Tag?.Name, name, StringComparison.OrdinalIgnoreCase));
        int starts = _rows.FindIndex(r => r.Tag?.Name.StartsWith(name, StringComparison.CurrentCultureIgnoreCase) == true);
        Activate(name.Length == 0 ? -1 : exact >= 0 ? exact : starts >= 0 ? starts : _rows.Count - 1);
    }

    private void Refresh()
    {
        string name = TagStore.CleanName(Query.Text);
        var all = _store.All;
        var assigned = _file == null ? [] : _store.For(_file).Select(t => t.Id).ToHashSet();
        string? activeId = _active >= 0 && _active < _rows.Count ? _rows[_active].Tag?.Id : null;
        Rows.Children.Clear();
        _rows.Clear();
        foreach (var tag in all.Where(t => t.Name.Contains(name, StringComparison.CurrentCultureIgnoreCase)))
        {
            var row = BuildRow(tag, assigned.Contains(tag.Id));
            Rows.Children.Add(row);
            _rows.Add((row, tag));
        }
        bool canCreate = name.Length > 0 && _store.Find(name) == null;
        CreateArea.Visibility = canCreate ? Visibility.Visible : Visibility.Collapsed;
        CreateText.Text = L.F("„{0}“ anlegen", name);
        AutomationProperties.SetName(CreateRow, CreateText.Text);
        if (canCreate) _rows.Add((CreateRow, null));
        Rows.Margin = new Thickness(0, 0, Rows.Children.Count > 7 ? 12 : 0, 0);  // more than 7 rows do not fit: space for the scroll bar
        Scroll.Visibility = Rows.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Visibility = all.Count == 0 && !canCreate ? Visibility.Visible : Visibility.Collapsed;
        Activate(_rows.FindIndex(r => r.Tag != null && r.Tag.Id == activeId));
    }

    private ToggleButton BuildRow(ClipTag tag, bool assigned)
    {
        var line = new DockPanel();
        // check mark on the right of assigned tags (when managing there is no assignment)
        if (_file != null)
        {
            var check = new TextBlock
            {
                Text = assigned ? "\uE73E" : "",
                Width = 16,
                Margin = new Thickness(4, 0, 6, 0),
                FontFamily = (FontFamily)FindResource("IconFont"),
                FontSize = 12,
                Foreground = (Brush)FindResource("AccentBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            DockPanel.SetDock(check, Dock.Right);
            line.Children.Add(check);
        }
        line.Children.Add(new System.Windows.Shapes.Ellipse { Width = 8, Height = 8, Fill = tag.Fill, VerticalAlignment = VerticalAlignment.Center });

        // pen and trash can only appear on the row that is currently up
        var tools = new StackPanel { Orientation = Orientation.Horizontal };
        DockPanel.SetDock(tools, Dock.Right);
        Button Tool(string glyph, string tip, Action run, string style = "TagIcon")
        {
            var button = new Button { Content = glyph, ToolTip = tip, Style = (Style)FindResource(style), Focusable = false };
            AutomationProperties.SetName(button, tip + ": " + tag.Name);
            button.Click += (_, e) =>
            {
                e.Handled = true;
                run();
            };
            return button;
        }
        tools.Children.Add(Tool("\uE70F", L.T("Umbenennen oder umfärben"), () => ShowEdit(tag)));
        tools.Children.Add(Tool("\uE74D", L.T("Tag löschen"), () => AskDelete(tag), "TagIconRemove"));
        line.Children.Add(tools);

        int count = _store.Count(tag.Id);
        var number = new TextBlock
        {
            Text = count > 0 ? count.ToString(Lang.Culture) : "",
            FontSize = 12,
            Foreground = (Brush)FindResource("MutedBrush"),
            Margin = new Thickness(8, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        DockPanel.SetDock(number, Dock.Right);
        line.Children.Add(number);
        line.Children.Add(new TextBlock { Text = tag.Name, Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });

        var row = new ToggleButton { Style = (Style)FindResource("TagRow"), Content = line, IsChecked = assigned };
        AutomationProperties.SetName(row, tag.Name);
        void ShowTools() => tools.Opacity = row.IsMouseOver || Equals(row.Tag, "aktiv") ? 1 : 0;
        ShowTools();
        row.MouseEnter += (_, _) => ShowTools();
        row.MouseLeave += (_, _) => ShowTools();
        row.Loaded += (_, _) => ShowTools();
        row.ContextMenuOpening += (_, e) => e.Handled = true;
        System.ComponentModel.DependencyPropertyDescriptor.FromProperty(TagProperty, typeof(ToggleButton)).AddValueChanged(row, (_, _) => ShowTools());
        row.Click += (_, _) => Use(tag);
        return row;
    }

    private void Activate(int index)
    {
        _active = index;
        for (int i = 0; i < _rows.Count; i++) _rows[i].Row.Tag = i == index ? "aktiv" : null;
        if (index >= 0 && _rows[index].Tag != null) _rows[index].Row.BringIntoView();
    }

    /// <summary>Row clicked or chosen with Enter: assign or remove, edit when managing.</summary>
    private void Use(ClipTag tag)
    {
        if (_file == null)
        {
            ShowEdit(tag);
            return;
        }
        _store.Set(_file, tag.Id, !_store.For(_file).Any(t => t.Id == tag.Id));
        Done();
    }

    private void OnCreate(object sender, RoutedEventArgs e) => Create();

    private void Create()
    {
        CreateRow.IsChecked = false;
        if (_store.Create(Query.Text, ColorOf(NewColors)) is not { } tag) return;
        if (_file != null) _store.Set(_file, tag.Id, true);
        FillColors(NewColors, _store.NextColor());
        Done();
    }

    private void Done()
    {
        if (Query.Text.Length > 0) Query.Clear();  // ready for the next tag; rebuilds the list
        else Refresh();
        FocusInput();
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ Colors

    private void FillColors(StackPanel panel, string selected)
    {
        panel.Children.Clear();
        foreach (string color in TagPalette.Colors.Contains(selected) ? TagPalette.Colors : [.. TagPalette.Colors, selected])
            panel.Children.Add(new RadioButton
            {
                Style = (Style)FindResource("TagSwatch"),
                Background = TagPalette.Brush(color, 0xFF),
                Tag = color,
                ToolTip = TagPalette.NameOf(color),
                IsChecked = color == selected,
            });
    }

    private static string ColorOf(StackPanel panel) =>
        panel.Children.OfType<RadioButton>().FirstOrDefault(r => r.IsChecked == true)?.Tag as string ?? TagPalette.Colors[0];

    // ------------------------------------------------------------------ Editing and deleting

    private void ShowPage(StackPanel page)
    {
        foreach (var other in new[] { ListPage, EditPage, DeletePage }) other.Visibility = other == page ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ShowEdit(ClipTag tag)
    {
        _editing = tag;
        EditName.Text = tag.Name;
        FillColors(EditColors, tag.Color);
        ShowPage(EditPage);
        UpdateLayout();
        Keyboard.Focus(EditName);
        EditName.SelectAll();
    }

    private void OnEditNameChanged(object sender, TextChangedEventArgs e)
    {
        if (_editing == null) return;
        string name = TagStore.CleanName(EditName.Text);
        bool taken = _store.Find(name) is { } other && other.Id != _editing.Id;
        EditProblem.Text = taken ? L.F("„{0}“ gibt es schon.", name) : "";
        EditProblem.Visibility = taken ? Visibility.Visible : Visibility.Collapsed;
        SaveEdit.IsEnabled = name.Length > 0 && !taken;
    }

    private void OnSaveEdit(object sender, RoutedEventArgs e)
    {
        if (_editing == null || !_store.Edit(_editing.Id, EditName.Text, ColorOf(EditColors))) return;
        BackToList();
        Changed?.Invoke();
    }

    private void OnBack(object sender, RoutedEventArgs e) => BackToList();

    private void BackToList()
    {
        _editing = null;
        ShowPage(ListPage);
        UpdateLayout();
        Refresh();
        FocusInput();
    }

    private void OnAskDelete(object sender, RoutedEventArgs e)
    {
        if (_editing != null) AskDelete(_editing);
    }

    /// <summary>Always ask (also on Del), because a deleted tag does not come back.</summary>
    private void AskDelete(ClipTag tag)
    {
        _editing = tag;
        int count = _store.Count(tag.Id);
        DeleteTitle.Text = L.F("„{0}“ endgültig löschen?", tag.Name);
        DeleteText.Text = count == 0 ? L.T("Das Tag ist an kein Video vergeben.")
            : count == 1 ? L.T("Das Tag ist an 1 Video vergeben. Das Video selbst bleibt erhalten.")
            : L.F("Das Tag ist an {0} Videos vergeben. Die Videos selbst bleiben erhalten.", count);
        ShowPage(DeletePage);
        UpdateLayout();
        Keyboard.Focus(KeepTag);
    }

    private void OnDelete(object sender, RoutedEventArgs e)
    {
        if (_editing == null) return;
        _store.Delete(_editing.Id);
        BackToList();
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ Keyboard

    private void OnKeys(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None) return;
        bool list = ListPage.Visibility == Visibility.Visible, onButton = e.OriginalSource is Button;
        ClipTag? active = list && _active >= 0 && _active < _rows.Count ? _rows[_active].Tag : null;
        switch (e.Key)
        {
            case Key.Escape:
                if (e.IsRepeat) break;
                if (list) CloseRequested?.Invoke();
                else BackToList();
                break;
            case Key.Enter when list:
                if (e.IsRepeat) break;  // held: do not select and deselect again
                if (active != null) Use(active);
                else if (_active >= 0 || e.OriginalSource is RadioButton) Create();
                break;
            case Key.Enter when EditPage.Visibility == Visibility.Visible && !onButton:
                if (!e.IsRepeat) OnSaveEdit(this, e);
                break;
            case Key.Down when list && e.OriginalSource is TextBox && _rows.Count > 0: Activate((_active + 1) % _rows.Count); break;
            case Key.Up when list && e.OriginalSource is TextBox && _rows.Count > 0: Activate(_active <= 0 ? _rows.Count - 1 : _active - 1); break;
            case Key.F2 when active != null: ShowEdit(active); break;
            case Key.Delete when active != null && Query.SelectionLength == 0 && Query.CaretIndex == Query.Text.Length: AskDelete(active); break;
            default: return;
        }
        e.Handled = true;
    }
}
