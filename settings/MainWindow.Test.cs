// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace WrenClip.Settings;

// "Debug" and "Testing" pages at the bottom of the sidebar. Both exist only with "debug": true in debug.json (DebugMode), "Testing"
// also only once it is switched on in the "Debug" tab (debug.testTab). "Testing" triggers hints, notifications and dialogs to
// try them out. None of it changes clips, settings or the saved update state, except the setup with "save the choice" switched on.
public partial class MainWindow
{
    private UpdateState? _testUpdates;  // simulated state, null = the real one applies
    private System.Windows.Controls.Primitives.ToggleButton? _debugFoot, _testFoot;

    private void WireTest()
    {
        Tabs.ApplyTemplate();
        _debugFoot = Tabs.Template.FindName("DebugFoot", Tabs) as System.Windows.Controls.Primitives.ToggleButton;
        _testFoot = Tabs.Template.FindName("TestFoot", Tabs) as System.Windows.Controls.Primitives.ToggleButton;
        if (_debugFoot != null) _debugFoot.Click += (_, _) => OpenFoot(DebugTab);
        if (_testFoot != null) _testFoot.Click += (_, _) => OpenFoot(TestTab);
        DbgTestTab.Checked += (_, _) => ShowFeet();
        DbgTestTab.Unchecked += (_, _) => ShowFeet();
        Activated += (_, _) =>  // debug.json just changed in the editor: applies without a restart
        {
            if (!DebugMode.Read()) return;
            ShowFeet();
            DebugLog.ApplyWindowSettings();
        };
        ShowFeet();
    }

    private void OpenFoot(TabItem page)
    {
        SettingsSearch.Clear();  // otherwise the page would stand next to the search matches
        Tabs.SelectedItem = page;
        MarkFeet();
    }

    private void MarkFeet()
    {
        if (_debugFoot != null) _debugFoot.IsChecked = ReferenceEquals(Tabs.SelectedItem, DebugTab);
        if (_testFoot != null) _testFoot.IsChecked = ReferenceEquals(Tabs.SelectedItem, TestTab);
    }

    private void ShowFeet()
    {
        bool debug = DebugMode.On, test = debug && DbgTestTab.IsChecked == true;
        if (_debugFoot != null)
        {
            _debugFoot.Visibility = debug ? Visibility.Visible : Visibility.Collapsed;
            _debugFoot.Margin = new Thickness(0, 0, 0, test ? 2 : 8);
        }
        if (_testFoot != null) _testFoot.Visibility = test ? Visibility.Visible : Visibility.Collapsed;
        if (!debug && ReferenceEquals(Tabs.SelectedItem, DebugTab)) Tabs.SelectedItem = RecordingTab;
        if (test) return;
        if (ReferenceEquals(Tabs.SelectedItem, TestTab)) Tabs.SelectedItem = debug ? DebugTab : RecordingTab;
        TestUpdateOff.IsChecked = true;  // without the page a simulated update could no longer be switched off
    }

    // ------------------------------------------------------------------ setup of the first start

    private bool _setupTest;  // the setup is only played: no settings, no clip, no state in the database
    private long _setupTestSince;
    private DispatcherTimer? _setupTestKeys;

    private void OnTestSetup(object sender, RoutedEventArgs e)
    {
        bool save = TestSetupSave.IsChecked == true;
        Leave(() => BeginSetup(test: !save));
    }

    /// <summary>A replay that fills up in real time.</summary>
    private CoreStatus TestStatus()
    {
        int passed = _setupTestSince == 0 ? 0 : (int)((Environment.TickCount64 - _setupTestSince) / 1000);
        return new CoreStatus(true, false, passed > 0, false, Math.Min(passed, Setup.Seconds), Setup.Seconds, 0, "");
    }

    /// <summary>In front the real hotkeys rest, otherwise the recorder would save a real clip. It lifts that by itself after 3 s.</summary>
    private void StartTestPractice()
    {
        _setupTestSince = Environment.TickCount64;
        _setupTestKeys ??= new DispatcherTimer(TimeSpan.FromMilliseconds(300), DispatcherPriority.Normal, (_, _) => HoldKeys(), Dispatcher);
        _setupTestKeys.Start();
        HoldKeys();

        void HoldKeys()
        {
            if (IsActive && Setup.Step == 2) CoreWindow.SuspendHotkeys();
        }
    }

    private bool SetupTestKey(KeyEventArgs e)
    {
        if (e.IsRepeat || Setup.Step != 2 || Keyboard.FocusedElement is HotkeyBox || Setup.SaveKey.Length == 0 || HotkeyBox.Pressed(e) != Setup.SaveKey) return false;
        e.Handled = true;
        if (TestStatus().Replay) ((ISetupHost)this).SaveClip();
        return true;
    }

    private void EndSetupTest()
    {
        if (!_setupTest) return;
        _setupTest = false;
        _setupTestSince = 0;
        if (_setupTestKeys?.IsEnabled != true) return;
        _setupTestKeys.Stop();
        CoreWindow.ResumeHotkeys();
    }

    private void ShowTestEnd() => Okay(L.T("Test beendet, nichts wurde gespeichert"));

    // ------------------------------------------------------------------ updates

    private void OnTestUpdate(object sender, RoutedEventArgs e)
    {
        if (!IsInitialized) return;
        string kind = (sender as FrameworkElement)?.Tag as string ?? "";
        _testUpdates = kind.Length > 0 ? FakeUpdates(kind) : null;
        DebugLog.Write("TEST", kind.Length > 0 ? $"Simulated update state: {kind}" : "Simulated update state ended");
        ReadUpdates();
    }

    private static UpdateState FakeUpdates(string kind)
    {
        var parts = AppInfo.Version.Split('.');
        string next = $"{parts[0]}.{int.Parse(parts[1]) + 1}.0";
        var state = new UpdateState { Checked = DateTime.Now };
        state.App = new UpdatePart { Installed = AppInfo.Version, Available = kind == "gap" ? AppInfo.Version : next, HasSource = true, Url = "test", Size = 66_250_752, Published = DateTime.UtcNow.AddHours(-2).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") };
        if (kind == "security") state.App.Fixed = next;
        if (kind == "beta") (state.App.Beta, state.App.Stable) = (true, AppInfo.Version);
        if (kind != "gap") state.App.Notes = [L.T("Das ist nur ein Test. Hier stehen sonst die Neuigkeiten der Version.")];
        state.Driver = new UpdatePart { Installed = "2.2.0", Available = "2.2.0" };
        state.Modules = new UpdatePart { Installed = "0.2.12", Available = "0.2.12" };
        if (kind == "gap") state.Driver.Security = [new Vulnerability("CVE-TEST", "high", L.T("Das ist nur ein Test, keine echte Lücke."), "<= 2.2.0", "", "")];
        return state;
    }

    private void OnTestUpdatesPage(object sender, RoutedEventArgs e) => ShowUpdatesPage();

    private async void OnTestDownload(object sender, RoutedEventArgs e) => await TestDownloadAsync();

    /// <summary>The progress bar of an update without anything being downloaded or installed. "Update now" also ends up here during the test.</summary>
    private async Task TestDownloadAsync()
    {
        const long size = 66_250_752;
        try
        {
            using var progress = AppDialog.OpenProgress(this, L.F("WrenClip {0} wird geladen", (_testUpdates is { AppUpdate: true } test ? test : FakeUpdates("update")).Offered),
                L.T("Das ist nur ein Test. Es wird nichts geladen oder installiert."));
            for (int i = 0; i <= 60; i++)
            {
                long done = size * i / 60;
                progress.Show(i / 60.0, L.F("{0} von {1}", Size(done), Size(size)));
                await Task.Delay(50, progress.Token);
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        Okay(L.T("Test beendet, es wurde nichts installiert"));
    }

    // ------------------------------------------------------------------ notifications, dialogs, log

    private void OnTestToast(object sender, RoutedEventArgs e)
    {
        string kind = (TestToastBox.SelectedItem as ComboBoxItem)?.Tag as string ?? "";
        // A click on the notification opens the "Updates" page: the matching update should then be there too
        if (kind == "8") TestUpdateNormal.IsChecked = true;
        if (kind == "100") TestUpdateBeta.IsChecked = true;  // kBetaSample in the core
        if (kind == "9") TestUpdateSecurity.IsChecked = true;
        bool shown = int.TryParse(kind, out int number) && CoreWindow.TestNotice(TestSound.IsChecked == true, number);
        TestToastRow.Error = shown ? ""
            : L.T("WrenClip läuft nicht, deshalb kann es nichts einblenden. Starte WrenClip und versuch es noch einmal.");
    }

    private void OnTestDialog(object sender, RoutedEventArgs e)
    {
        string text = L.T("Das ist nur ein Test. Kein Knopf ändert etwas.");
        switch ((TestDialogBox.SelectedItem as ComboBoxItem)?.Tag as string)
        {
            case "question": AppDialog.Confirm(this, L.T("Testfrage"), text, L.T("Bestätigen")); break;
            case "danger": AppDialog.Confirm(this, L.T("Testwarnung"), text, L.T("Löschen"), danger: true); break;
            case "info": AppDialog.Notify(this, L.T("Testhinweis"), text, DialogKind.Info); break;
            default: AppDialog.Notify(this, L.T("Testfehler"), text, DialogKind.Error); break;
        }
    }

    private void OnTestOkay(object sender, RoutedEventArgs e) => Okay(L.T("Testmeldung: alles in Ordnung"));

    private void OnTestFailed(object sender, RoutedEventArgs e) => ShowNotice(L.T("Testmeldung: etwas ist schiefgegangen"), failed: true);

    private void OnTestLog(object sender, RoutedEventArgs e)
    {
        DebugLog.Write("TEST", "Test line, written from the Test page");
        DebugLog.Write("WARN", "Test warning, written from the Test page. Nothing is wrong");
        DebugLog.Write("ERROR", "Test error, written from the Test page. Nothing is wrong");
        Okay(L.T("Drei Testzeilen ins Protokoll geschrieben"));
    }
}
