// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Closing only hides the window, so a click on the tray icon shows it at once instead of building it again. Hidden, nothing runs:
// no timer, no preview, no reading of folders. The process ends together with WrenClip itself (update, uninstall); Exit in the tray
// menu also closes a visible window.
public partial class MainWindow
{
    private bool _asleep;
    private int _watchedProcess;  // main process whose end is being waited for
    private Size _openSize;       // size from MainWindow.xaml

    /// <summary>In all other cases the window closes for good and the next click starts it again.</summary>
    private bool CanHide() =>
        !_closeConfirmed && !_setupOpen && !_saving && !_installing && !_fullscreen && !_shotFull && !AppDialog.IsOpen
        && Lang.Normalize(_cfg.Section("general").Get("language", "")) == Lang.Current  // a new language needs a new window
        && !Application.Current.Windows.OfType<Window>().Any(w => w != this && w is not DebugWindow && w.IsVisible)
        && WatchMainProcess();

    private void HideWindow()
    {
        if (_asleep || !CanHide()) return;
        _asleep = true;
        StopPreview();
        Hide();
        // Next time it opens like a fresh one: gallery, nothing selected, normal size
        ClearPicks();
        SearchBox.Clear();
        ShowView(false);
        Tabs.SelectedIndex = 0;
        WindowState = WindowState.Normal;
        foreach (var timer in Clocks) timer.Stop();
        Db.PauseWatching(true);
        DebugLog.Write("WINDOW", "Main window hidden");
        DebugLog.Sleep(true);
        _ = TrimAsync();
    }

    private DispatcherTimer[] Clocks => [_statusTimer, _uploadTimer, _folderTimer, _shotTimer, _nextSecond, _stripTimer];

    /// <summary>Before the hidden window is shown again: bring everything up to date that has changed meanwhile.</summary>
    internal void WakeUp()
    {
        if (!_asleep) return;
        _asleep = false;
        DebugLog.Sleep(false);
        DebugLog.Write("WINDOW", "Main window shown again");
        PlaceOnMainScreen();
        try
        {
            JsonObject now = Core.LoadConfig();
            if (!JsonNode.DeepEquals(now, _cfg))
            {
                _cfg = now;
                ApplyToUi();
            }
        }
        catch (Exception ex)
        {
            DebugLog.Write("CONFIG", "Not readable, the last loaded state applies: " + DebugLog.Msg(ex));
        }
        Db.PauseWatching(false);
        _statusTimer.Start();
        _uploadTimer.Start();
        _ = PollStatusAsync();
        Dispatcher.BeginInvoke(() =>
        {
            if (_asleep) return;
            if (GalleryRoot.Visibility == Visibility.Visible) _ = RefreshRecordingsAsync(slide: false);
            RefreshUploads();
            _ = ReloadDevicesAsync();
        }, DispatcherPriority.Background);
    }

    /// <summary>Gives the memory back that only drawing and reading needed.</summary>
    private async Task TrimAsync()
    {
        await Task.Delay(1500);
        if (!_asleep) return;
        GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
        GC.Collect(2, GCCollectionMode.Aggressive, true, true);
        SetProcessWorkingSetSize(GetCurrentProcess(), -1, -1);
    }

    /// <summary>false: there is no main process (any more), then a hidden window would stay behind forever.</summary>
    private bool WatchMainProcess()
    {
        if (CoreWindow.MainProcessId() is not (> 0 and var id)) return false;
        if (id == _watchedProcess) return true;
        try
        {
            _ = CloseWithAsync(Process.GetProcessById(id));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return false;
        }
        _watchedProcess = id;
        return true;
    }

    private async Task CloseWithAsync(Process main)
    {
        using (main)
        {
            int id = main.Id;
            try
            {
                await main.WaitForExitAsync();
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                DebugLog.Write("WINDOW", "Main process cannot be watched: " + DebugLog.Msg(ex));
            }
            if (_watchedProcess == id) _watchedProcess = 0;
        }
        if (!_asleep) return;  // visible: after a crash or an update the user closes it, Exit arrives as ExitAsync
        AllowClose();
        Close();
    }

    private bool _exiting;

    /// <summary>"Exit" in the tray menu: closes this window too. It only stays if something is unsaved and the user wants to keep it.</summary>
    internal async Task ExitAsync()
    {
        if (_exiting) return;
        _exiting = true;
        try
        {
            DebugLog.Write("WINDOW", "Exit from the tray menu");
            for (int i = 0; i < 100 && _saving; i++) await Task.Delay(100);
            foreach (var editor in Application.Current.Windows.OfType<ImageEditorWindow>().ToList())
            {
                editor.Activate();
                editor.Close();  // asks by itself if something was drawn, and only after this call
                await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
                while (editor.IsVisible && AppDialog.IsOpen) await Task.Delay(50);
                if (editor.IsVisible) return;
            }
            bool settings = _uiState.Count > 0 && IsDirty;
            if (!_asleep && (settings || Editing && EditDirty))
            {
                if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
                Activate();
                if (!LeaveEditor() || settings && !await ResolveChangesAsync()) return;
            }
            UpdateInstaller.Quit();
        }
        finally
        {
            _exiting = false;
        }
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool SetProcessWorkingSetSize(IntPtr process, nint min, nint max);
}
