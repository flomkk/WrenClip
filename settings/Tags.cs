// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.Text;
using System.Text.Json.Serialization;
using System.Windows.Media;

namespace WrenClip.Settings;

/// <summary>A custom tag. Immutable: renaming and recoloring replace the entry, so every display notices the change.</summary>
internal sealed record ClipTag(string Id, string Name, string Color)
{
    /// <summary>Color dot.</summary>
    [JsonIgnore] public Brush Fill => TagPalette.Brush(Color, 0xFF);
    /// <summary>Tinted area behind the name.</summary>
    [JsonIgnore] public Brush Soft => TagPalette.Brush(Color, 0x38);
    /// <summary>Frame of a tinted area.</summary>
    [JsonIgnore] public Brush Edge => TagPalette.Brush(Color, 0x8C);
}

/// <summary>The selectable colors: bright enough for the almost black background, easy to tell apart.</summary>
internal static class TagPalette
{
    public static readonly string[] Colors =
        ["#FCAF17", "#FF8A4C", "#F0636A", "#F27BB8", "#A78BFA", "#5B9DFF", "#35C9D9", "#4CD08A", "#B9D34A", "#A3A1BD"];

    /// <summary>Name of the color for tooltip and screen reader.</summary>
    public static string NameOf(string color) => color switch
    {
        "#FCAF17" => L.T("Gelb"),
        "#FF8A4C" => "Orange",
        "#F0636A" => L.T("Rot"),
        "#F27BB8" => L.T("Rosa"),
        "#A78BFA" => L.T("Violett"),
        "#5B9DFF" => L.T("Blau"),
        "#35C9D9" => L.T("Türkis"),
        "#4CD08A" => L.T("Grün"),
        "#B9D34A" => L.T("Limette"),
        _ => L.T("Grau"),
    };

    private static readonly Dictionary<(string, byte), Brush> Cache = new();

    public static bool IsValid(string? color) =>
        color is { Length: 7 } && color[0] == '#' && color.AsSpan(1).IndexOfAnyExcept("0123456789ABCDEFabcdef") < 0;

    public static Brush Brush(string color, byte alpha)
    {
        if (Cache.TryGetValue((color, alpha), out var brush)) return brush;
        int rgb = Convert.ToInt32(color[1..], 16);
        brush = new SolidColorBrush(System.Windows.Media.Color.FromArgb(alpha, (byte)(rgb >> 16), (byte)(rgb >> 8), (byte)rgb));
        brush.Freeze();
        return Cache[(color, alpha)] = brush;
    }
}

/// <summary>Custom tags (table tags) and their assignment to clips. The videos themselves stay unchanged.</summary>
internal sealed class TagStore
{
    public const int MaxNameLength = 24;

    private readonly ClipLibrary _library;
    private readonly List<ClipTag> _tags = new();

    /// <summary>Last save failed: message, otherwise null.</summary>
    public string? SaveError => _library.SaveError;

    public TagStore(ClipLibrary library)
    {
        _library = library;
        try
        {
            Db.Query("SELECT tag_id, name, color FROM tags", r =>
            {
                string id = r.Text(0), name = CleanName(r.Text(1)), color = r.Text(2);
                if (name.Length > 0 && Find(name) == null) _tags.Add(new(id, name, TagPalette.IsValid(color) ? color.ToUpperInvariant() : TagPalette.Colors[0]));
            });
        }
        catch (DbException ex)
        {
            DebugLog.Write("ERROR", "Tags not readable: " + ex.Message);
        }
    }

    // ------------------------------------------------------------------ Tags

    /// <summary>All tags sorted by name.</summary>
    public List<ClipTag> All => _tags.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).ToList();

    public ClipTag? ById(string? id) => _tags.Find(t => t.Id == id);

    /// <summary>Searches by name, case-insensitive.</summary>
    public ClipTag? Find(string name)
    {
        name = CleanName(name);
        return _tags.Find(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Removes leading, trailing and double whitespace, at most MaxNameLength characters.</summary>
    public static string CleanName(string? name)
    {
        if (name == null) return "";
        try
        {
            name = name.Normalize(NormalizationForm.FormC);  // "ü" made of one or two characters is the same name
        }
        catch (ArgumentException)
        {
            return "";  // invalid string (half an emoji)
        }
        name = string.Join(' ', new string(name.Select(c => char.IsControl(c) ? ' ' : c).ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (name.Length <= MaxNameLength) return name;
        return name[..(char.IsHighSurrogate(name[MaxNameLength - 1]) ? MaxNameLength - 1 : MaxNameLength)].TrimEnd();
    }

    /// <summary>The least used color, so new tags differ by themselves.</summary>
    public string NextColor() => TagPalette.Colors.MinBy(c => _tags.Count(t => t.Color == c))!;

    /// <summary>Creates a tag. If the name already exists, the existing one is returned; null for an empty name.</summary>
    public ClipTag? Create(string name, string color)
    {
        name = CleanName(name);
        if (name.Length == 0) return null;
        if (Find(name) is { } existing) return existing;
        var tag = new ClipTag(Guid.NewGuid().ToString("N")[..8], name, color);
        _tags.Add(tag);
        _library.Save(() => Db.Exec("INSERT INTO tags(tag_id, name, color) VALUES(?, ?, ?)", tag.Id, tag.Name, tag.Color));
        return tag;
    }

    /// <summary>Change name and color. false if the name is empty or already belongs to another tag.</summary>
    public bool Edit(string id, string name, string color)
    {
        int index = _tags.FindIndex(t => t.Id == id);
        name = CleanName(name);
        if (index < 0 || name.Length == 0 || Find(name) is { } other && other.Id != id) return false;
        var changed = _tags[index] with { Name = name, Color = color };
        if (changed == _tags[index]) return true;
        _tags[index] = changed;
        _library.Save(() => Db.Exec("UPDATE tags SET name = ?, color = ? WHERE tag_id = ?", changed.Name, changed.Color, id));
        return true;
    }

    /// <summary>Deletes the tag and all assignments; the videos stay.</summary>
    public void Delete(string id)
    {
        if (_tags.RemoveAll(t => t.Id == id) == 0) return;
        _library.RemoveTag(id);
        _library.Save(() => Db.Exec("DELETE FROM tags WHERE tag_id = ?", id));  // the assignments go with it
    }

    /// <summary>Whether a file is still in the folder; if not specified, every assignment counts.</summary>
    public Func<string, bool>? IsPresent { get; set; }

    /// <summary>How many existing videos have the tag (without the recycle bin and without files deleted outside).</summary>
    public int Count(string id) => _library.Count(c => c.Tags.Contains(id) && (IsPresent?.Invoke(c.Path) ?? true));

    // ------------------------------------------------------------------ Assignment

    public List<ClipTag> For(string path) =>
        _library.Get(path) is { Tags.Count: > 0 } clip ? All.Where(t => clip.Tags.Contains(t.Id)).ToList() : [];

    public void Set(string path, string id, bool on)
    {
        if (ById(id) == null || _library.Get(path)?.Tags.Contains(id) == on) return;
        _library.Change(path, c => { if (on) c.Tags.Add(id); else c.Tags.Remove(id); }, c => Db.Exec(on
            ? "INSERT OR IGNORE INTO content_tags(local_content_id, tag_id) VALUES(?, ?)" : "DELETE FROM content_tags WHERE local_content_id = ? AND tag_id = ?", c.Id, id));
    }

    /// <summary>Transfers the tags to a new file (export from the editor).</summary>
    public void Copy(string from, string to)
    {
        foreach (var tag in For(from)) Set(to, tag.Id, on: true);
    }

    /// <summary>Gallery filter: all selected tags must apply.</summary>
    public static bool Matches(IReadOnlyCollection<ClipTag> tags, IReadOnlyCollection<string> wanted) =>
        wanted.Count == 0 || wanted.All(id => tags.Any(t => t.Id == id));
}
