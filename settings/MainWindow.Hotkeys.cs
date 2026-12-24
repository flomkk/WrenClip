// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Hotkeys page: duplicate combinations and ones taken by others, test mode. Plus "Test" for the notifications.
public partial class MainWindow
{
    private HashSet<CoreAction> _heldByOthers = [];
    private readonly DispatcherTimer _hotkeyTest = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly Dictionary<SettingRow, DispatcherTimer> _lit = [];
    private bool _hotkeyHooked;

    private (CoreAction Action, HotkeyBox Box, SettingRow Row)[] HotkeyRows =>
    [
        (CoreAction.ToggleRecording, HkRecord, HkRecordRow),
        (CoreAction.SaveReplay, HkSave, HkSaveRow),
        (CoreAction.ToggleReplay, HkReplay, HkReplayRow),
        (CoreAction.ToggleOverlay, HkOverlay, HkOverlayRow),
        (CoreAction.Screenshot, HkScreenshot, HkScreenshotRow),
        (CoreAction.Region, HkRegion, HkRegionRow),
        (CoreAction.LastRegion, HkLastRegion, HkLastRegionRow),
        (CoreAction.ActiveWindow, HkWindow, HkWindowRow),
    ];

    private static string HotkeyKey(CoreAction action) => action switch
    {
        CoreAction.ToggleRecording => "toggleRecording",
        CoreAction.SaveReplay => "saveReplay",
        CoreAction.ToggleReplay => "toggleReplay",
        CoreAction.ToggleOverlay => "toggleOverlay",
        CoreAction.Region => "region",
        CoreAction.LastRegion => "lastRegion",
        CoreAction.ActiveWindow => "activeWindow",
        _ => "screenshot",
    };

    /// <summary>Once, in the constructor.</summary>
    private void WireHotkeys()
    {
        foreach (var (_, box, row) in HotkeyRows)
        {
            box.Rejected += (_, message) => row.Error = message;
            box.TextChanged += (_, _) =>
            {
                if (_loading) return;
                UpdateHotkeyErrors();
                UpdateOverlayPreview();
            };
            box.LostKeyboardFocus += (_, _) => UpdateHotkeyErrors();
            box.GotKeyboardFocus += (_, _) => StopHotkeyTest(resume: false);  // the box suspends the hotkeys itself
        }
        // A click next to the boxes cancels capturing
        ((FrameworkElement)HotkeysTab.Content).PreviewMouseDown += (_, e) =>
        {
            if (System.Windows.Input.Keyboard.FocusedElement is HotkeyBox box && e.OriginalSource is DependencyObject hit
                && !(hit is Visual visual && (visual == box || visual.IsDescendantOf(box))))
                System.Windows.Input.Keyboard.ClearFocus();
        };
        _hotkeyTest.Tick += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is HwndSource source) CoreWindow.TestHotkeys(source.Handle);
        };
        Tabs.SelectionChanged += (_, e) =>
        {
            if (!ReferenceEquals(e.OriginalSource, Tabs)) return;
            if (!ReferenceEquals(Tabs.SelectedItem, HotkeysTab))
            {
                StopHotkeyTest();
                return;
            }
            // On a page switch WPF puts the focus into the first box: the next key press would change the hotkey
            Dispatcher.BeginInvoke(() =>
            {
                if (System.Windows.Input.Keyboard.FocusedElement is HotkeyBox) System.Windows.Input.Keyboard.ClearFocus();
                UpdateHotkeyHints();
                _ = CheckHotkeyConflictsAsync(300);
            }, DispatcherPriority.Loaded);
        };
        SettingsRoot.IsVisibleChanged += (_, _) =>
        {
            if (!SettingsRoot.IsVisible) StopHotkeyTest();
        };
        Deactivated += (_, _) => StopHotkeyTest();
        Closed += (_, _) => StopHotkeyTest();
    }

    private void UpdateHotkeyErrors()
    {
        var rows = HotkeyRows;
        var saved = _cfg.Section("hotkeys");
        foreach (var (action, box, row) in rows)
        {
            var twin = rows.FirstOrDefault(o => o.Box != box && o.Box.Value == box.Value);
            row.Error = box.Value.Length == 0 ? ""
                : twin.Box != null ? L.F("Diese Kombination hat schon „{0}“.", twin.Row.Title)
                : _heldByOthers.Contains(action) && box.Value == saved.Get(HotkeyKey(action), box.Value) ? L.T("Diese Kombination belegt schon ein anderes Programm.")
                : "";
        }
    }

    /// <summary>Asks the core which saved hotkeys it could not register. After saving it needs a moment.</summary>
    private async Task CheckHotkeyConflictsAsync(int delay)
    {
        await Task.Delay(delay);
        if (System.Windows.Input.Keyboard.FocusedElement is HotkeyBox || _hotkeyTest.IsEnabled) return;  // Hotkeys are suspended right now
        var failed = await Task.Run(CoreWindow.FailedHotkeys);
        _heldByOthers = failed ?? [];
        UpdateHotkeyErrors();
    }

    /// <summary>After saving: true if a newly chosen hotkey belongs to another program. The page then stays open.</summary>
    private async Task<bool> NewHotkeyConflictAsync(JsonObject before)
    {
        var changed = HotkeyRows.Where(r => r.Box.Value != before.Get(HotkeyKey(r.Action), r.Box.Value)).ToList();
        if (changed.Count == 0) return false;
        await CheckHotkeyConflictsAsync(700);
        var held = changed.FirstOrDefault(r => _heldByOthers.Contains(r.Action));
        if (held.Box == null) return false;
        ShowView(true);
        Tabs.SelectedItem = HotkeysTab;
        MarkTab(NavSettings);
        _ = Dispatcher.BeginInvoke(held.Row.BringIntoView, DispatcherPriority.Background);
        return true;
    }

    private void OnTestHotkeys(object sender, RoutedEventArgs e)
    {
        if (_hotkeyTest.IsEnabled)
        {
            StopHotkeyTest();
            return;
        }
        if (!CoreWindow.IsRunning || PresentationSource.FromVisual(this) is not HwndSource source)
        {
            ShowTestNote(L.T("WrenClip läuft nicht. Starte es, dann kannst du testen."), problem: true);
            return;
        }
        bool unsaved = HotkeyRows.Any(r => r.Box.Value != _cfg.Section("hotkeys").Get(HotkeyKey(r.Action), r.Box.Value));
        ShowTestNote(unsaved ? L.T("Getestet werden die gespeicherten Kürzel. Speichere zuerst deine Änderungen.")
                             : L.T("Drück ein Kürzel, seine Zeile leuchtet auf"), problem: unsaved);
        if (!_hotkeyHooked)
        {
            source.AddHook(HotkeyHook);
            _hotkeyHooked = true;
        }
        CoreWindow.TestHotkeys(source.Handle);
        _hotkeyTest.Start();
        HotkeyTestButton.Content = L.T("Test beenden");
        ButtonGlyph.SetGlyph(HotkeyTestButton, "\uE71A");
    }

    private void StopHotkeyTest(bool resume = true)
    {
        if (!_hotkeyTest.IsEnabled) return;
        _hotkeyTest.Stop();
        if (resume) CoreWindow.ResumeHotkeys();
        HotkeyTestButton.Content = L.T("Hotkeys testen");
        ButtonGlyph.SetGlyph(HotkeyTestButton, "\uE768");
        ShowTestNote(L.T("Alt+F9 und Alt+F10 belegt oft die NVIDIA App"), problem: false);
        foreach (var (row, timer) in _lit)
        {
            timer.Stop();
            row.IsLit = false;
        }
        _lit.Clear();
    }

    private void ShowTestNote(string text, bool problem)
    {
        HotkeyTestNote.Text = text;
        HotkeyTestNote.SetResourceReference(TextBlock.ForegroundProperty, problem ? "DangerHoverBrush" : "MutedBrush");
    }

    private IntPtr HotkeyHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if ((uint)msg != CoreWindow.HotkeyPressedMessage || !_hotkeyTest.IsEnabled) return IntPtr.Zero;
        handled = true;
        var pressed = HotkeyRows.FirstOrDefault(r => (int)r.Action == wParam.ToInt64());
        if (pressed.Row != null) Light(pressed.Row);
        return IntPtr.Zero;
    }

    private void Light(SettingRow row)
    {
        if (_lit.Remove(row, out var old)) old.Stop();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.2) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _lit.Remove(row);
            row.IsLit = false;
        };
        _lit[row] = timer;
        row.IsLit = true;
        row.BringIntoView();
        timer.Start();
    }

    private void OnOpenScreenshots(object sender, RoutedEventArgs e)
    {
        try
        {
            string folder = Core.ScreenshotDir;
            Directory.CreateDirectory(folder);
            using (Process.Start(new ProcessStartInfo(folder) { UseShellExecute = true })) { }
        }
        catch (Exception ex)
        {
            Fail(L.F("Ordner kann nicht geöffnet werden: {0}", ex.Message));
        }
    }

    private void OnTestNotice(object sender, RoutedEventArgs e) =>
        NotificationsRow.Error = CoreWindow.TestNotice(NotificationSound.IsChecked == true) ? ""
            : L.T("WrenClip läuft nicht, deshalb kann es nichts einblenden. Starte WrenClip und versuch es noch einmal.");
}
