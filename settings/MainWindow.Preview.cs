// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace WrenClip.Settings;

// Gallery: with the mouse on a tile, the clip plays there as a preview. Only one at a time.
public partial class MainWindow
{
    // Wait briefly so that not every tile opens its video when passing over or scrolling
    private readonly DispatcherTimer _previewDelay = new() { Interval = TimeSpan.FromMilliseconds(280) };
    private FrameworkElement? _previewCard;   // Tile under the mouse, waiting or running
    private ClipPreview? _preview;
    private Decorator? _previewHost;
    private Decorator? _previewFoot;
    private FrameworkElement? _previewMarks, _previewText;  // Duration on the picture and details in the footer, hidden meanwhile
    private bool _previewFailed;              // this tile cannot be played, retry only after leaving it

    private void WirePreview()
    {
        _previewDelay.Tick += (_, _) =>
        {
            _previewDelay.Stop();
            if (_previewCard is { } card && IsOver(card) && IsActive) StartPreview(card);
            else StopPreview();
        };
        Deactivated += (_, _) => StopPreview();
        StateChanged += (_, _) => StopPreview();
        LibraryView.IsVisibleChanged += (_, _) => StopPreview();
        Closing += (_, e) =>
        {
            if (!e.Cancel) StopPreview();
        };
    }

    /// <summary>MouseEnter and MouseMove: after a menu or window switch the next movement is enough.</summary>
    private void OnCardHover(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement card || ReferenceEquals(card, _previewCard)) return;
        StopPreview();
        if (Picking) return;  // while selecting, every click counts, including one on the seek bar
        if (!IsActive || !IsOver(card) || AppDialog.IsOpen || e.LeftButton == MouseButtonState.Pressed) return;
        _previewCard = card;
        _previewDelay.Start();
    }

    /// <summary>Really on the tile: IsMouseOver also applies to menus attached to it.</summary>
    private static bool IsOver(FrameworkElement card) => Mouse.DirectlyOver is Visual over && card.IsAncestorOf(over);

    private void OnCardLeave(object sender, MouseEventArgs e)
    {
        if (ReferenceEquals(sender, _previewCard)) StopPreview();
    }

    private void OnCardMenuOpening(object sender, ContextMenuEventArgs e)
    {
        StopPreview();
        if (sender is FrameworkElement { ContextMenu: { } menu } && RowOf(sender) is { } row) PrepareCardMenu(menu, row);
    }

    private void StartPreview(FrameworkElement card)
    {
        if (_preview != null || _previewFailed || RowOf(card) is not { } row || !File.Exists(row.FilePath)) return;
        if (VisualTreeHelper.GetParent(card) is not ContentPresenter { ContentTemplate: { } template } presenter ||
            template.FindName("PreviewHost", presenter) is not Decorator host) return;
        _previewCard = card;
        _previewHost = host;
        _previewMarks = template.FindName("Marks", presenter) as FrameworkElement;
        _previewFoot = template.FindName("FootHost", presenter) as Decorator;
        _previewText = template.FindName("FootText", presenter) as FrameworkElement;
        double volume = _playerState.PreviewVolume ?? (VolumeBar.Value > 0 ? VolumeBar.Value : 0.5);  // never set yet: as in the player
        var preview = new ClipPreview(row.FilePath, volume, _playerState.PreviewMuted);
        preview.BarPressed += () => _cardPressed = false;
        preview.MutedChanged += muted =>
        {
            _playerState.PreviewMuted = muted;
            _playerState.Save();
            DebugLog.Write("ACTION", $"Gallery preview sound {(muted ? "off" : "on")}");
        };
        preview.VolumeChanged += value =>
        {
            _playerState.PreviewVolume = value;
            _playerState.Save();
            DebugLog.Write("ACTION", $"Gallery preview volume {value * 100:0} %");
        };
        preview.Failed += reason =>
        {
            DebugLog.Write("PLAYER", $"Gallery preview not playable: {row.FilePath} ({reason})");
            if (!ReferenceEquals(preview, _preview)) return;
            var failed = _previewCard;
            StopPreview();
            _previewCard = failed;  // the thumbnail stays
            _previewFailed = true;
        };
        preview.Unloaded += (_, _) => { if (ReferenceEquals(preview, _preview)) StopPreview(); };  // List was rebuilt
        _preview = preview;
        host.Child = preview;
        if (_previewFoot != null) _previewFoot.Child = preview.Foot;
        // Only once the bar is there: until then the footer would otherwise stay empty
        preview.FootShown += () => { if (ReferenceEquals(preview, _preview) && _previewText != null) _previewText.Visibility = Visibility.Hidden; };
        if (_previewMarks != null) _previewMarks.Visibility = Visibility.Hidden;
        DebugLog.Write("PLAYER", $"Gallery preview: {row.FilePath}");
    }

    /// <summary>Ends the preview and releases the file.</summary>
    private void StopPreview()
    {
        _previewDelay.Stop();
        _previewCard = null;
        _previewFailed = false;
        if (_preview is not { } preview) return;
        _preview = null;
        preview.Close();
        if (_previewHost != null) _previewHost.Child = null;
        if (_previewMarks != null) _previewMarks.Visibility = Visibility.Visible;
        if (_previewFoot != null) _previewFoot.Child = null;
        if (_previewText != null) _previewText.Visibility = Visibility.Visible;
        _previewHost = _previewFoot = null;
        _previewMarks = _previewText = null;
    }
}
