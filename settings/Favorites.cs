// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
namespace WrenClip.Settings;

/// <summary>Favorite videos. The recorder never deletes them, not even for the storage limit.</summary>
internal sealed class FavoriteStore(ClipLibrary library)
{
    public bool Contains(string path) => library.Get(path)?.Favorite == true;

    /// <summary>Toggles and returns the new state (true = now a favorite).</summary>
    public bool Toggle(string path)
    {
        library.Change(path, c => c.Favorite = !c.Favorite,
                       c => Db.Exec("UPDATE contents SET is_favorite = ? WHERE local_content_id = ?", c.Favorite, c.Id));
        return Contains(path);
    }
}
