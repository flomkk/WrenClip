// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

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
        // A click beside a text field leaves it, wherever the click goes. WPF alone keeps the focus until something else takes it
        EventManager.RegisterClassHandler(typeof(Window), UIElement.PreviewMouseDownEvent, new MouseButtonEventHandler((_, e) =>
        {
            if (Field is { } field && !Within(e.OriginalSource as DependencyObject, field)) LeaveSoon(field);
        }), true);
        // The empty part of the title bar belongs to Windows, no mouse event of WPF arrives from there
        EventManager.RegisterClassHandler(typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
        {
            if (PresentationSource.FromVisual((Window)s) is not HwndSource source) return;
            source.RemoveHook(OnTitleBar);
            source.AddHook(OnTitleBar);
        }));
        // Coming back with Alt + Tab gives the focus back, nobody has moved it
        if (Application.Current is { } app) app.Deactivated += (_, _) => Show(false);
    }

    /// <summary>Where the focus goes when a text field below this element is left. Without it: nowhere, keys then go to the window.</summary>
    public static readonly DependencyProperty HomeProperty = DependencyProperty.RegisterAttached("Home", typeof(UIElement), typeof(KeyFocus));
    public static void SetHome(DependencyObject o, UIElement? home) => o.SetValue(HomeProperty, home);
    public static UIElement? GetHome(DependencyObject o) => (UIElement?)o.GetValue(HomeProperty);

    private static UIElement? Field => Keyboard.FocusedElement is UIElement field and (TextBoxBase or PasswordBox) ? field : null;

    private static IntPtr OnTitleBar(IntPtr window, int message, IntPtr w, IntPtr l, ref bool handled)
    {
        const int WM_NCLBUTTONDOWN = 0x00A1;
        if (message == WM_NCLBUTTONDOWN && Field is { } field) LeaveSoon(field);
        return IntPtr.Zero;
    }

    /// <summary>After the click itself: if that has moved the focus, there is nothing left to do.</summary>
    private static void LeaveSoon(UIElement field) => field.Dispatcher.BeginInvoke(() =>
    {
        if (!ReferenceEquals(Field, field)) return;
        UIElement? home = null;
        for (DependencyObject? o = field; o != null && home == null; o = Parent(o)) home = GetHome(o);
        if (ReferenceEquals(home, field)) return;
        if (home != null)
        {
            if (!home.Focusable)
            {
                home.Focusable = true;
                KeyboardNavigation.SetIsTabStop(home, false);
                if (home is FrameworkElement element) element.FocusVisualStyle = null;
            }
            Keyboard.Focus(home);
            return;
        }
        // The search fields of the small lists (tags, games) also take the arrow keys for the list and live only as long as it is open
        if (PresentationSource.FromVisual(field)?.RootVisual is not Window) return;
        FocusManager.SetFocusedElement(FocusManager.GetFocusScope(field), null);  // otherwise it comes back with Alt + Tab
        Keyboard.ClearFocus();
    }, DispatcherPriority.Input);

    private static bool Within(DependencyObject? o, DependencyObject ancestor)
    {
        for (; o != null; o = Parent(o))
            if (ReferenceEquals(o, ancestor)) return true;
        return false;
    }

    private static DependencyObject? Parent(DependencyObject o) =>
        (o is Visual ? VisualTreeHelper.GetParent(o) : null) ?? LogicalTreeHelper.GetParent(o);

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
