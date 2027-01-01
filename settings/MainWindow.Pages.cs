// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Odds and ends of the YouTube, Overlay, Hotkeys and Debug pages
public partial class MainWindow
{
    private readonly DispatcherTimer _tailTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private string _tailShown = "";

    /// <summary>Once, in the constructor.</summary>
    private void WirePages()
    {
        _tailTimer.Tick += (_, _) => ShowLogTail();
        Tabs.SelectionChanged += (_, e) =>
        {
            if (ReferenceEquals(e.OriginalSource, Tabs)) WatchLogTail();
        };
        SettingsRoot.IsVisibleChanged += (_, _) => WatchLogTail();
        DbgEnabled.Click += (_, _) => ShowLogTail();
        DbgFontSize.ValueChanged += (_, _) => ShowLogTail();
    }

    // ------------------------------------------------------------------ YouTube

    private IEnumerable<RadioButton> PrivacyChoices => [PrivacyPrivate, PrivacyUnlisted, PrivacyPublic];

    private string PrivacyTag => (string)(PrivacyChoices.FirstOrDefault(b => b.IsChecked == true) ?? PrivacyPrivate).Tag;

    private void SelectPrivacy(string tag) => (PrivacyChoices.FirstOrDefault(b => (string)b.Tag == tag) ?? PrivacyPrivate).IsChecked = true;

    private string PrivacyName(string tag) => PrivacyChoices.FirstOrDefault(b => (string)b.Tag == tag)?.Content?.ToString() ?? tag;

    /// <summary>Preview as the explanation of the row: the same placeholders as the core (src/output/FileNamer.cpp), with sample values.</summary>
    private void OnTitleTemplateChanged(object sender, TextChangedEventArgs e)
    {
        DateTime now = DateTime.Now;
        VideoTitleRow.Hint = L.F("Wird zu: {0}", Regex.Replace(TitleTemplate.Text, @"\{(date|time|programm|program|source|type)\}", m => m.Groups[1].Value.ToLowerInvariant() switch
        {
            "date" => now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            "time" => now.ToString("HH-mm-ss", System.Globalization.CultureInfo.InvariantCulture),
            "source" => "Monitor1",
            "type" => "Clip",
            _ => L.T("Spiel"),
        }, RegexOptions.IgnoreCase));
    }

    private void OnSecretTyped(object sender, RoutedEventArgs e) => UpdateSecretPlaceholder();

    /// <summary>"Empty" only if nothing has been typed and no secret is saved yet.</summary>
    private void UpdateSecretPlaceholder() =>
        SecretEmpty.Visibility = ClientSecret.Password.Length == 0 && !Credentials.Exists(Credentials.ClientSecret) ? Visibility.Visible : Visibility.Collapsed;

    // ------------------------------------------------------------------ overlay and hotkeys

    private void OnShowHotkeys(object sender, RoutedEventArgs e)
    {
        SettingsSearch.Clear();  // the search could hide the page
        Tabs.SelectedItem = HotkeysTab;
        _ = Dispatcher.BeginInvoke(HkOverlayRow.BringIntoView, DispatcherPriority.Background);
    }

    private void UpdateHotkeyHints()
    {
        int seconds = _replaySeconds;
        HkSaveRow.Hint = seconds <= 0 ? L.T("Replay muss dafür laufen")
            : seconds < 60 ? L.F("Sichert die letzten {0} Sekunden", seconds)
            : seconds == 60 ? L.T("Sichert die letzte Minute")
            : L.F("Sichert die letzten {0} Minuten", (seconds / 60.0).ToString("0.##", Lang.Culture));
    }

    // ------------------------------------------------------------------ debug: the last lines of the log

    private void WatchLogTail()
    {
        bool shown = SettingsRoot.IsVisible && ReferenceEquals(Tabs.SelectedItem, DebugTab);
        _tailTimer.IsEnabled = shown;
        if (shown) ShowLogTail();
    }

    private void ShowLogTail()
    {
        if (!_tailTimer.IsEnabled || WindowState == WindowState.Minimized) return;
        double size = DbgFontSize.Value;
        int fit = Math.Max(1, (int)(144 / (size * 1.2)));  // Height of the stage without margin
        string[] lines = DbgEnabled.IsChecked == true ? DebugLog.Tail(fit) : [];
        string key = $"{size} {DbgEnabled.IsChecked} {(lines.Length > 0 ? lines[^1] : "")} {lines.Length}";
        if (key == _tailShown) return;
        _tailShown = key;
        DbgTail.FontSize = size;
        DbgTail.Inlines.Clear();
        if (DbgEnabled.IsChecked != true)
        {
            DbgTail.Inlines.Add(new Run(L.T("Protokoll ist aus")));
            return;
        }
        var strong = (Brush)FindResource("TextBrush");
        foreach (string line in lines)
        {
            if (DbgTail.Inlines.Count > 0) DbgTail.Inlines.Add(new LineBreak());
            string text = line.ReplaceLineEndings(" ");
            int open = text.IndexOf('['), close = open < 0 ? -1 : text.IndexOf(']', open);
            if (close < 0)
            {
                DbgTail.Inlines.Add(new Run(text));
                continue;
            }
            DbgTail.Inlines.Add(new Run(text[..Math.Min(8, text.Length)] + "  "));
            DbgTail.Inlines.Add(new Run(text[(open + 1)..close].Trim().ToLowerInvariant().PadRight(8)) { Foreground = strong });
            DbgTail.Inlines.Add(new Run(text[(close + 1)..].TrimStart()));
        }
    }
}
