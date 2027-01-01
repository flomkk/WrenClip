// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
// "Edit uploader": all fields of a .sxcu. A layer in the main window like the other dialogs.
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WrenClip.Settings;

internal sealed class UploaderDialog
{
    private static T Res<T>(string key) => (T)Application.Current.FindResource(key);

    /// <summary>Name/value list. Secret values are masked, "Show" reveals them.</summary>
    private sealed class PairList
    {
        public readonly StackPanel Panel = new();
        private readonly StackPanel _rows = new();
        private readonly List<(TextBox Name, Secret Value)> _fields = [];

        public PairList(Dictionary<string, string> pairs, string label)
        {
            Panel.Children.Add(_rows);
            foreach (var (name, value) in pairs) Add(name, value, label);
            var add = new Button { Content = L.T("Zeile hinzufügen"), Style = Res<Style>("Btn"), MinHeight = 30, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Left };
            System.Windows.Automation.AutomationProperties.SetName(add, label + ": " + L.T("Zeile hinzufügen"));
            add.Click += (_, _) => Add("", "", label).Focus();
            Panel.Children.Add(add);
        }

        private TextBox Add(string name, string value, string label)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(2, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(3, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var key = new TextBox { Text = name, Style = Res<Style>("Input"), Margin = new Thickness(0, 0, 6, 0) };
            System.Windows.Automation.AutomationProperties.SetName(key, label + ": " + L.T("Name"));
            var secret = new Secret(value, label + ": " + L.T("Wert"));
            var remove = new Button { Content = "\uE74D", Style = Res<Style>("BtnIconRemove"), Margin = new Thickness(6, 0, 0, 0), ToolTip = L.T("Zeile entfernen") };
            Grid.SetColumn(secret.Element, 1);
            Grid.SetColumn(remove, 2);
            row.Children.Add(key);
            row.Children.Add(secret.Element);
            row.Children.Add(remove);
            var entry = (key, secret);
            _fields.Add(entry);
            _rows.Children.Add(row);
            remove.Click += (_, _) =>
            {
                _rows.Children.Remove(row);
                _fields.Remove(entry);
            };
            return key;
        }

        /// <summary>null: a name occurs twice or is missing for a value.</summary>
        public Dictionary<string, string>? Read()
        {
            var result = new Dictionary<string, string>();
            foreach (var (name, value) in _fields)
            {
                string key = name.Text.Trim();
                if (key.Length == 0 && value.Value.Length == 0) continue;
                if (key.Length == 0 || !result.TryAdd(key, value.Value)) return null;
            }
            return result;
        }
    }

    /// <summary>Masked field with a show button. Revealed it is a TextBox: DebugLog logs that only with its length.</summary>
    private sealed class Secret
    {
        public readonly Grid Element = new();
        private readonly PasswordBox _hidden = new() { MinHeight = 36, VerticalContentAlignment = VerticalAlignment.Center };
        private readonly TextBox _shown = new() { Style = Res<Style>("Input"), Visibility = Visibility.Collapsed };

        public Secret(string value, string name)
        {
            Element.ColumnDefinitions.Add(new ColumnDefinition());
            Element.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            _hidden.Password = value;
            System.Windows.Automation.AutomationProperties.SetName(_hidden, name);
            System.Windows.Automation.AutomationProperties.SetName(_shown, name);
            var reveal = new Button { Content = L.T("Anzeigen"), Style = Res<Style>("Btn"), MinWidth = 84, Margin = new Thickness(6, 0, 0, 0) };
            reveal.Click += (_, _) =>
            {
                bool show = _shown.Visibility != Visibility.Visible;
                if (show) _shown.Text = _hidden.Password;
                else
                {
                    _hidden.Password = _shown.Text;
                    _shown.Clear();
                }
                _shown.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
                _hidden.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
                reveal.Content = show ? L.T("Verbergen") : L.T("Anzeigen");
            };
            Grid.SetColumn(reveal, 1);
            Element.Children.Add(_hidden);
            Element.Children.Add(_shown);
            Element.Children.Add(reveal);
        }

        public string Value => _shown.Visibility == Visibility.Visible ? _shown.Text : _hidden.Password;
    }

    /// <summary>null = canceled. The passed object stays unchanged.</summary>
    public static UploaderItem? Show(MainWindow owner, UploaderItem item, string title)
    {
        var fields = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };

        TextBlock Label(string text)
        {
            var label = new TextBlock { Text = text, Style = Res<Style>("Label") };
            fields.Children.Add(label);
            return label;
        }
        TextBox Box(string label, string value, string? hint = null)
        {
            Label(label);
            var box = new TextBox { Text = value, Style = Res<Style>("Input") };
            System.Windows.Automation.AutomationProperties.SetName(box, label);
            fields.Children.Add(box);
            if (hint != null) fields.Children.Add(new TextBlock { Text = hint, Style = Res<Style>("Hint"), Margin = new Thickness(0, 4, 0, 0) });
            return box;
        }
        // show and hide heading and content together, depending on the kind of content
        StackPanel Group(string label, UIElement content)
        {
            var group = new StackPanel();
            group.Children.Add(new TextBlock { Text = label, Style = Res<Style>("Label") });
            group.Children.Add(content);
            fields.Children.Add(group);
            return group;
        }

        var name = Box(L.T("Name"), item.Name);
        Label(L.T("Wofür"));
        var types = new WrapPanel();
        CheckBox Type(string text, UploaderTypes type)
        {
            var check = new CheckBox { Content = text, IsChecked = item.Types.HasFlag(type), Style = Res<Style>("Check"), Margin = new Thickness(0, 0, 20, 0) };
            types.Children.Add(check);
            return check;
        }
        var images = Type(L.T("Bilder"), UploaderTypes.ImageUploader);
        var files = Type(L.T("Dateien"), UploaderTypes.FileUploader);
        var texts = Type("Text", UploaderTypes.TextUploader);
        fields.Children.Add(types);

        Label(L.T("Methode"));
        var method = new ComboBox { ItemsSource = UploaderItem.Methods, SelectedItem = item.Method, Width = 160, HorizontalAlignment = HorizontalAlignment.Left };
        System.Windows.Automation.AutomationProperties.SetName(method, L.T("Methode"));
        fields.Children.Add(method);
        var url = Box(L.T("Anfrage-URL"), item.RequestURL);
        var insecure = new TextBlock
        {
            Text = L.T("Ohne https geht alles unverschlüsselt über das Netz, auch dein API-Schlüssel."),
            Foreground = Res<Brush>("DangerBrush"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 0),
        };
        fields.Children.Add(insecure);
        void CheckUrl() => insecure.Visibility = new UploaderItem { RequestURL = url.Text }.IsInsecure ? Visibility.Visible : Visibility.Collapsed;
        url.TextChanged += (_, _) => CheckUrl();
        CheckUrl();

        var parameters = new PairList(item.Parameters, L.T("URL-Parameter"));
        Group(L.T("URL-Parameter"), parameters.Panel);
        var headers = new PairList(item.Headers, "Header");
        Group("Header", headers.Panel);

        Label(L.T("Inhalt der Anfrage"));
        var body = new ComboBox { Width = 260, HorizontalAlignment = HorizontalAlignment.Left };
        System.Windows.Automation.AutomationProperties.SetName(body, L.T("Inhalt der Anfrage"));
        foreach (UploaderBody value in Enum.GetValues<UploaderBody>())
            body.Items.Add(new ComboBoxItem { Content = value == UploaderBody.None ? L.T("Keiner") : value.ToString(), Tag = value });
        body.SelectedIndex = (int)item.Body;
        fields.Children.Add(body);

        var arguments = new PairList(item.Arguments, L.T("Argumente"));
        var argumentGroup = Group(L.T("Argumente"), arguments.Panel);
        var fileName = new TextBox { Text = item.FileFormName, Style = Res<Style>("Input") };
        System.Windows.Automation.AutomationProperties.SetName(fileName, L.T("Feldname der Datei"));
        var fileGroup = Group(L.T("Feldname der Datei"), fileName);

        var dataPanel = new StackPanel();
        var data = new TextBox { Text = item.Data, Style = Res<Style>("Input"), AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 110, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = item.Data.Length > 0 ? Visibility.Collapsed : Visibility.Visible };
        System.Windows.Automation.AutomationProperties.SetName(data, L.T("Daten"));
        var showData = new Button { Content = L.T("Daten anzeigen"), Style = Res<Style>("Btn"), HorizontalAlignment = HorizontalAlignment.Left, Visibility = item.Data.Length > 0 ? Visibility.Visible : Visibility.Collapsed };
        showData.Click += (_, _) =>
        {
            data.Visibility = Visibility.Visible;
            showData.Visibility = Visibility.Collapsed;
        };
        dataPanel.Children.Add(showData);
        dataPanel.Children.Add(data);
        var dataGroup = Group(L.T("Daten"), dataPanel);

        void UpdateBody()
        {
            var kind = (UploaderBody)((ComboBoxItem)body.SelectedItem).Tag;
            argumentGroup.Visibility = kind is UploaderBody.MultipartFormData or UploaderBody.FormURLEncoded ? Visibility.Visible : Visibility.Collapsed;
            fileGroup.Visibility = kind == UploaderBody.MultipartFormData ? Visibility.Visible : Visibility.Collapsed;
            dataGroup.Visibility = kind is UploaderBody.JSON or UploaderBody.XML ? Visibility.Visible : Visibility.Collapsed;
        }
        body.SelectionChanged += (_, _) => UpdateBody();
        UpdateBody();

        var link = Box(L.T("Link (URL)"), item.URL, L.T("Zum Beispiel {json:data.link}. Leer: Die ganze Antwort ist der Link."));
        var thumbnail = Box(L.T("Vorschaubild-URL"), item.ThumbnailURL);
        var deletion = Box(L.T("Lösch-URL"), item.DeletionURL);
        var error = Box(L.T("Fehlermeldung"), item.ErrorMessage, L.T("Zum Beispiel {json:error}"));

        var problem = new TextBlock { Foreground = Res<Brush>("DangerBrush"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 10, 0, 0) };
        var save = new Button { Content = L.T("Speichern"), Style = Res<Style>("BtnPrimary"), MinWidth = 120, Margin = new Thickness(8, 0, 0, 0) };
        var cancel = new Button { Content = L.T("Abbrechen"), Style = Res<Style>("Btn"), MinWidth = 100 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);

        var layout = new DockPanel { Margin = new Thickness(22) };
        var head = new TextBlock { Text = title, FontSize = 18, FontFamily = Res<FontFamily>("DisplayFont"), FontWeight = FontWeights.SemiBold };
        DockPanel.SetDock(head, Dock.Top);
        DockPanel.SetDock(buttons, Dock.Bottom);
        DockPanel.SetDock(problem, Dock.Bottom);
        layout.Children.Add(head);
        layout.Children.Add(buttons);
        layout.Children.Add(problem);
        layout.Children.Add(new ScrollViewer { Content = fields, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false });

        var card = new Border
        {
            Width = 640, MaxHeight = 760,
            Background = Res<Brush>("PanelBrush"), BorderBrush = Res<Brush>("MenuStrokeBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Child = layout,
        };
        var scrim = new Grid { Background = Res<Brush>("ScrimBrush") };
        var floating = SoftShadow.Under(card, Elevation.Dialog, room: false);
        floating.Margin = new Thickness(24);
        floating.HorizontalAlignment = HorizontalAlignment.Center;
        floating.VerticalAlignment = VerticalAlignment.Center;
        scrim.Children.Add(floating);
        KeyboardNavigation.SetTabNavigation(scrim, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetControlTabNavigation(scrim, KeyboardNavigationMode.Cycle);

        UploaderItem? result = null;
        var frame = new DispatcherFrame();
        void Close() => frame.Continue = false;

        UploaderItem? Collect()
        {
            var p = parameters.Read();
            var h = headers.Read();
            var a = arguments.Read();
            string Fail(string text)
            {
                problem.Text = text;
                problem.Visibility = Visibility.Visible;
                return text;
            }
            if (url.Text.Trim().Length == 0) { Fail(L.T("Trag die Anfrage-URL ein.")); return null; }
            if (p == null || h == null || a == null) { Fail(L.T("In den Listen fehlt ein Name oder einer kommt doppelt vor.")); return null; }
            var kind = (UploaderBody)((ComboBoxItem)body.SelectedItem).Tag;
            if (kind == UploaderBody.MultipartFormData && fileName.Text.Trim().Length == 0 && (images.IsChecked == true || files.IsChecked == true))
            { Fail(L.T("Trag den Feldnamen der Datei ein, oft „file“.")); return null; }
            var copy = item.Clone();
            copy.Name = name.Text.Trim();
            copy.Types = copy.Types & (UploaderTypes.URLShortener | UploaderTypes.URLSharingService)
                | (images.IsChecked == true ? UploaderTypes.ImageUploader : 0)
                | (files.IsChecked == true ? UploaderTypes.FileUploader : 0)
                | (texts.IsChecked == true ? UploaderTypes.TextUploader : 0);
            copy.Method = (string)method.SelectedItem;
            copy.RequestURL = url.Text.Trim();
            copy.Parameters = p;
            copy.Headers = h;
            copy.Body = kind;
            copy.Arguments = a;
            copy.FileFormName = fileName.Text.Trim();
            copy.Data = data.Text;
            copy.URL = link.Text.Trim();
            copy.ThumbnailURL = thumbnail.Text.Trim();
            copy.DeletionURL = deletion.Text.Trim();
            copy.ErrorMessage = error.Text.Trim();
            return copy;
        }

        string initial = "";
        save.Click += (_, _) =>
        {
            if (Collect() is not { } collected) return;
            result = collected;
            Close();
        };
        void Cancel()
        {
            // do not lose everything typed by accident
            if (initial.Length > 0 && (Collect() is not { } now || now.ToSxcu() != initial)
                && !AppDialog.Confirm(owner, L.T("Änderungen verwerfen?"), L.T("Die Änderungen an diesem Uploader gehen verloren."), L.T("Verwerfen"), danger: true)) return;
            problem.Visibility = Visibility.Collapsed;
            Close();
        }
        cancel.Click += (_, _) => Cancel();
        KeyFocus.SetHome(scrim, scrim);
        scrim.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.OriginalSource is ComboBoxItem || method.IsDropDownOpen || body.IsDropDownOpen) return;
            e.Handled = true;
            Cancel();
        };

        Grid host = owner.DialogHost;
        IInputElement? previous = Keyboard.FocusedElement;
        host.Children.Add(scrim);
        host.Visibility = Visibility.Visible;
        AppDialog.Hold(true);
        Motion.Pop(card, 0.97, 180);
        scrim.Dispatcher.BeginInvoke(() =>
        {
            initial = Collect()?.ToSxcu() ?? "";
            problem.Visibility = Visibility.Collapsed;
            name.Focus();
        }, DispatcherPriority.Input);
        try
        {
            DebugLog.Write("DIALOG", "Open: uploader editor");
            Dispatcher.PushFrame(frame);
        }
        finally
        {
            host.Children.Remove(scrim);
            host.Visibility = host.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            AppDialog.Hold(host.Children.Count > 0);
            if (previous is UIElement element && element.IsVisible) element.Focus();
            DebugLog.Write("DIALOG", "Closed: uploader editor");
        }
        return result;
    }
}
