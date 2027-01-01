// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace WrenClip.Settings;

// Replay page: timeline, length as segments and what the buffer takes up
public partial class MainWindow
{
    private const int MinReplaySeconds = 30, MaxReplaySeconds = 7200;
    private static readonly int[] ReplayPresets = [30, 120, 300, 600, 1200, 1800, 3600, 7200];

    private int _replaySeconds = 120;

    /// <summary>Show the saved length. One that does not match the segments gets its own and is thus kept.</summary>
    private void SetReplaySeconds(int seconds)
    {
        _replaySeconds = seconds;
        ReplayLengths.Children.Clear();
        foreach (int value in ReplayPresets.Append(seconds).Distinct().Order())
        {
            var button = new RadioButton
            {
                Style = (Style)FindResource("Seg"), GroupName = "replayLength", IsChecked = value == seconds,
                // As in the design: the unit is only on the first and last segment
                Content = value < 60 ? L.F("{0} s", value) : value == MaxReplaySeconds || !ReplayPresets.Contains(value) ? L.F("{0} Min.", Minutes(value))
                    : Minutes(value),
            };
            AutomationProperties.SetName(button, SpanText(value));
            button.Checked += (_, _) =>
            {
                _replaySeconds = value;
                ReplayLengthRow.Error = "";
                UpdateReplayHint();
                if (!_loading) UpdatePresets();
            };
            ReplayLengths.Children.Add(button);
        }
    }

    internal static string Minutes(int seconds) => (seconds / 60.0).ToString("0.##", Lang.Culture);

    /// <summary>"30 seconds", "1 minute", "10 minutes".</summary>
    internal static string SpanText(int seconds) =>
        seconds < 60 ? L.F("{0} Sekunden", seconds) : seconds == 60 ? L.T("1 Minute") : L.F("{0} Minuten", Minutes(seconds));

    /// <summary>"Ctrl+Alt+F10 saves the last 10 minutes".</summary>
    internal static string SaveSentence(string key, int seconds) => key.Length == 0 ? L.T("Noch kein Kürzel zum Speichern belegt")
        : seconds == 60 ? L.F("{0} speichert die letzte Minute", HotkeyBox.Display(key)) : L.F("{0} speichert die letzten {1}", HotkeyBox.Display(key), SpanText(seconds));

    /// <summary>Sentence and time marks above the bar.</summary>
    private void UpdateReplayStage()
    {
        if (ReplaySentence == null || HkSave == null) return;
        int s = _replaySeconds;
        ReplaySentence.Text = SaveSentence(HkSave.Value, s);

        if (ReplayTicks.Children.Count == 0)
            for (int i = 0; i < 6; i++)
            {
                bool first = i == 0, last = i == 5;
                // Margins half as wide: the marks in between are exactly at 20, 40, 60 and 80 %
                ReplayTicks.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(first || last ? 1 : 2, GridUnitType.Star) });
                var side = first ? HorizontalAlignment.Left : last ? HorizontalAlignment.Right : HorizontalAlignment.Center;
                var line = new Border { Width = 1, Height = 5, Margin = new Thickness(0, 0, 0, 4), HorizontalAlignment = side };
                line.SetResourceReference(Border.BackgroundProperty, "MenuStrokeBrush");
                var text = new TextBlock { FontSize = 12.5, HorizontalAlignment = side };
                text.SetResourceReference(TextBlock.ForegroundProperty, last ? "TextBrush" : "MutedBrush");
                var mark = new StackPanel { Children = { line, text } };
                Grid.SetColumn(mark, i);
                ReplayTicks.Children.Add(mark);
            }
        for (int i = 0; i < 6; i++)
        {
            int ago = (int)Math.Round(s * (5 - i) / 5.0);
            ((TextBlock)((StackPanel)ReplayTicks.Children[i]).Children[1]).Text =
                ago == 0 ? L.T("jetzt") : ago < 60 ? L.F("vor {0} s", ago)
                : L.F("vor {0} Min.", ago % 60 == 0 ? (ago / 60).ToString() : $"{ago / 60}:{ago % 60:00}");
        }
    }

    private void UpdateReplayHint()
    {
        if (ReplayLengthRow == null || Bitrate == null || RateControl == null || Fps60 == null || AudioQuality == null) return;
        UpdateReplayStage();
        int s = _replaySeconds;
        if (s is < MinReplaySeconds or > MaxReplaySeconds)
        {
            ReplayLengthRow.Hint = L.T("Die Replay-Länge muss zwischen 0,5 und 120 Minuten liegen.");
            return;
        }
        double bytes = ReplayBytes(s);
        // Index in RAM: about 48 bytes per packet (video frames + AAC packets per track)
        double ramMb = 48.0 * (FpsValue + 46.9 * DistinctAudioTracks) * s / 1e6;

        string text = L.F("Belegt ca. {0:0.0} GB Festplatte und etwa {1:0} MB Arbeitsspeicher", bytes / 1073741824, Math.Max(ramMb, 1));
        double? free = ReplayDriveFreeBytes();
        if (free is double f && f < bytes + 1e9)
            text += "\n" + L.F("⚠ Auf dem Laufwerk der Replay-Datei sind nur {0:0.0} GB frei, Replay startet dann nicht.", f / 1073741824);
        ReplayLengthRow.Hint = text;
    }

    /// <summary>Same estimate as the core (ReplayBuffer::Start).</summary>
    private double ReplayBytes(int seconds)
    {
        double mbps = TagOf(RateControl, "vbr") == "cqp" ? 50 : Bitrate.Value;
        int audioKbps = AudioKbps * DistinctAudioTracks;
        return (mbps * 1000 * 1.5 + audioKbps) * 1000 / 8 * (seconds + 3) * 1.25 + 32 * 1048576;
    }

    private double? ReplayDriveFreeBytes()
    {
        try
        {
            string dir = ReplayDir.Text.Trim();
            dir = dir.Length == 0 ? Path.Combine(Core.LocalDir, "replay") : Environment.ExpandEnvironmentVariables(dir);
            string? root = Path.GetPathRoot(Path.GetFullPath(dir));
            return string.IsNullOrEmpty(root) ? null : new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return null;
        }
    }

    private void OnReplayDirChanged(object sender, TextChangedEventArgs e) => UpdateReplayHint();
}
