// WrenClip, Copyright (c) 2026 flomkk. Based on LiteCap by fabianpriv4t. GNU GPL v3 with additional terms, see ADDITIONAL-TERMS.md
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WrenClip.Settings;

/// <summary>Save settings to a file and read them in, plus the core's default values. Never contains credentials.</summary>
internal static class SettingsTransfer
{
    private const long MaxBytes = 1024 * 1024;

    public static void Export(string path, JsonObject config)
    {
        var settings = (JsonObject)config.DeepClone();
        RemovePrivate(settings);
        var root = new JsonObject { ["app"] = "WrenClip", ["format"] = 1, ["settings"] = settings };
        string tmp = path + ".tmp";
        try
        {
            File.WriteAllText(tmp, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
    }

    /// <summary>Reads an exported file or a config.json from 0.5.5 and older. Throws FormatException with a ready-made message.</summary>
    public static JsonObject Import(string path)
    {
        JsonObject? root;
        try
        {
            if (new FileInfo(path).Length > MaxBytes) throw new FormatException(L.T("Die Datei enthält keine Einstellungen von WrenClip."));
            var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            root = JsonNode.Parse(File.ReadAllText(path), documentOptions: options) as JsonObject;
            _ = root?.Count;  // duplicate keys only show up on first access
        }
        catch (Exception e) when (e is JsonException or ArgumentException)
        {
            throw new FormatException(L.T("Die Datei enthält keine Einstellungen von WrenClip."), e);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new FormatException(L.F("Die Datei konnte nicht gelesen werden: {0}", e.Message), e);
        }
        if (root?["format"] is JsonValue f && f.TryGetValue(out int format) && format > 1)
            throw new FormatException(L.T("Die Datei stammt aus einer neueren Version von WrenClip."));
        JsonObject? settings = root?["settings"] as JsonObject ?? root;
        // at least two known sections, otherwise it is some other JSON file
        string[] sections = ["general", "capture", "video", "audio", "replay", "output", "hotkeys", "notifications", "overlay", "updates", "debug", "youtube", "screenshots"];
        if (settings == null || sections.Count(s => settings[s] is JsonObject) < 2)
            throw new FormatException(L.T("Die Datei enthält keine Einstellungen von WrenClip."));
        var result = new JsonObject();
        foreach (string s in sections)
            if (settings[s] is JsonObject section) result[s] = section.DeepClone();
        RemovePrivate(result);
        return result;
    }

    /// <summary>Default values of the core. Throws if the core does not answer.</summary>
    public static async Task<JsonObject> DefaultsAsync()
    {
        var (code, output) = await Core.RunAsync(["--default-config"], TimeSpan.FromSeconds(15));
        return code == 0 && JsonNode.Parse(output) is JsonObject config ? config
            : throw new InvalidOperationException(L.F("WrenClipEncoder.exe antwortete nicht (Exitcode {0}).", code));
    }


    // IDs of the YouTube access belong neither in a file that is passed on nor taken over from someone else's
    private static void RemovePrivate(JsonObject settings)
    {
        if (settings["youtube"] is not JsonObject yt) return;
        yt.Remove("clientId");
        yt.Remove("channelName");
    }
}
