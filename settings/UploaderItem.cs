// Format of the custom uploaders (.sxcu) including conversion of old files.
// Based on ShareX, Copyright (c) 2007-2026 ShareX Team, GPL v3 (ShareX.UploadersLib/CustomUploader/CustomUploaderItem.cs)
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace WrenClip.Settings;

[Flags]
internal enum UploaderTypes { None = 0, ImageUploader = 1, TextUploader = 2, FileUploader = 4, URLShortener = 8, URLSharingService = 16 }

internal enum UploaderBody { None, MultipartFormData, FormURLEncoded, JSON, XML, Binary }

/// <summary>A custom uploader. Deliberately not a record: ToString must never output keys (DebugLog logs list entries).</summary>
internal sealed class UploaderItem
{
    public const int MaxFileBytes = 512 * 1024;
    public static readonly string[] Methods = ["GET", "POST", "PUT", "PATCH", "DELETE"];

    public string Version = "";
    public string Name = "";
    public UploaderTypes Types;
    public string Method = "POST";
    public string RequestURL = "";
    public Dictionary<string, string> Parameters = new();
    public Dictionary<string, string> Headers = new();
    public UploaderBody Body = UploaderBody.MultipartFormData;
    public Dictionary<string, string> Arguments = new();
    public string FileFormName = "";
    public string Data = "";
    public string URL = "";
    public string ThumbnailURL = "";
    public string DeletionURL = "";
    public string ErrorMessage = "";

    public override string ToString() => DisplayName;

    public string DisplayName => Name.Length > 0 ? Name : Host.Length > 0 ? Host : "Uploader";

    /// <summary>Only the host name of the request URL (for messages and log), empty if it is only known at upload time.</summary>
    public string Host
    {
        get
        {
            var m = Regex.Match(RequestURL.Trim(), @"^(?:[a-zA-Z][a-zA-Z0-9+.\-]*://)?(?:[^/?#@]*@)?(\[[0-9a-fA-F:.]+\]|[^/?#:\s]+)");
            return m.Success && !m.Groups[1].Value.Contains('{') ? m.Groups[1].Value : "";
        }
    }

    /// <summary>Unencrypted and not just to this machine.</summary>
    public bool IsInsecure
    {
        get
        {
            if (!RequestURL.TrimStart().StartsWith("http://", StringComparison.OrdinalIgnoreCase)) return false;
            string host = Host.Trim('[', ']').ToLowerInvariant();
            return !(host == "localhost" || host == "::1" || host.EndsWith(".localhost") || Regex.IsMatch(host, @"^127\.\d+\.\d+\.\d+$"));
        }
    }

    public UploaderItem Clone() => FromJson(ToJson());

    /// <summary>Reads a .sxcu. Throws FormatException with a ready-made message; the message never contains values from the file.</summary>
    public static UploaderItem Parse(string json)
    {
        JsonObject? root;
        try
        {
            if (json.Length > MaxFileBytes) throw new FormatException(L.T("Das ist keine Uploader-Datei (.sxcu)."));
            var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
            root = JsonNode.Parse(json.Trim('\uFEFF', ' ', '\r', '\n', '\t'), documentOptions: options) as JsonObject;
            if (root != null) return FromJson(root);
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException)
        {
            // without the exception itself: its text could contain parts of the file
        }
        throw new FormatException(L.T("Das ist keine Uploader-Datei (.sxcu)."));
    }

    public static UploaderItem FromJson(JsonObject root)
    {
        var map = new Dictionary<string, JsonNode?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in root) map[key] = value;
        string Text(string key) => map.GetValueOrDefault(key) is JsonValue v ? v.ToString() : "";
        Dictionary<string, string> Pairs(string key)
        {
            var result = new Dictionary<string, string>();
            if (map.GetValueOrDefault(key) is JsonObject o)
                foreach (var (name, value) in o) result[name] = value?.ToString() ?? "";
            return result;
        }

        var item = new UploaderItem
        {
            Version = Text("Version"), Name = Text("Name"),
            RequestURL = Text("RequestURL"),
            Parameters = Pairs("Parameters"), Headers = Pairs("Headers"), Arguments = Pairs("Arguments"),
            FileFormName = Text("FileFormName"), Data = Text("Data"),
            URL = Text("URL"), ThumbnailURL = Text("ThumbnailURL"), DeletionURL = Text("DeletionURL"), ErrorMessage = Text("ErrorMessage"),
        };
        if (item.RequestURL.Trim().Length == 0) throw new FormatException(L.T("Das ist keine Uploader-Datei (.sxcu)."));

        string method = Text("RequestMethod");
        if (method.Length == 0) method = Text("RequestType");  // very old files
        if (method.Length > 0)
        {
            item.Method = method.ToUpperInvariant();
            if (!Methods.Contains(item.Method)) throw new FormatException(L.T("Der Uploader nutzt eine unbekannte Anfragemethode."));
        }

        string body = Text("Body");
        if (body.Length > 0)
        {
            if (!Enum.TryParse(body, true, out UploaderBody parsed) || !Enum.IsDefined(parsed))
                throw new FormatException(L.T("Der Uploader nutzt eine unbekannte Art von Anfrageinhalt."));
            item.Body = parsed;
        }
        else item.Body = item.FileFormName.Length > 0 ? UploaderBody.MultipartFormData : UploaderBody.None;

        foreach (string part in Text("DestinationType").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (Enum.TryParse(part, true, out UploaderTypes type)) item.Types |= type & (UploaderTypes)31;

        // ShareX up to 13.7.1 wrote $json:path$ instead of {json:path}
        System.Version? version = System.Version.TryParse(item.Version, out var v13) ? v13 : null;
        bool old = version != null ? version <= new System.Version(13, 7, 1) : item.UsesOldSyntax();
        if (old)
        {
            var regexList = (map.GetValueOrDefault("RegexList") as JsonArray)?.Select(n => n?.ToString() ?? "").ToList();
            item.Migrate(regexList);
        }
        return item;
    }

    private static readonly Regex OldFunction = new(@"\$(json|xml|regex|response|responseurl|header|filename|input|random|base64|select|inputbox|prompt|outputbox)(:[^$]*)?\$", RegexOptions.IgnoreCase);

    private bool UsesOldSyntax() =>
        new[] { RequestURL, URL, ThumbnailURL, DeletionURL, ErrorMessage, Data }.Concat(Headers.Values).Concat(Parameters.Values).Concat(Arguments.Values)
            .Any(t => OldFunction.IsMatch(t));

    private void Migrate(List<string>? regexList)
    {
        string Text(string value)
        {
            if (value.Length == 0) return value;
            var result = new StringBuilder();
            var marks = new List<int>();  // positions of the $, in pairs { and }
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == '\\' && i + 1 < value.Length) { result.Append(c).Append(value[++i]); continue; }
                if (c == '$') { marks.Add(result.Length); result.Append('$'); }
                else if (c is '{' or '}') result.Append('\\').Append(c);
                else result.Append(c);
            }
            for (int n = marks.Count / 2 * 2 - 1; n >= 0; n--) result[marks[n]] = n % 2 == 0 ? '{' : '}';
            string migrated = result.ToString();
            if (regexList == null) return migrated;
            // $regex:1|2$ used to name the pattern by its number in RegexList
            return Regex.Replace(migrated, @"\{regex:(\d+)(?:[|,]([^}|]*))?\}", m =>
                int.TryParse(m.Groups[1].Value, out int number) && number >= 1 && number <= regexList.Count
                    ? "{regex:" + Regex.Replace(regexList[number - 1], @"[\\{}|]", @"\$0") + (m.Groups[2].Success ? "|" + m.Groups[2].Value : "") + "}"
                    : m.Value);
        }

        RequestURL = Text(RequestURL);
        foreach (var pairs in new[] { Parameters, Headers, Arguments })
            foreach (string key in pairs.Keys.ToList()) pairs[key] = Text(pairs[key]);
        URL = Text(URL);
        ThumbnailURL = Text(ThumbnailURL);
        DeletionURL = Text(DeletionURL);
        ErrorMessage = Text(ErrorMessage);
        Data = Data.Replace("$input$", "{input}").Replace("$filename$", "{filename}");
        Version = "14.0.0";  // is now in the new notation
    }

    /// <summary>The same fields as ShareX; empty ones are omitted.</summary>
    public JsonObject ToJson()
    {
        var o = new JsonObject { ["Version"] = System.Version.TryParse(Version, out var v) && v > new System.Version(13, 7, 1) ? Version : "14.0.0" };
        void Add(string key, string value)
        {
            if (value.Length > 0) o[key] = value;
        }
        void Pairs(string key, Dictionary<string, string> pairs)
        {
            if (pairs.Count == 0) return;
            var target = new JsonObject();
            foreach (var (name, value) in pairs) target[name] = value;
            o[key] = target;
        }
        Add("Name", Name);
        if (Types != UploaderTypes.None) o["DestinationType"] = Types.ToString();
        o["RequestMethod"] = Method;
        o["RequestURL"] = RequestURL;
        Pairs("Parameters", Parameters);
        Pairs("Headers", Headers);
        o["Body"] = Body.ToString();
        if (Body is UploaderBody.MultipartFormData or UploaderBody.FormURLEncoded) Pairs("Arguments", Arguments);
        if (Body == UploaderBody.MultipartFormData) Add("FileFormName", FileFormName);
        if (Body is UploaderBody.JSON or UploaderBody.XML) Add("Data", Data);
        Add("URL", URL);
        Add("ThumbnailURL", ThumbnailURL);
        Add("DeletionURL", DeletionURL);
        Add("ErrorMessage", ErrorMessage);
        return o;
    }

    public string ToSxcu() => ToJson().ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });

    /// <summary>Same request, same name and same kind: the same uploader (the version does not count).</summary>
    public bool SameAs(UploaderItem other)
    {
        JsonObject a = ToJson(), b = other.ToJson();
        a.Remove("Version");
        b.Remove("Version");
        return JsonNode.DeepEquals(a, b);
    }
}
