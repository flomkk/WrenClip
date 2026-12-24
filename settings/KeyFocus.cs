// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace WrenClip.Settings;

/// <summary>
/// Whether the frame around the focused element is shown: only while moving through the window with Tab or the arrow keys.
/// WPF alone also shows it after Alt, Alt + Tab or any shortcut, because it only asks whether the last input was a key.
/// </summary>
public static class KeyFocus
{
    private static bool _wired;

    public static bool Shown { get; private set; }
    public static event Action? Changed;

    public static void Wire()
    {
        if (_wired) return;
        _wired = true;
        InputManager.Current.PreProcessInput += (_, e) =>
        {
            if (e.StagingItem.Input is MouseButtonEventArgs mouse && mouse.RoutedEvent == Mouse.PreviewMouseDownEvent) Show(false);
            else if (e.StagingItem.Input is KeyEventArgs key && key.RoutedEvent == Keyboard.PreviewKeyDownEvent && Moves(key.Key)) Show(true);
        };
        // Coming back with Alt + Tab gives the focus back, nobody has moved it
        if (Application.Current is { } app) app.Deactivated += (_, _) => Show(false);
    }

    /// <summary>In a text field the arrow keys move the caret, not the focus.</summary>
    private static bool Moves(Key key) =>
        key == Key.Tab || key is >= Key.PageUp and <= Key.Down && Keyboard.FocusedElement is not (TextBoxBase or PasswordBox);

    private static void Show(bool on)
    {
        if (Shown == on) return;
        Shown = on;
        Changed?.Invoke();
    }
}

/// <summary>The frame itself, see the style FocusRing.</summary>
public sealed class FocusFrame : Border
{
    public FocusFrame()
    {
        IsHitTestVisible = false;
        Update();
        Loaded += (_, _) => { KeyFocus.Changed -= Update; KeyFocus.Changed += Update; Update(); };
        Unloaded += (_, _) => KeyFocus.Changed -= Update;
    }

    private void Update() => Visibility = KeyFocus.Shown ? Visibility.Visible : Visibility.Hidden;
}
