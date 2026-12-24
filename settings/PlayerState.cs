// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Text.Json;

namespace WrenClip.Settings;

/// <summary>
/// What the player remembers: volume, whether the preview in the gallery is muted and whether the clip list is open.
/// It does not remember the position, clips always start from the beginning. Stored in the database under "player".
/// Errors while reading and writing are swallowed: the default values then apply.
/// </summary>
internal sealed class PlayerState
{
    public double Volume { get; set; } = 0.8;
    public bool PreviewMuted { get; set; }  // preview in the gallery without sound
    public bool ShowList { get; set; } = true;
    public double? PreviewVolume { get; set; }  // separate volume for the preview in the gallery, null = same as in the player
    public string GalleryLayout { get; set; } = "standard";  // see MainWindow.Layout.cs

    public static PlayerState Load()
    {
        try
        {
            if (Db.Get("player") is { } text && JsonSerializer.Deserialize<PlayerState>(text) is { } state)
            {
                state.Volume = Math.Clamp(state.Volume, 0, 1);
                if (state.PreviewVolume is { } preview) state.PreviewVolume = Math.Clamp(preview, 0, 1);
                return state;
            }
        }
        catch
        {
            // not readable: start with default values
        }
        return new PlayerState();
    }

    public void Save()
    {
        try
        {
            Db.Set("player", JsonSerializer.Serialize(this), durable: false);
        }
        catch
        {
            // cannot be saved: then only applies until closing
        }
    }
}
