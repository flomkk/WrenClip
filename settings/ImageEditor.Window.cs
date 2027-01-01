// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;

namespace WrenClip.Settings;

internal enum EditorOutcome { Cancelled, Done, Upload }

internal sealed record EditorResult(EditorOutcome Outcome, BitmapSource? Image);

/// <summary>Image editor: drawing surface with all tools, zoom, image operations; Copy and Save stay in the window.</summary>
internal partial class ImageEditorWindow : Window, IDialogHost
{
    private readonly Grid _dialogs = new() { Visibility = Visibility.Collapsed };
    private readonly Button _back;
    Grid IDialogHost.DialogHost => _dialogs;

    private readonly AnnotationSurface _surface;
    private readonly AnnotationToolbar _toolbar;
    private readonly ScrollViewer _viewer;
    private readonly Grid _stage = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24) };
    private readonly Image _preview = new() { Visibility = Visibility.Collapsed, Stretch = Stretch.Fill };
    private readonly Border _side;
    private readonly DockPanel _root;
    private readonly Grid _all = new();
    private readonly Button _maximize;
    private readonly TextBlock _size = new(), _zoomText = new(), _message = new();
    private readonly DispatcherTimer _messageTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private readonly UIElement _operations, _actions;
    private readonly bool _canUpload;
    private double _zoom = 1;   // screen pixels per image pixel
    private bool _fit = true, _space, _confirmed, _asking;
    private bool _tabbed;       // focus came via Tab: the space bar then belongs to the button
    private Point _panFrom;
    private Vector _panAt;

    public EditorResult Result { get; private set; } = new(EditorOutcome.Cancelled, null);

    internal AnnotationSurface Surface => _surface;

    public ImageEditorWindow(BitmapSource image, string title, bool canUpload)
    {
        _canUpload = canUpload;
        _surface = new AnnotationSurface(image) { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        _toolbar = new AnnotationToolbar(_surface, false);
        Title = title;
        MinWidth = 1040;
        MinHeight = 640;
        var area = SystemParameters.WorkArea;
        Width = Math.Clamp(_surface.PixelWidth + 100, 1180, Math.Max(1180, area.Width * 0.92));
        Height = Math.Clamp(_surface.PixelHeight + 320, 720, Math.Max(720, area.Height * 0.92));
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        SetResourceReference(BackgroundProperty, "FrameBrush");
        SetResourceReference(ForegroundProperty, "TextBrush");
        SetResourceReference(FontFamilyProperty, "UiFont");
        FontSize = 13;
        UseLayoutRounding = true;
        Focusable = true;
        // Custom title bar as in the main window; Windows still handles dragging, snapping and resizing
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 56, ResizeBorderThickness = new Thickness(6), GlassFrameThickness = new Thickness(-1),
            CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false,
        });

        _stage.Children.Add(new PlateElement());
        _stage.Children.Add(_surface);
        _stage.Children.Add(_preview);
        _viewer = new ScrollViewer
        {
            Content = _stage, Focusable = false,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        };
        _side = new Border { BorderThickness = new Thickness(1, 0, 0, 0), Width = 300 };
        _side.SetResourceReference(Border.BackgroundProperty, "BgBrush");
        _side.SetResourceReference(Border.BorderBrushProperty, "StrokeBrush");
        _side.Visibility = Visibility.Collapsed;
        // Tab stays in the open panel, the rest is locked meanwhile
        KeyboardNavigation.SetTabNavigation(_side, KeyboardNavigationMode.Cycle);

        // ---------- bottom: image operations, zoom, selected object ----------
        var operations = new StackPanel { Orientation = Orientation.Horizontal };
        operations.Children.Add(PanelKnob("\uF21B", L.T("Größe ändern"), ShowResize));
        operations.Children.Add(PanelKnob("\uF21C", L.T("Leinwand und Rand"), ShowCanvas));
        operations.Children.Add(IconKnob("\uF219", L.T("Nach links drehen"), () => Apply(image => ImageOps.Transform(image, new RotateTransform(270)))));
        operations.Children.Add(IconKnob("\uF21A", L.T("Nach rechts drehen"), () => Apply(image => ImageOps.Transform(image, new RotateTransform(90)))));
        operations.Children.Add(IconKnob("\uF217", L.T("Waagerecht spiegeln"), () => Apply(image => ImageOps.Transform(image, new ScaleTransform(-1, 1)))));
        operations.Children.Add(IconKnob("\uF218", L.T("Senkrecht spiegeln"), () => Apply(image => ImageOps.Transform(image, new ScaleTransform(1, -1)))));
        operations.Children.Add(PanelKnob("\uF21D", L.T("Anpassungen"), ShowAdjust));
        _operations = operations;

        var zoom = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center };
        zoom.Children.Add(IconKnob("\uF222", L.T("Verkleinern (Strg+Minus)"), () => SetZoom(_zoom / 1.25)));
        _zoomText.VerticalAlignment = VerticalAlignment.Center;
        _zoomText.MinWidth = 44;
        _zoomText.TextAlignment = TextAlignment.Center;
        zoom.Children.Add(_zoomText);
        zoom.Children.Add(IconKnob("\uF221", L.T("Vergrößern (Strg+Plus)"), () => SetZoom(_zoom * 1.25)));
        zoom.Children.Add(IconKnob("\uF223", L.T("Einpassen (Strg+0)"), Fit));

        // ---------- top: like the header of the video editor ----------
        var actions = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        actions.Children.Add(Glyph(Action(L.T("Kopieren"), "Btn", L.T("In die Zwischenablage (Strg+C)"), Copy), "\uE8C8"));
        actions.Children.Add(Glyph(Action(L.T("Speichern unter"), "Btn", L.T("Als Datei speichern (Strg+S)"), SaveAs), "\uE74E"));
        if (canUpload) actions.Children.Add(Glyph(Action(L.T("Hochladen"), "Btn", L.T("Übernehmen und hochladen (Strg+U)"), () => Finish(EditorOutcome.Upload)), "\uE898"));
        actions.Children.Add(Action(L.T("Fertig"), "BtnPrimary", L.T("Übernehmen (Strg+Eingabe)"), () => Finish(EditorOutcome.Done)));

        foreach (Button button in actions.Children)
        {
            bool main = button == actions.Children[^1];
            button.Height = button.MinHeight = 36;
            button.MinWidth = 0;
            button.Margin = new Thickness(0, 0, main ? 0 : 8, 0);
            if (main) button.Padding = new Thickness(20, 0, 20, 0);
        }
        _actions = actions;

        _size.VerticalAlignment = _message.VerticalAlignment = VerticalAlignment.Center;
        _size.Margin = _message.Margin = new Thickness(12, 2, 0, 0);
        _size.FontSize = _message.FontSize = 12.5;
        _size.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
        _message.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        _message.TextTrimming = TextTrimming.CharacterEllipsis;
        _messageTimer.Tick += (_, _) =>
        {
            _messageTimer.Stop();
            _message.Text = "";
            _message.ToolTip = null;
            _size.Visibility = Visibility.Visible;
        };

        // zoom exactly in the middle, as in the large view of the screenshots
        var bottom = new Grid { Height = 48, Margin = new Thickness(14, 0, 14, 0) };
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bottom.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        operations.VerticalAlignment = zoom.VerticalAlignment = _toolbar.ObjectActions.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(zoom, 1);
        Grid.SetColumn(_toolbar.ObjectActions, 2);
        bottom.Children.Add(operations);
        bottom.Children.Add(zoom);
        bottom.Children.Add(_toolbar.ObjectActions);

        // only the arrow, the label is in the tooltip
        _back = new Button { Content = "\uE72B", ToolTip = L.T("Zurück zu den Screenshots (Esc)"), Visibility = Visibility.Collapsed };
        System.Windows.Automation.AutomationProperties.SetName(_back, L.T("Zurück zu den Screenshots (Esc)"));
        _back.SetResourceReference(StyleProperty, "BtnIcon");
        _back.Margin = new Thickness(0, 0, 10, 0);
        _back.Click += (_, _) => Close();

        // file name from the gallery, otherwise "Screenshot"; long names end with an ellipsis
        var name = new TextBlock { Text = title, FontSize = 18, FontWeight = FontWeights.SemiBold, MaxWidth = 330, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        name.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
        _toolbar.History.Margin = new Thickness(0, 0, 12, 0);
        var right = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        right.Children.Add(_toolbar.History);
        right.Children.Add(actions);
        var line = new DockPanel();
        DockPanel.SetDock(_back, Dock.Left);
        DockPanel.SetDock(right, Dock.Right);
        DockPanel.SetDock(name, Dock.Left);
        DockPanel.SetDock(_size, Dock.Left);
        line.Children.Add(_back);
        line.Children.Add(right);
        line.Children.Add(name);
        line.Children.Add(_size);
        line.Children.Add(_message);
        var bar = new Border { Height = 56, Padding = new Thickness(14, 0, 16, 0), Child = line };

        _maximize = CaptionButton("\uE922", L.T("Maximieren"), () => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
        var header = Header(_maximize);

        // title bar on the frame, everything else on the rounded surface below
        _root = new DockPanel();
        _root.SetResourceReference(Panel.BackgroundProperty, "FrameBrush");
        var sheet = new DockPanel { Margin = new Thickness(10, 0, 10, 10) };
        sheet.SetResourceReference(Panel.BackgroundProperty, "BgBrush");
        var work = new Border { Child = _viewer };
        work.SetResourceReference(Border.BackgroundProperty, "WorkBrush");
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(bar, Dock.Top);
        DockPanel.SetDock(_toolbar, Dock.Top);
        DockPanel.SetDock(bottom, Dock.Bottom);
        DockPanel.SetDock(_side, Dock.Right);
        sheet.Children.Add(bar);
        sheet.Children.Add(_toolbar);
        sheet.Children.Add(bottom);
        sheet.Children.Add(_side);
        sheet.Children.Add(work);
        _root.Children.Add(header);
        _root.Children.Add(new Grid { Children = { sheet, new CornerMask { Margin = sheet.Margin } } });
        _all.Children.Add(_root);
        _all.Children.Add(_dialogs);
        Content = _all;

        _surface.Changed += UpdateSize;
        _surface.VisibleCenter = () =>
        {
            var p = _viewer.TranslatePoint(new Point(_viewer.ViewportWidth / 2, _viewer.ViewportHeight / 2), _surface);
            return new Point(Math.Clamp(p.X, 0, _surface.PixelWidth), Math.Clamp(p.Y, 0, _surface.PixelHeight));
        };
        _viewer.SizeChanged += (_, _) => { if (_fit && !_surface.IsDragging) Fit(); };
        _viewer.PreviewMouseWheel += OnWheel;
        _viewer.PreviewMouseDown += OnPanStart;
        _viewer.PreviewMouseMove += OnPan;
        _viewer.PreviewMouseUp += OnPanEnd;
        PreviewKeyDown += OnKey;
        KeyFocus.SetHome(this, _surface);
        PreviewMouseDown += (_, _) => _tabbed = false;
        PreviewKeyUp += (_, e) =>
        {
            if (e.Key != Key.Space) return;
            _space = false;
            _viewer.Cursor = null;
            _viewer.ForceCursor = false;
        };
        Deactivated += (_, _) => { _space = false; _viewer.ForceCursor = false; _viewer.Cursor = null; };
        Closing += OnClosingAsk;
        Loaded += (_, _) =>
        {
            _back.Visibility = Owner is MainWindow ? Visibility.Visible : Visibility.Collapsed;
            Fit();
            Keyboard.Focus(this);
        };
        UpdateSize();
    }

    // ------------------------------------------------------------------ Layout

    private static FrameworkElement Brand()
    {
        var logo = new ContentControl { Width = 30, Height = 30, Focusable = false, IsHitTestVisible = false };
        logo.SetResourceReference(TemplateProperty, "LogoMark");
        var name = new TextBlock { Text = L.T("Bildeditor"), FontSize = 17, FontWeight = FontWeights.SemiBold, Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        name.SetResourceReference(TextBlock.FontFamilyProperty, "DisplayFont");
        var brand = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(24, 0, 18, 0), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        brand.Children.Add(logo);
        brand.Children.Add(name);
        return brand;
    }

    private DockPanel Header(Button maximize)
    {
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        buttons.Children.Add(CaptionButton("\uE921", L.T("Minimieren"), () => WindowState = WindowState.Minimized));
        buttons.Children.Add(maximize);
        var close = CaptionButton("\uE8BB", L.T("Schließen"), Close);
        close.SetResourceReference(TagProperty, "DangerBrush");
        buttons.Children.Add(close);

        var row = new DockPanel { Height = 56 };
        DockPanel.SetDock(buttons, Dock.Right);
        row.Children.Add(buttons);
        row.Children.Add(Brand());
        return row;
    }

    private static Button CaptionButton(string glyph, string tip, Action click)
    {
        var button = new Button { Content = glyph, ToolTip = tip };
        button.SetResourceReference(StyleProperty, "CaptionBtn");
        button.Click += (_, _) => click();
        return button;
    }

    // ------------------------------------------------------------------ Room on the screen

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        if (WindowStartupLocation != WindowStartupLocation.CenterScreen) return;
        // what matters is the screen the window appears on, not the main screen
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        var near = Owner is { } owner ? new WindowInteropHelper(owner).Handle : new WindowInteropHelper(this).Handle;
        if (!GetMonitorInfo(MonitorFromWindow(near, 2), ref info)) return;
        double dpi = Dpi;
        Place(new Rect(info.Work.Left / dpi, info.Work.Top / dpi, (info.Work.Right - info.Work.Left) / dpi, (info.Work.Bottom - info.Work.Top) / dpi));
    }

    /// <summary>Adjust size and minimum size to the work area and center it.</summary>
    internal void Place(Rect work)
    {
        MinWidth = Math.Min(1040, work.Width);
        MinHeight = Math.Min(640, work.Height);
        Width = Math.Min(work.Width, Math.Clamp(_surface.PixelWidth + 100, 1180, Math.Max(1180, work.Width * 0.92)));
        Height = Math.Min(work.Height, Math.Clamp(_surface.PixelHeight + 320, 720, Math.Max(720, work.Height * 0.92)));
        Left = work.Left + (work.Width - Width) / 2;
        Top = work.Top + (work.Height - Height) / 2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Edges { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfo
    {
        public int Size;
        public Edges Screen, Work;
        public int Flags;
    }

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr window, int flags);
    [DllImport("user32.dll", EntryPoint = "GetMonitorInfoW")] private static extern bool GetMonitorInfo(IntPtr monitor, ref MonitorInfo info);

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        ShowMaximized(WindowState == WindowState.Maximized);
    }

    private void ShowMaximized(bool maximized)
    {
        _maximize.Content = maximized ? "\uE923" : "\uE922";
        _maximize.ToolTip = maximized ? L.T("Verkleinern") : L.T("Maximieren");
        // a maximized window with a custom title bar extends beyond the screen by the frame width
        _all.Margin = new Thickness(maximized ? 8 : 0);
    }

    private Button IconKnob(string glyph, string tip, Action click)
    {
        var button = new Button { Content = glyph, ToolTip = tip, Focusable = false };
        button.SetResourceReference(StyleProperty, "BtnIcon");
        System.Windows.Automation.AutomationProperties.SetName(button, tip);
        button.Click += (_, _) => click();
        return button;
    }

    private static Button Glyph(Button button, string glyph)
    {
        ButtonGlyph.SetGlyph(button, glyph);
        System.Windows.Automation.AutomationProperties.SetName(button, (string)button.Content);
        return button;
    }

    // buttons of the side panels: while the panel is open, they are marked as selected
    private Button? _openKnob;

    private Button PanelKnob(string glyph, string tip, Action open)
    {
        Button button = null!;
        button = IconKnob(glyph, tip, () =>
        {
            open();
            if (_side.Visibility != Visibility.Visible) return;
            _openKnob = button;
            button.SetResourceReference(BackgroundProperty, "ControlBrush");
            button.SetResourceReference(ForegroundProperty, "AccentBrush");
            button.Opacity = 1;
        });
        return button;
    }

    private static Button Action(string text, string style, string tip, Action click)
    {
        var button = new Button { Content = text, ToolTip = tip, Margin = new Thickness(8, 0, 0, 0), MinWidth = 90 };
        button.SetResourceReference(StyleProperty, style);
        button.Click += (_, _) => click();
        return button;
    }

    // ------------------------------------------------------------------ Zoom and panning

    private double Dpi => VisualTreeHelper.GetDpi(this).DpiScaleX;
    private int _lastWidth, _lastHeight;

    private void UpdateSize()
    {
        int w = _surface.PixelWidth, h = _surface.PixelHeight;
        _size.Text = $"{w} × {h}";
        if (w == _lastWidth && h == _lastHeight) return;
        _lastWidth = w;
        _lastHeight = h;
        if (IsLoaded) Fit();
    }

    internal void Fit()
    {
        _fit = true;
        double w = _viewer.ActualWidth - 56, h = _viewer.ActualHeight - 56;
        Zoom(w > 10 && h > 10 ? Math.Min(1, Math.Min(w * Dpi / _surface.PixelWidth, h * Dpi / _surface.PixelHeight)) : 1);
    }

    internal void SetZoom(double zoom)
    {
        _fit = false;
        Zoom(zoom);
    }

    private void Zoom(double zoom)
    {
        _zoom = Math.Clamp(zoom, 0.02, 16);
        double f = _zoom / Dpi;
        _surface.LayoutTransform = new ScaleTransform(f, f);
        _preview.Width = _surface.PixelWidth * f;
        _preview.Height = _surface.PixelHeight * f;
        _zoomText.Text = $"{Math.Round(_zoom * 100)} %";
        _surface.UpdateLayout();
        _surface.RefreshHandles();
    }

    private void OnWheel(object sender, MouseWheelEventArgs e)
    {
        e.Handled = true;
        var on = e.GetPosition(_surface);
        var at = e.GetPosition(_viewer);
        SetZoom(_zoom * Math.Pow(1.2, e.Delta / 120.0));
        _viewer.UpdateLayout();
        // the point under the pointer stays put
        var moved = _surface.TranslatePoint(on, _viewer);
        _viewer.ScrollToHorizontalOffset(_viewer.HorizontalOffset + moved.X - at.X);
        _viewer.ScrollToVerticalOffset(_viewer.VerticalOffset + moved.Y - at.Y);
    }

    private void OnPanStart(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Middle && !(e.ChangedButton == MouseButton.Left && _space)) return;
        _panFrom = e.GetPosition(_viewer);
        _panAt = new Vector(_viewer.HorizontalOffset, _viewer.VerticalOffset);
        _viewer.CaptureMouse();
        e.Handled = true;
    }

    private void OnPan(object sender, MouseEventArgs e)
    {
        if (!_viewer.IsMouseCaptured) return;
        var d = e.GetPosition(_viewer) - _panFrom;
        _viewer.ScrollToHorizontalOffset(_panAt.X - d.X);
        _viewer.ScrollToVerticalOffset(_panAt.Y - d.Y);
        e.Handled = true;
    }

    private void OnPanEnd(object sender, MouseButtonEventArgs e)
    {
        if (!_viewer.IsMouseCaptured) return;
        _viewer.ReleaseMouseCapture();
        e.Handled = true;
    }

    // ------------------------------------------------------------------ Keys and actions

    private void OnKey(object sender, KeyEventArgs e)
    {
        if (_dialogs.Children.Count > 0) return;  // the keys belong to the dialog
        var mods = Keyboard.Modifiers;
        if (e.Key == Key.Tab) _tabbed = true;
        // open list: Esc, Enter and arrows belong to it, otherwise Esc would close the window
        if (e.OriginalSource is ComboBoxItem or ComboBox { IsDropDownOpen: true }) return;
        if (e.Key == Key.Space && (_tabbed && e.OriginalSource is ButtonBase || e.OriginalSource is ComboBox)) return;
        if (_side.Visibility == Visibility.Visible)
        {
            if (e.Key != Key.Escape) return;
            ClosePanel();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Space && !_surface.IsEditingText && e.OriginalSource is not TextBox)
        {
            _space = true;
            _viewer.Cursor = Cursors.ScrollAll;
            _viewer.ForceCursor = true;
            e.Handled = true;
            return;
        }
        if (_surface.HandleKey(e)) return;
        if (e.OriginalSource is TextBox) return;
        e.Handled = true;
        if (mods == ModifierKeys.Control && e.Key == Key.Enter) Finish(EditorOutcome.Done);
        else if (mods == ModifierKeys.Control && e.Key == Key.U && _canUpload) Finish(EditorOutcome.Upload);
        else if (mods == ModifierKeys.Control && e.Key == Key.C) Copy();
        else if (mods == ModifierKeys.Control && e.Key == Key.S) SaveAs();
        else if (mods == ModifierKeys.Control && e.Key is Key.D0 or Key.NumPad0) Fit();
        else if (mods == ModifierKeys.Control && e.Key is Key.D1 or Key.NumPad1) SetZoom(1);
        else if (mods == ModifierKeys.Control && e.Key is Key.OemPlus or Key.Add) SetZoom(_zoom * 1.25);
        else if (mods == ModifierKeys.Control && e.Key is Key.OemMinus or Key.Subtract) SetZoom(_zoom / 1.25);
        else if (e.Key == Key.Escape)
        {
            if (_surface.Selected.Count > 0) _surface.Select();
            else Close();
        }
        else e.Handled = false;
    }

    private void Say(string text)
    {
        _message.Text = text;
        _message.ToolTip = text;  // when narrow the message is shortened
        _size.Visibility = Visibility.Collapsed;
        _messageTimer.Stop();
        _messageTimer.Start();
    }

    /// <summary>Finished image; null if memory does not suffice (with a message then).</summary>
    private BitmapSource? Current()
    {
        try
        {
            return _surface.Render(new Int32Rect(0, 0, _surface.PixelWidth, _surface.PixelHeight));
        }
        catch (Exception e)
        {
            Failed(L.T("Das Bild ließ sich nicht erstellen."), e);
            return null;
        }
    }

    private void Failed(string message, Exception e)
    {
        DebugLog.Write("EDITOR", "Editor operation failed: " + e.Message);
        AppDialog.Notify(this, L.T("Fehler##Editor"), message, DialogKind.Error);
    }

    private void Copy()
    {
        if (Current() is not { } image) return;
        if (ImageClipboard.Copy(image)) Say(L.T("In die Zwischenablage kopiert"));
        else AppDialog.Notify(this, L.T("Nicht kopiert"), L.T("Die Zwischenablage ist gerade belegt. Versuch es noch einmal."));
    }

    internal static Func<Window, string, string?> PickSaveFile = (owner, name) =>
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Filter = "PNG|*.png|JPEG|*.jpg|BMP|*.bmp|GIF|*.gif|TIFF|*.tif",
            FileName = name,
            AddExtension = true,
        };
        if (Directory.Exists(Core.ScreenshotDir)) dialog.InitialDirectory = Core.ScreenshotDir;
        return dialog.ShowDialog(owner) == true ? dialog.FileName : null;
    };

    private void SaveAs()
    {
        if (Current() is not { } image) return;
        try
        {
            if (PickSaveFile(this, $"WrenClip {DateTime.Now:yyyy-MM-dd HH-mm-ss}.png") is not { } path) return;
            ImageOps.Save(image, path);
            Say(L.F("Gespeichert: {0}", Path.GetFileName(path)));
        }
        catch (Exception e)
        {
            Failed(L.T("Die Datei ließ sich nicht speichern."), e);
        }
    }

    private void Finish(EditorOutcome outcome)
    {
        if (_side.Visibility == Visibility.Visible) return;
        if (Current() is not { } image) return;
        Result = new EditorResult(outcome, image);
        _confirmed = true;
        Close();
    }

    internal static Func<Window, bool> ConfirmDiscard = owner => AppDialog.Confirm(owner, L.T("Änderungen verwerfen?"),
        L.T("Deine Bearbeitung geht verloren."), L.T("Verwerfen"), danger: true);

    private void OnClosingAsk(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_confirmed || !_surface.CanUndo) return;
        _surface.CommitText();
        if (!_surface.CanUndo) return;
        // Cancel first, then ask: while Windows is closing a window, nothing may open in it anymore
        e.Cancel = true;
        if (_asking) return;
        _asking = true;
        Dispatcher.BeginInvoke(() =>
        {
            try
            {
                if (!ConfirmDiscard(this)) return;
                _confirmed = true;
                Close();
            }
            finally
            {
                _asking = false;
            }
        });
    }

    /// <summary>Operation on the image including drawings; Undo brings both back.</summary>
    internal void Apply(Func<BitmapSource, BitmapSource> operation)
    {
        if (Current() is not { } image) return;
        try
        {
            var result = operation(image);
            _surface.ReplaceImage(result);
        }
        catch (Exception e)
        {
            Failed(L.T("Das Bild ließ sich nicht ändern."), e);
        }
    }
}
