// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Globalization;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using TitleLayer = WrenClip.Settings.EditTitle;  // Alias: "EditTitle" is already the name of the heading in the window's header

namespace WrenClip.Settings;

// "Graphics" tab of the edit view: titles and text as layers over the picture (Premiere: Graphics / Texts).
// The UI only fills the model (EditProject.Titles); drawing happens in the export by the core, here only the preview.
public partial class MainWindow
{
    private TitleLayer? _titleSel;
    private TitleOverlay? _titleOverlay;
    private string _titlesJson = "";        // State of the layers at the last build of the cards
    private bool _titleGrab;                // only one step for "Undo" within one input
    private bool _titlesWired;

    private static readonly string[] TitleFonts = "Segoe_UI|Segoe_UI_Variable_Display|Arial|Bahnschrift|Impact|Georgia|Consolas|Trebuchet_MS".Replace('_', ' ').Split('|');
    private static readonly string[] TitleColors = ["#FFFFFF", "#F2B01E", "#FF5C5C", "#4FD18B", "#4DA3FF", "#000000"];

    /// <summary>Once when building the edit view: insert the preview layer over the video.</summary>
    private void InitTitles()
    {
        if (_titlesWired) return;
        _titlesWired = true;
        _titleOverlay = new TitleOverlay { IsHitTestVisible = false };
        int at = VideoContent.Children.IndexOf(CropArea);
        VideoContent.Children.Insert(at < 0 ? VideoContent.Children.Count : at, _titleOverlay);
        VideoContent.SizeChanged += (_, _) => RefreshTitlePreview();
        Timeline.TitleClicked += layer => { _titleSel = layer; TabTitles.IsChecked = true; BuildTitlePage(); RefreshTitlePreview(); };
        Timeline.TitlesChanging += RefreshTitlePreview;
    }

    private string TitlesJson() => _edit == null ? "" : JsonSerializer.Serialize(_edit.Titles);

    /// <summary>Called by LoadInspector: rebuild the cards if the layers were changed from outside (undo, another clip).</summary>
    private void RefreshTitles()
    {
        InitTitles();
        if (_edit == null || PageTitles == null) return;
        string json = TitlesJson();
        if (json != _titlesJson)
        {
            _titlesJson = json;
            if (_titleSel != null && !_edit.Titles.Contains(_titleSel)) _titleSel = null;
            _titleSel ??= _edit.Titles.FirstOrDefault();
            BuildTitlePage();
        }
        SyncTimelineTitle();
        RefreshTitlePreview();
    }

    /// <summary>An input changes the layer directly; only the first character adds a step for "Undo".</summary>
    private void TitleEdit(Action<TitleLayer> change, bool rebuild = false)
    {
        if (_edit == null || _titleSel is not { } layer || _edLoading) return;
        if (!_titleGrab)
        {
            _undo.Push(_edit.ToJson());
            _redo.Clear();
            _titleGrab = true;
        }
        change(layer);
        _titlesJson = TitlesJson();
        UndoButton.IsEnabled = true;
        RedoButton.IsEnabled = false;
        SaveDraft();
        Timeline.Redraw();
        RefreshTitlePreview();
        RefreshExportState();
        if (rebuild) BuildTitlePage();
    }

    private void EndTitleGrab() => _titleGrab = false;

    /// <summary>The timeline highlights the bar of the selected card.</summary>
    private void SyncTimelineTitle()
    {
        if (Timeline.SelectedTitle == _titleSel) return;
        Timeline.SelectedTitle = _titleSel;
        Timeline.Redraw();
    }

    private void OnAddTitle(object sender, RoutedEventArgs e)
    {
        if (_edit == null) return;
        double length = Math.Min(3, _edit.OutputLength), at = Math.Min(Timeline.SeqPosition, _edit.OutputLength - Math.Min(length, 0.5));  // at the end: move inwards
        length = Math.Min(length, _edit.OutputLength - at);
        var layer = new TitleLayer { Text = L.T("Dein Text"), Start = at, End = at + length };
        Change(p => { p.Titles.Add(layer); return true; });
        _titleSel = layer;
        _titlesJson = "";
        RefreshTitles();
    }

    private void OnDeleteTitle(TitleLayer layer)
    {
        if (_edit == null) return;
        Change(p => p.Titles.Remove(layer));
        _titleSel = _edit.Titles.FirstOrDefault();
        _titlesJson = "";
        RefreshTitles();
    }

    // ------------------------------------------------------------------ building the page

    private TextBlock Head(string text, double top = 10) => new() { Text = text, Style = (Style)FindResource("EdHead"), Margin = new Thickness(0, top, 0, 8) };

    private FrameworkElement Row(string label, FrameworkElement control)
    {
        var row = new DockPanel { Margin = new Thickness(0, 0, 0, 14), LastChildFill = true };
        var name = new TextBlock { Text = label, Style = (Style)FindResource("EdLabel"), Width = 120, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(name, Dock.Left);
        row.Children.Add(name);
        row.Children.Add(control);
        return row;
    }

    /// <summary>Row with a choice of fixed values, in the style of the other segmented controls.</summary>
    private Border SegBox<T>(string group, IEnumerable<(string Text, T Value)> items, Func<T> current, Action<T> set)
    {
        var grid = new UniformGrid { Rows = 1 };
        foreach (var (text, value) in items)
        {
            var button = new RadioButton { GroupName = group, Style = (Style)FindResource("EdSeg"), Content = text, IsChecked = EqualityComparer<T>.Default.Equals(value, current()) };
            button.Checked += (_, _) => { if (!_edLoading) { EndTitleGrab(); TitleEdit(_ => set(value)); EndTitleGrab(); } };
            grid.Children.Add(button);
        }
        return new Border { Style = (Style)FindResource("EdSegBox"), Child = grid };
    }

    private TextBox NumberBox(double value, Action<double> set)
    {
        string shown = value.ToString("0.0", Lang.Culture) + " s";
        var box = new TextBox { Style = (Style)FindResource("EdInput"), Text = shown };
        box.GotKeyboardFocus += (_, _) => box.SelectAll();
        void Apply()
        {
            if (box.Text == shown) return;  // only clicked into: no step for "Undo", and the exact value stays
            shown = box.Text;
            string text = box.Text.Replace("s", "").Trim().Replace(',', '.');
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v >= 0) { EndTitleGrab(); TitleEdit(_ => set(v)); EndTitleGrab(); }
        }
        box.LostKeyboardFocus += (_, _) => { Apply(); BuildTitlePageLater(); };
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Apply(); PlayerView.Focus(); } };
        return box;
    }

    private void BuildTitlePageLater() => Dispatcher.BeginInvoke(new Action(() => { if (_titleSel != null && PageTitles.IsVisible) BuildTitlePage(); }), System.Windows.Threading.DispatcherPriority.Background);

    private WrapPanel Swatches(Func<string> current, Action<string> set)
    {
        var wrap = new WrapPanel();
        for (int i = 0; i < TitleColors.Length; i++)
        {
            string color = TitleColors[i];
            string name = ColourText(i);
            bool on = string.Equals(current(), color, StringComparison.OrdinalIgnoreCase);
            var swatch = new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Margin = new Thickness(0, 2, 4, 2), Cursor = Cursors.Hand,
                Background = new SolidColorBrush(Rgb(color, 1)),
                BorderThickness = new Thickness(on ? 2.5 : 1), ToolTip = name,
            };
            swatch.SetResourceReference(Border.BorderBrushProperty, on ? "AccentBrush" : "StrokeStrongBrush");
            System.Windows.Automation.AutomationProperties.SetName(swatch, name);
            swatch.MouseLeftButtonUp += (_, _) => { EndTitleGrab(); TitleEdit(_ => set(color), rebuild: true); EndTitleGrab(); };
            wrap.Children.Add(swatch);
        }
        return wrap;
    }

    internal static Color Rgb(string hex, double alpha)
    {
        byte a = (byte)Math.Clamp(alpha * 255, 0, 255);
        try { var c = (Color)ColorConverter.ConvertFromString(hex); return Color.FromArgb(a, c.R, c.G, c.B); }
        catch (FormatException) { return Color.FromArgb(a, 255, 255, 255); }
    }

    private static string ColourText(int i) => i switch { 0 => L.T("Weiß"), 1 => L.T("Gelb"), 2 => L.T("Rot"), 3 => L.T("Grün"), 4 => L.T("Blau"), _ => L.T("Schwarz") };

    private FrameworkElement Slide(string label, double min, double max, double value, Func<double, string> text, Action<double> set)
    {
        var slider = new Slider { Style = (Style)FindResource("Range"), Minimum = min, Maximum = max, Value = value, Focusable = false };
        var shown = new TextBlock { Text = text(value), Width = 56, TextAlignment = TextAlignment.Right, FontSize = 13, FontFamily = (FontFamily)FindResource("UiFont"), VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Documents.Typography.SetNumeralAlignment(shown, FontNumeralAlignment.Tabular);
        slider.ValueChanged += (_, _) => { shown.Text = text(slider.Value); if (!_edLoading) TitleEdit(_ => set(slider.Value)); };
        slider.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler((_, _) => EndTitleGrab()), true);
        slider.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler((_, _) => EndTitleGrab()), true);
        var line = new DockPanel { Height = 34, Margin = new Thickness(0, 0, 0, 4) };
        line.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("EdLabel"), Width = 120, VerticalAlignment = VerticalAlignment.Center });
        DockPanel.SetDock(shown, Dock.Right);
        line.Children.Add(shown);
        line.Children.Add(slider);
        return line;
    }

    private FrameworkElement Toggle(string label, bool on, Action<bool> set)
    {
        var check = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = on };
        System.Windows.Automation.AutomationProperties.SetName(check, label);
        check.Click += (_, _) => { EndTitleGrab(); TitleEdit(_ => set(check.IsChecked == true)); EndTitleGrab(); };
        return SwitchRow(label, check);
    }

    /// <summary>Label left, switch right (the switch template shows no text itself).</summary>
    private DockPanel SwitchRow(string label, CheckBox box)
    {
        var row = new DockPanel { LastChildFill = false, MinHeight = 34, Margin = new Thickness(0, 0, 0, 8) };
        DockPanel.SetDock(box, Dock.Right);
        row.Children.Add(new TextBlock { Text = label, Style = (Style)FindResource("EdLabel") });
        row.Children.Add(box);
        return row;
    }

    private void BuildTitlePage()
    {
        if (_edit == null) return;
        bool before = _edLoading;
        _edLoading = true;
        PageTitles.Children.Clear();
        PageTitles.Children.Add(Head(L.T("Grafiken")));
        var add = new Button { Style = (Style)FindResource("EdBtn"), Content = L.T("+ Text hinzufügen"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 14), ToolTip = L.T("Fügt einen Text an der Abspielposition ein") };
        add.Click += OnAddTitle;
        PageTitles.Children.Add(add);

        if (_edit.Titles.Count == 0)
            PageTitles.Children.Add(new TextBlock { Style = (Style)FindResource("EdHint"), Margin = new Thickness(0), Text = L.T("Noch kein Text. Titel, Namen oder Hinweise erscheinen im fertigen Clip über dem Bild.") });

        foreach (var layer in _edit.Titles.OrderBy(t => t.Start))
        {
            var l = layer;
            bool selected = l == _titleSel;
            var title = new TextBlock { Text = string.IsNullOrWhiteSpace(l.Text) ? L.T("(leer)") : l.Text.Replace('\n', ' '), FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var time = new TextBlock { Text = $"{l.Start:0.0}–{l.End:0.0} s", FontSize = 12, Foreground = (Brush)FindResource("MutedBrush"), FontFamily = (FontFamily)FindResource("UiFont"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            System.Windows.Documents.Typography.SetNumeralAlignment(time, FontNumeralAlignment.Tabular);
            var remove = new Button { Style = (Style)FindResource("EdIconBtnRemove"), Content = new System.Windows.Shapes.Path { Style = (Style)FindResource("EdLine"), Data = Geometry.Parse("M4,4 L12,12 M12,4 L4,12") }, ToolTip = L.T("Text löschen") };
            System.Windows.Automation.AutomationProperties.SetName(remove, L.T("Text löschen"));
            remove.Click += (_, _) => OnDeleteTitle(l);
            var head = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(remove, Dock.Right);
            DockPanel.SetDock(time, Dock.Right);
            head.Children.Add(remove);
            head.Children.Add(time);
            head.Children.Add(title);
            var card = new Border
            {
                Padding = new Thickness(12, 8, 12, selected ? 4 : 8), Margin = new Thickness(0, 0, 0, 10), CornerRadius = new CornerRadius(8), Cursor = selected ? Cursors.Arrow : Cursors.Hand,
                Background = (Brush)FindResource("InnerBrush"), BorderThickness = new Thickness(1),
            };
            card.SetResourceReference(Border.BorderBrushProperty, selected ? "AccentBorderBrush" : "ControlStrokeBrush");
            var body = new StackPanel();
            body.Children.Add(head);
            card.Child = body;
            PageTitles.Children.Add(card);
            if (!selected)
            {
                card.MouseLeftButtonUp += (_, _) => { _titleSel = l; BuildTitlePage(); SyncTimelineTitle(); SeekToTitle(l); };
                continue;
            }

            var text = new TextBox { Style = (Style)FindResource("EdInput"), Text = l.Text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 64, Margin = new Thickness(0, 10, 0, 14), VerticalContentAlignment = VerticalAlignment.Top };
            System.Windows.Automation.AutomationProperties.SetName(text, L.T("Text"));
            text.TextChanged += (_, _) => { if (_edLoading) return; TitleEdit(t => t.Text = text.Text); title.Text = string.IsNullOrWhiteSpace(text.Text) ? L.T("(leer)") : text.Text.Replace('\n', ' '); };
            text.LostKeyboardFocus += (_, _) => EndTitleGrab();
            body.Children.Add(text);

            var from = NumberBox(l.Start, v => { l.Start = Math.Min(v, Math.Max(0, _edit!.OutputLength - 0.1)); if (l.End < l.Start + 0.1) l.End = l.Start + 0.1; });
            var to = NumberBox(l.End, v => l.End = Math.Max(Math.Min(v, _edit!.OutputLength), l.Start + 0.1));
            from.Margin = new Thickness(0, 0, 6, 0);
            var times = new UniformGrid { Rows = 1 };
            times.Children.Add(from);
            times.Children.Add(to);
            body.Children.Add(Row(L.T("Von / bis"), times));
            var here = new Button { Style = (Style)FindResource("EdBtn"), Content = L.T("Zeitraum auf Abspielposition"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 14), ToolTip = L.T("Beginn = Abspielposition, Dauer bleibt") };
            here.Click += (_, _) =>
            {
                double at = Timeline.SeqPosition;
                EndTitleGrab();
                TitleEdit(t => { double length = t.End - t.Start; t.Start = Math.Max(0, Math.Min(at, _edit!.OutputLength - length)); t.End = Math.Min(t.Start + length, _edit.OutputLength); }, rebuild: true);
                EndTitleGrab();
            };
            body.Children.Add(here);

            var font = new ComboBox { Height = 34, MinHeight = 34, ItemsSource = TitleFonts, SelectedItem = TitleFonts.Contains(l.Font) ? l.Font : null };
            font.SelectionChanged += (_, _) => { if (font.SelectedItem is string f) { EndTitleGrab(); TitleEdit(t => t.Font = f); EndTitleGrab(); } };
            System.Windows.Automation.AutomationProperties.SetName(font, L.T("Schriftart"));
            body.Children.Add(Row(L.T("Schrift"), font));
            body.Children.Add(Slide(L.T("Größe"), 2, 25, l.Size * 100, v => $"{v:0} %", v => l.Size = v / 100));
            body.Children.Add(Row(L.T("Farbe"), Swatches(() => l.Color, c => l.Color = c)));
            body.Children.Add(Row(L.T("Kontur"), Swatches(() => l.OutlineColor, c => l.OutlineColor = c)));
            var style = new StackPanel();
            style.Children.Add(Toggle(L.T("Fett"), l.Bold, v => l.Bold = v));
            style.Children.Add(Toggle(L.T("Kursiv"), l.Italic, v => l.Italic = v));
            style.Children.Add(Toggle(L.T("Schatten"), l.Shadow, v => l.Shadow = v));
            body.Children.Add(style);
            body.Children.Add(Slide(L.T("Konturbreite"), 0, 20, l.Outline * 100, v => v < 0.5 ? L.T("Aus") : $"{v:0} %", v => l.Outline = v / 100));

            body.Children.Add(Head(L.T("Position"), 20));
            var grid = new Grid { Width = 120, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 0, 0, 14) };
            for (int i = 0; i < 3; i++) { grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(26) }); grid.ColumnDefinitions.Add(new ColumnDefinition()); }
            double[] spots = [0.12, 0.5, 0.88];
            for (int r = 0; r < 3; r++)
                for (int c = 0; c < 3; c++)
                {
                    double px = spots[c], py = spots[r];
                    bool on = Math.Abs(l.X - px) < 0.04 && Math.Abs(l.Y - py) < 0.04;
                    var spot = new Border { Margin = new Thickness(2), CornerRadius = new CornerRadius(4), Cursor = Cursors.Hand, BorderBrush = (Brush)FindResource("ControlStrokeBrush"), BorderThickness = new Thickness(1) };
                    spot.SetResourceReference(Border.BackgroundProperty, on ? "AccentBrush" : "ControlBrush");
                    spot.MouseLeftButtonUp += (_, _) => { EndTitleGrab(); TitleEdit(t => (t.X, t.Y) = (px, py), rebuild: true); EndTitleGrab(); };
                    Grid.SetRow(spot, r);
                    Grid.SetColumn(spot, c);
                    grid.Children.Add(spot);
                }
            body.Children.Add(grid);
            body.Children.Add(Slide(L.T("Waagerecht"), 0, 100, l.X * 100, v => $"{v:0} %", v => l.X = v / 100));
            body.Children.Add(Slide(L.T("Senkrecht"), 0, 100, l.Y * 100, v => $"{v:0} %", v => l.Y = v / 100));

            body.Children.Add(Head(L.T("Überblenden"), 20));
            (string, double)[] fades = [(L.T("Aus"), 0), (L.T("0,5 s"), 0.5), ("1 s", 1)];
            body.Children.Add(Row(L.T("Einblenden"), SegBox("TitleFadeIn", fades, () => l.FadeIn, v => l.FadeIn = v)));
            body.Children.Add(Row(L.T("Ausblenden##Blende"), SegBox("TitleFadeOut", fades, () => l.FadeOut, v => l.FadeOut = v)));
        }
        PageTitles.Children.Add(new TextBlock { Style = (Style)FindResource("EdHint"), Margin = new Thickness(0, 6, 0, 0), Text = L.T("Zeiten in Sekunden des fertigen Clips. Die Vorschau im Bild ist grob; der Export zeichnet die Schrift scharf. Texte brauchen eine Neukodierung.") });
        _edLoading = before;
    }

    private void SeekToTitle(TitleLayer layer)
    {
        if (_edit == null) return;
        EdSeekSeq(Math.Min(layer.Start + 0.05, Math.Max(0, _edit.OutputLength - 0.05)));
    }

    // ------------------------------------------------------------------ preview over the video

    /// <summary>Draws the layers visible at the playhead, within the crop.</summary>
    private void RefreshTitlePreview()
    {
        if (_titleOverlay == null) return;
        if (_edit == null || !Editing || _edit.Titles.Count == 0 || VideoContent.ActualHeight < 10)
        {
            _titleOverlay.Set([], 0, new Rect(0, 0, 0, 0));
            return;
        }
        double at = Timeline.SeqPosition;
        double w = VideoContent.ActualWidth, h = VideoContent.ActualHeight;
        var area = new Rect(_edit.CropX * w, _edit.CropY * h, _edit.CropW * w, _edit.CropH * h);
        _titleOverlay.Set(_edit.Titles.Where(t => at >= t.Start && at < t.End).ToList(), at, area);
    }

    /// <summary>Drawn titles: fill, outline and shadow as in the export, just without its fine details.</summary>
    private sealed class TitleOverlay : FrameworkElement
    {
        private List<TitleLayer> _layers = [];
        private double _at;
        private Rect _area;

        public void Set(List<TitleLayer> layers, double at, Rect area)
        {
            _layers = layers;
            (_at, _area) = (at, area);
            InvalidateVisual();
        }

        private static Color Rgb(string hex, double alpha) => MainWindow.Rgb(hex, alpha);

        protected override void OnRender(DrawingContext dc)
        {
            foreach (var t in _layers)
            {
                if (string.IsNullOrWhiteSpace(t.Text) || _area.Height < 10) continue;
                double alpha = 1;
                if (t.FadeIn > 0) alpha = Math.Min(alpha, (_at - t.Start) / t.FadeIn);
                if (t.FadeOut > 0) alpha = Math.Min(alpha, (t.End - _at) / t.FadeOut);
                alpha = Math.Clamp(alpha, 0, 1);
                var face = new Typeface(new FontFamily(t.Font), t.Italic ? FontStyles.Italic : FontStyles.Normal, t.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
                double size = Math.Max(6, t.Size * _area.Height);
                var text = new FormattedText(t.Text, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, size, Brushes.White, VisualTreeHelper.GetDpi(this).PixelsPerDip)
                {
                    TextAlignment = TextAlignment.Center,
                    MaxTextWidth = Math.Max(20, _area.Width * 0.94),
                };
                var origin = new Point(_area.X + t.X * _area.Width - text.MaxTextWidth / 2, _area.Y + t.Y * _area.Height - text.Height / 2);
                var geometry = text.BuildGeometry(origin);
                if (t.Shadow)
                {
                    var shadow = geometry.Clone();
                    shadow.Transform = new TranslateTransform(size * 0.05, size * 0.05);
                    dc.DrawGeometry(new SolidColorBrush(Color.FromArgb((byte)(alpha * 150), 0, 0, 0)), null, shadow);
                }
                var pen = t.Outline > 0.004 ? new Pen(new SolidColorBrush(Rgb(t.OutlineColor, alpha)), Math.Max(1, size * t.Outline)) { LineJoin = PenLineJoin.Round } : null;
                dc.DrawGeometry(new SolidColorBrush(Rgb(t.Color, alpha)), pen, geometry);
            }
        }
    }
}
