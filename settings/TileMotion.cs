// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;

namespace WrenClip.Settings;

/// <summary>
/// Brings a tile list up to date without rebuilding it: existing tiles stay as they are and, if requested, glide to their
/// new place.
/// </summary>
internal static class TileMotion
{
    private const int ManyChanges = 200;  // above this a rebuild is faster

    public static void Sync<T>(ItemsControl list, IReadOnlyList<T> wanted, bool slide) where T : class
    {
        if (list.ItemsSource is not ObservableCollection<T> shown)
        {
            list.ItemsSource = new ObservableCollection<T>(wanted);
            return;
        }
        if (shown.SequenceEqual(wanted)) return;
        var keep = new HashSet<T>(wanted, ReferenceEqualityComparer.Instance);
        var known = new HashSet<T>(shown, ReferenceEqualityComparer.Instance);
        if (shown.Count(x => !keep.Contains(x)) + wanted.Count(x => !known.Contains(x)) > ManyChanges)
        {
            list.ItemsSource = new ObservableCollection<T>(wanted);
            return;
        }

        slide = slide && Motion.Enabled && list.IsVisible;
        var before = slide ? Places(list, shown) : [];
        for (int i = shown.Count - 1; i >= 0; i--)
            if (!keep.Contains(shown[i])) shown.RemoveAt(i);
        for (int i = 0; i < wanted.Count; i++)
        {
            if (i < shown.Count && ReferenceEquals(shown[i], wanted[i])) continue;
            int at = known.Contains(wanted[i]) ? shown.IndexOf(wanted[i]) : -1;
            if (at > i) shown.Move(at, i);
            else shown.Insert(i, wanted[i]);
        }
        if (!slide) return;

        list.UpdateLayout();
        foreach (var (item, now) in Places(list, shown))
        {
            if (list.ItemContainerGenerator.ContainerFromItem(item) is not UIElement tile) continue;
            if (!before.TryGetValue(item, out var old))
            {
                Motion.Enter(tile, 0, 220);
                continue;
            }
            double dx = old.X - now.X, dy = old.Y - now.Y;
            if (Math.Abs(dx) < 1 && Math.Abs(dy) < 1) continue;
            // flying into another row across the window would look wild: there the tile fades in
            if (Math.Abs(dy) >= 1 && Math.Abs(dx) >= 1) Motion.Enter(tile, 0, 220);
            else Motion.Slide(tile, dx, dy);
        }
    }

    private static Dictionary<T, Point> Places<T>(ItemsControl list, IEnumerable<T> items) where T : class
    {
        var places = new Dictionary<T, Point>(ReferenceEqualityComparer.Instance);
        foreach (var item in items)
            if (list.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement { IsLoaded: true } tile && tile.IsDescendantOf(list))
                places[item] = tile.TransformToAncestor(list).Transform(default);
        return places;
    }

    /// <summary>Fades the tile out; after that it may leave the list.</summary>
    public static Task VanishAsync(ItemsControl list, object item)
    {
        if (!Motion.Enabled || !list.IsVisible || list.ItemContainerGenerator.ContainerFromItem(item) is not UIElement tile) return Task.CompletedTask;
        return Motion.LeaveAsync(tile);
    }
}
