// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.ComponentModel;
using System.IO;
using System.Media;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WrenClip.Settings;

/// <summary>One row of the track list: the number in the file and its sources.</summary>
public sealed class AudioTrackRow
{
    public required double Track { get; init; }
    public required int Number { get; init; }
    public required IReadOnlyList<AudioSourceRow> Sources { get; init; }
}

/// <summary>Audio tracks card on the "Audio" page: rows, menu, dragging, "Add" and the test recording.</summary>
public partial class AudioPanel : UserControl
{
    private const string DragFormat = "WrenClip.AudioSource";
    private const int TestSeconds = 5;

    private MainWindow? _owner;
    private bool _building;
    private Point _dragStart;
    private AudioSourceRow? _dragRow;
    private Border? _dropTarget;
    private string _editedLabel = "";

    public AudioPanel()
    {
        InitializeComponent();
        SetColumns(false);
        SizeChanged += (_, e) => SetColumns(e.NewSize.Width < 800);
        AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(OnRowButton));
        AddHandler(Keyboard.GotKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnNameFocused));
        AddHandler(Keyboard.LostKeyboardFocusEvent, new KeyboardFocusChangedEventHandler(OnNameLeft));
        PreviewKeyDown += OnNameKey;
        PreviewMouseLeftButtonDown += OnPress;
        PreviewMouseMove += OnDrag;
        DragOver += OnDragOver;
        DragLeave += (_, _) => Highlight(null);
        Drop += OnDrop;
        // Leaving the page: cancel the test recording, stop playback, close the selection
        Unloaded += (_, _) => Leave();
        IsVisibleChanged += (_, _) => { if (!IsVisible) Leave(); };
    }

    internal void Attach(MainWindow owner) => _owner = owner;

    private void Leave()
    {
        AddPopup.IsOpen = false;
        ResetTest();
    }

    private bool? _narrow;

    // Column widths for all rows (DynamicResource); in a narrow window name and volume make room for the waveform.
    // No binding via "(local:…)": WPF internally throws an exception each time, which shows up as an error in the debug log.
    private void SetColumns(bool narrow)
    {
        if (_narrow == narrow) return;
        _narrow = narrow;
        double volume = narrow ? 160 : 196;
        Resources["AudioNameWidth"] = narrow ? 164.0 : 210.0;
        Resources["AudioVolumeWidth"] = volume;
        Resources["AudioMixWidth"] = volume + 16 + 68;
    }

    // ------------------------------------------------------------------ Layout

    internal void Rebuild()
    {
        if (_owner == null) return;
        _building = true;
        try
        {
            var rows = _owner.AudioRows;
            foreach (var row in rows)
            {
                row.PropertyChanged -= OnRowChanged;
                row.PropertyChanged += OnRowChanged;
                row.TextsChanged();
            }
            var tracks = _owner.AudioTracks();
            bool several = rows.Count >= 2;
            int first = several && _owner.MixOn ? 2 : 1;
            TrackList.ItemsSource = tracks.Select((t, i) => new AudioTrackRow { Track = t[0].Track, Number = first + i, Sources = t }).ToList();

            MixRow.Visibility = several ? Visibility.Visible : Visibility.Collapsed;
            NoSource.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            MixSwitch.IsChecked = _owner.MixOn;
            MixNumber.Text = _owner.MixOn ? "1" : "";
            MixName.Opacity = _owner.MixOn ? 1 : 0.55;
            MixWaveLane.Wave = _owner.MixWave;
            MixWaveLane.Blank = !_owner.MixOn;
            MixOffText.Visibility = _owner.MixOn ? Visibility.Collapsed : Visibility.Visible;
            UpdateMixText();
            UpdateSummary();
            DropStaleTest();
        }
        finally
        {
            _building = false;
        }
    }

    private void UpdateMixText()
    {
        if (_owner == null) return;
        var tracks = _owner.AudioTracks();
        MixSays.Text = _owner.MixOn || tracks.Count == 0 ? L.T("Das hört man auf YouTube und Discord")
            : L.F("Man hört nur {0}", string.Join(" + ", tracks[0].Select(r => r.Title)));
    }

    /// <summary>After every change: the old test no longer sounds like the settings, so have it recorded again.</summary>
    internal void DropStaleTest()
    {
        if (_recorded != null && _owner != null && _owner.CurrentAudio().ToJsonString() != _recordedWith)
        {
            _recorded = null;
            ShowTest();
        }
    }

    internal void UpdateSummary()
    {
        if (_owner == null) return;
        int tracks = _owner.AudioTrackTotal;
        double megabytes = Math.Round(tracks * _owner.AudioKbps * 600 / 8.0 / 1024);
        Summary.Visibility = tracks == 0 ? Visibility.Collapsed : Visibility.Visible;
        Summary.Text = tracks == 1 ? L.F("1 Spur, {0} MB Ton je 10 Minuten", megabytes) : L.F("{0} Spuren, {1} MB Ton je 10 Minuten", tracks, megabytes);
        Summary.ToolTip = Summary.Text;
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not AudioSourceRow row) return;
        if (e.PropertyName == nameof(AudioSourceRow.SubText)) UpdateMixText();  // also after a rename
        if (e.PropertyName is nameof(AudioSourceRow.GainDb) or nameof(AudioSourceRow.GateDb) or nameof(AudioSourceRow.OffsetMs) or nameof(AudioSourceRow.Muted)
            or nameof(AudioSourceRow.Mono) or nameof(AudioSourceRow.Duck)) DropStaleTest();
    }

    private void OnMixSwitched(object sender, RoutedEventArgs e)
    {
        if (!_building && _owner != null) _owner.MixOn = MixSwitch.IsChecked == true;
    }

    internal void CloseFine()
    {
        if (_owner == null) return;
        foreach (var row in _owner.AudioRows) row.IsFine = false;
    }

    // ------------------------------------------------------------------ Rows

    private void OnRowButton(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not Button { Tag: string action, DataContext: AudioSourceRow row } button || _owner == null) return;
        if (action == "mute") row.Muted = !row.Muted;
        else if (action == "fine")
        {
            bool open = !row.IsFine;
            CloseFine();
            row.IsFine = open;
        }
        else if (action == "more") OpenMenu(button, row);
    }

    private void OpenMenu(Button button, AudioSourceRow row)
    {
        if (_owner == null) return;
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        void Item(string glyph, string text, Action run)
        {
            var item = new MenuItem { Header = new TextBlock { Text = text }, Tag = glyph };
            item.Click += (_, _) => run();
            menu.Items.Add(item);
        }
        Item("\uE70F", L.T("Umbenennen"), () => Dispatcher.BeginInvoke(() =>
        {
            if (Find<TextBox>(row, _ => true) is not { } box) return;
            box.Focus();
            box.SelectAll();
        }, DispatcherPriority.Input));
        var tracks = _owner.AudioTracks();
        foreach (var track in tracks.Where(t => t[0].Track != row.Track))
            // Two sources often have the same name (Windows default, GoXLR): the line below then tells them apart
            Item("\uE71B", L.F("Auf eine Spur mit {0}", tracks.Any(t => t != track && t[0].Title == track[0].Title) ? $"{track[0].Title} ({track[0].SubText})" : track[0].Title), () => _owner.MoveToTrack(row, track[0].Track));
        if (tracks.Any(t => t.Count > 1 && t.Contains(row)) && tracks.Count < AudioSourceRow.MaxTrack)
            Item("\uE710", L.T("Eigene Spur"), () => _owner.MoveToOwnTrack(row));
        menu.Items.Add(new Separator());
        var remove = new MenuItem { Header = L.T("Entfernen"), Tag = "\uE74D", Style = (Style)FindResource("MenuItemDanger") };
        remove.Click += (_, _) => Dispatcher.BeginInvoke(() => _owner.RemoveAudioSource(row), DispatcherPriority.Background);
        menu.Items.Add(remove);
        menu.IsOpen = true;
    }

    /// <summary>After a rebuild: continue at the same row (keyboard) and show it.</summary>
    internal void FocusRow(AudioSourceRow row)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (Find<Button>(row, b => b.Tag is "more") is not { } button) return;
            button.BringIntoView();
            button.Focus();
        }, DispatcherPriority.Background);
    }

    internal T? Find<T>(AudioSourceRow row, Func<T, bool> match) where T : FrameworkElement
    {
        T? Search(DependencyObject parent)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is T element && ReferenceEquals(element.DataContext, row) && match(element)) return element;
                if (Search(child) is { } found) return found;
            }
            return null;
        }
        UpdateLayout();
        return Search(TrackList);
    }

    // ------------------------------------------------------------------ Renaming

    private void OnNameFocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.NewFocus is TextBox { DataContext: AudioSourceRow row }) _editedLabel = row.Label;
    }

    private void OnNameLeft(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (e.OldFocus is not TextBox { DataContext: AudioSourceRow row }) return;
        row.Label = row.Label.Trim();
        row.TextsChanged();  // a cleared field shows the device name again
        UpdateMixText();
    }

    private void OnNameKey(object sender, KeyEventArgs e)
    {
        if (e.OriginalSource is not TextBox { DataContext: AudioSourceRow row } box || e.Key is not (Key.Enter or Key.Escape)) return;
        if (e.Key == Key.Escape)
        {
            row.Label = _editedLabel;
            row.TextsChanged();
        }
        e.Handled = true;  // Enter would otherwise save all settings
        box.MoveFocus(new TraversalRequest(FocusNavigationDirection.Next));
    }

    // ------------------------------------------------------------------ Dragging onto another track

    private static T? Up<T>(object? from, Func<T, bool> match) where T : DependencyObject
    {
        for (var current = from as DependencyObject; current != null;
             current = current is Visual ? VisualTreeHelper.GetParent(current) : LogicalTreeHelper.GetParent(current))
            if (current is T hit && match(hit)) return hit;
        return null;
    }

    private void OnPress(object sender, MouseButtonEventArgs e)
    {
        _dragRow = null;
        // Sliders, buttons and the name field keep their own mouse
        if (Up<FrameworkElement>(e.OriginalSource, f => f is Slider or ButtonBase or TextBox) != null) return;
        if (Up<FrameworkElement>(e.OriginalSource, f => f.DataContext is AudioSourceRow)?.DataContext is not AudioSourceRow row) return;
        _dragRow = row;
        _dragStart = e.GetPosition(this);
    }

    private void OnDrag(object sender, MouseEventArgs e)
    {
        if (_dragRow == null || e.LeftButton != MouseButtonState.Pressed) return;
        Vector moved = e.GetPosition(this) - _dragStart;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        var row = _dragRow;
        _dragRow = null;
        DragDrop.DoDragDrop(this, new DataObject(DragFormat, row), DragDropEffects.Move);
        Highlight(null);
    }

    private static Border? TrackAt(object source) => Up<Border>(source, b => b.Name == "TrackBox");

    private void OnDragOver(object sender, DragEventArgs e)
    {
        var target = TrackAt(e.OriginalSource);
        var row = e.Data.GetData(DragFormat) as AudioSourceRow;
        bool fits = row != null && target?.DataContext is AudioTrackRow track && track.Track != row.Track;
        e.Effects = fits ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
        Highlight(fits ? target : null);
    }

    private void Highlight(Border? target)
    {
        if (ReferenceEquals(_dropTarget, target)) return;
        if (_dropTarget != null) _dropTarget.Background = Brushes.Transparent;
        _dropTarget = target;
        if (target != null) target.Background = (Brush)FindResource("AccentSoftBrush");
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        Highlight(null);
        e.Handled = true;
        if (e.Data.GetData(DragFormat) is AudioSourceRow row && TrackAt(e.OriginalSource)?.DataContext is AudioTrackRow track)
            _owner?.MoveToTrack(row, track.Track);
    }

    // ------------------------------------------------------------------ Adding

    private static readonly Dictionary<string, string> AppColors = new()
    {
        ["discord"] = "#5865F2", ["spotify"] = "#1DB954", ["firefox"] = "#FF7139", ["chrome"] = "#4C8BF5", ["msedge"] = "#2C9FD9",
        ["brave"] = "#FB542B", ["opera"] = "#FF1B2D", ["vivaldi"] = "#EF3939", ["vlc"] = "#FF8800", ["teams"] = "#6264A7",
        ["ms-teams"] = "#6264A7", ["zoom"] = "#2D8CFF", ["slack"] = "#E01E5A", ["skype"] = "#00AFF0", ["whatsapp"] = "#25D366",
        ["telegram"] = "#2AABEE", ["signal"] = "#3A76F0", ["obs64"] = "#8A8D93",
    };

    private async void OnAdd(object sender, RoutedEventArgs e)
    {
        if (_owner == null) return;
        AddBox.Width = Math.Min(640, Math.Max(420, ActualWidth - 40));
        FillChoices();
        AddPopup.IsOpen = true;
        FocusChoice();
        await _owner.ReloadAudioListAsync();  // programs just started and devices just plugged in
        if (!AddPopup.IsOpen) return;
        bool hadFocus = AddBox.IsKeyboardFocusWithin;
        FillChoices();
        if (hadFocus) FocusChoice();
    }

    private void FocusChoice() => Dispatcher.BeginInvoke(() => AddBox.MoveFocus(new TraversalRequest(FocusNavigationDirection.First)), DispatcherPriority.Input);

    internal void FillChoices()
    {
        Programs.Children.Clear();
        DeviceChoices.Children.Clear();
        var devices = _owner?.DeviceList;
        foreach (var app in (devices?["apps"] as JsonArray)?.OfType<JsonObject>() ?? [])
        {
            string exe = app.Get("exe", ""), name = app.Get("name", exe);
            if (exe.Length == 0) continue;
            var mark = new Border
            {
                Width = 18, Height = 18, CornerRadius = new CornerRadius(4), VerticalAlignment = VerticalAlignment.Center,
                Background = AppColors.TryGetValue(Path.GetFileNameWithoutExtension(exe), out string? color)
                    ? (Brush)new BrushConverter().ConvertFromString(color)! : (Brush)FindResource("SurfaceRaisedBrush"),
            };
            Programs.Children.Add(Choice(mark, name, "", "app", "", exe, name));
        }
        NoPrograms.Visibility = Programs.Children.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        void Device(string kind, string id, string text, string name)
        {
            var mark = new TextBlock
            {
                Text = kind == "input" ? "\uE720" : "\uE767", FontSize = 14, Width = 18, TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center, Foreground = (Brush)FindResource("MutedBrush"),
            };
            mark.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
            DeviceChoices.Children.Add(Choice(mark, text, kind == "input" ? L.T("Eingang") : L.T("Wiedergabe"), kind, id, "", name));
        }
        Device("output", "", L.T("Windows-Standard"), "");
        Device("input", "", L.T("Windows-Standard"), "");
        foreach (var (kind, key) in new[] { ("output", "outputs"), ("input", "inputs") })
            foreach (var d in (devices?[key] as JsonArray)?.OfType<JsonObject>() ?? [])
                Device(kind, d.Get("id", ""), d.Get("name", "?"), d.Get("name", "?"));
    }

    private Button Choice(FrameworkElement mark, string text, string note, string kind, string id, string exe, string name)
    {
        var line = new DockPanel();
        DockPanel.SetDock(mark, Dock.Left);
        line.Children.Add(mark);
        var small = new TextBlock { Text = note, Style = (Style)FindResource("Small"), Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(small, Dock.Right);
        line.Children.Add(small);
        line.Children.Add(new TextBlock { Text = text, Margin = new Thickness(11, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
        var button = new Button
        {
            Style = (Style)FindResource("Btn"), Content = line, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            FontWeight = FontWeights.Normal, MinHeight = 34, Padding = new Thickness(10, 0, 10, 0), ToolTip = text,
        };
        // row across the full width instead of centered
        button.Loaded += (_, _) => Stretch(button);
        System.Windows.Automation.AutomationProperties.SetName(button, note.Length > 0 ? $"{text}, {note}" : text);
        button.Click += (_, _) =>
        {
            AddPopup.IsOpen = false;
            _owner?.AddAudioSource(kind, id, exe, name);
        };
        return button;
    }

    private static void Stretch(Button button)
    {
        DependencyObject current = button;
        while (VisualTreeHelper.GetChildrenCount(current) > 0)
        {
            current = VisualTreeHelper.GetChild(current, VisualTreeHelper.GetChildrenCount(current) - 1);
            if (current is ContentPresenter presenter)
            {
                presenter.HorizontalAlignment = HorizontalAlignment.Stretch;
                return;
            }
        }
    }

    private void OnAddKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        AddPopup.IsOpen = false;
    }

    private void OnAddClosed(object? sender, EventArgs e)
    {
        if (IsVisible && Keyboard.FocusedElement is null or Window) AddButton.Focus();
    }

    // ------------------------------------------------------------------ Test recording

    private readonly DispatcherTimer _countdown = new() { Interval = TimeSpan.FromSeconds(1) };
    private CancellationTokenSource? _test;
    private byte[]? _recorded;
    private string _recordedWith = "";  // settings of the test: after a change "Listen" would be misleading
    private SoundPlayer? _player;
    private int _left;

    private async void OnTest(object sender, RoutedEventArgs e)
    {
        if (_owner == null || _test != null) return;  // already running
        if (_recorded != null)
        {
            Play(_recorded);
            _recorded = null;
            ShowTest();
            return;
        }
        if (_owner.AudioRows.Count == 0)
        {
            _owner.AudioTestFailed(L.T("Füge zuerst eine Tonquelle hinzu."));
            return;
        }
        _player?.Stop();
        using var cancel = new CancellationTokenSource();
        _test = cancel;
        _left = TestSeconds;
        _countdown.Tick -= OnCountdown;
        _countdown.Tick += OnCountdown;
        _countdown.Start();
        ShowTest();
        string? failed = null;
        try
        {
            var audio = _owner.CurrentAudio();
            string settings = audio.ToJsonString();
            byte[] wav = await AudioTest.RecordAsync(audio, TestSeconds, cancel.Token);
            if (!cancel.IsCancellationRequested) (_recorded, _recordedWith) = (wav, settings);
        }
        catch (OperationCanceledException) { }  // page left
        catch (Exception ex) when (!cancel.IsCancellationRequested)
        {
            DebugLog.Write("WARN", "Audio test failed: " + DebugLog.Msg(ex));
            failed = ex.Message;
        }
        catch (Exception) { }  // canceled, the result no longer matters
        finally
        {
            if (ReferenceEquals(_test, cancel))
            {
                _test = null;
                _countdown.Stop();
                ShowTest();
            }
        }
        if (failed != null) _owner.AudioTestFailed(failed);  // only now: otherwise the dialog keeps the counter running
    }

    private void OnCountdown(object? sender, EventArgs e)
    {
        _left = Math.Max(1, _left - 1);
        ShowTest();
    }

    private void Play(byte[] wav)
    {
        try
        {
            _player?.Dispose();
            _player = new SoundPlayer(new MemoryStream(wav));
            _player.Play();
        }
        catch (Exception ex)  // damaged file or no playback device
        {
            DebugLog.Write("WARN", "Audio test not played: " + DebugLog.Msg(ex));
            _owner?.AudioTestFailed(ex.Message);
        }
    }

    private void ShowTest()
    {
        TestButton.Content = _test != null ? L.F("Nimmt auf, noch {0} s", _left) : _recorded != null ? L.T("Anhören") : L.T("5 Sekunden testen");
        ButtonGlyph.SetGlyph(TestButton, _test != null ? "\uE7C8" : "\uE768");
    }

    /// <summary>Discard and stop the test recording.</summary>
    internal void ResetTest()
    {
        _test?.Cancel();
        _test = null;
        _recorded = null;
        _player?.Stop();
        _player?.Dispose();
        _player = null;
        _countdown.Stop();
        ShowTest();
    }
}
