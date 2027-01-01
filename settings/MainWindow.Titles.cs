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

// Texts as layers over the picture: the page with the settings of the selected text, the templates in the library and the preview.
// The UI only fills the model (EditProject.Titles); drawing happens in the export by the core, here only the preview.
public partial class MainWindow
{
    private TitleLayer? _titleSel => Timeline.SelectedBar as TitleLayer;
    private TitleOverlay? _titleOverlay;
    private string _titlesJson = "";        // State of the layers at the last build of the page
    private bool _titleGrab;                // only one step for "Undo" within one input
    private bool _titlesWired;

    private static readonly string[] TitleFonts = "Onest|Segoe_UI|Segoe_UI_Variable_Display|Arial|Bahnschrift|Impact|Georgia|Consolas|Trebuchet_MS".Replace('_', ' ').Split('|');
    private static readonly string[] TitleColors = ["#FFFFFF", "#F2B01E", "#FF5C5C", "#4FD18B", "#4DA3FF", "#000000"];

    /// <summary>Once when building the edit view: insert the preview layer over the video.</summary>
    private void InitTitles()
    {
        if (_titlesWired) return;
        _titlesWired = true;
        _titleOverlay = new TitleOverlay { IsHitTestVisible = false };
        int at = VideoContent.Children.IndexOf(CropArea);
        VideoContent.Children.Insert(at < 0 ? VideoContent.Children.Count : at, _titleOverlay);
        _pictureOverlay = new PictureOverlay();
        VideoContent.Children.Insert(VideoContent.Children.IndexOf(_titleOverlay), _pictureOverlay);
        VideoContent.SizeChanged += (_, _) => { FitPicture(); RefreshTitlePreview(); };
        Timeline.BarClicked += _ => LoadInspector();
        Timeline.BarsChanging += () => { RefreshTitlePreview(); ApplyLiveFx(); };
        InitEffects();
    }

    private string TitlesJson() => _edit == null ? "" : JsonSerializer.Serialize(_edit.Titles) + JsonSerializer.Serialize(_edit.Effects) + JsonSerializer.Serialize(_edit.Pictures) + JsonSerializer.Serialize(_edit.Sounds);

    private EditBar? _titleShown;           // the text or effect the page was built for

    /// <summary>Called by LoadInspector: rebuild the page if the layers were changed from outside (undo, another clip).</summary>
    private void RefreshTitles()
    {
        InitTitles();
        if (_edit == null) return;
        if (Timeline.SelectedBar is { } gone && !_edit.Bars.Contains(gone)) Timeline.SelectBar(null);
        if (!ReferenceEquals(_titleShown, Timeline.SelectedBar) || TitlesJson() != _titlesJson) BuildTitlePage();
        RefreshTitlePreview();
    }

    /// <summary>An input changes the layer directly; only the first character adds a step for "Undo".</summary>
    private void TitleEdit(Action<TitleLayer> change, bool rebuild = false)
    {
        if (_titleSel is { } layer) BarEdit(() => change(layer), rebuild);
    }

    private void BarEdit(Action change, bool rebuild = false)
    {
        if (_edit == null || Timeline.SelectedBar == null || _edLoading) return;
        if (!_titleGrab)
        {
            _undo.Push(_edit.ToJson());
            _redo.Clear();
            _titleGrab = true;
        }
        change();
        _titlesJson = TitlesJson();
        UndoButton.IsEnabled = true;
        RedoButton.IsEnabled = false;
        SaveDraft();
        Timeline.Redraw();
        RefreshTitlePreview();
        RefreshEffectArea();
        ApplyLiveFx();
        RequestFxPreview();
        RefreshExportState();
        if (rebuild) BuildTitlePage();
    }

    private void EndTitleGrab() => _titleGrab = false;

    private void AddTitle(Action<TitleLayer>? look = null)
    {
        var layer = new TitleLayer { Text = L.T("Dein Text"), End = 3 };
        look?.Invoke(layer);
        if (layer.Animation == "count") layer.Text = L.T("25 Kills");  // counts up to the number in the text
        AddBar(layer, p => p.Titles.Add(layer));
    }

    /// <summary>Puts something new at the playhead and selects it. Its length so far is in End.</summary>
    private void AddBar(EditBar bar, Action<EditProject> add)
    {
        if (_edit == null) return;
        double length = Math.Min(bar.End, _edit.OutputLength), at = Math.Min(Timeline.SeqPosition, _edit.OutputLength - Math.Min(length, 0.5));  // at the end: move inwards
        (bar.Start, bar.End) = (at, Math.Min(at + length, _edit.OutputLength));
        Change(p => { add(p); return true; });
        Timeline.SelectBar(bar);
        FitTimelineHeight();
    }

    private void DeleteBar(EditBar bar)
    {
        if (_edit == null) return;
        Timeline.SelectBar(null);
        Change(p => { p.RemoveBar(bar); return true; });
        FitTimelineHeight();
    }

    // ------------------------------------------------------------------ templates in the library

    private static (string Name, Action<TitleLayer> Look)[] TextTemplates =>
    [
        (L.T("Titel"), t => (t.Font, t.Size, t.Y, t.Animation) = ("Onest", 0.13, 0.5, "rise")),
        (L.T("Name##Textvorlage"), t => (t.Font, t.Size, t.X, t.Y, t.Color, t.Box, t.Shadow, t.Animation) = ("Onest", 0.05, 0.16, 0.88, "#000000", "#F2B01E", false, "slide")),
        (L.T("Kontur"), t => (t.Font, t.Size, t.Outline, t.Shadow, t.Y, t.Animation) = ("Impact", 0.14, 0.09, false, 0.5, "pop")),
        (L.T("Neon"), t => (t.Font, t.Size, t.Y, t.Color, t.Glow, t.Shadow) = ("Onest", 0.12, 0.5, "#FFE9B8", "#F2B01E", false)),
        (L.T("Kasten"), t => (t.Font, t.Size, t.Y, t.Box, t.Shadow) = ("Onest", 0.06, 0.85, "#000000", false)),
        (L.T("Zähler"), t => (t.Font, t.Size, t.Y, t.Color, t.Animation) = ("Onest", 0.16, 0.5, "#FF5C5C", "count")),
        (L.T("Ecke"), t => (t.Font, t.Size, t.X, t.Y, t.Color) = ("Bahnschrift", 0.05, 0.88, 0.12, "#F2B01E")),
        (L.T("Tippen"), t => (t.Font, t.Size, t.Y, t.Animation) = ("Consolas", 0.07, 0.8, "type")),
    ];

    private void BuildTextPage()
    {
        var grid = new UniformGrid { Columns = TileColumns, Margin = new Thickness(2, 12, 4, 0) };
        foreach (var (name, look) in TextTemplates)
        {
            var sample = new TitleLayer { Text = name };
            look(sample);
            var tile = Tile(name, new TextThumb(sample), () => AddTitle(look));
            tile.ToolTip = L.T("Fügt einen Text an der Abspielposition ein");
            grid.Children.Add(tile);
            _textTiles.Add(tile);
        }
        PageText.Children.Add(Scrolling(grid, LibraryPages, 4));
        _libraryRefresh["Text"] = () => { foreach (var tile in _textTiles) tile.IsChecked = false; };  // a template is not a state
    }

    private readonly List<ToggleButton> _textTiles = [];

    /// <summary>Tile of a template: its own name in its own look.</summary>
    private sealed class TextThumb(TitleLayer sample) : FrameworkElement
    {
        protected override Size MeasureOverride(Size room)
        {
            double width = double.IsInfinity(room.Width) ? 82 : room.Width;
            return new Size(width, Math.Round(width * 47 / 82));
        }

        protected override void OnRender(DrawingContext dc)
        {
            var large = sample.Clone();
            (large.X, large.Y, large.Size) = (0.5, 0.5, sample.Size > 0.1 ? 0.36 : 0.3);
            TitleOverlay.Draw(dc, large, new Rect(RenderSize), 1, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        }
    }

    // ------------------------------------------------------------------ building the page

    private Border SegBox(IEnumerable<(string Text, double Value)> items, double current, Action<double> set)
    {
        var panel = Segments([.. items.Select(i => (i.Value.ToString(Inv), i.Text))], out var box);
        Choose(panel, current.ToString(Inv));
        foreach (var radio in Choices(panel)) radio.Checked += (_, _) => { if (!_edLoading) { EndTitleGrab(); BarEdit(() => set(double.Parse((string)radio.Tag, Inv))); EndTitleGrab(); } };
        return box;
    }

    private TextBox NumberBox(double value, Action<double> set)
    {
        string shown = value.ToString("0.0", Lang.Culture) + " s";
        var box = new TextBox { Style = (Style)FindResource("EdInput"), Text = shown, Width = 64, Padding = new Thickness(8, 0, 8, 0) };
        box.GotKeyboardFocus += (_, _) => box.SelectAll();
        void Apply()
        {
            if (box.Text == shown) return;  // only clicked into: no step for "Undo", and the exact value stays
            shown = box.Text;
            string text = box.Text.Replace("s", "").Trim().Replace(',', '.');
            if (double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v >= 0) { EndTitleGrab(); BarEdit(() => set(v)); EndTitleGrab(); }
        }
        box.LostKeyboardFocus += (_, _) => { Apply(); BuildTitlePageLater(); };
        box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Apply(); PlayerView.Focus(); } };
        return box;
    }

    private void BuildTitlePageLater() => Dispatcher.BeginInvoke(new Action(() => { if (Timeline.SelectedBar != null && EditTitlePage.IsVisible) BuildTitlePage(); }), System.Windows.Threading.DispatcherPriority.Background);

    private WrapPanel Swatches(Func<string> current, Action<string> set, bool none = false)
    {
        var wrap = new WrapPanel();
        for (int i = none ? -1 : 0; i < TitleColors.Length; i++)
        {
            string color = i < 0 ? "" : TitleColors[i];
            string name = i < 0 ? L.T("Aus") : ColourText(i);
            bool on = string.Equals(current(), color, StringComparison.OrdinalIgnoreCase);
            var swatch = new Border
            {
                Width = 24, Height = 24, CornerRadius = new CornerRadius(4), Margin = new Thickness(6, 0, 0, 0), Cursor = Cursors.Hand,
                Background = i < 0 ? Brushes.Transparent : new SolidColorBrush(Rgb(color, 1)),
                Child = i < 0 ? new System.Windows.Shapes.Line { X1 = 3, Y1 = 17, X2 = 17, Y2 = 3, Stroke = (Brush)FindResource("MutedBrush"), StrokeThickness = 1.5, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center } : null,
                BorderThickness = new Thickness(on ? 2.5 : 1), ToolTip = name,
            };
            swatch.SetResourceReference(Border.BorderBrushProperty, on ? "AccentBrush" : "StrokeStrongBrush");
            System.Windows.Automation.AutomationProperties.SetName(swatch, name);
            swatch.MouseLeftButtonUp += (_, _) => { EndTitleGrab(); BarEdit(() => set(color), rebuild: true); EndTitleGrab(); };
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
        var shown = new TextBlock { Text = text(value), Width = 52, TextAlignment = TextAlignment.Right, FontSize = 13, FontFamily = (FontFamily)FindResource("UiFont"), VerticalAlignment = VerticalAlignment.Center };
        System.Windows.Documents.Typography.SetNumeralAlignment(shown, FontNumeralAlignment.Tabular);
        slider.ValueChanged += (_, _) => { shown.Text = text(slider.Value); if (!_edLoading) BarEdit(() => set(slider.Value)); };
        slider.AddHandler(Mouse.PreviewMouseDownEvent, new MouseButtonEventHandler((_, _) => EndTitleGrab()), true);
        slider.AddHandler(Mouse.PreviewMouseUpEvent, new MouseButtonEventHandler((_, _) => EndTitleGrab()), true);
        var line = new DockPanel { Height = 32 };
        line.Children.Add(new TextBlock { Text = label, Style = Res("EdLabel"), Width = 92 });
        DockPanel.SetDock(shown, Dock.Right);
        line.Children.Add(shown);
        line.Children.Add(slider);
        return line;
    }

    private ToggleButton Sign(string sign, string name, bool on, Action<bool> set)
    {
        var button = new ToggleButton { Style = Res("EdSign"), Content = sign, IsChecked = on, ToolTip = name, Margin = new Thickness(4, 0, 0, 0) };
        System.Windows.Automation.AutomationProperties.SetName(button, name);
        button.Click += (_, _) => { EndTitleGrab(); TitleEdit(_ => set(button.IsChecked == true)); EndTitleGrab(); };
        return button;
    }

    /// <summary>When a bar begins and ends, in seconds of the finished clip.</summary>
    private void BarTimes(StackPanel page, EditBar l)
    {
        Section(page, L.T("Zeit"));
        var from = NumberBox(l.Start, v => { l.TrimStart(Math.Min(v, Math.Max(0, (l is EditSound ? l.End : _edit!.OutputLength) - 0.1))); if (l.End < l.Start + 0.1) l.End = l.Start + 0.1; });
        var to = NumberBox(l.End, v => l.End = Math.Max(Math.Min(v, Math.Min(_edit!.OutputLength, l.Start + l.MaxLength)), l.Start + 0.1));
        to.Margin = new Thickness(6, 0, 0, 0);
        OptionRow(page, L.T("Von / bis"), new StackPanel { Orientation = Orientation.Horizontal, Children = { from, to } }, L.T("Zeiten in Sekunden des fertigen Clips"));
        var here = FxButton(L.T("Zur Abspielposition"), (_, _) =>
        {
            double at = Timeline.SeqPosition, length = l.End - l.Start;
            EndTitleGrab();
            BarEdit(() => { l.Start = Math.Max(0, Math.Min(at, _edit!.OutputLength - length)); l.End = Math.Min(l.Start + length, _edit.OutputLength); }, rebuild: true);
            EndTitleGrab();
        }, L.T("Beginn = Abspielposition, Dauer bleibt"));
        OptionRow(page, L.T("Verschieben"), here);
    }

    private void BarRemove(StackPanel page, EditBar l, string text)
    {
        Line(page);
        var remove = FxButton(text, (_, _) => DeleteBar(l), remove: true);
        remove.Margin = new Thickness(0, 4, 0, 6);
        page.Children.Add(remove);
    }

    private void BuildTitlePage()
    {
        _titleShown = Timeline.SelectedBar;
        _titlesJson = TitlesJson();
        var page = EditTitlePage;
        page.Children.Clear();
        RefreshEffectArea();
        if (_edit != null && Timeline.SelectedBar is EditEffect effect) BuildEffectPage(page, effect);
        if (_edit != null && Timeline.SelectedBar is EditPicture picture) BuildPicturePage(page, picture);
        if (_edit != null && Timeline.SelectedBar is EditSound sound) BuildSoundBarPage(page, sound);
        if (_edit == null || _titleSel is not { } l) return;
        bool before = _edLoading;
        _edLoading = true;

        var text = new TextBox { Style = Res("EdInput"), Text = l.Text, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, MinHeight = 60, Margin = new Thickness(0, 14, 0, 6), VerticalContentAlignment = VerticalAlignment.Top };
        System.Windows.Automation.AutomationProperties.SetName(text, L.T("Text"));
        text.TextChanged += (_, _) => { if (!_edLoading) TitleEdit(x => x.Text = text.Text); };
        text.LostKeyboardFocus += (_, _) => EndTitleGrab();
        page.Children.Add(text);

        var font = new ComboBox { Width = 170, Height = 30, MinHeight = 30, ItemsSource = TitleFonts, SelectedItem = TitleFonts.Contains(l.Font) ? l.Font : null };
        font.SelectionChanged += (_, _) => { if (!_edLoading && font.SelectedItem is string f) { EndTitleGrab(); TitleEdit(x => x.Font = f); EndTitleGrab(); } };
        System.Windows.Automation.AutomationProperties.SetName(font, L.T("Schriftart"));
        OptionRow(page, L.T("Schrift"), font);
        var bold = Sign(L.T("F##Fett"), L.T("Fett"), l.Bold, v => l.Bold = v);
        bold.FontWeight = FontWeights.Bold;
        var italic = Sign(L.T("K##Kursiv"), L.T("Kursiv"), l.Italic, v => l.Italic = v);
        italic.FontStyle = FontStyles.Italic;
        OptionRow(page, L.T("Stil"), new StackPanel { Orientation = Orientation.Horizontal, Children = { bold, italic } });
        page.Children.Add(Slide(L.T("Größe"), 2, 25, l.Size * 100, v => $"{v:0} %", v => l.Size = v / 100));
        OptionRow(page, L.T("Farbe"), Swatches(() => l.Color, c => l.Color = c));
        OptionRow(page, L.T("Kontur"), Swatches(() => l.OutlineColor, c => l.OutlineColor = c));
        page.Children.Add(Slide(L.T("Konturbreite"), 0, 20, l.Outline * 100, v => v < 0.5 ? L.T("Aus") : $"{v:0} %", v => l.Outline = v / 100));
        OptionRow(page, L.T("Kasten"), Swatches(() => l.Box, c => l.Box = c, none: true), L.T("Farbige Fläche hinter dem Text"));
        OptionRow(page, L.T("Leuchten"), Swatches(() => l.Glow, c => l.Glow = c, none: true), L.T("Weiches Licht um die Buchstaben"));
        var shadow = new CheckBox { Style = Res("Switch"), IsChecked = l.Shadow };
        System.Windows.Automation.AutomationProperties.SetName(shadow, L.T("Schatten"));
        shadow.Click += (_, _) => { EndTitleGrab(); TitleEdit(_ => l.Shadow = shadow.IsChecked == true); EndTitleGrab(); };
        OptionRow(page, L.T("Schatten"), shadow, height: 34);

        Section(page, L.T("Position"));
        var grid = new UniformGrid { Rows = 3, Columns = 3, Width = 108, Height = 66 };
        double[] spots = [0.12, 0.5, 0.88];
        foreach (double py in spots)
            foreach (double px in spots)
            {
                bool on = Math.Abs(l.X - px) < 0.04 && Math.Abs(l.Y - py) < 0.04;
                var spot = new Border { Margin = new Thickness(1.5), CornerRadius = new CornerRadius(3), Cursor = on ? Cursors.Arrow : Cursors.Hand };
                spot.SetResourceReference(Border.BackgroundProperty, on ? "AccentBrush" : "ControlBrush");
                spot.MouseLeftButtonUp += (_, _) => { EndTitleGrab(); TitleEdit(x => (x.X, x.Y) = (px, py), rebuild: true); EndTitleGrab(); };
                grid.Children.Add(spot);
            }
        OptionRow(page, L.T("Ort"), grid, height: 74);
        page.Children.Add(Slide(L.T("Waagerecht"), 0, 100, l.X * 100, v => $"{v:0} %", v => l.X = v / 100));
        page.Children.Add(Slide(L.T("Senkrecht"), 0, 100, l.Y * 100, v => $"{v:0} %", v => l.Y = v / 100));

        BarTimes(page, l);
        Section(page, L.T("Animation"));
        (string Id, string Name)[] ways = [("", L.T("Keine##Animation")), ("type", L.T("Tippen")), ("count", L.T("Hochzählen")), ("pop", L.T("Aufspringen")), ("rise", L.T("Aufsteigen")), ("slide", L.T("Hereingleiten"))];
        var way = new ComboBox { Width = 150, Height = 30, MinHeight = 30, ItemsSource = ways.Select(w => w.Name).ToList(), SelectedIndex = Math.Max(0, Array.FindIndex(ways, w => w.Id == l.Animation)) };
        way.SelectionChanged += (_, _) => { if (_edLoading || way.SelectedIndex < 0) return; EndTitleGrab(); TitleEdit(x => x.Animation = ways[way.SelectedIndex].Id); EndTitleGrab(); };
        System.Windows.Automation.AutomationProperties.SetName(way, L.T("Animation"));
        OptionRow(page, L.T("Auftritt"), way, L.T("So erscheint der Text. Hochzählen beginnt bei 0 und endet bei der Zahl im Text."));
        (string, double)[] fades = [(L.T("Aus"), 0), (L.T("0,5 s"), 0.5), ("1 s", 1)];
        OptionRow(page, L.T("Einblenden"), SegBox(fades, l.FadeIn, v => l.FadeIn = v));
        OptionRow(page, L.T("Ausblenden##Blende"), SegBox(fades, l.FadeOut, v => l.FadeOut = v));
        BarRemove(page, l, L.T("Text löschen"));
        _edLoading = before;
    }

    // ------------------------------------------------------------------ preview over the video

    /// <summary>Draws the layers visible at the playhead, within the crop.</summary>
    private void RefreshTitlePreview()
    {
        if (_titleOverlay == null) return;
        ShowPictures(Timeline.SeqPosition);
        if (_edit == null || !Editing || _edit.Titles.Count == 0 || VideoContent.ActualHeight < 10)
        {
            _titleOverlay.Set([], 0, new Rect(0, 0, 0, 0));
            return;
        }
        ShowTitles(Timeline.SeqPosition);
    }

    /// <summary>True while one of the texts moves.</summary>
    private bool ShowTitles(double at)
    {
        if (_titleOverlay == null || _edit == null || _edit.Titles.Count == 0) return false;
        var (x, y, w, h) = (PictureRect().X, PictureRect().Y, PictureRect().Width, PictureRect().Height);
        var area = new Rect(x + _edit.CropX * w, y + _edit.CropY * h, _edit.CropW * w, _edit.CropH * h);
        var shown = _edit.Titles.Where(t => t.At(at)).ToList();
        _titleOverlay.Set(shown, at, area);
        return shown.Any(t => t.Animation != "" && at < t.Start + t.AnimationLength || t.FadeIn > 0 && at < t.Start + t.FadeIn || t.FadeOut > 0 && at > t.End - t.FadeOut);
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
                double alpha = 1;
                if (t.FadeIn > 0) alpha = Math.Min(alpha, (_at - t.Start) / t.FadeIn);
                if (t.FadeOut > 0) alpha = Math.Min(alpha, (t.End - _at) / t.FadeOut);
                double length = t.AnimationLength;
                Draw(dc, t, _area, Math.Clamp(alpha, 0, 1), VisualTreeHelper.GetDpi(this).PixelsPerDip, t.Animation != "" && length > 0 ? Math.Clamp((_at - t.Start) / length, 0, 1) : 1);
            }
        }

        public static void Draw(DrawingContext dc, TitleLayer t, Rect area, double alpha, double dpi, double p = 1)
        {
            if (string.IsNullOrWhiteSpace(t.Text) || area.Height < 10) return;
            var face = new Typeface(TitleLayer.Family(t.Font), t.Italic ? FontStyles.Italic : FontStyles.Normal, t.Bold ? FontWeights.Bold : FontWeights.Normal, FontStretches.Normal);
            double size = Math.Max(6, t.Size * area.Height), soft = 1 - Math.Pow(1 - p, 3);  // p = progress of the animation, same ways as in the core
            string words = t.Animation == "count" && p < 1 ? Counted(t.Text, soft) : t.Text;
            var text = new FormattedText(words, CultureInfo.CurrentCulture, FlowDirection.LeftToRight, face, size, Brushes.White, dpi)
            {
                TextAlignment = TextAlignment.Center,
                MaxTextWidth = Math.Max(20, area.Width * 0.9),
            };
            var center = new Point(area.X + t.X * area.Width, area.Y + t.Y * area.Height);
            if (t.Animation == "rise") (center.Y, alpha) = (center.Y + (1 - soft) * area.Height * 0.08, alpha * p);
            if (t.Animation == "slide") (center.X, alpha) = (center.X - (1 - soft) * area.Width * 0.12, alpha * p);
            int pushed = 0;
            if (t.Animation == "pop" && p < 1)
            {
                double scale = Math.Max(0.05, 0.4 + 0.6 * (1 + 2.2 * Math.Pow(p - 1, 3) + 1.2 * Math.Pow(p - 1, 2)));
                alpha *= Math.Min(1, p * 3);
                dc.PushTransform(new ScaleTransform(scale, scale, center.X, center.Y));
                pushed++;
            }
            var origin = new Point(center.X - text.MaxTextWidth / 2, center.Y - text.Height / 2);
            var geometry = text.BuildGeometry(origin);
            var box = new Rect(center.X - text.Width / 2 - size * 0.3, origin.Y - size * 0.1, text.Width + size * 0.6, text.Height + size * 0.2);
            if (t.Box != "")
            {
                if (t.Shadow) dc.DrawRoundedRectangle(new SolidColorBrush(Color.FromArgb((byte)(alpha * 120), 0, 0, 0)), null, Rect.Offset(box, size * 0.05, size * 0.05), size / 12, size / 12);
                dc.DrawRoundedRectangle(new SolidColorBrush(Rgb(t.Box, alpha)), null, box, size / 12, size / 12);
            }
            if (t.Animation == "type" && p < 1)
            {
                int typed = (int)(words.Length * p);
                dc.PushClip((typed > 0 ? text.BuildHighlightGeometry(origin, 0, typed) : null) ?? Geometry.Empty);
                pushed++;
            }
            if (t.Glow != "")
                for (int i = 7; i >= 1; i--) dc.DrawGeometry(null, new Pen(new SolidColorBrush(Rgb(t.Glow, alpha * 0.2)), size * 0.075 * i) { LineJoin = PenLineJoin.Round }, geometry);
            if (t.Shadow && t.Box == "")
            {
                var shadow = geometry.Clone();
                shadow.Transform = new TranslateTransform(size * 0.05, size * 0.05);
                dc.DrawGeometry(new SolidColorBrush(Color.FromArgb((byte)(alpha * 150), 0, 0, 0)), null, shadow);
            }
            var pen = t.Outline > 0.004 ? new Pen(new SolidColorBrush(Rgb(t.OutlineColor, alpha)), Math.Max(1, size * t.Outline * 2)) { LineJoin = PenLineJoin.Round } : null;
            if (pen != null) dc.DrawGeometry(null, pen, geometry);  // behind the letters, so they keep their full width
            dc.DrawGeometry(new SolidColorBrush(Rgb(t.Color, alpha)), null, geometry);
            for (; pushed > 0; pushed--) dc.Pop();
        }

        /// <summary>The first number in the text, only counted up so far.</summary>
        private static string Counted(string text, double part) =>
            new System.Text.RegularExpressions.Regex("[0-9]{1,9}").Replace(text, m => Math.Round(double.Parse(m.Value, CultureInfo.InvariantCulture) * part).ToString("0", CultureInfo.InvariantCulture), 1);
    }
}
