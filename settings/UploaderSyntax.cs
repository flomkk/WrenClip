// Placeholders in the fields of an uploader: {json:…}, {regex:…}, {filename} etc.
// Based on ShareX, Copyright (c) 2007-2026 ShareX Team, GPL v3 (ShareXSyntaxParser.cs, CustomUploader/Functions, NameParser.cs)
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.XPath;

namespace WrenClip.Settings;

/// <summary>Prompts while uploading ({select:}, {inputbox:}, {outputbox:}). null = canceled.</summary>
internal interface IUploadPrompts
{
    string? Select(string[] values);
    string? Input(string title, string defaultText);
    void Output(string title, string text);
}

internal sealed class UploadResponse
{
    public string Text = "";
    public string Url = "";
    public readonly Dictionary<string, string> Headers = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>Message without secrets, already translated.</summary>
internal sealed class UploadException(string message) : Exception(message)
{
    public string Response { get; init; } = "";
    public int Status { get; init; }
}

internal sealed class UploaderSyntax
{
    public string FileName = "";
    public string Input = "";
    public UploadResponse? Response;
    public bool UrlEncode;
    public IUploadPrompts? Prompts;

    private const int MaxDepth = 32;

    public string Parse(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        int end = 0;
        return Parse(text, false, ref end, 0, top: true);
    }

    // end: on call the start, afterwards the position of the closing character
    private string Parse(string text, bool isFunction, ref int end, int depth, bool top = false)
    {
        if (depth > MaxDepth) throw new UploadException(L.T("Die Platzhalter im Uploader sind zu tief verschachtelt."));
        var output = new StringBuilder();
        bool escape = false;
        int i;
        for (i = end; i < text.Length; i++)
        {
            char c = text[i];
            if (!escape)
            {
                if (c == '{')
                {
                    int next = i + 1;
                    output.Append(Parse(text, true, ref next, depth + 1));
                    i = next;
                    continue;
                }
                if (c is '}' or '|' && !top) break;  // outside of functions both are ordinary characters
                if (c == '\\')
                {
                    escape = true;
                    continue;
                }
                if (isFunction && c == ':')
                {
                    var parameters = new List<string>();
                    do
                    {
                        int next = i + 1;
                        parameters.Add(Parse(text, false, ref next, depth + 1));
                        i = next;
                    } while (i < text.Length && text[i] == '|');
                    end = i;
                    return Call(output.ToString(), parameters.ToArray());
                }
            }
            escape = false;
            output.Append(c);
        }
        end = i;
        return isFunction ? Call(output.ToString(), []) : output.ToString();
    }

    private string Call(string name, string[] p)
    {
        void Need(int count)
        {
            if (p.Length < count) throw new UploadException(L.F("Dem Platzhalter „{0}“ fehlt eine Angabe.", "{" + name + "}"));
        }
        string encode(string s) => UrlEncode ? Uri.EscapeDataString(s) : s;
        switch (name.ToLowerInvariant())
        {
            case "filename": return encode(FileName);
            case "input": return encode(Input);
            case "response": return Response?.Text ?? "";
            case "responseurl": return Response?.Url ?? "";
            case "header": Need(1); return Response?.Headers.GetValueOrDefault(p[0]) ?? "";
            case "json": Need(1); return p.Length > 1 ? Json(p[0], p[1]) : Json(Response?.Text ?? "", p[0]);
            case "xml": Need(1); return p.Length > 1 ? Xml(p[0], p[1]) : Xml(Response?.Text ?? "", p[0]);
            case "regex": Need(1); return p.Length > 2 ? Match(p[0], p[1], p[2]) : Match(Response?.Text ?? "", p[0], p.Length > 1 ? p[1] : "");
            case "base64": Need(1); return Convert.ToBase64String(Encoding.UTF8.GetBytes(p[0]));
            case "random": Need(2); return p[Random.Shared.Next(p.Length)];
            case "select":
                Need(1);
                string[] values = p.Where(v => v.Length > 0).ToArray();
                if (values.Length == 0) return "";
                return Prompts == null ? values[0] : Prompts.Select(values) ?? throw new OperationCanceledException();
            case "inputbox" or "prompt":
                string title = p.Length > 0 ? p[0] : L.T("Eingabe"), preset = p.Length > 1 ? p[1] : "";
                return Prompts == null ? preset : Prompts.Input(title, preset) ?? throw new OperationCanceledException();
            case "outputbox":
                Need(1);
                string text = p.Length > 1 ? p[1] : p[0];
                if (text.Length > 0) Prompts?.Output(p.Length > 1 && p[0].Length > 0 ? p[0] : L.T("Ausgabe##Uploader"), text);
                return "";
            default:
                throw new UploadException(L.F("Unbekannter Platzhalter im Uploader: {0}", "{" + (name.Length > 40 ? name[..40] + "…" : name) + "}"));
        }
    }

    // ------------------------------------------------------------------ Regex, XML, JSON

    private static string Match(string input, string pattern, string group)
    {
        if (input.Length == 0 || pattern.Length == 0) return "";
        var match = Regex.Match(input, pattern, RegexOptions.None, TimeSpan.FromSeconds(2));
        if (!match.Success) return "";
        if (group.Length == 0) return match.Value;
        return int.TryParse(group, out int number) ? match.Groups[number].Value : match.Groups[group].Value;
    }

    private static string Xml(string input, string xpath)
    {
        if (input.Length == 0 || xpath.Length == 0) return "";
        using var reader = XmlReader.Create(new StringReader(input.TrimStart('\uFEFF', ' ', '\r', '\n', '\t')),
                                            new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        return new XPathDocument(reader).CreateNavigator().SelectSingleNode(xpath)?.Value ?? "";
    }

    /// <summary>Subset of JsonPath: $, .name, ..name, ['name'], [0], [-1], [*], .*. The first match counts.</summary>
    internal static string Json(string input, string path)
    {
        if (input.Length == 0 || path.Length == 0) return "";
        using var document = JsonDocument.Parse(input.TrimStart('\uFEFF'));
        List<JsonElement> found = [document.RootElement];
        int i = path.StartsWith('$') ? 1 : 0;
        while (i < path.Length && found.Count > 0)
        {
            bool deep = false;
            if (path[i] == '.')
            {
                i++;
                if (i < path.Length && path[i] == '.')
                {
                    deep = true;
                    i++;
                }
                if (i >= path.Length) break;
            }
            string key;
            bool bracket = path[i] == '[';
            if (bracket)
            {
                int close = path.IndexOf(']', i + 1);
                if (i + 1 < path.Length && path[i + 1] is '\'' or '"')
                {
                    int quote = path.IndexOf(path[i + 1], i + 2);
                    close = quote < 0 ? -1 : path.IndexOf(']', quote);
                    if (close < 0) return "";
                    key = path[(i + 2)..quote];
                    bracket = false;  // a name, not a number
                }
                else
                {
                    if (close < 0) return "";
                    key = path[(i + 1)..close].Trim();
                }
                i = close + 1;
            }
            else
            {
                int stop = i;
                while (stop < path.Length && path[stop] is not ('.' or '[')) stop++;
                key = path[i..stop];
                i = stop;
            }

            var next = new List<JsonElement>();
            foreach (JsonElement element in deep ? found.SelectMany(Descendants).ToList() : found)
            {
                if (key == "*")
                {
                    if (element.ValueKind == JsonValueKind.Array) next.AddRange(element.EnumerateArray());
                    else if (element.ValueKind == JsonValueKind.Object) next.AddRange(element.EnumerateObject().Select(p => p.Value));
                }
                else if (element.ValueKind == JsonValueKind.Array && bracket && int.TryParse(key, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int index))
                {
                    int length = element.GetArrayLength();
                    if (index < 0) index += length;
                    if (index >= 0 && index < length) next.Add(element[index]);
                }
                else if (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out JsonElement value)) next.Add(value);
            }
            found = next;
        }
        if (found.Count == 0) return "";
        JsonElement result = found[0];
        return result.ValueKind switch
        {
            JsonValueKind.String => result.GetString()!,
            JsonValueKind.Null or JsonValueKind.Undefined => "",
            _ => result.GetRawText(),
        };
    }

    private static IEnumerable<JsonElement> Descendants(JsonElement element)
    {
        yield return element;
        IEnumerable<JsonElement> children = element.ValueKind == JsonValueKind.Array ? element.EnumerateArray()
            : element.ValueKind == JsonValueKind.Object ? element.EnumerateObject().Select(p => p.Value) : [];
        foreach (var child in children)
            foreach (var found in Descendants(child)) yield return found;
    }

    // ------------------------------------------------------------------ % codes (parameters, headers, arguments, data)

    private static readonly Regex Codes = new(@"\\.|%(unix|guid|mon|yy|mo|ms|mi|pm|wy|rn|ra|rx|un|cn|y|d|h|s)(\{(\d{1,3})\})?");

    /// <summary>Date, time and random values as in ShareX. With \ in front a character stays as it is.</summary>
    public static string ExpandCodes(string text)
    {
        if (!text.Contains('%')) return text;
        DateTime now = DateTime.Now;
        static string Pick(string alphabet, int count) => new(Enumerable.Range(0, Math.Max(1, count)).Select(_ => alphabet[Random.Shared.Next(alphabet.Length)]).ToArray());
        return Codes.Replace(text, m =>
        {
            if (!m.Groups[1].Success) return m.Value;
            int count = m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 1;
            string rest = m.Groups[2].Value;
            return m.Groups[1].Value switch
            {
                "y" => now.ToString("yyyy", CultureInfo.InvariantCulture) + rest,
                "yy" => now.ToString("yy", CultureInfo.InvariantCulture) + rest,
                "mo" => now.ToString("MM", CultureInfo.InvariantCulture) + rest,
                "mon" => now.ToString("MMMM", CultureInfo.CurrentCulture) + rest,
                "d" => now.ToString("dd", CultureInfo.InvariantCulture) + rest,
                "h" => now.ToString("HH", CultureInfo.InvariantCulture) + rest,
                "mi" => now.ToString("mm", CultureInfo.InvariantCulture) + rest,
                "s" => now.ToString("ss", CultureInfo.InvariantCulture) + rest,
                "ms" => now.ToString("fff", CultureInfo.InvariantCulture) + rest,
                "pm" => (now.Hour >= 12 ? "PM" : "AM") + rest,
                "wy" => ISOWeek.GetWeekOfYear(now).ToString("00", CultureInfo.InvariantCulture) + rest,
                "unix" => DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture) + rest,
                "guid" => Guid.NewGuid().ToString() + rest,
                "un" => Environment.UserName + rest,
                "cn" => Environment.MachineName + rest,
                "rn" => Pick("0123456789", count),
                "ra" => Pick("0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz", count),
                "rx" => Pick("0123456789abcdef", count),
                _ => m.Value,
            };
        });
    }

    /// <summary>Data: only {input} and {filename}, escaped for JSON or XML depending on content. All other braces stay.</summary>
    public string Fill(string data, UploaderBody body)
    {
        string Encode(string value) => body switch
        {
            UploaderBody.JSON => JsonEncodedText.Encode(value, JavaScriptEncoder.UnsafeRelaxedJsonEscaping).ToString(),
            UploaderBody.XML => System.Security.SecurityElement.Escape(value) ?? "",
            _ => value,
        };
        return Regex.Replace(ExpandCodes(data), @"\{(input|filename)\}", m => Encode(m.Groups[1].Value.Equals("input", StringComparison.OrdinalIgnoreCase) ? Input : FileName), RegexOptions.IgnoreCase);
    }
}
