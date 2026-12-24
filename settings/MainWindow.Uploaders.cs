// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;

namespace WrenClip.Settings;

// "Screenshots" page: after capture, custom uploaders, import from ShareX. Plus "Edit" and "Upload" in the Screenshots tab.
// Uploaders are saved immediately; which one is chosen is in the settings (Save/Discard).
public partial class MainWindow
{
    private sealed class UploaderRow
    {
        public required UploaderEntry Entry { get; init; }
        public string Name => Entry.Name;
        public required string Info { get; init; }
        public bool Usable => Entry.Item != null;
        public override string ToString() => Name;
    }

    private List<UploaderEntry> _uploaders = [];
    private string _imageUploader = "", _fileUploader = "", _textUploader = "";

    private void FillScreenshots(JsonObject section)
    {
        var s = ShotSettings.From(section);
        ShotEdit.IsChecked = s.Edit;
        ShotSave.IsChecked = s.Save;
        ShotCopyImage.IsChecked = s.CopyImage;
        ShotUpload.IsChecked = s.Upload;
        ShotCopyLink.IsChecked = s.CopyLink;
        ShotOpenLink.IsChecked = s.OpenLink;
        ShotCursor.IsChecked = section.Get("showCursor", false);
        _imageUploader = s.ImageUploader;
        _fileUploader = s.FileUploader;
        _textUploader = s.TextUploader;
        RefreshUploaderList();
        UpdateShotSteps();
    }

    private void OnShotStepChanged(object sender, RoutedEventArgs e) => UpdateShotSteps();

    /// <summary>Numbers only for the steps that really happen; the link steps need "Upload".</summary>
    private void UpdateShotSteps()
    {
        if (ShotOpenLink == null) return;
        bool upload = ShotUpload.IsChecked == true;
        int number = 0;
        foreach (var (row, box, hint, needsUpload) in new[]
        {
            (ShotEditRow, ShotEdit, L.T("Zeichnen, zuschneiden und verpixeln"), false),
            (ShotSaveRow, ShotSave, L.T("Als PNG in Bilder\\WrenClip"), false),
            (ShotCopyImageRow, ShotCopyImage, L.T("Zum Einfügen mit Strg+V"), false),
            (ShotUploadRow, ShotUpload, L.T("Mit dem Uploader für Bilder"), false),
            (ShotCopyLinkRow, ShotCopyLink, L.T("In die Zwischenablage"), true),
            (ShotOpenLinkRow, ShotOpenLink, L.T("Im Browser"), true),
        })
        {
            row.Number = box.IsChecked == true && (upload || !needsUpload) ? (++number).ToString() : "";
            row.Hint = needsUpload && !upload ? L.T("Braucht „Hochladen“") : hint;
        }
    }

    private void CollectScreenshots(JsonObject section)
    {
        section["edit"] = ShotEdit.IsChecked == true;
        section["save"] = ShotSave.IsChecked == true;
        section["copyImage"] = ShotCopyImage.IsChecked == true;
        section["upload"] = ShotUpload.IsChecked == true;
        section["copyLink"] = ShotCopyLink.IsChecked == true;
        section["openLink"] = ShotOpenLink.IsChecked == true;
        section["showCursor"] = ShotCursor.IsChecked == true;
        section["imageUploader"] = _imageUploader;
        section["fileUploader"] = _fileUploader;
        section["textUploader"] = _textUploader;
    }

    private void RefreshUploaderList()
    {
        try
        {
            _uploaders = UploaderStore.Load();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _uploaders = [];
            StatusText.Text = L.F("Die Uploader sind nicht lesbar: {0}", ex.Message);
        }
        foreach (var old in UploaderCard.Children.OfType<SettingRow>().ToList()) UploaderCard.Children.Remove(old);
        foreach (var entry in _uploaders)
            UploaderCard.Children.Insert(UploaderCard.Children.IndexOf(UploaderFoot), UploaderLine(new UploaderRow { Entry = entry, Info = UploaderInfo(entry.Item) }));
        UploaderFoot.BorderThickness = new Thickness(0, _uploaders.Count > 0 ? 1 : 0, 0, 0);
        UploaderCount.Text = _uploaders.Count == 0 ? L.T("Noch kein eigener Uploader") : L.F("{0} Uploader", _uploaders.Count);
    }

    private SettingRow UploaderLine(UploaderRow data)
    {
        var test = new Button { Style = (Style)FindResource("Btn"), Content = L.T("Testen"), IsEnabled = data.Usable };
        ButtonGlyph.SetGlyph(test, "\uE768");
        test.Click += OnTestUploader;
        AutomationProperties.SetName(test, L.F("„{0}“ testen", data.Name));
        var more = new Button { Style = (Style)FindResource("BtnIcon"), Content = "\uE712", ToolTip = L.T("Mehr"), Margin = new Thickness(8, 0, 0, 0) };
        AutomationProperties.SetName(more, L.F("Mehr zu „{0}“", data.Name));
        more.Click += (_, _) => OpenUploaderMenu(more, data);
        var row = new SettingRow
        {
            Glyph = "\uE898", Title = data.Name, Hint = UploaderUse(data), DataContext = data, ToolTip = data.Info,
            Content = new StackPanel { Orientation = Orientation.Horizontal, Children = { test, more } },
        };
        SettingRow.SetKeywords(row, data.Info);
        return row;
    }

    /// <summary>What the uploader is chosen for, e.g. "For files and text".</summary>
    private string UploaderUse(UploaderRow data)
    {
        if (data.Entry.Item is not { } item) return data.Info;
        var uses = new List<string>();
        if (_imageUploader == data.Entry.Id) uses.Add(L.T("Bilder"));
        if (_fileUploader == data.Entry.Id) uses.Add(L.T("Dateien"));
        if (_textUploader == data.Entry.Id) uses.Add("Text");
        string text = uses.Count == 0 ? L.T("Nicht ausgewählt")
            : L.F("Für {0}", uses.Count == 1 ? uses[0] : L.F("{0} und {1}", string.Join(", ", uses.Take(uses.Count - 1)), uses[^1]));
        return item.IsInsecure ? text + ", " + L.T("unverschlüsselt (http)") : text;
    }

    private void OpenUploaderMenu(Button button, UploaderRow data)
    {
        var menu = new ContextMenu { PlacementTarget = button, Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        MenuItem Add(string header, string glyph, RoutedEventHandler click, bool enabled = true)
        {
            var item = new MenuItem { Header = header, Tag = glyph, DataContext = data, IsEnabled = enabled };
            item.Click += click;
            menu.Items.Add(item);
            return item;
        }
        menu.Items.Add(new MenuItem { Header = L.T("Verwenden für"), IsEnabled = false });
        void Use(string header, UploaderTypes type, string chosen, Action<string> choose)
        {
            bool on = chosen == data.Entry.Id;
            var item = Add(header, on ? "\uE73E" : "", (_, _) =>
            {
                choose(on ? "" : data.Entry.Id);  // choosing it again takes back the selection
                RefreshUploaderList();
                UpdateSaveBar();
            }, data.Entry.Item is { } i && (on || i.Types == UploaderTypes.None || i.Types.HasFlag(type)));
            item.IsCheckable = true;
            item.IsChecked = on;
        }
        Use(L.T("Bilder"), UploaderTypes.ImageUploader, _imageUploader, id => _imageUploader = id);
        Use(L.T("Dateien"), UploaderTypes.FileUploader, _fileUploader, id => _fileUploader = id);
        Use("Text", UploaderTypes.TextUploader, _textUploader, id => _textUploader = id);
        menu.Items.Add(new Separator());
        Add(L.T("Bearbeiten"), "\uE70F", OnEditUploader, data.Usable);
        Add(L.T("Duplizieren"), "\uE8C8", OnDuplicateUploader, data.Usable);
        Add(L.T("Exportieren"), "\uE72D", OnExportUploader, data.Usable);
        menu.Items.Add(new Separator());
        Add(L.T("Löschen"), "\uE74D", OnDeleteUploader).Style = (Style)FindResource("MenuItemDanger");
        menu.IsOpen = true;
    }

    private void OnAddUploaderMenu(object sender, RoutedEventArgs e)
    {
        var menu = AddUploaderButton.ContextMenu;
        menu.PlacementTarget = AddUploaderButton;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
        menu.IsOpen = true;
    }

    private static string UploaderInfo(UploaderItem? item)
    {
        if (item == null) return L.T("Auf diesem PC nicht lesbar (anderes Windows-Konto). Neu importieren.");
        var kinds = new List<string>();
        if (item.Types.HasFlag(UploaderTypes.ImageUploader)) kinds.Add(L.T("Bilder"));
        if (item.Types.HasFlag(UploaderTypes.FileUploader)) kinds.Add(L.T("Dateien"));
        if (item.Types.HasFlag(UploaderTypes.TextUploader)) kinds.Add("Text");
        string info = item.Host.Length > 0 ? item.Host : item.Method;
        if (kinds.Count > 0) info += ", " + string.Join(", ", kinds);
        if (item.IsInsecure) info += ", " + L.T("unverschlüsselt (http)");
        return info;
    }

    /// <summary>A new uploader is chosen right away wherever none is set yet.</summary>
    private void SelectIfNone(string id, UploaderTypes types)
    {
        bool Free(string current) => _uploaders.All(u => u.Id != current);
        if (types.HasFlag(UploaderTypes.ImageUploader) && Free(_imageUploader)) _imageUploader = id;
        if (types.HasFlag(UploaderTypes.FileUploader) && Free(_fileUploader)) _fileUploader = id;
        if (types.HasFlag(UploaderTypes.TextUploader) && Free(_textUploader)) _textUploader = id;
    }

    /// <summary>Report a save error when changing the uploaders. true = it worked.</summary>
    private bool TryStore(Action change)
    {
        try
        {
            change();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            Fail(L.F("Der Uploader konnte nicht gespeichert werden: {0}", ex.Message));
            return false;
        }
    }

    private static UploaderRow? UploaderOf(object sender) => (sender as FrameworkElement)?.DataContext as UploaderRow;

    private void OnAddUploader(object sender, RoutedEventArgs e)
    {
        var fresh = new UploaderItem { Types = UploaderTypes.ImageUploader | UploaderTypes.FileUploader, FileFormName = "file" };
        if (UploaderDialog.Show(this, fresh, L.T("Uploader hinzufügen")) is not { } item) return;
        AddUploaders([item]);
    }

    private void OnEditUploader(object sender, RoutedEventArgs e)
    {
        if (UploaderOf(sender) is not { Entry: { Item: { } item } entry }) return;
        if (UploaderDialog.Show(this, item, L.T("Uploader bearbeiten")) is not { } changed) return;
        if (TryStore(() => UploaderStore.Update(entry.Id, changed))) RefreshUploaderList();
    }

    private void OnDuplicateUploader(object sender, RoutedEventArgs e)
    {
        if (UploaderOf(sender) is not { Entry.Item: { } item }) return;
        var copy = item.Clone();
        for (int i = 1; _uploaders.Any(u => u.Item?.SameAs(copy) == true); i++)
            copy.Name = i == 1 ? L.F("{0} (Kopie)", item.DisplayName) : L.F("{0} (Kopie {1})", item.DisplayName, i);
        if (TryStore(() => UploaderStore.Add(copy))) RefreshUploaderList();
    }

    private void OnDeleteUploader(object sender, RoutedEventArgs e)
    {
        if (UploaderOf(sender) is not { Entry: var entry }) return;
        if (!AppDialog.Confirm(this, L.T("Uploader löschen?"), L.F("„{0}“ wird samt gespeichertem Schlüssel gelöscht.", entry.Name), L.T("Endgültig löschen"),
                               danger: true, detail: L.T("Das lässt sich nicht rückgängig machen."))) return;
        if (!TryStore(() => UploaderStore.Remove(entry.Id))) return;
        if (_imageUploader == entry.Id) _imageUploader = "";
        if (_fileUploader == entry.Id) _fileUploader = "";
        if (_textUploader == entry.Id) _textUploader = "";
        RefreshUploaderList();
        UpdateSaveBar();
    }

    // ------------------------------------------------------------------ import and export

    /// <returns>Number of newly created uploaders.</returns>
    private int AddUploaders(IReadOnlyList<UploaderItem> items, List<string>? ids = null)
    {
        int added = 0;
        TryStore(() =>
        {
            foreach (var item in items)
            {
                var (id, isNew) = UploaderStore.Add(item);
                ids?.Add(id);
                if (isNew) added++;
            }
        });
        RefreshUploaderList();
        foreach (var entry in _uploaders.Where(u => items.Count == 1 && u.Item?.SameAs(items[0]) == true)) SelectIfNone(entry.Id, entry.Item!.Types);
        RefreshUploaderList();
        UpdateSaveBar();
        return added;
    }

    private void OnImportShareX(object sender, RoutedEventArgs e)
    {
        string path = ShareXImport.DefaultPath;
        if (!File.Exists(path))
        {
            var dlg = new OpenFileDialog { Title = L.T("UploadersConfig.json von ShareX wählen"), Filter = "UploadersConfig.json|UploadersConfig*.json|JSON|*.json" };
            if (dlg.ShowDialog(this) != true) return;
            path = dlg.FileName;
        }
        ImportShareX(path);
    }

    private void ImportShareX(string path)
    {
        ShareXImport.Result found;
        try
        {
            found = ShareXImport.Read(path);
        }
        catch (FormatException ex)
        {
            Fail(ex.Message);
            return;
        }
        if (found.Items.Count == 0)
        {
            Fail(L.T("In ShareX sind keine eigenen Uploader eingerichtet."));
            return;
        }
        var ids = new List<string>();
        int added = AddUploaders(found.Items, ids);
        if (ids.Count < found.Items.Count) return;  // The message has already appeared
        // Take over the ones chosen in ShareX
        if (found.Image >= 0) _imageUploader = ids[found.Image];
        if (found.File >= 0) _fileUploader = ids[found.File];
        if (found.Text >= 0) _textUploader = ids[found.Text];
        RefreshUploaderList();
        UpdateSaveBar();
        var lines = new List<string> { L.F("Neu übernommen: {0}. Schon vorhanden: {1}.", added, found.Items.Count - added) };
        if (found.Broken > 0) lines.Add(L.F("Nicht lesbar: {0}.", found.Broken));
        if (found.Items.Any(i => i.IsInsecure)) lines.Add(L.T("Achtung: Mindestens einer sendet unverschlüsselt über http, auch den Schlüssel."));
        if (IsDirty) lines.Add(L.T("Die Auswahl der Uploader gilt erst nach „Speichern“."));
        AppDialog.Notify(this, L.T("Aus ShareX übernommen"), string.Join("\n", lines), DialogKind.Info);
    }

    private void OnImportSxcuFile(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = L.T("Uploader-Datei öffnen"), Filter = L.T("ShareX-Uploader") + " (*.sxcu)|*.sxcu|JSON|*.json", Multiselect = true };
        if (dlg.ShowDialog(this) != true) return;
        var items = new List<UploaderItem>();
        foreach (string file in dlg.FileNames)
        {
            try
            {
                if (new FileInfo(file).Length > UploaderItem.MaxFileBytes) throw new FormatException(L.T("Das ist keine Uploader-Datei (.sxcu)."));
                items.Add(UploaderItem.Parse(File.ReadAllText(file)));
            }
            catch (Exception ex) when (ex is FormatException or IOException or UnauthorizedAccessException)
            {
                Fail(Path.GetFileName(file) + ": " + ex.Message);
            }
        }
        FinishImport(items);
    }

    private void OnImportSxcuClipboard(object sender, RoutedEventArgs e)
    {
        UploaderItem item;
        try
        {
            item = UploaderItem.Parse(Clipboard.GetText());
        }
        catch (FormatException)
        {
            Fail(L.T("In der Zwischenablage liegt kein Uploader (.sxcu)."));
            return;
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            Fail(L.F("Zwischenablage nicht verfügbar: {0}", ex.Message));
            return;
        }
        FinishImport([item]);
    }

    private void FinishImport(List<UploaderItem> items)
    {
        if (items.Count == 0) return;
        // A third-party uploader will receive your pictures from now on: say beforehand where to
        string targets = string.Join(", ", items.Select(i => i.Host.Length > 0 ? i.Host : i.DisplayName).Distinct());
        string message = L.F("Was du damit hochlädst, geht an {0}.", targets);
        if (items.Any(i => i.IsInsecure)) message += "\n" + L.T("Die Verbindung ist unverschlüsselt (http).");
        if (!AppDialog.Confirm(this, L.T("Uploader hinzufügen?"), message, L.T("Hinzufügen"), detail: L.T("Füge nur Uploader aus Quellen hinzu, denen du vertraust."))) return;
        int added = AddUploaders(items);
        StatusText.Text = added > 0 ? L.F("Uploader hinzugefügt: {0}", added) : L.T("Diesen Uploader gibt es schon.");
    }

    private void OnExportUploader(object sender, RoutedEventArgs e)
    {
        if (UploaderOf(sender) is not { Entry.Item: { } item }) return;
        if (!AppDialog.Confirm(this, L.T("Uploader exportieren?"), L.T("Die Datei enthält deinen API-Schlüssel und alle Zugangsdaten im Klartext."),
                               L.T("Exportieren"), detail: L.T("Gib sie nicht weiter und lösche sie, wenn du sie nicht mehr brauchst."))) return;
        var dlg = new SaveFileDialog { Title = L.T("Uploader exportieren"), FileName = CleanFileName(item.DisplayName) + ".sxcu", Filter = L.T("ShareX-Uploader") + " (*.sxcu)|*.sxcu" };
        if (dlg.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dlg.FileName, item.ToSxcu(), new System.Text.UTF8Encoding(false));
            Okay(L.T("Uploader exportiert"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Fail(L.F("Die Datei konnte nicht gespeichert werden: {0}", ex.Message));
        }
    }

    // ------------------------------------------------------------------ test

    private async void OnTestUploader(object sender, RoutedEventArgs e)
    {
        if (UploaderOf(sender) is not { Entry: { Item: { } item } entry }) return;
        bool textOnly = item.Types == UploaderTypes.TextUploader;
        string host = item.Host.Length > 0 ? item.Host : L.T("die Adresse, die beim Hochladen gewählt wird");
        string message = textOnly ? L.F("Ein kurzer Testtext wird an {0} hochgeladen.", host) : L.F("Ein kleines Testbild wird an {0} hochgeladen.", host);
        if (item.IsInsecure) message += "\n" + L.T("Die Verbindung ist unverschlüsselt (http).");
        if (!AppDialog.Confirm(this, L.T("Uploader testen?"), message, L.T("Testen"), detail: L.T("Der Test landet dort wie jeder andere Upload."))) return;
        await TestUploaderAsync(entry.Name, item, textOnly);
    }

    private async Task TestUploaderAsync(string name, UploaderItem item, bool textOnly)
    {
        UploadResult? result = null;
        string problem = "", response = "";
        var progress = AppDialog.OpenProgress(this, L.T("Wird hochgeladen"), name);
        try
        {
            var source = textOnly ? UploadSource.FromText("WrenClip test") : UploadSource.FromBytes("wrenclip-test.png", ShotFlow.Png(TestPicture()));
            result = await CustomUploader.UploadAsync(item, source, new UploaderUi.Prompts(),
                new Progress<double>(f => progress.Show(f, f >= 1 ? L.T("Warte auf die Antwort …") : L.F("{0} % gesendet", (int)(f * 100)))), progress.Token);
            response = result.Response;
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (UploadException ex)
        {
            problem = ex.Message;
            response = ex.Response;
        }
        finally
        {
            progress.Dispose();
        }

        // Link and response are in text boxes: DebugLog logs only their length
        var extra = new StackPanel { Margin = new Thickness(0, 0, 14, 0) };  // Room for the scroll bar
        void Field(string label, string value, double height = 0)
        {
            if (value.Length == 0) return;
            extra.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("Label"), Margin = new Thickness(0, 8, 0, 4) });
            var box = new TextBox { Text = value.Length > 4000 ? value[..4000] + "…" : value, Style = (Style)FindResource("Input"), IsReadOnly = true, Width = 400 };
            if (height > 0)
            {
                box.Height = height;
                box.AcceptsReturn = true;
                box.TextWrapping = TextWrapping.Wrap;
                box.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            }
            extra.Children.Add(box);
        }
        Field("Link", result?.Url ?? "");
        Field(L.T("Vorschaubild-URL"), result?.ThumbnailUrl ?? "");
        Field(L.T("Lösch-URL"), result?.DeletionUrl ?? "");
        Field(L.T("Antwort des Servers"), response, 54);
        string title = result != null ? L.T("Test gelungen") : L.T("Test fehlgeschlagen");
        string text = result != null ? L.F("{0} hat den Test angenommen (HTTP {1}).", item.Host, result.Status) : problem.Split('\n')[0];
        if (result is { Url.Length: > 0 })
        {
            if (AppDialog.Ask(this, title, text, L.T("Link kopieren"), L.T("Schließen"), extra, kind: DialogKind.Info) && !await ShotFlow.CopyTextAsync(result.Url))
                Fail(L.T("Der Link ließ sich nicht kopieren."));
        }
        else AppDialog.Ask(this, title, text, L.T("Schließen"), null, extra, kind: result != null ? DialogKind.Info : DialogKind.Error);
    }

    private static BitmapSource TestPicture()
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(new SolidColorBrush(Color.FromRgb(0x17, 0x18, 0x1A)), null, new Rect(0, 0, 320, 180));
            var text = new FormattedText("WrenClip Test", System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 28, Brushes.White, 1);
            dc.DrawText(text, new Point((320 - text.Width) / 2, (180 - text.Height) / 2));
        }
        var image = new RenderTargetBitmap(320, 180, 96, 96, PixelFormats.Pbgra32);
        image.Render(visual);
        image.Freeze();
        return image;
    }

    // ------------------------------------------------------------------ Screenshots tab: region, edit, upload

    private void OnCaptureRegion(object sender, RoutedEventArgs e)
    {
        if (!CoreWindow.IsRunning)
        {
            Fail(L.T("WrenClip läuft nicht. Starte es, dann kannst du einen Bereich aufnehmen."));
            return;
        }
        CoreWindow.Send(CoreAction.Region);
    }

    private void OnShotEditImage(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row) EditShot(row);
    }

    private async void EditShot(RecordingRow row)
    {
        if (IsGif(row))
        {
            Fail(L.T("GIFs lassen sich hier nicht bearbeiten. Öffne den Clip im Editor und erstell das GIF neu."));
            return;
        }
        BitmapSource? image = await Task.Run(() => LoadImage(row.FilePath, 0));
        if (image == null)
        {
            Fail(L.T("Das Bild lässt sich nicht lesen."));
            return;
        }
        var settings = ShotSettings.Load();
        var editor = new ImageEditorWindow(image, row.DisplayTitle, ShotFlow.Find(settings.ImageUploader) != null) { Owner = this };
        editor.ShowDialog();
        if (editor.Result.Outcome == EditorOutcome.Cancelled) return;
        string path;
        try
        {
            // Always a new file next to the original
            path = ShotFlow.SaveImage(editor.Result.Image ?? image, null, Path.GetFileNameWithoutExtension(row.FilePath), Path.GetDirectoryName(row.FilePath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or System.Runtime.InteropServices.ExternalException)
        {
            Fail(L.F("Speichern fehlgeschlagen: {0}", ex.Message));
            return;
        }
        CloseShot();
        await RefreshScreenshotsAsync();
        ShotsInfo.Text = L.F("Als „{0}“ gespeichert", Path.GetFileName(path));
        if (editor.Result.Outcome == EditorOutcome.Upload) await ShotFlow.UploadFileAsync(path);
    }

    private async void OnShotUploadImage(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row) return;
        if (ShotFlow.Find(ShotSettings.Load().ImageUploader) is not { Item: { } item } uploader)
        {
            if (AppDialog.Confirm(this, L.T("Kein Uploader gewählt"), L.T("Für Bilder ist noch kein Uploader gewählt."), L.T("Einstellungen öffnen")))
            {
                Tabs.SelectedItem = ScreenshotsTab;
                ShowView(true);
            }
            return;
        }
        if (!AppDialog.Confirm(this, L.T("Bild hochladen?"), L.F("„{0}“ wird mit „{1}“ an {2} hochgeladen.", row.DisplayTitle, uploader.Name, item.Host), L.T("Hochladen"))) return;
        await ShotFlow.UploadFileAsync(row.FilePath);
    }

    // ------------------------------------------------------------------ "Uploads" tab: own uploads

    private static List<UploadRow> CustomUploadRows() => UploadHistory.Load().Select(u => new UploadRow(
        u.File,
        u.Error.Length > 0 ? L.T("Fehlgeschlagen") : L.T("Fertig"),
        u.Error.Length > 0 ? u.Error : u.Url)
    { Uploader = u.Uploader, Link = u.Url, Deletion = u.DeletionUrl }).ToList();

    private async void OnCopyUploadLink(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not UploadRow { Link.Length: > 0 } row) return;
        var button = (Button)sender;
        if (!await ShotFlow.CopyTextAsync(row.Link)) Fail(L.T("Der Link ließ sich nicht kopieren."));
        else
        {
            button.Content = L.T("Kopiert");
            await Task.Delay(1500);
            button.Content = L.T("Link kopieren");
        }
    }

    private void OnOpenDeletionLink(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not UploadRow { Deletion.Length: > 0 } row) return;
        if (AppDialog.Confirm(this, L.T("Upload löschen?"), L.F("Der Löschlink für „{0}“ wird im Browser geöffnet. Das entfernt die Datei beim Anbieter.", row.File),
                              L.T("Löschlink öffnen"), danger: true)) ShotFlow.OpenLink(row.Deletion);
    }
}
