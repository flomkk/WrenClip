// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>Toolbar for the drawing surface: the tools on top, below them the options of the tool or the selection.</summary>
internal sealed class AnnotationToolbar : ContentControl
{
    private readonly AnnotationSurface _surface;
    private readonly bool _overlay;
    private readonly Dictionary<AnnotationTool, ToggleButton> _tools = [];
    private readonly WrapPanel _toolRow = new(), _optionRow;
    private readonly Button _undo, _redo;
    private readonly TranslateTransform _move = new();
    private Button? _cropApply;
    private TextBlock? _number;
    private Popup? _popup;
    private string _shown = "";

    private const double OneRowWidth = 1256, WideHeight = 96, NarrowHeight = 130;

    /// <summary>Related tools; in the editor a divider precedes these.</summary>
    private static readonly AnnotationTool[] GroupStarts = [AnnotationTool.Rectangle, AnnotationTool.Text, AnnotationTool.Image, AnnotationTool.Highlight, AnnotationTool.Crop];

    /// <summary>In the editor Undo and Redo are at the top with the actions, as in the video editor.</summary>
    internal StackPanel History { get; } = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };

    /// <summary>In the editor the buttons for the selected object are at the bottom right, so the options keep one row.</summary>
    internal StackPanel ObjectActions { get; } = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Visibility = Visibility.Hidden };

    private static readonly (AnnotationTool Tool, string Glyph, string Name)[] AllTools =
    [
        (AnnotationTool.Region, "\uF200", "Bereich auswählen"),
        (AnnotationTool.Select, "\uF201", "Auswählen und verschieben"),
        (AnnotationTool.Rectangle, "\uF202", "Rechteck"),
        (AnnotationTool.Ellipse, "\uF203", "Ellipse"),
        (AnnotationTool.Line, "\uF204", "Linie"),
        (AnnotationTool.Arrow, "\uF205", "Pfeil"),
        (AnnotationTool.Freehand, "\uF206", "Freihand"),
        (AnnotationTool.Text, "\uF207", "Text"),
        (AnnotationTool.Balloon, "\uF208", "Sprechblase"),
        (AnnotationTool.Step, "\uF209", "Schrittnummer"),
        (AnnotationTool.Image, "\uF20A", "Bild einfügen"),
        (AnnotationTool.Clone, "\uF20B", "Bereich klonen"),
        (AnnotationTool.Emoji, "\uF20C", "Emoji"),
        (AnnotationTool.Cursor, "\uF20D", "Mauszeiger einfügen"),
        (AnnotationTool.Highlight, "\uF20E", "Marker"),
        (AnnotationTool.Eraser, "\uF20F", "Radierer"),
        (AnnotationTool.Blur, "\uF210", "Weichzeichnen"),
        (AnnotationTool.Pixelate, "\uF211", "Verpixeln"),
        (AnnotationTool.Magnify, "\uF212", "Lupe"),
        (AnnotationTool.Spotlight, "\uF213", "Spotlight"),
        (AnnotationTool.Crop, "\uF214", "Zuschneiden"),
        (AnnotationTool.CutOut, "\uF215", "Streifen herausschneiden"),
    ];

    public AnnotationToolbar(AnnotationSurface surface, bool overlay)
    {
        _surface = surface;
        _overlay = overlay;
        _optionRow = overlay ? new WrapPanel() : new CenteredWrapPanel();
        Focusable = false;
        surface.HasRegionTool = overlay;
        surface.HasCropTools = !overlay;
        SetResourceReference(FontFamilyProperty, "UiFont");
        FontSize = 13;
        SetResourceReference(ForegroundProperty, "TextBrush");

        if (overlay) _toolRow.Children.Add(Grip());
        foreach (var (tool, glyph, name) in AllTools)
        {
            if (tool == AnnotationTool.Region && !overlay || tool is AnnotationTool.Crop or AnnotationTool.CutOut && overlay) continue;
            var button = new ToggleButton
            {
                Style = ToolStyle.Value,
                Content = glyph,
                ToolTip = $"{L.T(name)} ({AnnotationSurface.KeyOf(tool)})",
            };
            System.Windows.Automation.AutomationProperties.SetName(button, L.T(name));
            button.Click += (_, _) =>
            {
                _surface.Select();
                _surface.Tool = tool;
                Sync();
            };
            _tools[tool] = button;
            if (!overlay && GroupStarts.Contains(tool)) _toolRow.Children.Add(Divider());
            _toolRow.Children.Add(button);
            if (tool == AnnotationTool.Region) _toolRow.Children.Add(Divider());
        }
        _undo = IconButton("\uE7A7", L.T("Rückgängig (Strg+Z)"), () => _surface.Undo());
        _redo = IconButton("\uE7A6", L.T("Wiederholen (Strg+Y)"), () => _surface.Redo());
        if (overlay) _toolRow.Children.Add(Divider());
        Panel history = overlay ? _toolRow : History;
        history.Children.Add(_undo);
        history.Children.Add(_redo);
        if (!overlay) AddObjectActions(ObjectActions);

        _optionRow.Margin = new Thickness(overlay ? 4 : 0, overlay ? 4 : 0, 0, 0);
        _optionRow.MinHeight = 34;
        _optionRow.VerticalAlignment = VerticalAlignment.Center;
        Panel rows;
        if (overlay) rows = new StackPanel();
        else
        {
            // two rows of fixed height across the full width: nothing moves when switching tools
            var grid = new Grid();
            grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(46) });
            grid.RowDefinitions.Add(new RowDefinition());
            _toolRow.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetRow(_optionRow, 1);
            rows = grid;
        }
        rows.Children.Add(_toolRow);
        rows.Children.Add(_optionRow);
        var panel = new Border { Child = rows, Padding = new Thickness(5), CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1) };
        panel.SetResourceReference(Border.BackgroundProperty, "PanelBrush");
        panel.SetResourceReference(Border.BorderBrushProperty, "MenuStrokeBrush");
        if (overlay)
        {
            panel.HorizontalAlignment = HorizontalAlignment.Left;
            RenderTransform = _move;
            HorizontalAlignment = HorizontalAlignment.Left;
            VerticalAlignment = VerticalAlignment.Top;
            // the options should not make the bar wider than the tools
            _toolRow.SizeChanged += (_, e) => _optionRow.MaxWidth = Math.Max(480, e.NewSize.Width);
        }
        else
        {
            // in the editor the bar lies on the surface without a box of its own
            panel.ClearValue(Border.BackgroundProperty);
            panel.ClearValue(Border.BorderBrushProperty);
            panel.BorderThickness = new Thickness(0);
            panel.CornerRadius = new CornerRadius(0);
            panel.Padding = new Thickness(0);
            _toolRow.HorizontalAlignment = _optionRow.HorizontalAlignment = HorizontalAlignment.Center;
            // Fixed height (two option rows when narrow), otherwise the image moves mid-click as soon as the options change
            Height = NarrowHeight;
            SizeChanged += (_, e) => Height = e.NewSize.Width >= OneRowWidth ? WideHeight : NarrowHeight;
        }
        Content = overlay ? SoftShadow.Under(panel, Elevation.Menu, room: false) : panel;  // over the picture the bar floats

        surface.ToolChanged += Sync;
        surface.SelectionChanged += Sync;
        surface.Restored += () =>
        {
            _shown = "";
            Sync();
        };
        surface.Changed += UpdateState;
        var start = overlay ? AnnotationTool.Region : surface.Options.Tool;
        if (!overlay && start is AnnotationTool.Region or AnnotationTool.Crop or AnnotationTool.CutOut) start = AnnotationTool.Rectangle;
        surface.Tool = start;
        Sync();
    }

    // clicks on the bar do not belong to the region selection below
    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        base.OnMouseDown(e);
        e.Handled = true;
    }

    protected override void OnMouseUp(MouseButtonEventArgs e)
    {
        base.OnMouseUp(e);
        e.Handled = true;
    }

    // ------------------------------------------------------------------ Building blocks

    private static ControlTemplate Template_(string xaml) => (ControlTemplate)XamlReader.Parse(xaml);

    private const string Ns = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";

    /// <summary>Tool button: selected in the accent color.</summary>
    private static readonly Lazy<Style> ToolStyle = new(() => (Style)XamlReader.Parse($@"
<Style {Ns} TargetType='ToggleButton'>
  <Setter Property='Foreground' Value='{{DynamicResource TextBrush}}'/>
  <Setter Property='FontFamily' Value='{{DynamicResource IconFont}}'/>
  <Setter Property='FontSize' Value='16'/>
  <Setter Property='Width' Value='34'/>
  <Setter Property='Height' Value='34'/>
  <Setter Property='Margin' Value='1'/>
  <Setter Property='Focusable' Value='False'/>
  <Setter Property='Cursor' Value='Hand'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ToggleButton'>
        <Border x:Name='Bd' CornerRadius='8' Background='Transparent'>
          <ContentPresenter HorizontalAlignment='Center' VerticalAlignment='Center'/>
        </Border>
        <ControlTemplate.Triggers>
          <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Bd' Property='Background' Value='{{DynamicResource SurfaceRaisedBrush}}'/></Trigger>
          <Trigger Property='IsChecked' Value='True'>
            <Setter TargetName='Bd' Property='Background' Value='{{DynamicResource ControlBrush}}'/>
            <Setter Property='Foreground' Value='{{DynamicResource AccentBrush}}'/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>"));

    private static Button IconButton(string glyph, string tip, Action click, bool remove = false)
    {
        var button = new Button { Content = glyph, ToolTip = tip, Width = 34, Height = 34, MinHeight = 34, Margin = new Thickness(1), Focusable = false };
        System.Windows.Automation.AutomationProperties.SetName(button, tip);
        button.SetResourceReference(StyleProperty, remove ? "BtnIconRemove" : "BtnIcon");
        button.Click += (_, _) => click();
        return button;
    }

    private static Border Divider()
    {
        var line = new Border { Width = 1, Height = 22, Margin = new Thickness(5, 0, 5, 0), VerticalAlignment = VerticalAlignment.Center };
        line.SetResourceReference(Border.BackgroundProperty, "StrokeStrongBrush");
        return line;
    }

    /// <summary>Drag handle of the floating bar.</summary>
    private Border Grip()
    {
        var dots = new TextBlock { Text = "\uF216", FontSize = 16, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        dots.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
        dots.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        var grip = new Border { Width = 22, Height = 34, Margin = new Thickness(1), Background = Brushes.Transparent, Cursor = Cursors.SizeAll, Child = dots, ToolTip = L.T("Leiste verschieben") };
        Point from = default;
        grip.MouseLeftButtonDown += (_, e) =>
        {
            var p = e.GetPosition(Parent as IInputElement ?? Window.GetWindow(this));
            from = new Point(p.X - _move.X, p.Y - _move.Y);
            grip.CaptureMouse();
            e.Handled = true;
        };
        grip.MouseMove += (_, e) =>
        {
            if (!grip.IsMouseCaptured) return;
            var p = e.GetPosition(Parent as IInputElement ?? Window.GetWindow(this));
            _move.X = p.X - from.X;
            _move.Y = p.Y - from.Y;
        };
        grip.MouseLeftButtonUp += (_, e) =>
        {
            grip.ReleaseMouseCapture();
            e.Handled = true;
        };
        return grip;
    }

    private void Label(Panel into, string text)
    {
        var block = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 0), FontSize = 12 };
        block.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        into.Children.Add(block);
    }

    private StackPanel Group()
    {
        // in the editor equal margins left and right, otherwise the row is not centered
        var group = new StackPanel { Orientation = Orientation.Horizontal, Margin = _overlay ? new Thickness(0, 1, 14, 1) : new Thickness(6, 0, 6, 0), MinHeight = 32 };
        _optionRow.Children.Add(group);
        return group;
    }

    private void Range(string label, double min, double max, double value, Action<double> set, string unit = "")
    {
        var group = Group();
        Label(group, label);
        var slider = new Slider { Minimum = min, Maximum = max, Value = value, Width = _overlay ? 96 : 84, Focusable = false, VerticalAlignment = VerticalAlignment.Center, IsMoveToPointEnabled = true };
        slider.SetResourceReference(StyleProperty, "Range");
        System.Windows.Automation.AutomationProperties.SetName(slider, label);
        var shown = new TextBlock { Width = 34, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0), FontSize = 12 };
        string Text(double v) => (max <= 10 ? v.ToString("0.##", Lang.Culture) : Math.Round(v).ToString(Lang.Culture)) + unit;
        shown.Text = Text(value);
        slider.ValueChanged += (_, e) =>
        {
            double v = max <= 10 ? Math.Round(e.NewValue * 4) / 4 : Math.Round(e.NewValue);
            shown.Text = Text(v);
            set(v);
        };
        group.Children.Add(slider);
        group.Children.Add(shown);
    }

    private void Check(string label, bool value, Action<bool> set, string? content = null, FontWeight? weight = null, FontStyle? italic = null)
    {
        var button = new ToggleButton
        {
            Content = content ?? label, IsChecked = value, Focusable = false, ToolTip = content == null ? null : label,
            Style = ToolStyle.Value, Height = 30, Width = content == null ? double.NaN : 30,
        };
        button.SetResourceReference(FontFamilyProperty, "UiFont");
        if (italic != null) button.FontFamily = new FontFamily("Georgia");  // a slanted I without serifs would look like a stroke
        button.FontSize = 12.5;
        if (content == null) button.Template = TextToggle.Value;
        if (weight is { } w) button.FontWeight = w;
        if (italic is { } s) button.FontStyle = s;
        System.Windows.Automation.AutomationProperties.SetName(button, label);
        button.Click += (_, _) => set(button.IsChecked == true);
        Group().Children.Add(button);
    }

    /// <summary>Yes/no option: label with a switch, on in the accent color.</summary>
    private static readonly Lazy<ControlTemplate> TextToggle = new(() => Template_($@"
<ControlTemplate {Ns} TargetType='ToggleButton'>
  <StackPanel Orientation='Horizontal' Background='Transparent'>
    <ContentPresenter VerticalAlignment='Center' Margin='0,0,10,0'/>
    <Border x:Name='Track' Width='38' Height='22' CornerRadius='11' Padding='3' Background='{{DynamicResource SurfaceRaisedBrush}}' VerticalAlignment='Center'>
      <Ellipse x:Name='Dot' Width='16' Height='16' Fill='White' HorizontalAlignment='Left'/>
    </Border>
  </StackPanel>
  <ControlTemplate.Triggers>
    <Trigger Property='IsMouseOver' Value='True'><Setter TargetName='Track' Property='Opacity' Value='0.85'/></Trigger>
    <Trigger Property='IsEnabled' Value='False'><Setter Property='Opacity' Value='0.45'/></Trigger>
    <Trigger Property='IsChecked' Value='True'>
      <Setter TargetName='Track' Property='Background' Value='{{DynamicResource AccentBrush}}'/>
      <Setter TargetName='Dot' Property='Fill' Value='{{DynamicResource OnAccentBrush}}'/>
      <Setter TargetName='Dot' Property='HorizontalAlignment' Value='Right'/>
    </Trigger>
  </ControlTemplate.Triggers>
</ControlTemplate>"));

    private Button TextButton(string text, Action click, bool primary = false)
    {
        var button = new Button { Content = text, Height = 30, MinHeight = 30, Padding = new Thickness(12, 0, 12, 0), Focusable = false };
        button.SetResourceReference(StyleProperty, primary ? "BtnPrimary" : "Btn");
        button.MinHeight = 30;
        button.Click += (_, _) => click();
        var group = Group();
        group.Margin = _overlay ? new Thickness(0, 1, 8, 1) : new Thickness(4, 0, 4, 0);
        group.Children.Add(button);
        return button;
    }

    private void Hint(string text) => Label(Group(), text);

    private static Border Swatch(Color color, double size)
    {
        var box = new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), BorderThickness = new Thickness(1), Background = new SolidColorBrush(color) };
        box.SetResourceReference(Border.BorderBrushProperty, "StrokeStrongBrush");
        if (color.A == 0)  // "none": diagonal stroke
            box.Child = new System.Windows.Shapes.Line { X1 = 2, Y1 = size - 4, X2 = size - 4, Y2 = 2, Stroke = new SolidColorBrush(Color.FromRgb(0xE5, 0x48, 0x4D)), StrokeThickness = 2 };
        return box;
    }

    private static readonly string[] Presets =
        ["#E5484D", "#FF8B3E", "#FFD60A", "#FFEB3B", "#46C45A", "#2EC4B6", "#3B9EFF", "#7C5CFF", "#E152C4", "#FFFFFF", "#ADAEB3", "#55565C", "#222226", "#000000"];

    private void ColorChoice(string label, Color value, bool allowNone, Action<Color> set)
    {
        var group = Group();
        Label(group, label);
        var button = new Button { Content = Swatch(value, 20), Focusable = false, ToolTip = label };
        button.SetResourceReference(StyleProperty, "BtnIcon");
        button.Width = button.Height = button.MinHeight = 30;
        System.Windows.Automation.AutomationProperties.SetName(button, label);
        void Take(Color c)
        {
            button.Content = Swatch(c, 20);
            set(c);
        }
        button.Click += (_, _) =>
        {
            var swatches = new WrapPanel { Width = 256, Margin = new Thickness(0, 0, 0, 8) };
            void Add(Color c, string tip)
            {
                var pick = new Button { Width = 32, Height = 32, MinHeight = 32, Padding = new Thickness(0), Content = Swatch(c, 22), ToolTip = tip, Focusable = false };
                pick.SetResourceReference(StyleProperty, "BtnIcon");
                pick.Width = pick.Height = 32;
                if (c == value && pick.Content is Border chosen)  // selected color in the accent color
                {
                    chosen.BorderThickness = new Thickness(2);
                    chosen.SetResourceReference(Border.BorderBrushProperty, "AccentBrush");
                }
                pick.Click += (_, _) =>
                {
                    Take(c);
                    ClosePopup();
                };
                swatches.Children.Add(pick);
            }
            if (allowNone) Add(Colors.Transparent, L.T("Keine"));
            foreach (string hex in Presets) Add((Color)ColorConverter.ConvertFromString(hex), hex);
            var picker = new ColorPicker(value.A == 0 ? Colors.White : value) { BorderThickness = new Thickness(0), Padding = new Thickness(14, 0, 14, 0), Background = Brushes.Transparent };
            picker.Picked += c => Take(Color.FromRgb(c.R, c.G, c.B));
            var all = new StackPanel();
            all.Children.Add(swatches);
            all.Children.Add(picker);
            Open(button, all);
        };
        group.Children.Add(button);
    }

    private void Open(UIElement target, UIElement content)
    {
        ClosePopup();
        var card = new Border { Child = content, Padding = new Thickness(8), CornerRadius = new CornerRadius(12), BorderThickness = new Thickness(1) };
        card.SetResourceReference(Border.BackgroundProperty, "MenuBrush");
        card.SetResourceReference(Border.BorderBrushProperty, "MenuStrokeBrush");
        System.Windows.Documents.TextElement.SetFontFamily(card, (FontFamily)Application.Current.FindResource("UiFont"));
        _popup = new Popup { PlacementTarget = target, StaysOpen = false, AllowsTransparency = true, Child = SoftShadow.Under(card, Elevation.Menu) };
        DropDown.SetPlace(_popup, "Below");
        _popup.Closed += (_, _) => _surface.FocusEditor();
        _popup.IsOpen = true;
    }

    private void ClosePopup()
    {
        if (_popup != null) _popup.IsOpen = false;
        _popup = null;
    }

    private static readonly Lazy<List<string>> Fonts_ = new(() =>
    {
        try
        {
            return Fonts.SystemFontFamilies.Select(f => f.Source).Order(StringComparer.CurrentCultureIgnoreCase).ToList();
        }
        catch (Exception e)  // damaged font file
        {
            DebugLog.Write("EDITOR", "Font list not readable: " + e.Message);
            return ["Segoe UI", "Arial", "Consolas"];
        }
    });

    private void FontChoice(string value)
    {
        var box = new ComboBox { Width = _overlay ? 160 : 140, Height = 30, MinHeight = 30, ItemsSource = Fonts_.Value, SelectedItem = value, VerticalAlignment = VerticalAlignment.Center, ToolTip = L.T("Schriftart") };
        System.Windows.Automation.AutomationProperties.SetName(box, L.T("Schriftart"));
        box.SelectionChanged += (_, _) =>
        {
            if (box.SelectedItem is string name) _surface.ApplyStyle("font", s => s with { Font = name });
        };
        box.DropDownClosed += (_, _) => _surface.FocusEditor();
        Group().Children.Add(box);
    }

    private static Image EmojiImage(string emoji, double size)
    {
        var group = new DrawingGroup();
        using (var dc = group.Open())
        {
            dc.DrawRectangle(Brushes.Transparent, null, new Rect(0, 0, size, size));
            EmojiArt.Draw(dc, emoji, new Rect(0, 0, size, size));
        }
        return new Image { Source = new DrawingImage(group), Width = size, Height = size };
    }

    private void EmojiChoice(string value)
    {
        var button = new Button { Width = 40, Height = 30, MinHeight = 30, Padding = new Thickness(0), Content = EmojiImage(value, 20), Focusable = false, ToolTip = L.T("Emoji wählen") };
        button.SetResourceReference(StyleProperty, "Btn");
        button.MinHeight = 30;
        button.Click += (_, _) =>
        {
            var grid = new UniformGrid { Columns = 8 };
            foreach (string emoji in EmojiArt.Choices)
            {
                var pick = new Button { Content = EmojiImage(emoji, 22), Focusable = false };
                pick.SetResourceReference(StyleProperty, "BtnIcon");
                pick.Click += (_, _) =>
                {
                    button.Content = EmojiImage(emoji, 20);
                    _surface.ApplyStyle("emoji", s => s with { Emoji = emoji });
                    ClosePopup();
                };
                grid.Children.Add(pick);
            }
            Open(button, grid);
        };
        Group().Children.Add(button);
    }

    // ------------------------------------------------------------------ Options

    private void Sync()
    {
        var active = _surface.Tool;
        foreach (var (tool, button) in _tools) button.IsChecked = tool == active;
        var tool_ = _surface.OptionsTool;
        var selected = _surface.Selected;
        string key = $"{active}|{tool_}|{string.Join(',', selected.Select(a => a.Id))}|{_surface.NextNumber()}";
        if (key != _shown)
        {
            _shown = key;
            Rebuild(tool_, selected.Count);
        }
        UpdateState();
    }

    private void UpdateState()
    {
        _undo.IsEnabled = _surface.CanUndo;
        _redo.IsEnabled = _surface.CanRedo;
        if (_cropApply != null) _cropApply.IsEnabled = _surface.HasCrop;
        if (_number != null)
            _number.Text = (_surface.Selected.FirstOrDefault(a => a.Kind == AnnotationTool.Step)?.Number ?? _surface.NextNumber()).ToString(CultureInfo.InvariantCulture);
    }

    private void Set(string name, Func<AnnotationStyle, AnnotationStyle> change) => _surface.ApplyStyle(name, change);

    private void Rebuild(AnnotationTool tool, int selected)
    {
        ClosePopup();
        _optionRow.Children.Clear();
        _cropApply = null;
        _number = null;
        var s = _surface.CurrentStyle;

        // in the editor it says up front what the options belong to
        if (!_overlay && AllTools.FirstOrDefault(t => t.Tool == tool).Name is { } toolName)
        {
            var title = new TextBlock { Text = L.T(toolName), FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
            Group().Children.Add(title);
        }

        void Stroke() => ColorChoice(L.T("Farbe"), s.Color, false, c => Set("color", x => x with { Color = c }));
        void Fill(string label) => ColorChoice(label, s.Fill, true, c => Set("fill", x => x with { Fill = c }));
        void Size(string label, double min = 1, double max = 60) => Range(label, min, max, s.Size, v => Set("size", x => x with { Size = v }));
        void Radius() => Range(L.T("Ecken"), 0, 60, s.Radius, v => Set("radius", x => x with { Radius = v }));
        void Shade() => Check(L.T("Schatten"), s.Shadow, v => Set("shadow", x => x with { Shadow = v }));
        void FontOptions()
        {
            FontChoice(s.Font);
            Range(L.T("Größe"), 8, 144, s.FontSize, v => Set("fontsize", x => x with { FontSize = v }));
            Check(L.T("Fett"), s.Bold, v => Set("bold", x => x with { Bold = v }), "B", FontWeights.Bold);
            Check(L.T("Kursiv"), s.Italic, v => Set("italic", x => x with { Italic = v }), "I", italic: FontStyles.Italic);
            ColorChoice(L.T("Schrift##Editor"), s.TextColor, false, c => Set("textcolor", x => x with { TextColor = c }));
        }
        void Strength(string label, string unit = "")
        {
            var (min, max) = AnnotationStyle.StrengthRange(tool);
            Range(label, min, max, s.Strength, v => Set("strength", x => x with { Strength = v }), unit);
        }
        void Round() => Check(L.T("Rund"), s.Round, v => Set("round", x => x with { Round = v }));

        switch (tool)
        {
            case AnnotationTool.Region:
                Hint(L.T("Bereich aufziehen. Zeichnungen davor landen im Bild."));
                break;
            case AnnotationTool.Select:
                Hint(L.T("Objekt anklicken oder einen Rahmen darum aufziehen"));
                break;
            case AnnotationTool.Rectangle:
                Stroke();
                Fill(L.T("Füllung"));
                Size(L.T("Stärke"), 0);
                Radius();
                Shade();
                break;
            case AnnotationTool.Ellipse:
                Stroke();
                Fill(L.T("Füllung"));
                Size(L.T("Stärke"), 0);
                Shade();
                break;
            case AnnotationTool.Line or AnnotationTool.Freehand:
                Stroke();
                Size(L.T("Stärke"));
                Shade();
                break;
            case AnnotationTool.Arrow:
                Stroke();
                Size(L.T("Stärke"));
                var heads = Group();
                Label(heads, L.T("Spitze"));
                var box = new ComboBox { Width = 120, Height = 30, MinHeight = 30, ToolTip = L.T("Spitze") };
                foreach (string item in new[] { L.T("Am Ende"), L.T("Beidseitig"), L.T("Am Anfang"), L.T("Offen") }) box.Items.Add(item);
                box.SelectedIndex = (int)s.Heads;
                System.Windows.Automation.AutomationProperties.SetName(box, L.T("Spitze"));
                box.SelectionChanged += (_, _) => Set("heads", x => x with { Heads = (ArrowHeads)box.SelectedIndex });
                box.DropDownClosed += (_, _) => _surface.FocusEditor();
                heads.Children.Add(box);
                Shade();
                break;
            case AnnotationTool.Text:
                FontOptions();
                Stroke_(L.T("Umrandung"), s.Color);
                Range(L.T("Breite"), 0, 16, s.Size, v => Set("size", x => x with { Size = v }));
                Fill(L.T("Hintergrund"));
                Shade();
                break;
            case AnnotationTool.Balloon:
                FontOptions();
                Fill(L.T("Hintergrund"));
                Stroke_(L.T("Rand"), s.Color);
                Size(L.T("Stärke"), 0, 20);
                Radius();
                Shade();
                break;
            case AnnotationTool.Step:
                Fill(L.T("Füllung"));
                ColorChoice(L.T("Zahl##Editor"), s.TextColor, false, c => Set("textcolor", x => x with { TextColor = c }));
                Stroke_(L.T("Rand"), s.Color);
                Range(L.T("Größe"), 8, 80, s.FontSize, v => _surface.SetStepSize(v));
                var counter = Group();
                Label(counter, selected > 0 ? L.T("Nummer") : L.T("Nächste Nummer"));
                int Current() => _surface.Selected.FirstOrDefault(a => a.Kind == AnnotationTool.Step)?.Number ?? _surface.NextNumber();
                var less = IconButton("", L.T("Kleiner"), () => _surface.SetNumber(Current() - 1));
                less.Content = "−";
                less.SetResourceReference(FontFamilyProperty, "UiFont");
                _number = new TextBlock { MinWidth = 26, TextAlignment = TextAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                counter.Children.Add(less);
                counter.Children.Add(_number);
                counter.Children.Add(IconButton("\uE710", L.T("Größer"), () => _surface.SetNumber(Current() + 1)));
                Shade();
                break;
            case AnnotationTool.Image:
                TextButton(L.T("Datei wählen"), () =>
                {
                    if (AnnotationSurface.PickImageFile(Window.GetWindow(this)) is { } picture) _surface.InsertPicture(picture);
                });
                TextButton(L.T("Aus der Zwischenablage"), () =>
                {
                    if (ImageClipboard.Image() is { } picture) _surface.InsertPicture(picture);
                    else AppDialog.Notify(Window.GetWindow(this), L.T("Kein Bild"), L.T("In der Zwischenablage liegt kein Bild."), DialogKind.Info);
                });
                Size(L.T("Rand"), 0, 20);
                Stroke();
                Shade();
                break;
            case AnnotationTool.Clone:
                if (selected == 0) Hint(L.T("Ausschnitt aufziehen, die Kopie lässt sich dann verschieben"));
                Size(L.T("Rand"), 0, 20);
                Stroke();
                Shade();
                break;
            case AnnotationTool.Emoji:
                EmojiChoice(s.Emoji);
                Range(L.T("Größe"), 16, 256, s.FontSize, v => _surface.SetEmojiSize(v));
                break;
            case AnnotationTool.Cursor:
                Hint(L.T("Ins Bild klicken, um den Mauszeiger zu setzen"));
                Range(L.T("Größe"), 24, 128, s.FontSize, v => _surface.SetCursorSize(v));
                break;
            case AnnotationTool.Highlight:
                Stroke();
                if (selected == 0)  // an existing marker keeps its shape
                    Check(L.T("Als Rechteck"), s.Box, v =>
                    {
                        Set("box", x => x with { Box = v });
                        _shown = "";
                        Sync();
                    });
                if (!s.Box) Size(L.T("Stärke"), 4, 80);
                break;
            case AnnotationTool.Eraser:
                Size(L.T("Stärke"), 4, 100);
                Hint(L.T("Übermalt mit der Farbe am Startpunkt"));
                break;
            case AnnotationTool.Blur:
                Strength(L.T("Stärke"));
                break;
            case AnnotationTool.Pixelate:
                Strength(L.T("Blockgröße"));
                break;
            case AnnotationTool.Magnify:
                Strength(L.T("Vergrößerung"), "×");
                Round();
                Stroke();
                Size(L.T("Rand"), 0, 20);
                Shade();
                break;
            case AnnotationTool.Spotlight:
                Strength(L.T("Abdunkelung"), " %");
                Round();
                break;
            case AnnotationTool.Crop:
                Hint(L.T("Bereich aufziehen"));
                _cropApply = TextButton(L.T("Zuschneiden"), () => _surface.ApplyCrop(), primary: true);
                break;
            case AnnotationTool.CutOut:
                Hint(L.T("Waagerecht ziehen entfernt Spalten, senkrecht ziehen entfernt Zeilen"));
                break;
        }

        ObjectActions.Visibility = selected > 0 ? Visibility.Visible : Visibility.Hidden;
        if (selected > 0 && _overlay) AddObjectActions(Group());

        void Stroke_(string label, Color value) => ColorChoice(label, value, false, c => Set("color", x => x with { Color = c }));
    }

    private void AddObjectActions(Panel actions)
    {
        actions.Children.Add(IconButton("\uF21E", L.T("Nach vorn (Bild auf)"), () => _surface.Reorder(1)));
        actions.Children.Add(IconButton("\uF21F", L.T("Nach hinten (Bild ab)"), () => _surface.Reorder(-1)));
        actions.Children.Add(IconButton("\uE8C8", L.T("Duplizieren (Strg+D)"), () => _surface.Duplicate()));
        actions.Children.Add(IconButton("\uE74D", L.T("Löschen (Entf)"), () => _surface.DeleteSelected(), remove: true));
    }
}

/// <summary>Wrapping row whose lines are centered individually.</summary>
internal sealed class CenteredWrapPanel : WrapPanel
{
    protected override Size ArrangeOverride(Size finalSize)
    {
        var line = new List<UIElement>();
        double width = 0, height = 0, y = 0;
        void Flush()
        {
            double x = Math.Max(0, (finalSize.Width - width) / 2);
            foreach (var child in line)
            {
                child.Arrange(new Rect(x, y, child.DesiredSize.Width, height));
                x += child.DesiredSize.Width;
            }
            y += height;
            width = height = 0;
            line.Clear();
        }
        foreach (UIElement child in InternalChildren)
        {
            var size = child.DesiredSize;
            if (line.Count > 0 && width + size.Width > finalSize.Width + 0.01) Flush();
            line.Add(child);
            width += size.Width;
            height = Math.Max(height, size.Height);
        }
        Flush();
        return finalSize;
    }
}
