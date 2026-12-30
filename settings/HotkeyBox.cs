// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WrenClip.Settings;

/// <summary>
/// Field that captures the pressed key combination and shows it as keys (style HotkeyCaps in App.xaml). Value has the core's format
/// ("Ctrl+Alt+F9"), the key names of the chosen language are shown ("Strg+Alt+F9"). Del/Backspace without modifiers = delete hotkey.
/// </summary>
public sealed class HotkeyBox : TextBox
{
    private string _value = "";

    public string Value
    {
        get => _value;
        set
        {
            _value = value;
            Text = Display(value);
            Draw();
        }
    }

    public static readonly DependencyProperty IsRecordingProperty =
        DependencyProperty.Register(nameof(IsRecording), typeof(bool), typeof(HotkeyBox), new PropertyMetadata(false, (d, _) => ((HotkeyBox)d).Draw()));

    /// <summary>Waits for keys. No longer after an input, even if the field keeps the focus.</summary>
    public bool IsRecording
    {
        get => (bool)GetValue(IsRecordingProperty);
        private set => SetValue(IsRecordingProperty, value);
    }

    private Panel? _caps;
    private bool _done;  // combination accepted; Enter, Space or a click start again

    public override void OnApplyTemplate()
    {
        base.OnApplyTemplate();
        _caps = GetTemplateChild("Caps") as Panel;
        Draw();
    }

    private void Draw()
    {
        if (_caps == null) return;
        if (!IsRecording)
        {
            ShowCaps(_caps, _value, L.T("Klicken und Tasten drücken"));
            return;
        }
        _caps.Children.Clear();
        _caps.Children.Add(new TextBlock { Text = L.T("Tasten drücken, Entf leert"), FontSize = 13, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
    }

    /// <summary>Draws the combination as individual keys, without a combination the placeholder text.</summary>
    public static void ShowCaps(Panel panel, string hotkey, string empty)
    {
        panel.Children.Clear();
        if (hotkey.Length == 0)
        {
            var none = new TextBlock { Text = empty, FontSize = 13, FontWeight = FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center };
            none.SetResourceReference(TextBlock.ForegroundProperty, "MutedBrush");
            // dashed border: something is still missing here
            var dashes = new System.Windows.Shapes.Rectangle { RadiusX = 7, RadiusY = 7, StrokeThickness = 1, StrokeDashArray = [3, 3], SnapsToDevicePixels = true };
            dashes.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "StrokeStrongBrush");
            none.Margin = new Thickness(13, 0, 13, 0);
            panel.Children.Add(new Grid { Height = 30, Children = { dashes, none } });
            return;
        }
        foreach (string key in hotkey.Split('+'))
        {
            var text = new TextBlock { Text = Display(key), FontSize = 13, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            var cap = new Border
            {
                Height = 30, MinWidth = 34, Padding = new Thickness(11, 0, 11, 0), CornerRadius = new CornerRadius(7), Child = text,
                BorderThickness = new Thickness(0, 0, 0, 2), BorderBrush = new SolidColorBrush(Color.FromRgb(0x20, 0x21, 0x25)),
                Margin = new Thickness(panel.Children.Count > 0 ? 6 : 0, 0, 0, 0),
            };
            cap.SetResourceReference(Border.BackgroundProperty, "SurfaceRaisedBrush");
            panel.Children.Add(cap);
        }
    }

    private void Restart()
    {
        _done = false;
        IsRecording = true;
    }

    private void Finish()
    {
        _done = true;
        IsRecording = false;
    }

    // without a text area in the template a click does not take the focus by itself
    protected override void OnPreviewMouseLeftButtonDown(MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (IsKeyboardFocused) Restart();
        else Focus();
    }

    /// <summary>For display only: Value is always what gets saved and passed to the core.</summary>
    public static string Display(string hotkey) => string.Join("+", hotkey.Split('+').Select(DisplayName));

    private static string DisplayName(string key) => key switch
    {
        "Ctrl" => L.T("Strg"),
        "Shift" => L.T("Umschalt"),
        "PrintScreen" => L.T("Druck"),
        "ScrollLock" => L.T("Rollen"),
        "Insert" => L.T("Einfg"),
        "Delete" => L.T("Entf"),
        "Home" => L.T("Pos1"),
        "End" => L.T("Ende"),
        "PageUp" => L.T("Bild↑"),
        "PageDown" => L.T("Bild↓"),
        "Space" => L.T("Leertaste"),
        "CapsLock" => L.T("Feststelltaste"),
        "Enter" => L.T("Eingabe"),
        "Up" => "↑",
        "Down" => "↓",
        "Left" => "←",
        "Right" => "→",
        "NumMultiply" => "Num *",
        "NumAdd" => "Num +",
        "NumSubtract" => "Num −",
        "NumDivide" => "Num /",
        "NumDecimal" => "Num " + Lang.Culture.NumberFormat.NumberDecimalSeparator,
        _ when key.Length == 4 && key.StartsWith("Num", StringComparison.Ordinal) => "Num " + key[3],
        _ => key,
    };

    /// <summary>The pressed combination is not suitable; with a ready-made message.</summary>
    public event Action<object, string>? Rejected;

    // While a field has the focus, the core's hotkeys are paused: otherwise an already assigned combination would trigger its action.
    // The core lifts this by itself after 3 s, so it is renewed every second.
    private readonly DispatcherTimer _suspend = new() { Interval = TimeSpan.FromSeconds(1) };

    protected override void OnGotKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnGotKeyboardFocus(e);
        Restart();
        CoreWindow.SuspendHotkeys();
        _suspend.Start();
    }

    protected override void OnLostKeyboardFocus(KeyboardFocusChangedEventArgs e)
    {
        base.OnLostKeyboardFocus(e);
        _done = false;
        IsRecording = false;
        _suspend.Stop();
        if (e.NewFocus is not HotkeyBox) CoreWindow.ResumeHotkeys();
    }

    public HotkeyBox()
    {
        _suspend.Tick += (_, _) =>
        {
            if (IsKeyboardFocused && IsVisible) CoreWindow.SuspendHotkeys();
            else _suspend.Stop();
        };
        IsReadOnly = true;
        IsReadOnlyCaretVisible = false;
        Cursor = Cursors.Hand;
        ToolTip = L.T("Klicken und die gewünschte Tastenkombination drücken. Entf löscht.");
    }

    /// <summary>Keys are in the normal font (monospace only for log lines), even if the XAML sets something else.</summary>
    protected override void OnInitialized(EventArgs e)
    {
        base.OnInitialized(e);
        SetResourceReference(FontFamilyProperty, "UiFont");
        System.Windows.Documents.Typography.SetNumeralAlignment(this, System.Windows.FontNumeralAlignment.Tabular);
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        var mods = Keyboard.Modifiers;
        // moving on and closing the window belong to Windows
        if ((key == Key.Tab && (mods & ~ModifierKeys.Shift) == 0) || (key == Key.F4 && mods == ModifierKeys.Alt)) return;
        e.Handled = true;
        if (key == Key.Escape && mods == ModifierKeys.None)
        {
            Keyboard.ClearFocus();
            return;
        }

        if (_done)
        {
            if (mods == ModifierKeys.None && key is Key.Enter or Key.Space) Restart();
            return;
        }

        if (mods == ModifierKeys.None && (key is Key.Delete or Key.Back))
        {
            Value = "";
            Finish();
            return;
        }
        // wait for more than pure modifiers
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift
            or Key.RightShift or Key.LWin or Key.RWin)
            return;

        Take(key, mods);
    }

    // Windows reports the Print Screen key only on release
    protected override void OnPreviewKeyUp(KeyEventArgs e)
    {
        Key key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key == Key.Snapshot)
        {
            e.Handled = true;
            if (!_done) Take(key, Keyboard.Modifiers);
        }
        base.OnPreviewKeyUp(e);
    }

    private void Take(Key key, ModifierKeys mods)
    {
        string? name = KeyName(key);
        if (name is null)
        {
            Rejected?.Invoke(this, L.T("Diese Taste lässt sich nicht verwenden."));
            return;
        }

        var parts = new List<string>();
        if (mods.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (mods.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (mods.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (mods.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        // A hotkey applies in every program: alone, with Shift or with only Ctrl the key would be missing when typing and copying
        bool special = (name.StartsWith('F') && name.Length > 1) || name is "PrintScreen" or "Pause" or "ScrollLock";
        if (!special && (mods is ModifierKeys.None or ModifierKeys.Shift or ModifierKeys.Control))
        {
            Rejected?.Invoke(this, L.T("Nimm mindestens Alt oder zwei Zusatztasten dazu, sonst fehlt die Taste in anderen Programmen."));
            return;
        }
        parts.Add(name);
        Value = string.Join("+", parts);
        Finish();
    }

    /// <summary>Tries the combination out for a moment: Windows gives each one to a single program only.</summary>
    internal static bool IsFree(string value)
    {
        string[] parts = value.Split('+');
        uint mods = (parts.Contains("Alt") ? 1u : 0) | (parts.Contains("Ctrl") ? 2u : 0) | (parts.Contains("Shift") ? 4u : 0) | (parts.Contains("Win") ? 8u : 0);
        foreach (Key key in Enum.GetValues<Key>())
        {
            if (KeyName(key) != parts[^1]) continue;
            const int id = 0x5752;
            if (!RegisterHotKey(IntPtr.Zero, id, mods, (uint)KeyInterop.VirtualKeyFromKey(key))) return false;
            UnregisterHotKey(IntPtr.Zero, id);
            return true;
        }
        return true;
    }

    [DllImport("user32.dll")]
    private static extern bool RegisterHotKey(IntPtr window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr window, int id);

    /// <summary>Key names exactly as in the C++ parser (app/Hotkeys.cpp).</summary>
    private static string? KeyName(Key k)
    {
        if (k >= Key.A && k <= Key.Z) return k.ToString();
        if (k >= Key.D0 && k <= Key.D9) return ((char)('0' + (k - Key.D0))).ToString();
        if (k >= Key.F1 && k <= Key.F24) return "F" + (k - Key.F1 + 1);
        if (k >= Key.NumPad0 && k <= Key.NumPad9) return "Num" + (k - Key.NumPad0);
        return k switch
        {
            Key.Snapshot => "PrintScreen",
            Key.Pause => "Pause",
            Key.Scroll => "ScrollLock",
            Key.CapsLock => "CapsLock",
            Key.Insert => "Insert",
            Key.Delete => "Delete",
            Key.Home => "Home",
            Key.End => "End",
            Key.PageUp => "PageUp",
            Key.PageDown => "PageDown",
            Key.Space => "Space",
            Key.Enter => "Enter",
            Key.Tab => "Tab",
            Key.Up => "Up",
            Key.Down => "Down",
            Key.Left => "Left",
            Key.Right => "Right",
            Key.Multiply => "NumMultiply",
            Key.Add => "NumAdd",
            Key.Subtract => "NumSubtract",
            Key.Divide => "NumDivide",
            Key.Decimal => "NumDecimal",
            _ => null,
        };
    }
}
