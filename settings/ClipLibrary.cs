// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Win32.SafeHandles;

namespace WrenClip.Settings;

/// <summary>A video file as it lies in the folder.</summary>
internal readonly record struct ClipFile(string Path, long Size, long Modified)
{
    public static ClipFile? Of(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? new ClipFile(info.FullName, info.Length, info.LastWriteTimeUtc.ToFileTimeUtc()) : null;
    }
}

/// <summary>
/// What WrenClip knows about each clip: own name, favorite, tags (tables contents and content_tags). Every clip has a
/// fixed key; its file is recognized again by its file ID. So everything stays with the clip, even if it is renamed or moved
/// in Explorer. The videos themselves stay unchanged.
/// </summary>
internal sealed class ClipLibrary
{
    internal sealed class Clip
    {
        public required string Id { get; init; }
        public string Path = "";
        public string? FileId;
        public long Size, Modified, Created;
        public long? Saved;  // save time if it counts toward the storage limit (only the recorder sets it)
        public string? Title;
        public bool Favorite;
        public long? Edited;  // last exported from the editor, Unix milliseconds
        public string? Game;  // key in the table games, null = never looked, "" = no game
        public string? Program;  // program file it was recognized by, "" = unknown
        public bool GameFixed;   // chosen by the user, never recognized again
        public HashSet<string> Tags = [];
        public bool HasNotes => Title != null || Favorite || Edited != null || GameFixed || Tags.Count > 0;
    }

    private const long TwoSeconds = 20_000_000;  // on FAT drives the time is no more precise
    private static readonly TimeSpan KeepDeleted = TimeSpan.FromDays(365);

    private readonly object _gate = new();
    private readonly Dictionary<string, Clip> _clips = new(StringComparer.OrdinalIgnoreCase);  // by path
    private readonly HashSet<string> _withoutId = new(StringComparer.OrdinalIgnoreCase);        // file system without file IDs
    private long _version = -2;

    /// <summary>Last save failed: message, otherwise null.</summary>
    public string? SaveError { get; private set; }

    public ClipLibrary()
    {
        try
        {
            lock (_gate) Reload();
            Db.Exec("DELETE FROM deleted_contents WHERE deleted_at < ?", DateTimeOffset.UtcNow.Subtract(KeepDeleted).ToUnixTimeMilliseconds());
        }
        catch (DbException ex)
        {
            DebugLog.Write("ERROR", "Clip data not readable: " + ex.Message);
        }
    }

    public Clip? Get(string path)
    {
        lock (_gate) return _clips.GetValueOrDefault(path);
    }

    /// <summary>Number of clips this applies to.</summary>
    public int Count(Func<Clip, bool> match)
    {
        lock (_gate) return _clips.Values.Count(match);
    }

    /// <summary>Changes a clip. change changes it in memory, write in the database.</summary>
    public void Change(string path, Action<Clip> change, Action<Clip> write)
    {
        lock (_gate)
        {
            if (Ensure(path) is not { } clip) return;
            change(clip);
            Save(() => write(clip));
        }
    }

    /// <summary>Saves; an error is then in SaveError. The change then only lasts until closing.</summary>
    public void Save(Action write)
    {
        try
        {
            Db.Write(write);
            SaveError = null;
        }
        catch (DbException ex)
        {
            SaveError = ex.Message;
            DebugLog.Write("ERROR", "Clip data not saved: " + ex.Message);
        }
    }

    public void RemoveTag(string id)
    {
        lock (_gate) foreach (var clip in _clips.Values) clip.Tags.Remove(id);
    }

    // ------------------------------------------------------------------ Files

    /// <summary>WrenClip renamed the file. A leftover entry under the new name does not count.</summary>
    public void Renamed(string from, string to)
    {
        lock (_gate)
        {
            if (Ensure(from, to) is not { } clip) return;
            if (_clips.TryGetValue(to, out var stale) && stale != clip) Drop(stale);
            _clips.Remove(from);
            clip.Path = to;
            _clips[to] = clip;
            Save(() => Store(clip));
        }
    }

    /// <summary>The edited clip (path) has taken the place of the deleted original and takes over its details.</summary>
    public void Overwrote(string path, string? title, bool favorite) => Change(path, c =>
    {
        c.Title = title;
        c.Favorite = favorite;
        c.Edited = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }, Store);

    /// <summary>The clip comes from the editor: scissors badge in the gallery.</summary>
    public void MarkEdited(string path) => Change(path, c => c.Edited = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Store);

    /// <summary>A clip exported from another one shows the same game.</summary>
    public void InheritGame(string from, string to)
    {
        if (Get(from) is { Game: not null } source) Change(to, c => TakeGame(c, source), Store);
    }

    private static void TakeGame(Clip clip, Clip from) => (clip.Game, clip.Program, clip.GameFixed) = (from.Game, from.Program, from.GameFixed);

    /// <summary>
    /// The user's choice; game null = no game. program: applies from now on to everything recorded with this program file,
    /// also to the clips already there, except for those the user has chosen a game for.
    /// </summary>
    public void SetGame(IReadOnlyList<string> paths, GameInfo? game, string? program)
    {
        lock (_gate)
        {
            var chosen = paths.Select(p => Ensure(p)).OfType<Clip>().ToList();
            string rule = program == null ? "" : RuleKey(program);
            var others = program == null ? [] : _clips.Values.Where(c => !c.GameFixed && c.Program is { Length: > 0 } own && RuleKey(own) == rule).Except(chosen).ToList();
            foreach (var clip in chosen) clip.GameFixed = true;
            foreach (var clip in chosen.Concat(others)) clip.Game = game?.Key ?? "";
            Save(() =>
            {
                if (game != null) Db.Exec("INSERT OR IGNORE INTO games(game_id, name, first_seen) VALUES(?, ?, ?)", game.Key, game.Name, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                if (program != null) Db.Exec("INSERT OR REPLACE INTO game_programs(program, game_id) VALUES(?, ?)", rule, game?.Key ?? "");
                foreach (var clip in chosen.Concat(others)) Db.Exec("UPDATE contents SET game_id = ?, game_fixed = ? WHERE local_content_id = ?", clip.Game, clip.GameFixed, clip.Id);
            });
        }
    }

    /// <summary>"folder/game.exe", exactly as RuleKey in src/app/Games.cpp.</summary>
    private static string RuleKey(string program) =>
        (Path.GetFileName(Path.GetDirectoryName(program) ?? "") + "/" + Path.GetFileName(program)).ToLowerInvariant();

    /// <summary>Reads again if the recorder has changed something. true: it was read again.</summary>
    public bool Refresh()
    {
        lock (_gate)
        {
            long before = _version;
            try { ReloadIfChanged(); }
            catch (DbException ex) { DebugLog.Write("WARN", "Clip data not readable: " + ex.Message); }
            return _version != before;
        }
    }

    /// <summary>The file was deleted. If it is in the Recycle Bin, everything stays remembered for restoring.</summary>
    public void Deleted(string path, long size, long modified, bool recoverable)
    {
        lock (_gate)
        {
            if (!_clips.Remove(path, out var clip)) return;
            clip.Size = size;
            clip.Modified = modified;
            Save(() =>
            {
                if (recoverable) Remember(clip);
                Db.Exec("DELETE FROM contents WHERE local_content_id = ?", clip.Id);
            });
        }
    }

    private static void Remember(Clip clip)
    {
        if (!clip.HasNotes && clip.Saved == null && clip.Game == null) return;
        var data = new JsonObject { ["created"] = clip.Created };
        if (clip.Title != null) data["title"] = clip.Title;
        if (clip.Favorite) data["favorite"] = true;
        if (clip.Tags.Count > 0) data["tags"] = new JsonArray(clip.Tags.Select(t => (JsonNode)t!).ToArray());
        if (clip.Saved is { } saved) data["saved"] = saved;
        if (clip.Edited is { } edited) data["edited"] = edited;
        if (clip.Game != null) data["game"] = clip.Game;
        if (clip.Program is { Length: > 0 }) data["program"] = clip.Program;
        if (clip.GameFixed) data["gameFixed"] = true;
        Db.Exec("INSERT OR REPLACE INTO deleted_contents(local_content_id, deleted_at, file_name, size, modified, data) VALUES(?, ?, ?, ?, ?, ?)",
                clip.Id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Path.GetFileName(clip.Path), clip.Size, clip.Modified, data.ToJsonString(Db.Relaxed));
    }

    /// <summary>
    /// Syncs the scanned folder with the database: add new clips, recognize renamed and moved ones,
    /// ones restored from the Recycle Bin get their details back. Known, unchanged files are not touched.
    /// Do not call on the UI thread.
    /// </summary>
    public void Sync(string folder, IReadOnlyList<ClipFile> files)
    {
        try
        {
            List<ClipFile> unknown;
            lock (_gate)
            {
                ReloadIfChanged();
                unknown = files.Where(f => !Known(f)).ToList();
            }
            var ids = unknown.ToDictionary(f => f.Path, f => FileIdOf(f.Path), StringComparer.OrdinalIgnoreCase);
            lock (_gate)
            {
                var present = files.Select(f => f.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
                var gone = _clips.Values.Where(c => !c.HasNotes && c.Saved == null && !present.Contains(c.Path)
                                                    && string.Equals(Path.GetDirectoryName(c.Path), folder, StringComparison.OrdinalIgnoreCase) && !File.Exists(c.Path)).ToList();
                if (unknown.Count == 0 && gone.Count == 0) return;
                Db.Write(() =>
                {
                    ReloadIfChanged();  // the recorder may have just added the clip itself
                    Match(files.Where(f => !Known(f)).ToList(), ids);
                    foreach (var clip in gone)
                        if (_clips.GetValueOrDefault(clip.Path) is { HasNotes: false, Saved: null } current) Drop(current);
                });
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            lock (_gate) _version = -2;  // memory may be ahead of the database: read again next time
            DebugLog.Write("ERROR", "Clip data not updated: " + DebugLog.Msg(ex));
        }
    }

    private bool Known(ClipFile f) =>
        _clips.TryGetValue(f.Path, out var c) && c.Size == f.Size && c.Modified == f.Modified && (c.FileId != null || _withoutId.Contains(f.Path));

    /// <summary>Entry for a file that did not exist yet at the last scan. at: where it is now.</summary>
    private Clip? Ensure(string path, string? at = null)
    {
        if (_clips.TryGetValue(path, out var clip)) return clip;
        try
        {
            if (ClipFile.Of(at ?? path) is not { } file) return null;
            file = file with { Path = path };
            Db.Write(() => Match([file], new() { [path] = FileIdOf(at ?? path) }));
            return _clips.GetValueOrDefault(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SaveError = ex.Message;
            DebugLog.Write("ERROR", "Clip not registered: " + DebugLog.Msg(ex));
            return null;
        }
    }

    private void Match(List<ClipFile> files, Dictionary<string, string?> ids)
    {
        var byId = _clips.Values.Where(c => c.FileId != null).GroupBy(c => c.FileId!).ToDictionary(g => g.Key, g => g.First());
        var here = files.Select(f => ids.GetValueOrDefault(f.Path)).Where(id => id != null).ToHashSet();
        var displaced = new HashSet<Clip>();
        foreach (var file in files)
        {
            string? id = ids.TryGetValue(file.Path, out var known) ? known : FileIdOf(file.Path);
            if (id == null) _withoutId.Add(file.Path);
            var at = _clips.GetValueOrDefault(file.Path);
            var same = id != null ? byId.GetValueOrDefault(id) : null;
            if (same != null)
            {
                if (at != null && at != same) displaced.Add(at);
                displaced.Remove(same);
                Place(same, file, id);
            }
            else if (at != null && !(at.FileId != null && id != null && at.FileId != id && here.Contains(at.FileId)))
            {
                Place(at, file, id);  // same file changed or replaced in its place (AV1 conversion)
            }
            else
            {
                if (at != null) displaced.Add(at);  // has a different name now and will still get its turn
                Place(Returned(file) ?? Moved(file) ?? Copied(file) ?? New(file), file, id);
            }
        }
        // The file is gone and another is in its place: treat as deleted, it may still be in the Recycle Bin
        foreach (var clip in displaced)
        {
            Remember(clip);
            Db.Exec("DELETE FROM contents WHERE local_content_id = ?", clip.Id);
        }
    }

    private void Place(Clip clip, ClipFile file, string? id)
    {
        if (_clips.GetValueOrDefault(clip.Path) == clip) _clips.Remove(clip.Path);
        clip.Path = file.Path;
        clip.FileId = id;
        clip.Size = file.Size;
        clip.Modified = file.Modified;
        _clips[file.Path] = clip;
        Store(clip);
    }

    /// <summary>Back from the Recycle Bin.</summary>
    private static Clip? Returned(ClipFile file)
    {
        Clip? found = null;
        Db.Query("SELECT local_content_id, data FROM deleted_contents WHERE file_name = ? COLLATE NOCASE AND size = ? AND modified BETWEEN ? AND ? ORDER BY deleted_at", r =>
        {
            JsonObject data;
            try { data = JsonNode.Parse(r.Text(1)) as JsonObject ?? []; }
            catch (System.Text.Json.JsonException) { data = []; }
            found = new Clip
            {
                Id = r.Text(0),
                Created = data.Get("created", UnixMs(file.Modified)),
                Saved = data.Get<long?>("saved", null),
                Title = ClipNames.Clean(data.Get("title", "")) is { Length: > 0 } title ? title : null,
                Favorite = data.Get("favorite", false),
                Edited = data.Get<long?>("edited", null),
                Game = data.Get<string?>("game", null),
                Program = data.Get<string?>("program", null),
                GameFixed = data.Get("gameFixed", false),
                Tags = (data["tags"] as JsonArray ?? []).Select(t => t?.ToString() ?? "").ToHashSet(),
            };
        }, Path.GetFileName(file.Path), file.Size, file.Modified - TwoSeconds, file.Modified + TwoSeconds);
        if (found == null) return null;
        Db.Exec("DELETE FROM deleted_contents WHERE local_content_id = ?", found.Id);
        found.Tags.RemoveWhere(t => Db.Number("SELECT count(*) FROM tags WHERE tag_id = ?", t) == 0);
        return found;
    }

    private IEnumerable<Clip> Twins(ClipFile file)
    {
        string name = Path.GetFileName(file.Path);
        return _clips.Values.Where(c => !string.Equals(c.Path, file.Path, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Path.GetFileName(c.Path), name, StringComparison.OrdinalIgnoreCase)
            && (c.Size == 0 || c.Size == file.Size && Math.Abs(c.Modified - file.Modified) <= TwoSeconds)).ToList();
    }

    /// <summary>Moved to another drive: same file but new file ID.</summary>
    private Clip? Moved(ClipFile file) => Twins(file).FirstOrDefault(c => !File.Exists(c.Path));

    /// <summary>A copy takes over the details but does not count toward the storage limit.</summary>
    private Clip? Copied(ClipFile file) =>
        Twins(file).FirstOrDefault() is { } from && (from.HasNotes || from.Game != null) ? Fill(New(file), from) : null;

    private static Clip Fill(Clip clip, Clip from)
    {
        clip.Title = from.Title;
        clip.Favorite = from.Favorite;
        clip.Edited = from.Edited;
        TakeGame(clip, from);
        clip.Tags = [.. from.Tags];
        return clip;
    }

    private static Clip New(ClipFile file) => new() { Id = Guid.NewGuid().ToString(), Created = UnixMs(file.Modified) };

    private static long UnixMs(long fileTime) => new DateTimeOffset(DateTime.FromFileTimeUtc(fileTime)).ToUnixTimeMilliseconds();

    private void Drop(Clip clip)
    {
        if (_clips.GetValueOrDefault(clip.Path) == clip) _clips.Remove(clip.Path);
        Save(() => Db.Exec("DELETE FROM contents WHERE local_content_id = ?", clip.Id));
    }

    /// <summary>Writes the whole entry including tags.</summary>
    private static void Store(Clip c)
    {
        // The recorder may have recognized the game since the last read: do not overwrite that
        if (!c.GameFixed)
            Db.Query("SELECT game_id, game_program, game_fixed FROM contents WHERE local_content_id = ? AND game_id IS NOT NULL", r => (c.Game, c.Program, c.GameFixed) = (r.Text(0), r.Text(1), r.Int(2) != 0), c.Id);
        Db.Exec("DELETE FROM contents WHERE local_content_id = ?", c.Id);
        Db.Exec("INSERT INTO contents(local_content_id, created_at, path, file_name, file_id, size, modified, saved, title, is_favorite, edited_at, game_id, game_program, game_fixed) VALUES(?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)",
                c.Id, c.Created, c.Path, Path.GetFileName(c.Path), c.FileId, c.Size, c.Modified, c.Saved, c.Title, c.Favorite, c.Edited, c.Game, c.Program, c.GameFixed);
        foreach (string tag in c.Tags) Db.Exec("INSERT OR IGNORE INTO content_tags(local_content_id, tag_id) VALUES(?, ?)", c.Id, tag);
    }

    // ------------------------------------------------------------------ Loading

    private void ReloadIfChanged()
    {
        if (Db.Version() is var version && version == _version && version >= 0) return;
        Reload();
    }

    private void Reload()
    {
        long version = Db.Version();
        var byKey = new Dictionary<string, Clip>();
        Db.Query("SELECT local_content_id, path, file_id, size, modified, created_at, saved, title, is_favorite, edited_at, game_id, game_program, game_fixed FROM contents", r => byKey[r.Text(0)] = new Clip
        {
            Id = r.Text(0),
            Path = r.Text(1),
            FileId = r.Null(2) ? null : r.Text(2),
            Size = r.Int(3),
            Modified = r.Int(4),
            Created = r.Int(5),
            Saved = r.Null(6) ? null : r.Int(6),
            Title = ClipNames.Clean(r.Text(7)) is { Length: > 0 } title ? title : null,
            Favorite = r.Int(8) != 0,
            Edited = r.Null(9) ? null : r.Int(9),
            Game = r.Null(10) ? null : r.Text(10),
            Program = r.Null(11) ? null : r.Text(11),
            GameFixed = r.Int(12) != 0,
        });
        Db.Query("SELECT local_content_id, tag_id FROM content_tags", r =>
        {
            if (byKey.TryGetValue(r.Text(0), out var clip)) clip.Tags.Add(r.Text(1));
        });
        _clips.Clear();
        foreach (var clip in byKey.Values.OrderBy(c => c.HasNotes)) _clips[clip.Path] = clip;
        _version = version;
    }

    // ------------------------------------------------------------------ File ID, exactly as in src/util/FileIdentity.cpp

    /// <summary>null on drives without stable file IDs (FAT, some network drives) or if the file is not reachable.</summary>
    internal static string? FileIdOf(string path)
    {
        using var file = CreateFile(path, 0x80, FileShare.ReadWrite | FileShare.Delete, IntPtr.Zero, FileMode.Open, 0, IntPtr.Zero);
        if (file.IsInvalid) return null;
        var system = new StringBuilder(16);
        if (!GetVolumeInformationByHandle(file, null, 0, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, system, 16) || system.ToString() is not ("NTFS" or "ReFS")) return null;
        var info = new byte[24];
        if (!GetFileInformationByHandleEx(file, 18, info, info.Length)) return null;
        var id = info.AsSpan(8);
        if (id.IndexOfAnyExcept((byte)0, (byte)0xFF) < 0) return null;
        return $"{BitConverter.ToUInt64(info):x16}-{Convert.ToHexStringLower(id)}";
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(string name, uint access, FileShare share, IntPtr security, FileMode mode, uint flags, IntPtr template);
    [DllImport("kernel32.dll", EntryPoint = "GetVolumeInformationByHandleW", CharSet = CharSet.Unicode)]
    private static extern bool GetVolumeInformationByHandle(SafeFileHandle file, StringBuilder? name, int size, IntPtr serial, IntPtr length, IntPtr flags, StringBuilder system, int systemSize);
    [DllImport("kernel32.dll")]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int kind, byte[] info, int size);
}
