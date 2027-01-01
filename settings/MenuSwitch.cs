// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WrenClip.Settings;

/// <summary>
/// One click goes from an open list or menu straight to the next one. In WPF an open menu holds the mouse: the click beside it
/// only closes it and never reaches the button below. Everything else still needs its own click, so closing a menu changes nothing by accident.
/// </summary>
public static class MenuSwitch
{
    private static readonly ConditionalWeakTable<Popup, object> Menus = [];
    private static bool _wired;
    private static Control? _pressed;  // button that was pressed while another menu was open

    /// <summary>Every popup placed by DropDown takes part.</summary>
    public static void Add(Popup popup)
    {
        Menus.AddOrUpdate(popup, string.Empty);
        if (_wired) return;
        _wired = true;
        InputManager.Current.PreProcessInput += (_, e) =>
        {
            if (e.StagingItem.Input is not MouseButtonEventArgs { ChangedButton: MouseButton.Left } mouse) return;
            if (mouse.RoutedEvent == Mouse.PreviewMouseDownEvent) OnPress();
            else if (mouse.RoutedEvent == Mouse.PreviewMouseUpEvent) OnRelease();
        };
    }

    private static void OnPress()
    {
        _pressed = null;
        Popup? open = null;
        foreach (var (popup, _) in Menus)
        {
            if (!popup.IsOpen) continue;
            if (popup.Child is { IsMouseOver: true }) return;  // a click inside
            open = popup;
        }
        if (open == null || Opener(open) is not { } own || Window.GetWindow(own) is not { } window) return;
        if (Below(window) is not { } next || ReferenceEquals(next, own)) return;
        if (next is not ComboBox box)
        {
            _pressed = next;
            return;
        }
        box.Dispatcher.BeginInvoke(() =>  // once the click has closed the open menu
        {
            if (open.IsOpen || !box.IsEnabled || !box.IsVisible) return;
            box.Focus();
            box.IsDropDownOpen = true;
        }, DispatcherPriority.Input);
    }

    /// <summary>Buttons open their menu when they are released, as always. Released elsewhere, nothing happens.</summary>
    private static void OnRelease()
    {
        if (_pressed is not { } button) return;
        _pressed = null;
        if (Window.GetWindow(button) is not { } window || !ReferenceEquals(Below(window), button)) return;
        button.Dispatcher.BeginInvoke(() =>
        {
            if (button.IsEnabled && button.IsVisible) button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent, button));
        }, DispatcherPriority.Input);
    }

    /// <summary>The list or the button the menu belongs to.</summary>
    private static Control? Opener(Popup popup) => (popup.PlacementTarget ?? popup.TemplatedParent) as Control;

    /// <summary>What is under the mouse, if it opens a menu itself.</summary>
    private static Control? Below(Window window)
    {
        for (var o = window.InputHitTest(Mouse.GetPosition(window)) as DependencyObject; o != null; o = o is Visual ? VisualTreeHelper.GetParent(o) : LogicalTreeHelper.GetParent(o))
        {
            if (o is ComboBox box) return box;
            if (o is ButtonBase { TemplatedParent: not ComboBox } button) return Menus.Any(m => ReferenceEquals(m.Key.PlacementTarget, button)) ? button : null;
        }
        return null;
    }
}
