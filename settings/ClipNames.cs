// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
namespace WrenClip.Settings;

/// <summary>Self-assigned names for clips. The video file keeps its name.</summary>
internal sealed class ClipNames(ClipLibrary library)
{
    public const int MaxLength = 80;

    /// <summary>Last save failed: message, otherwise null.</summary>
    public string? SaveError => library.SaveError;

    /// <summary>All characters are allowed; control characters become spaces, edges trimmed, at most MaxLength characters.</summary>
    public static string Clean(string? name)
    {
        if (name == null) return "";
        name = new string(name.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Trim();
        if (name.Length <= MaxLength) return name;
        return name[..(char.IsHighSurrogate(name[MaxLength - 1]) ? MaxLength - 1 : MaxLength)].TrimEnd();
    }

    public string? Get(string path) => library.Get(path)?.Title;

    /// <summary>Sets the name; empty removes it.</summary>
    public void Set(string path, string? name)
    {
        string? clean = Clean(name) is { Length: > 0 } text ? text : null;
        if (Get(path) == clean) return;
        library.Change(path, c => c.Title = clean, c => Db.Exec("UPDATE contents SET title = ? WHERE local_content_id = ?", c.Title, c.Id));
    }
}
