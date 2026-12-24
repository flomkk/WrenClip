// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.ComponentModel;

namespace WrenClip.Settings;

/// <summary>
/// Shared tile sizes of the gallery. The width is computed from the window width (not by
/// a layout panel of its own), so that each row always holds exactly as many tiles as the column count
/// dictates: no empty space on the right, also with grouping and when resizing the window.
/// The tiles bind to these values.
/// </summary>
public sealed class GalleryMetrics : INotifyPropertyChanged
{
    public static GalleryMetrics Instance { get; } = new();

    /// <summary>
    /// Own sizes for the screenshots: a hidden list keeps computing too, with its old width. If both
    /// lists shared the sizes, they would keep switching each other endlessly after a window resize.
    /// </summary>
    public static GalleryMetrics Screenshots { get; } = new();

    private const double MinTileWidth = 260;
    public const double Gap = 18;            // spacing on the right, is part of every tile as a margin
    public const double GapBelow = 22;       // spacing below
    private double _tileWidth = 300;

    /// <summary>Width of a tile including its frame (without the spacing).</summary>
    public double TileWidth => _tileWidth;

    /// <summary>Height of the thumbnail in 16:9 format.</summary>
    public double ThumbHeight => Math.Round(_tileWidth * 9 / 16);

    /// <summary>Tile width that results for this list width.</summary>
    public static double TileFor(double availableWidth)
    {
        int columns = Math.Max(1, (int)Math.Floor(availableWidth / (MinTileWidth + Gap)));
        return Math.Max(160, Math.Floor(availableWidth / columns) - Gap);  // columns × (tile + Gap) ≤ availableWidth
    }

    /// <summary>Recomputes the sizes; availableWidth is the usable width of the list without the scrollbar.</summary>
    public void Update(double availableWidth)
    {
        if (availableWidth < 200) return;  // list is hidden (player open) or not measured yet
        double tile = TileFor(availableWidth);
        if (Math.Abs(tile - _tileWidth) < 0.5) return;
        _tileWidth = tile;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(TileWidth)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(ThumbHeight)));
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}
