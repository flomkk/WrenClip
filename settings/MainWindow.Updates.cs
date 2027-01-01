// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WrenClip.Settings;

// "Updates" page: shows the state of the last check (written by the core), checks on request and starts installs
public partial class MainWindow
{
    private UpdateState? _updates;
    /// <summary>"Pause updates indefinitely": the switch affects the display right away, the core follows on save.</summary>
    private bool UpdatesPaused => UpdOff.IsChecked == true;

    private void OnUpdatesPaused(object sender, RoutedEventArgs e) => ShowUpdates();

    private void OnSecurityWarnings(object sender, RoutedEventArgs e)
    {
        if (UpdSecurity.IsChecked == true) return;
        if (!AppDialog.Confirm(this, L.T("Nicht mehr vor Sicherheitslücken warnen?"),
                L.T("Dann erfährst du nicht, wenn WrenClip oder PawnIO eine Lücke hat, die ein Update schließt."), L.T("Warnung ausschalten"), danger: true))
            UpdSecurity.IsChecked = true;
    }

    /// <summary>The update hint: in the settings at the bottom left above the version, otherwise at the top. At the top it would push out search and tabs there.</summary>
    private void ShowUpdateHint()
    {
        UpdateState? state = _updates;
        bool gap = UpdSecurity.IsChecked == true && (state?.AppSecurity == true || state?.Vulnerable == true);
        bool news = gap || state?.HasNews == true && !UpdatesPaused;
        TabDot.SetShow(UpdatesTab, news);
        // A security vulnerability is not good news: not green then
        TabDot.SetAlert(UpdatesTab, gap);
        string text = !gap ? L.T("Update verfügbar") : state!.Fixable ? L.T("Sicherheitsupdate") : L.T("Sicherheitslücke");
        // What it affects; with a vulnerability only what has one
        var parts = new List<string>();
        if (state != null && news)
        {
            if (gap ? state.AppSecurity : state.AppUpdate) parts.Add("WrenClip " + state.Offered);
            if (gap ? state.Driver.Security.Count > 0 : state.DriverUpdate) parts.Add("PawnIO " + (state.DriverUpdate ? state.Driver.Available : state.Driver.Installed));
            if (gap ? state.Modules.Security.Count > 0 : state.ModulesUpdate) parts.Add(L.T("Sensor-Module") + " " + (state.ModulesUpdate ? state.Modules.Available : state.Modules.Installed));
        }
        // Only a beta on offer: the heading says so, the pill at the top shows nothing else
        if (!gap && parts.Count == 1 && state is { AppUpdate: true, App.Beta: true }) text = L.T("Beta-Update verfügbar");
        string what = parts.Count == 1 ? parts[0] : L.F("{0} Programme", parts.Count);
        bool inSettings = SettingsRoot.Visibility == Visibility.Visible;
        UpdatePill.Visibility = news && !inSettings ? Visibility.Visible : Visibility.Collapsed;
        Tabs.ApplyTemplate();
        var foot = Tabs.Template.FindName("UpdateFoot", Tabs) as Button;
        foreach (Button? hint in new[] { UpdatePill, foot })
        {
            if (hint == null || !news) continue;  // while disappearing, text and color stay
            hint.Content = text;
            hint.Tag = what;
            AutomationProperties.SetName(hint, text + ", " + what);
            TabDot.SetAlert(hint, gap);
        }
        if (foot != null)
        {
            foot.Visibility = news ? Visibility.Visible : Visibility.Collapsed;
            foot.Click -= OnUpdatePill;
            foot.Click += OnUpdatePill;
        }
    }

    private bool _checking, _checkFailed, _installing;

    private void StartUpdates()
    {
        Activated += (_, _) => ReadUpdates();
        Db.Changed += ReadUpdates;
        Closed += (_, _) => Db.Changed -= ReadUpdates;
        ReadUpdates();
    }

    private void ReadUpdates()
    {
        try
        {
            _updates = _testUpdates ?? UpdateState.Read();
        }
        catch (Exception ex)
        {
            DebugLog.Write("UPDATE", "The stored result is not readable: " + DebugLog.Msg(ex));
        }
        ShowUpdates();
    }

    /// <summary>Opens the page, also from outside (--page updates, click on the notification).</summary>
    public void ShowUpdatesPage()
    {
        ShowView(true);
        Tabs.SelectedItem = UpdatesTab;
    }

    // ------------------------------------------------------------------ display

    private void ShowUpdates()
    {
        string[] words = SettingsSearch.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length > 0) ApplySettingsSearch([]);  // show everything first, otherwise the search restores old visibilities

        UpdateState? state = _updates;
        if (state != null) state.TakesBeta = UpdBeta.IsChecked == true || _testUpdates != null;  // simulated: also without having signed up
        AppInfo.SetBeta(state?.IsBeta == true);
        UpdCheckRow.IsEnabled = UpdNotifyRow.IsEnabled = UpdBetaRow.IsEnabled = !UpdatesPaused;
        ShowUpdateHint();

        ShowUpdateHead();
        ShowAppRow(state);
        ShowPartRow(UpdDriverRow, UpdDriverExtra, UpdDriverLinks, UpdDriverButton, state, state?.Driver, "PawnIO",
                    L.T("Treiber für die CPU-Temperatur"), state?.DriverUpdate == true,
                    (L.T("Website"), "https://pawnio.eu/"), (L.T("Quellcode"), "https://github.com/namazso/PawnIO"));
        ShowPartRow(UpdModulesRow, UpdModulesExtra, UpdModulesLinks, UpdModulesButton, state, state?.Modules, L.T("Sensor-Module"),
                    L.T("Kennen die Sensoren von AMD und Intel"), state?.ModulesUpdate == true,
                    (L.T("Versionen"), "https://github.com/namazso/PawnIO.Modules/releases"),
                    (L.T("Quellcode"), "https://github.com/namazso/PawnIO.Modules"));
        UpdBuildText.Text = L.F("Build {0}, {1} ({2})", AppInfo.BuildDate, AppInfo.WindowsName, AppInfo.WindowsBuild);

        if (words.Length > 0) ApplySettingsSearch(words);
    }

    private void ShowUpdateHead()
    {
        string last = _updates?.Checked is { } time
            ? L.F("Zuletzt geprüft {0}.", DayAndTime(time))
            : L.T("Noch nicht geprüft.");
        UpdHead.Text = _checking ? L.T("Wird geprüft …")
            : _updates?.AskAgain is { } again && again > DateTime.Now ? L.F("GitHub bittet um eine Pause, {0} geht es weiter.", DayAndTime(again)) + "\n" + last
            : _checkFailed ? L.T("Prüfen nicht möglich, besteht eine Internetverbindung?") + "\n" + last
            : UpdatesPaused ? (UpdSecurity.IsChecked == true ? L.T("Updates sind pausiert, Sicherheitsupdates nicht.") : L.T("Updates sind pausiert.")) + " " + last
            : _updates?.PartsAgain is { } parts && parts > DateTime.Now && _updates.Error.Length == 0
                ? last + "\n" + L.F("PawnIO und Sensor-Module sind {0} wieder dran, damit GitHub nicht sperrt.", DayAndTime(parts))
            : _updates?.Error.Length > 0 ? L.T("Die letzte Prüfung ist fehlgeschlagen.") + "\n" + last
            : last;
        ShowCheckButton();
    }

    private static string DayAndTime(DateTime time)
    {
        string clock = time.ToString(Lang.IsGerman ? "HH:mm" : "h:mm tt", Lang.Culture);
        return time.Date == DateTime.Today ? L.F("heute um {0}", clock)
            : time.Date == DateTime.Today.AddDays(-1) ? L.F("gestern um {0}", clock)
            : L.F("am {0} um {1}", Lang.Date(time), clock);
    }

    /// <summary>"Erschienen heute um 23:21. " in front of the installed version, empty if unknown. Older entries only hold the day.</summary>
    private static string ReleasedText(UpdatePart part)
    {
        if (!DateTime.TryParse(part.Published, System.Globalization.CultureInfo.InvariantCulture, out DateTime time)) return "";
        return (part.Published.Length > 10 ? L.F("Erschienen {0}.", DayAndTime(time)) : L.F("Erschienen am {0}.", Lang.Date(time))) + " ";
    }

    /// <summary>"Installiert ist 2.1.0, erschienen am 12.02.2026.", without the date if it is unknown.</summary>
    private static string InstalledText(string version, UpdatePart part) =>
        SinceDate(part) is { } date ? L.F("Installiert ist {0}, erschienen am {1}.", version, date) : L.F("Installiert ist {0}.", version);

    /// <summary>Adds the day on which the installed version came out, if it is known.</summary>
    private static string WithSince(string text, UpdatePart? part) =>
        SinceDate(part) is { } date ? L.F("{0}, erschienen am {1}", text, date) : text;

    private static string? SinceDate(UpdatePart? part) =>
        DateTime.TryParse(part?.Since, System.Globalization.CultureInfo.InvariantCulture, out DateTime time) ? Lang.Date(time) : null;

    /// <summary>Icon on the left: check mark in accent color if everything is current, green for an update, otherwise faint.</summary>
    private static void ShowRowState(SettingRow row, bool current, bool update, string otherwise)
    {
        row.Glyph = current ? "\uE73E" : otherwise;
        row.ApplyTemplate();
        if (row.Template.FindName("GlyphText", row) is not TextBlock glyph) return;
        if (current) glyph.SetResourceReference(TextBlock.ForegroundProperty, "AccentBrush");
        else if (update) glyph.SetResourceReference(TextBlock.ForegroundProperty, "UpdateBrush");
        else glyph.ClearValue(TextBlock.ForegroundProperty);
    }

    private void ShowAppRow(UpdateState? state)
    {
        bool gap = state?.AppSecurity == true;
        bool update = state?.AppUpdate == true && (!UpdatesPaused || gap);  // a known vulnerability can be closed even while paused
        UpdAppRow.Alert = gap ? L.T("schließt eine Sicherheitslücke") : "";
        bool waits = !update && !UpdatesPaused && state?.StableWaits == true;
        bool current = state is { App.HasSource: true } && !update && !waits && !UpdatesPaused;
        UpdAppExtra.Children.Clear();
        UpdAppButton.Visibility = update ? Visibility.Visible : Visibility.Collapsed;
        UpdAppButton.IsEnabled = !_installing;
        UpdAppNews.Visibility = !update && !UpdatesPaused && state != null && IsWeb(state.App.Page) ? Visibility.Visible : Visibility.Collapsed;
        ShowRowState(UpdAppRow, current, (update || waits) && !gap, gap ? "\uE7BA" : update || waits ? "\uE896" : "\uE946");
        if (update)
        {
            UpdatePart app = state!.App;
            UpdAppRow.Title = gap ? "WrenClip " + state.Offered : app.Beta ? L.F("Version {0} (Beta) ist verfügbar", app.Available) : L.F("Version {0} ist verfügbar", app.Available);
            UpdAppRow.Hint = ReleasedText(app) + InstalledText(state.AppInstalled, app) + (app.Size > 0 ? " " + L.F("Download {0}.", Size(app.Size)) : "");
            foreach (string note in app.Notes.Take(5))
                UpdAppExtra.Children.Add(Body("• " + note, new Thickness(2, 2, 0, 0)));
            if (IsWeb(app.Page))
                UpdAppExtra.Children.Add(Links((app.Notes.Count > 5 ? L.T("Alle Neuigkeiten") : L.T("Versionsseite"), app.Page)));
        }
        else if (waits)
        {
            UpdAppRow.Title = L.F("Version {0} ist verfügbar", state!.App.Stable);
            UpdAppRow.Hint = InstalledText(state.AppInstalled, state.App) + " " + L.T("Nach dem Speichern kannst du sie installieren.");
        }
        else
        {
            UpdAppRow.Title = "WrenClip";
            UpdAppRow.Hint = current && state!.IsBeta && state.TakesBeta ? WithSince(L.F("Version {0} (Beta) ist aktuell", AppInfo.Version), state.App)
                : current && state!.IsBeta ? L.F("Version {0} ist noch eine Beta, die nächste fertige Version löst sie ab", AppInfo.Version)
                    + (SinceDate(state.App) is { } date ? ". " + L.F("Erschienen am {0}", date) : "")
                : current ? WithSince(L.F("Version {0} ist aktuell", AppInfo.Version), state!.App)
                : WithSince(L.F("Version {0}", AppInfo.Version), state?.App) + (UpdatesPaused ? "" : ". " + (state == null ? L.T("Noch nicht geprüft.") : L.T("Für WrenClip ist noch keine Update-Quelle hinterlegt")));
        }
        ShowExtra(UpdAppExtra);
    }

    /// <summary>The addition under a row together with its icon column.</summary>
    private static void ShowExtra(StackPanel extra) =>
        ((FrameworkElement)extra.Parent).Visibility = extra.Children.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

    private void OnAppNews(object sender, RoutedEventArgs e) => OpenWeb(_updates?.App.Page ?? "");

    private void ShowPartRow(SettingRow row, StackPanel extra, StackPanel side, Button button, UpdateState? state, UpdatePart? part,
                             string name, string purpose, bool update, params (string Text, string Url)[] links)
    {
        string installed = part?.Installed ?? "";
        var gaps = installed.Length > 0 ? part!.Security : new List<Vulnerability>();
        // Paused: offer nothing new, unless it closes an already known vulnerability
        if (UpdatesPaused && gaps.Count == 0) update = false;
        // Does the available version close at least one of the vulnerabilities?
        bool fixes = update && gaps.Any(g => g.Fixed.Length == 0 || !UpdateState.IsNewer(g.Fixed, part!.Available));
        bool current = !update && !UpdatesPaused && gaps.Count == 0 && installed.Length > 0 && part!.Available.Length > 0;

        extra.Children.Clear();
        side.Children.Clear();
        row.Title = installed.Length == 0 ? name : $"{name} {(update ? part!.Available : installed)}";
        row.Alert = fixes ? L.T("schließt eine Sicherheitslücke") : gaps.Count > 0 ? L.T("hat eine Sicherheitslücke") : "";
        if (update && gaps.Count == 0) row.Title = L.F("{0} {1} ist verfügbar", name, part!.Available);

        bool paused = state?.Paused == true && gaps.Count > 0;
        row.Hint = gaps.Count > 0
            ? (update ? ReleasedText(part!) : "") + InstalledText(installed, part!) + (paused ? " " + (update ? L.T("Die CPU-Temperatur pausiert bis zum Update.")
                : L.T("Die CPU-Temperatur pausiert, bis es eine neue Version gibt.")) : update ? "" : " " + L.T("Noch gibt es keine neuere Version."))
            : update ? ReleasedText(part!) + InstalledText(installed, part!) + " " + purpose
            : current ? WithSince(L.F("{0}, aktuell", purpose), part)
            : state != null && installed.Length == 0 ? L.F("{0}, nicht eingerichtet", purpose)
            : WithSince(purpose, part);
        ShowRowState(row, current, update && gaps.Count == 0, gaps.Count > 0 ? "\uE7BA" : update ? "\uE896" : "\uE946");

        button.Visibility = update ? Visibility.Visible : Visibility.Collapsed;
        button.IsEnabled = !_installing && !_sensorBusy;

        foreach (Vulnerability gap in gaps) extra.Children.Add(GapBox(gap, part!, update));
        if (update && gaps.Count == 0 && part!.Notes.Count > 0) extra.Children.Add(VendorNotes(part));
        // Without an update and vulnerability the links are on the right in the row, otherwise below
        var panel = Links(links);
        if (update || gaps.Count > 0) extra.Children.Add(panel);
        else
        {
            panel.Margin = new Thickness(0);
            side.Children.Add(panel);
        }
        ShowExtra(extra);
    }

    /// <summary>Box with the details of a vulnerability. The vendor's text stays as it is and is plain text.</summary>
    private FrameworkElement GapBox(Vulnerability gap, UpdatePart part, bool update)
    {
        bool closed = update && (gap.Fixed.Length == 0 || !UpdateState.IsNewer(gap.Fixed, part.Available));
        string severity = gap.Severity.ToLowerInvariant() switch
        {
            "critical" => L.T("kritisch"),
            "high" => L.T("hoch"),
            "medium" or "moderate" => L.T("mittel"),
            "low" => L.T("niedrig"),
            _ => gap.Severity,
        };
        string title = closed ? L.F("Behobene Sicherheitslücke: {0}", gap.Id) : L.F("Offene Sicherheitslücke: {0}", gap.Id);
        if (severity.Length > 0) title += ", " + L.F("Schweregrad {0}", severity);

        var lines = new StackPanel();
        var head = Body(title, new Thickness(0));
        head.FontWeight = FontWeights.SemiBold;
        head.Foreground = (Brush)FindResource("TextBrush");
        lines.Children.Add(head);
        if (gap.Summary.Length > 0) lines.Children.Add(Body(gap.Summary, new Thickness(0, 2, 0, 0)));
        if (gap.Affected.Length > 0) lines.Children.Add(Body(L.F("Betroffen: {0}", gap.Affected), new Thickness(0, 2, 0, 0)));
        var links = new List<(string, string)>();
        if (IsWeb(gap.Url)) links.Add((L.T("Meldung des Herstellers"), gap.Url));
        if (update && IsWeb(part.Page)) links.Add((L.F("Was ist neu in {0}", part.Available), part.Page));
        if (links.Count > 0) lines.Children.Add(Links(links.ToArray()));
        return new Border
        {
            BorderBrush = (Brush)FindResource("DangerBrush"),
            BorderThickness = new Thickness(3, 0, 0, 0),
            Padding = new Thickness(14, 2, 0, 2),
            Margin = new Thickness(0, 8, 0, 4),
            Child = lines,
        };
    }

    /// <summary>The vendor's changelog, shortened, the rest is on their page.</summary>
    private FrameworkElement VendorNotes(UpdatePart part)
    {
        var lines = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
        string text = string.Join('\n', part.Notes.Take(6));
        bool cut = part.Notes.Count > 6 || text.Length > 500;
        if (text.Length > 500) text = text[..500].TrimEnd() + " …";
        else if (cut) text += "\n…";
        lines.Children.Add(Body(text, new Thickness(0)));
        var links = new List<(string, string)>();
        if (IsWeb(part.Page)) links.Add((L.F("Was ist neu in {0}", part.Available), part.Page));
        if (links.Count > 0) lines.Children.Add(Links(links.ToArray()));
        return lines;
    }

    private TextBlock Body(string text, Thickness margin) => new()
    {
        Text = text,
        Margin = margin,
        FontSize = 13,
        MaxWidth = 560,
        HorizontalAlignment = HorizontalAlignment.Left,
        TextWrapping = TextWrapping.Wrap,
        Foreground = (Brush)FindResource("MutedBrush"),
    };

    private static bool IsWeb(string url) => Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && uri.Scheme == Uri.UriSchemeHttps;

    private WrapPanel Links(params (string Text, string Url)[] links)
    {
        var panel = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        foreach (var (text, url) in links)
        {
            var link = new Hyperlink(new Run(text))
            {
                TextDecorations = null,
                ToolTip = url,
                FocusVisualStyle = (Style)FindResource("FocusRing"),
            };
            link.SetResourceReference(TextElement.ForegroundProperty, "AccentHoverBrush");
            link.MouseEnter += (_, _) => link.TextDecorations = TextDecorations.Underline;
            link.MouseLeave += (_, _) => link.TextDecorations = null;
            link.Click += (_, _) => OpenWeb(url);
            panel.Children.Add(new TextBlock(link) { FontSize = 13, Margin = new Thickness(0, 0, 18, 0) });
        }
        return panel;
    }

    /// <summary>Opens only https addresses in the browser.</summary>
    private void OpenWeb(string url)
    {
        if (!IsWeb(url)) return;
        DebugLog.Write("UPDATE", "Opening " + url);
        try
        {
            OpenLink(url);
        }
        catch (Exception ex)
        {
            Fail(L.F("Der Link lässt sich nicht öffnen: {0}", ex.Message));
        }
    }

    internal static Action<string> OpenLink { get; set; } = url =>
    {
        using var process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    };

    private static string Size(long bytes) => bytes < 1 << 20
        ? L.F("{0:0} KB", Math.Max(1, bytes / 1024.0))
        : L.F("{0:0} MB", bytes / 1048576.0);

    // ------------------------------------------------------------------ version

    private (string Driver, string Modules) InstalledSensor()
    {
        var (driver, modules) = AppInfo.Installed();
        return (driver.Length > 0 ? driver : _updates?.Driver.Installed ?? "", modules.Length > 0 ? modules : _updates?.Modules.Installed ?? "");
    }

    /// <summary>Details for a bug report, always in English.</summary>
    private string VersionReport()
    {
        var (driver, modules) = InstalledSensor();
        string none = "none";
        return $"WrenClip {AppInfo.Version} (build {AppInfo.BuildDate})\n{AppInfo.WindowsName} {AppInfo.WindowsBuild}, " +
               $"PawnIO {(driver.Length > 0 ? driver : none)}, modules {(modules.Length > 0 ? modules : none)}";
    }

    private void OnCopyVersion(object sender, RoutedEventArgs e)
    {
        try
        {
            CopyText(VersionReport());
            Okay(L.T("In die Zwischenablage kopiert"));
        }
        catch (Exception ex)  // the clipboard may be busy right now
        {
            Fail(L.F("Kopieren fehlgeschlagen: {0}", ex.Message));
        }
    }

    internal static Action<string> CopyText { get; set; } = Clipboard.SetText;

    // ------------------------------------------------------------------ check

    // Every click really asks, but after each one the button rests, longer and longer. After ten quiet minutes it starts over.
    // The recorder also makes sure that GitHub is never asked too often (PartsDue and WaitUntil in src/app/Updates.cpp).
    private static readonly int[] CheckPauses = [5, 5, 10, 20, 40, 60];
    private readonly List<DateTime> _checkClicks = [];
    private readonly DispatcherTimer _checkRest = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private DateTime _checkAgain;

    private async void OnCheckUpdates(object sender, RoutedEventArgs e)
    {
        if (_checking || UpdatesPaused) return;
        if (CheckRest > 0)
        {
            ShowHint(L.F("Immer mit der Ruhe, WrenClip hat gerade erst nachgesehen. In {0} s geht es wieder.", CheckRest));
            return;
        }
        await CheckUpdatesAsync();
        DateTime now = DateTime.UtcNow;
        _checkClicks.RemoveAll(t => now - t > TimeSpan.FromMinutes(10) || t > now);
        _checkClicks.Add(now);
        _checkAgain = now.AddSeconds(CheckPauses[Math.Min(_checkClicks.Count, CheckPauses.Length) - 1]);
        _checkRest.Tick -= OnCheckRest;
        _checkRest.Tick += OnCheckRest;
        _checkRest.Start();
        ShowCheckButton();
    }

    private void OnCheckRest(object? sender, EventArgs e)
    {
        if (DateTime.UtcNow >= _checkAgain) _checkRest.Stop();
        ShowCheckButton();
    }

    private void ShowCheckButton()
    {
        int left = _checking || UpdatesPaused ? 0 : CheckRest;
        CheckUpdatesButton.Content = left > 0 ? L.F("Wieder in {0} s", left) : L.T("Jetzt prüfen");
        CheckUpdatesButton.IsEnabled = !_checking && !_installing && !UpdatesPaused;
        // Resting it only looks disabled: whoever keeps clicking gets an explanation
        CheckUpdatesButton.Opacity = left > 0 ? 0.55 : 1;
        CheckUpdatesButton.Cursor = left > 0 ? Cursors.Arrow : Cursors.Hand;
    }

    /// <summary>Seconds until the next check by hand, 0 = right away (also if the clock was set back).</summary>
    private int CheckRest => (_checkAgain - DateTime.UtcNow).TotalSeconds is > 0 and <= 60 and var left ? (int)Math.Ceiling(left) : 0;

    private async Task CheckUpdatesAsync()
    {
        if (_checking || UpdatesPaused) return;
        TestUpdateOff.IsChecked = true;  // a real check ends the test
        _checking = true;
        _checkFailed = false;
        ShowUpdateHead();
        int code;
        try
        {
            code = await UpdateInstaller.CheckNow();
            DebugLog.Write("UPDATE", $"Update check finished with exit code {code}");
        }
        catch (Exception ex)
        {
            code = -1;
            DebugLog.Write("UPDATE", "Update check failed: " + DebugLog.Msg(ex));
        }
        _checking = false;
        _checkFailed = code != 0;
        ReadUpdates();
    }

    private void OnUpdatePill(object sender, RoutedEventArgs e) => ShowUpdatesPage();

    // ------------------------------------------------------------------ install

    private async void OnInstallApp(object sender, RoutedEventArgs e)
    {
        if (_testUpdates != null)
        {
            await TestDownloadAsync();
            return;
        }
        if (_installing || _updates is not { AppUpdate: true } state || UpdatesPaused && !state.AppSecurity || Recording()) return;
        if (_export != null)
        {
            AppDialog.Notify(this, L.T("Noch nicht möglich"), L.T("WrenClip schließt dieses Fenster für das Update. Warte, bis der Export fertig ist."), DialogKind.Info);
            return;
        }
        if (IsDirty && !await ResolveChangesAsync()) return;
        UpdatePart app = state.App;
        SetInstalling(true);
        try
        {
            using var progress = AppDialog.OpenProgress(this, L.F("WrenClip {0} wird geladen", state.Offered),
                L.T("Danach startet WrenClip kurz neu. Deine Clips und Einstellungen bleiben."));
            using FileStream file = await UpdateInstaller.DownloadAsync(app, "WrenClip-Setup.exe", app.Available, Report(progress), progress.Token);
            progress.Dispose();
            if (Recording()) return;  // a recording may have started meanwhile
            var info = new ProcessStartInfo(file.Name) { UseShellExecute = false };
            foreach (string argument in new[] { "--update", "--lang", Lang.Current }) info.ArgumentList.Add(argument);
            DebugLog.Write("UPDATE", $"Starting setup for version {app.Available}");
            UpdateInstaller.StartSetup(info);
            UpdateInstaller.Quit();
        }
        catch (OperationCanceledException)
        {
            DebugLog.Write("UPDATE", "Download cancelled");
        }
        catch (Exception ex)
        {
            ShowUpdateError(ex);
        }
        finally
        {
            SetInstalling(false);
        }
    }

    private bool Recording()
    {
        if (CoreWindow.Query().Hung)  // whether something is being recorded is unknown: better not install
        {
            AppDialog.Notify(this, L.T("WrenClip antwortet nicht"), L.T("Ob gerade eine Aufnahme läuft, lässt sich nicht feststellen. Versuche es gleich noch einmal."), DialogKind.Info);
            return true;
        }
        if (!QueryRecording()) return false;
        AppDialog.Notify(this, L.T("Aufnahme läuft"), L.T("Während einer Aufnahme wird nicht installiert. Beende sie zuerst."), DialogKind.Info);
        return true;
    }

    internal static Func<bool> QueryRecording { get; set; } = () => CoreWindow.Query().Recording;

    private void SetInstalling(bool on)
    {
        _installing = on;
        ShowUpdates();
    }

    private static Progress<(long Done, long Total)> Report(ProgressLayer layer) => new(p =>
        layer.Show(p.Total > 0 ? (double)p.Done / p.Total : 0, p.Total > 0 ? L.F("{0} von {1}", Size(p.Done), Size(p.Total)) : Size(p.Done)));

    private async void OnInstallDriver(object sender, RoutedEventArgs e) => await InstallPartAsync(driver: true);

    private async void OnInstallModules(object sender, RoutedEventArgs e) => await InstallPartAsync(driver: false);

    private async Task InstallPartAsync(bool driver)
    {
        if (_testUpdates != null) return;  // simulated state: never install anything
        if (_installing || _sensorBusy || _updates is not { } state || !(driver ? state.DriverUpdate : state.ModulesUpdate)) return;
        UpdatePart part = driver ? state.Driver : state.Modules;
        string name = driver ? "PawnIO" : L.T("Sensor-Module");
        // The version ends up in a command line with admin rights: only digits and dots
        if (!Regex.IsMatch(part.Available, @"^\d{1,5}(\.\d{1,5}){1,3}\z")) return;

        var gaps = new StackPanel();
        foreach (Vulnerability gap in part.Security) gaps.Children.Add(GapBox(gap, part, update: true));
        if (!AppDialog.Ask(this, L.F("{0} {1} installieren?", name, part.Available), L.F("Installiert ist {0}.", part.Installed),
                L.T("Installieren"), L.T("Später"), gaps.Children.Count > 0 ? gaps : null,
                driver ? L.T("WrenClip prüft vorher die Prüfsumme, das Hilfsprogramm die Signatur des Herstellers. Windows fragt einmal nach Adminrechten.")
                       : L.T("WrenClip prüft vorher die Prüfsumme. Windows fragt einmal nach Adminrechten.")))
            return;

        SetInstalling(true);
        int? code = null;
        bool ran = false;
        var held = new List<FileStream>();
        try
        {
            using var progress = AppDialog.OpenProgress(this, L.F("{0} {1} wird geladen", name, part.Available), L.T("Danach fragt Windows nach Adminrechten."));
            FileStream file = await UpdateInstaller.DownloadAsync(part, driver ? "PawnIO_setup.exe" : "modules.zip", null, Report(progress), progress.Token);
            held.Add(file);
            string arguments;
            if (driver) arguments = $"--update-driver \"{file.Name}\"";
            else
            {
                var (folder, modules) = UpdateInstaller.ExtractModules(file);
                held.AddRange(modules);
                arguments = $"--update-modules \"{folder}\" {part.Available}";
            }
            progress.Busy(L.T("Wird installiert …"));
            code = await RunSensorAsync(arguments, L.T("Wird aktualisiert …"));
            ran = true;
            DebugLog.Write("UPDATE", $"{name} {part.Available}: wrenclip-sensor.exe ended with {(code == null ? "no code, administrator rights declined" : "code " + code)}");
        }
        catch (OperationCanceledException)
        {
            DebugLog.Write("UPDATE", "Download cancelled");
        }
        catch (Exception ex)
        {
            ShowUpdateError(ex);
        }
        finally
        {
            held.ForEach(f => f.Dispose());
            SetInstalling(false);
        }
        if (!ran) return;
        ShowHelperResult(name, driver, code);
        await CheckUpdatesAsync();  // the new state is only in the database after a check
    }

    private void ShowHelperResult(string name, bool driver, int? code)
    {
        if (code == 0)
            AppDialog.Notify(this, L.T("Aktualisiert"), L.F("{0} ist jetzt auf dem neuen Stand.", name), DialogKind.Info);
        else if (code == 3010)
            AppDialog.Notify(this, L.T("Windows neu starten"), L.T("Fast fertig: Das Update ist erst nach einem Neustart von Windows abgeschlossen."), DialogKind.Info);
        else if (code == null)
            AppDialog.Notify(this, L.T("Nicht aktualisiert"), L.T("Ohne Adminrechte wurde nichts geändert."), DialogKind.Info);
        else
            AppDialog.Notify(this, L.T("Nicht aktualisiert"), code switch
            {
                10 => L.T("Dein Prozessor wird nicht unterstützt."),
                11 => L.T("Der Treiber ließ sich nicht aktualisieren. Möglicherweise blockiert ihn Windows, ein Virenschutz oder ein Anti-Cheat."),
                12 => L.T("Der Dienst für die CPU-Temperatur ließ sich nicht neu starten."),
                13 => L.T("Eine Datei fehlt oder wurde verändert. Bitte erneut versuchen oder WrenClip neu installieren."),
                14 => driver ? L.T("Nach dem Update kommen auf diesem PC keine Messwerte an.")
                             : L.T("Mit den neuen Modulen kamen keine Messwerte an. Die alten sind wieder aktiv."),
                15 => L.T("Die Signatur des Herstellers ist ungültig. Es wurde nichts installiert."),
                16 => L.T("Die heruntergeladene Version ist nicht neuer als die installierte."),
                _ => L.F("Das Update ist fehlgeschlagen (Fehler {0}).", code),
            });
    }

    private void ShowUpdateError(Exception ex)
    {
        DebugLog.Write("UPDATE", $"Update failed: {(ex is UpdateException ? ex.Message : ex.GetType().Name + ", " + DebugLog.Msg(ex))}{(ex.InnerException is { } inner ? ", " + inner.GetType().Name + ", " + DebugLog.Msg(inner) : "")}");
        string text = (ex as UpdateException)?.Reason switch
        {
            UpdateFailure.NotHttps => L.T("Die Adresse des Downloads ist nicht sicher (kein https)."),
            UpdateFailure.NoChecksum => L.T("Zu diesem Download fehlt die Prüfsumme."),
            UpdateFailure.Download => L.T("Der Download ist fehlgeschlagen. Besteht eine Internetverbindung?"),
            UpdateFailure.Size => L.T("Die Datei hat nicht die angegebene Größe."),
            UpdateFailure.Checksum => L.T("Die Prüfsumme stimmt nicht. Die Datei ist beschädigt oder wurde verändert."),
            UpdateFailure.Signature => L.T("Die Signatur ist ungültig oder fehlt."),
            UpdateFailure.Archive => L.T("Im Archiv fehlen die erwarteten Dateien."),
            _ => L.F("Das Update ließ sich nicht speichern oder starten: {0}", ex.InnerException?.Message ?? ex.Message),
        };
        AppDialog.Notify(this, L.T("Update nicht installiert"), text + "\n\n" + L.T("Es wurde nichts gestartet."));
    }
}
