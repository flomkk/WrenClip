// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace WrenClip.Settings;

/// <summary>Window with its own layer for dialogs above its content.</summary>
internal interface IDialogHost
{
    Grid DialogHost { get; }
}

/// <summary>Own content of a dialog in which something is chosen (AppDialog.Pick).</summary>
internal interface IDialogPanel
{
    FrameworkElement First { get; }  // gets the keyboard
    bool IsReady { get; }            // otherwise the dialog cannot be confirmed yet
    event Action? ReadyChanged;
    event Action? Accepted;          // e.g. double click
}

internal enum DialogKind { None, Info, Question, Warning, Error }

/// <summary>Answer to the question with three buttons.</summary>
internal enum DialogChoice { Cancel, Primary, Other }

/// <summary>
/// Uniform dialog in the app's design (instead of the standard Windows MessageBox): calm card with
/// a fine border and shadow, small icon, title, text (left-aligned) and buttons at the bottom right.
///
/// The dialog is a layer INSIDE the main window (MainWindow.DialogHost), not a window of its own:
/// this way the dimming covers exactly the window, whatever its size, position or scaling (DPI).
/// The call stays synchronous (modal): it only returns once the dialog is closed.
/// Controls: Esc cancels, Enter confirms (in delete prompts "Cancel" is preselected).
/// Without a visible main window a simple opaque window is shown instead.
/// </summary>
internal static class AppDialog
{
    /// <summary>While a dialog is open, the main window must not handle hotkeys of its own.</summary>
    public static bool IsOpen { get; private set; }

    /// <summary>For own layers such as the uploader dialog: the same rules as for the dialogs apply meanwhile.</summary>
    internal static void Hold(bool open) => IsOpen = open;

    private static FontFamily DialogFont => Res<FontFamily>("UiFont");

    private static T Res<T>(string key) => (T)Application.Current.FindResource(key);

    /// <summary>Yes/no prompt. danger = red primary button (e.g. delete), "Cancel" is then preselected.</summary>
    public static bool Confirm(Window? owner, string title, string message, string confirmText, bool danger = false, string? detail = null, UIElement? extra = null) =>
        Show(owner, title, message, detail, danger ? DialogKind.Warning : DialogKind.Question, confirmText, danger, L.T("Abbrechen"), null, out _, extra: extra);

    /// <summary>Notice or error message with an OK button.</summary>
    public static void Notify(Window? owner, string title, string message, DialogKind kind = DialogKind.Warning) =>
        Show(owner, title, message, null, kind, "OK", false, null, null, out _);

    /// <summary>Yes/no prompt with its own wording and additional content (e.g. details about a security vulnerability).</summary>
    public static bool Ask(Window? owner, string title, string message, string confirmText, string? cancelText, UIElement? extra, string? detail = null, DialogKind kind = DialogKind.Question) =>
        Show(owner, title, message, detail, kind, confirmText, false, cancelText, null, out _, extra: extra);

    /// <summary>Choosing something, see IDialogPanel.</summary>
    public static bool Pick(Window? owner, string title, string message, string okText, IDialogPanel panel) =>
        Show(owner, title, message, null, DialogKind.None, okText, false, L.T("Abbrechen"), null, out _, panel: panel);

    /// <summary>Three buttons: Cancel (also Esc), a discarding one (red only on hover) and the primary button.</summary>
    public static DialogChoice Choose(Window? owner, string title, string message, string primaryText, string otherText)
    {
        bool other = false;
        bool ok = Show(owner, title, message, null, DialogKind.Question, primaryText, false, L.T("Abbrechen"), null, out _,
                       otherText: otherText, onOther: () => other = true);
        return other ? DialogChoice.Other : ok ? DialogChoice.Primary : DialogChoice.Cancel;
    }

    /// <summary>Text input; returns null on cancel.</summary>
    public static string? Prompt(Window? owner, string title, string message, string initial, string okText, string? placeholder = null, int maxLength = 0)
    {
        bool ok = Show(owner, title, message, null, DialogKind.None, okText, false, L.T("Abbrechen"), initial, out string? text, placeholder, maxLength);
        return ok ? text : null;
    }

    /// <summary>
    /// Progress display in the same layer. Unlike the dialogs, the call does not wait: the work carries on,
    /// "Cancel" and Esc only set the token, Dispose closes the display.
    /// </summary>
    public static ProgressLayer OpenProgress(MainWindow owner, string title, string message)
    {
        DebugLog.Write("DIALOG", $"Open progress: \"{Lang.ForLog(title)}\"");
        var layer = new ProgressLayer(owner, title, message);
        IsOpen = true;
        return layer;
    }

    internal static void ProgressClosed(Grid host)
    {
        host.Visibility = host.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        IsOpen = host.Children.Count > 0;
    }

    // ------------------------------------------------------------------ Layout

    private sealed class Parts
    {
        public required Border Card;
        public required Button Primary;
        public Button? Cancel;
        public Button? Other;
        public TextBox? Input;
        public required FrameworkElement InitialFocus;
    }

    /// <summary>The same card as the recorder's notifications: a tile with an icon on the left, the content next to it.</summary>
    internal static UIElement WithField(FrameworkElement content, string glyph, bool danger)
    {
        var icon = new BannerTile { Glyph = glyph, GlyphSize = 22, Width = 24, Height = 24, IsDanger = danger, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var field = new Border
        {
            Width = 48, Height = 48, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(20, 20, 0, 0), CornerRadius = new CornerRadius(5),
            Background = Res<Brush>(danger ? "DangerFieldBrush" : "ControlBrush"), Child = icon,
        };
        content.Margin = new Thickness(16, 20, 20, 20);
        var card = new DockPanel();
        DockPanel.SetDock(field, Dock.Left);
        card.Children.Add(field);
        card.Children.Add(content);
        return card;
    }

    private static Parts BuildCard(string title, string message, string? detail, DialogKind kind,
                                   string primaryText, bool dangerPrimary, string? cancelText, string? inputInitial,
                                   string? placeholder, int maxLength, UIElement? extra = null, string? otherText = null, IDialogPanel? panel = null)
    {
        var texts = new StackPanel();
        texts.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 18,
            FontFamily = Res<FontFamily>("DisplayFont"),
            FontWeight = FontWeights.SemiBold,
            Foreground = Res<Brush>("TextBrush"),
            TextWrapping = TextWrapping.Wrap,
        });
        // Very long messages (e.g. the output of a helper program) scroll, the buttons stay inside the window
        texts.Children.Add(new ScrollViewer
        {
            Content = new TextBlock { Text = message, Foreground = Res<Brush>("TextBrush"), TextWrapping = TextWrapping.Wrap },
            MaxHeight = 320,
            Margin = new Thickness(0, 8, 0, 0),
            Padding = new Thickness(0, 0, message.Length > 900 ? 14 : 0, 0),
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Focusable = false,
        });
        if (extra != null)  // long vendor texts scroll, the buttons stay visible
            texts.Children.Add(new ScrollViewer { Content = extra, MaxHeight = 220, Margin = new Thickness(0, 4, 0, 0), VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Focusable = false });
        if (!string.IsNullOrEmpty(detail))
            texts.Children.Add(new TextBlock
            {
                Text = detail,
                FontSize = 12,
                Margin = new Thickness(0, 8, 0, 0),
                Foreground = Res<Brush>("MutedBrush"),
                TextWrapping = TextWrapping.Wrap,
            });
        var root = new StackPanel();
        root.Children.Add(texts);
        if (panel != null) root.Children.Add((UIElement)panel);

        TextBox? input = null;
        if (inputInitial != null)
        {
            input = new TextBox { Text = inputInitial, Style = Res<Style>("Input"), Margin = new Thickness(0, 16, 0, 0) };
            input.MaxLength = maxLength;
            if (placeholder == null) root.Children.Add(input);
            else
            {
                // Gray text in the empty field: what applies without input
                var hint = new TextBlock
                {
                    Text = placeholder,
                    Margin = new Thickness(13, 16, 13, 0),
                    VerticalAlignment = VerticalAlignment.Center,
                    Foreground = Res<Brush>("MutedBrush"),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    IsHitTestVisible = false,
                };
                var field = input;
                void Toggle() => hint.Visibility = field.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                field.TextChanged += (_, _) => Toggle();
                Toggle();
                System.Windows.Automation.AutomationProperties.SetHelpText(field, placeholder);
                var box = new Grid();
                box.Children.Add(field);
                box.Children.Add(hint);
                root.Children.Add(box);
            }
        }

        var primary = new Button
        {
            Content = primaryText,
            Style = Res<Style>(dangerPrimary ? "BtnDanger" : "BtnPrimary"),
            MinWidth = 120,
            Height = 36,
            Margin = new Thickness(8, 0, 0, 0),
        };
        if (panel != null)
        {
            primary.IsEnabled = panel.IsReady;
            panel.ReadyChanged += () => primary.IsEnabled = panel.IsReady;
            panel.Accepted += () => primary.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        }
        Button? cancel = cancelText == null
            ? null
            : new Button { Content = cancelText, Style = Res<Style>("Btn"), MinWidth = 100, Height = 36 };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 24, 0, 0) };
        Button? other = otherText == null
            ? null
            : new Button { Content = otherText, Style = Res<Style>("BtnRemove"), MinWidth = 100, Height = 36, Margin = new Thickness(8, 0, 0, 0) };
        if (cancel != null) buttons.Children.Add(cancel);
        if (other != null) buttons.Children.Add(other);
        buttons.Children.Add(primary);

        // Field with an icon on the left as in the notifications (src/app/Toast.cpp), buttons at the bottom right
        bool red = kind is DialogKind.Warning or DialogKind.Error;
        string glyph = kind switch
        {
            DialogKind.Warning => "\uE7BA",
            DialogKind.Error => "\uE783",
            DialogKind.Question => "\uE897",
            DialogKind.None => "\uE70F",  // Text input
            _ => "\uE946",
        };
        root.Children.Add(buttons);
        var body = SoftShadow.Under(new Border
        {
            Background = Res<Brush>("PanelBrush"),
            BorderBrush = Res<Brush>("MenuStrokeBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = WithField(root, glyph, red),
        }, Elevation.Dialog, room: false);
        var card = new Border
        {
            MinWidth = 440,
            MaxWidth = 560,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Child = body,
        };
        // Fixed font that exists everywhere: independent of the window the card is currently in
        TextElement.SetFontFamily(card, DialogFont);
        TextElement.SetFontSize(card, 13);

        FrameworkElement focus = (FrameworkElement?)input ?? panel?.First ?? (dangerPrimary && cancel != null ? cancel : primary);
        return new Parts { Card = card, Primary = primary, Cancel = cancel, Other = other, Input = input, InitialFocus = focus };
    }

    // ------------------------------------------------------------------ Display

    private static bool Show(Window? owner, string title, string message, string? detail, DialogKind kind,
                             string primaryText, bool dangerPrimary, string? cancelText, string? inputInitial, out string? text,
                             string? placeholder = null, int maxLength = 0, UIElement? extra = null, string? otherText = null, Action? onOther = null, IDialogPanel? panel = null)
    {
        DebugLog.Write("DIALOG", $"Open: \"{Lang.ForLog(title)}\" · text: \"{Lang.ForLog(message)}\"{(detail != null ? $" · detail: \"{Lang.ForLog(detail)}\"" : "")} · kind {kind}, input field: {inputInitial != null}, danger: {dangerPrimary}");
        DebugLog.CheckGlyphs("Dialog text", title + message + detail + primaryText + cancelText);
        Parts parts = BuildCard(title, message, detail, kind, primaryText, dangerPrimary, cancelText, inputInitial, placeholder, maxLength, extra, otherText, panel);
        if (parts.Other != null) parts.Other.Click += (_, _) => onOther!();  // runs before closing
        bool result = owner is IDialogHost layered && owner is { IsVisible: true, WindowState: not WindowState.Minimized }
            ? ShowInLayer(owner, layered.DialogHost, parts)
            : ShowInWindow(owner, title, parts);
        text = result ? parts.Input?.Text : null;
        DebugLog.Write("DIALOG", $"Closed: \"{Lang.ForLog(title)}\" -> {Lang.ForLog(result ? primaryText : cancelText ?? "OK")}{(text != null ? $" · input: {text.Length} characters" : "")}");
        return result;
    }

    private static bool ShowInLayer(Window owner, Grid host, Parts parts)
    {
        bool before = IsOpen;  // a dialog can already be open in the main window while the image editor asks
        IInputElement? previousFocus = Keyboard.FocusedElement;
        bool result = false;
        var frame = new DispatcherFrame();
        void Close(bool value)
        {
            result = value;
            frame.Continue = false;
        }

        // Dimming: covers exactly the window content and catches all mouse clicks below it
        var scrim = new Grid { Background = Res<Brush>("ScrimBrush"), Focusable = false };
        scrim.Children.Add(parts.Card);
        KeyFocus.SetHome(scrim, scrim);
        KeyboardNavigation.SetTabNavigation(scrim, KeyboardNavigationMode.Cycle);
        KeyboardNavigation.SetControlTabNavigation(scrim, KeyboardNavigationMode.Cycle);

        parts.Primary.Click += (_, _) => Close(true);
        if (parts.Cancel != null) parts.Cancel.Click += (_, _) => Close(false);
        if (parts.Other != null) parts.Other.Click += (_, _) => Close(false);
        scrim.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Close(false);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                // Enter triggers the focused button, in the input field it counts as OK
                if (Keyboard.FocusedElement is Button focused) focused.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                else if (parts.Primary.IsEnabled) Close(true);
                e.Handled = true;
            }
        };

        IsOpen = true;
        host.Children.Add(scrim);
        host.Visibility = Visibility.Visible;
        if (SystemParameters.ClientAreaAnimation)  // gentle fade-in, unless Windows animations are off
            scrim.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(160)) { EasingFunction = Motion.Out });
        Motion.Pop(parts.Card, 0.96, 200);  // the card grows slightly from 96 % to 100 %
        // Measure sizes only after layout: window, layer, dimming and card must coincide or be centered
        scrim.Dispatcher.BeginInvoke(() =>
        {
            if (!owner.IsAncestorOf(parts.Card)) return;  // already closed again
            Point cardPos = parts.Card.TransformToAncestor(owner).Transform(new Point(0, 0));
            DebugLog.Write("DIALOG", $"Sizes: window {owner.ActualWidth:0}x{owner.ActualHeight:0} (content {((FrameworkElement)owner.Content).ActualWidth:0}x{((FrameworkElement)owner.Content).ActualHeight:0}), layer {host.ActualWidth:0}x{host.ActualHeight:0}, scrim {scrim.ActualWidth:0}x{scrim.ActualHeight:0}, card {parts.Card.ActualWidth:0}x{parts.Card.ActualHeight:0} at {cardPos.X:0}, {cardPos.Y:0}, DPI factor {VisualTreeHelper.GetDpi(owner).DpiScaleX:0.00}, font {TextElement.GetFontFamily(parts.Card).Source}");
            DebugLog.DumpLayout("Dialog elements", scrim, 8, 60);
        }, DispatcherPriority.ApplicationIdle);
        scrim.Dispatcher.BeginInvoke(() =>
        {
            parts.InitialFocus.Focus();
            Keyboard.Focus(parts.InitialFocus);
            if (parts.Input != null) parts.Input.SelectAll();
        }, DispatcherPriority.Input);

        try
        {
            Dispatcher.PushFrame(frame);  // modal: runs until Close() is called
        }
        finally
        {
            host.Children.Remove(scrim);
            host.Visibility = host.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            IsOpen = host.Children.Count > 0 || before && owner is not MainWindow;
            if (previousFocus is UIElement element && element.IsVisible) element.Focus();
        }
        return result;
    }

    /// <summary>Fallback without a visible main window: only the card with its shadow in the middle of the screen.</summary>
    private static bool ShowInWindow(Window? owner, string title, Parts parts)
    {
        var window = new Window
        {
            Title = title,
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = true,
            SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            FontFamily = DialogFont,
            Topmost = true,
        };
        if (owner != null && owner.IsVisible) window.Owner = owner;
        parts.Card.Margin = SoftShadow.RoomOf(Elevation.Dialog);
        window.Content = parts.Card;

        parts.Primary.Click += (_, _) => window.DialogResult = true;
        if (parts.Cancel != null) parts.Cancel.Click += (_, _) => window.DialogResult = false;
        if (parts.Other != null) parts.Other.Click += (_, _) => window.DialogResult = false;
        window.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                window.DialogResult = false;
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                if (Keyboard.FocusedElement is Button focused) focused.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                else if (parts.Primary.IsEnabled) window.DialogResult = true;
                e.Handled = true;
            }
        };
        window.Loaded += (_, _) =>
        {
            parts.InitialFocus.Focus();
            if (parts.Input != null) parts.Input.SelectAll();
        };
        return window.ShowDialog() == true;
    }
}

/// <summary>Card with a bar, status and "Cancel".</summary>
internal sealed class ProgressLayer : IDisposable
{
    private readonly MainWindow _owner;
    private readonly CancellationTokenSource _cancel = new();
    private readonly Grid _scrim;
    private readonly ColumnDefinition _filled = new() { Width = new GridLength(0, GridUnitType.Star) };
    private readonly ColumnDefinition _rest = new() { Width = new GridLength(1, GridUnitType.Star) };
    private readonly TextBlock _state;
    private readonly Button _button;
    private bool _closed;

    public CancellationToken Token => _cancel.Token;

    public ProgressLayer(MainWindow owner, string title, string message)
    {
        _owner = owner;
        static Brush Res(string key) => (Brush)Application.Current.FindResource(key);
        var content = new StackPanel();
        content.Children.Add(new TextBlock { Text = title, FontSize = 18, FontFamily = (FontFamily)Application.Current.FindResource("DisplayFont"), FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });
        content.Children.Add(new TextBlock { Text = message, Margin = new Thickness(0, 8, 0, 0), Foreground = Res("MutedBrush"), TextWrapping = TextWrapping.Wrap });
        var bar = new Grid { Height = 6, Margin = new Thickness(0, 16, 0, 8) };
        bar.ColumnDefinitions.Add(_filled);
        bar.ColumnDefinitions.Add(_rest);
        var track = new Border { Background = Res("SurfaceRaisedBrush"), CornerRadius = new CornerRadius(3) };
        Grid.SetColumnSpan(track, 2);
        bar.Children.Add(track);
        bar.Children.Add(new Border { Background = Res("AccentBrush"), CornerRadius = new CornerRadius(3) });
        content.Children.Add(bar);
        _state = new TextBlock { Text = " ", Foreground = Res("MutedBrush"), FontSize = 12 };
        System.Windows.Documents.Typography.SetNumeralAlignment(_state, FontNumeralAlignment.Tabular);
        content.Children.Add(_state);
        _button = new Button { Content = L.T("Abbrechen"), Style = (Style)Application.Current.FindResource("Btn"), MinWidth = 100, Height = 36, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        _button.Click += (_, _) => _cancel.Cancel();
        content.Children.Add(_button);

        var card = new Border
        {
            Width = 460,
            Background = Res("PanelBrush"),
            BorderBrush = Res("MenuStrokeBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Child = AppDialog.WithField(content, "\uE896", danger: false),
        };
        _scrim = new Grid { Background = Res("ScrimBrush") };
        var floating = SoftShadow.Under(card, Elevation.Dialog, room: false);
        floating.HorizontalAlignment = HorizontalAlignment.Center;
        floating.VerticalAlignment = VerticalAlignment.Center;
        _scrim.Children.Add(floating);
        KeyboardNavigation.SetTabNavigation(_scrim, KeyboardNavigationMode.Cycle);
        _scrim.PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (_button.IsEnabled) _cancel.Cancel();
            e.Handled = true;
        };
        owner.DialogHost.Children.Add(_scrim);
        owner.DialogHost.Visibility = Visibility.Visible;
        owner.Closed += OnOwnerClosed;
        _scrim.Dispatcher.BeginInvoke(() => Keyboard.Focus(_button), DispatcherPriority.Input);
    }

    private void OnOwnerClosed(object? sender, EventArgs e) => _cancel.Cancel();

    public void Show(double fraction, string state)
    {
        fraction = Math.Clamp(fraction, 0, 1);
        _filled.Width = new GridLength(fraction, GridUnitType.Star);
        _rest.Width = new GridLength(1 - fraction, GridUnitType.Star);
        _state.Text = state;
    }

    /// <summary>From here on it can no longer be canceled (the helper program is running).</summary>
    public void Busy(string state)
    {
        Show(1, state);
        _button.IsEnabled = false;
    }

    public void Dispose()
    {
        if (_closed) return;
        _closed = true;
        _owner.Closed -= OnOwnerClosed;
        _owner.DialogHost.Children.Remove(_scrim);
        AppDialog.ProgressClosed(_owner.DialogHost);
        DebugLog.Write("DIALOG", "Progress closed");
    }
}
