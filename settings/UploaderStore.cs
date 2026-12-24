// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WrenClip.Settings;

/// <summary>A saved uploader. Item = null: cannot be decrypted on this PC or account (is kept anyway).</summary>
internal sealed class UploaderEntry
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public UploaderItem? Item { get; init; }
    public override string ToString() => Name;
}

/// <summary>
/// Custom uploaders, in the database under "uploaders". Name in plain text, everything else (address, headers, arguments …)
/// encrypted with DPAPI for the Windows account. Main window and ShotHost share the list: a named mutex.
/// </summary>
internal static class UploaderStore
{
    private static readonly byte[] Entropy = Encoding.UTF8.GetBytes("WrenClip.Uploaders.v1");

    private const string Key = "uploaders";

    public static List<UploaderEntry> Load() => Locked(() => Read().Select(Entry).ToList());

    public static UploaderEntry? Get(string id) => id.Length == 0 ? null : Load().FirstOrDefault(e => e.Id == id);

    /// <summary>Appends. If the same uploader already exists, the old one stays (added = false).</summary>
    public static (string Id, bool Added) Add(UploaderItem item) => Locked(() =>
    {
        var raw = Read();
        foreach (var other in raw.Select(Entry))
            if (other.Item?.SameAs(item) == true) return (other.Id, false);
        string id = Guid.NewGuid().ToString("N")[..12];
        raw.Add(Pack(id, item));
        Write(raw);
        return (id, true);
    });

    public static void Update(string id, UploaderItem item) => Locked(() =>
    {
        var raw = Read();
        int at = raw.FindIndex(o => o.Get("id", "") == id);
        if (at < 0) raw.Add(Pack(id, item));
        else raw[at] = Pack(id, item);
        Write(raw);
        return true;
    });

    public static void Remove(string id) => Locked(() =>
    {
        var raw = Read();
        if (raw.RemoveAll(o => o.Get("id", "") == id) > 0) Write(raw);
        return true;
    });

    /// <summary>All uploaders including keys (reset to factory state).</summary>
    public static void Clear() => Locked(() =>
    {
        if (Db.Get(Key) != null) Write([]);
        return true;
    });

    private static JsonObject Pack(string id, UploaderItem item) => new()
    {
        ["id"] = id,
        ["name"] = item.DisplayName,
        ["data"] = Protect(item.ToSxcu()),
    };

    private static UploaderEntry Entry(JsonObject o)
    {
        UploaderItem? item = null;
        if (Unprotect(o.Get("data", "")) is { } json)
        {
            try { item = UploaderItem.Parse(json); }
            catch (FormatException) { }
        }
        return new UploaderEntry { Id = o.Get("id", ""), Name = o.Get("name", "Uploader"), Item = item };
    }

    public static string Protect(string text) =>
        Convert.ToBase64String(ProtectedData.Protect(Encoding.UTF8.GetBytes(text), Entropy, DataProtectionScope.CurrentUser));

    public static string? Unprotect(string data)
    {
        try
        {
            return data.Length == 0 ? null : Encoding.UTF8.GetString(ProtectedData.Unprotect(Convert.FromBase64String(data), Entropy, DataProtectionScope.CurrentUser));
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            return null;
        }
    }

    private static List<JsonObject> Read()
    {
        if (Db.Get(Key) is not { } text) return [];  // locked or unreadable: pass the error on, never overwrite
        try
        {
            if (JsonNode.Parse(text) is JsonObject root && root["uploaders"] is JsonArray list && list.All(n => n is JsonObject o && o.Get("id", "").Length > 0))
                return list.Select(n => (JsonObject)n!.DeepClone()).ToList();
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { }
        Db.SetAside(Key);
        return [];
    }

    private static void Write(List<JsonObject> list) =>
        Db.Set(Key, new JsonObject { ["version"] = 1, ["uploaders"] = new JsonArray(list.Select(o => (JsonNode)o).ToArray()) });

    internal static T Locked<T>(Func<T> work)
    {
        using var mutex = new Mutex(false, @"Local\WrenClip.Uploaders");
        bool held;
        try { held = mutex.WaitOne(TimeSpan.FromSeconds(5)); }
        catch (AbandonedMutexException) { held = true; }
        if (!held) throw new IOException(L.T("Die Liste der Uploader ist gerade belegt."));
        try { return work(); }
        finally { mutex.ReleaseMutex(); }
    }
}

/// <summary>An entry for the "Uploads" tab.</summary>
internal sealed record UploadRecord(string File, string Uploader, string Url, string DeletionUrl, string Error, DateTime Time);

/// <summary>The last 200 uploads via custom uploaders, in the database under "uploadHistory".</summary>
internal static class UploadHistory
{
    private const int Keep = 200;

    private const string Key = "uploadHistory";

    /// <summary>Newest first.</summary>
    public static List<UploadRecord> Load()
    {
        try
        {
            return Read().Select(o => new UploadRecord(o.Get("file", ""), o.Get("uploader", ""), o.Get("url", ""),
                UploaderStore.Unprotect(o.Get("delete", "")) ?? "", o.Get("error", ""),
                DateTime.TryParse(o.Get("time", ""), null, System.Globalization.DateTimeStyles.RoundtripKind, out var t) ? t : default)).Reverse().ToList();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    public static void Add(UploadRecord record)
    {
        try
        {
            UploaderStore.Locked(() =>
            {
                var list = Read();
                list.Add(new JsonObject
                {
                    ["file"] = record.File, ["uploader"] = record.Uploader, ["url"] = record.Url,
                    ["delete"] = record.DeletionUrl.Length > 0 ? UploaderStore.Protect(record.DeletionUrl) : "",
                    ["error"] = record.Error, ["time"] = record.Time.ToString("o"),
                });
                Db.Set(Key, new JsonArray(list.TakeLast(Keep).Select(o => (JsonNode)o).ToArray()));
                return true;
            });
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            DebugLog.Write("FILE", "Upload history not saved: " + e.GetType().Name);
        }
    }

    private static List<JsonObject> Read()
    {
        if (Db.Get(Key) is not { } text) return [];
        try
        {
            if (JsonNode.Parse(text) is JsonArray list) return list.OfType<JsonObject>().Select(o => (JsonObject)o.DeepClone()).ToList();
        }
        catch (Exception e) when (e is JsonException or ArgumentException) { }
        Db.SetAside(Key);
        return [];
    }
}

/// <summary>Reads the custom uploaders from ShareX. ShareX's files are only read, never changed.</summary>
internal static class ShareXImport
{
    public static string DefaultPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "ShareX", "UploadersConfig.json");

    internal sealed class Result
    {
        public readonly List<UploaderItem> Items = [];
        public int Broken;
        public int Image = -1, File = -1, Text = -1;  // chosen, as an index into Items
    }

    /// <summary>Throws FormatException with a ready-made message.</summary>
    public static Result Read(string path)
    {
        JsonObject? root;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 16 << 20) throw new FormatException(L.T("Das ist keine Einstellungsdatei von ShareX."));
            using var reader = new StreamReader(stream);
            root = JsonNode.Parse(reader.ReadToEnd().TrimStart('\uFEFF'), documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject;
            if (root?["CustomUploadersList"] is not JsonArray list) throw new FormatException(L.T("Das ist keine Einstellungsdatei von ShareX."));
            var result = new Result();
            var positions = new Dictionary<int, int>();  // position in ShareX -> position in Items
            for (int i = 0; i < list.Count; i++)
            {
                try
                {
                    if (list[i] is not JsonObject o) continue;
                    var item = UploaderItem.FromJson(o);
                    positions[i] = result.Items.Count;
                    result.Items.Add(item);
                }
                catch (Exception e) when (e is FormatException or ArgumentException or InvalidOperationException)
                {
                    result.Broken++;
                }
            }
            int Selected(string key) => root[key] is JsonValue v && v.TryGetValue(out int index) && positions.TryGetValue(index, out int at) ? at : -1;
            result.Image = Selected("CustomImageUploaderSelected");
            result.File = Selected("CustomFileUploaderSelected");
            result.Text = Selected("CustomTextUploaderSelected");
            return result;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            throw new FormatException(L.T("Das ist keine Einstellungsdatei von ShareX."));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new FormatException(L.F("Die Datei konnte nicht gelesen werden: {0}", e.Message));
        }
    }
}
