// Executes the request of a custom uploader.
// Based on ShareX, Copyright (c) 2007-2026 ShareX Team, GPL v3 (CustomUploaderItem.cs, CustomFileUploader.cs)
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;

namespace WrenClip.Settings;

/// <summary>What gets uploaded: a file, an image from memory or text.</summary>
internal sealed class UploadSource
{
    public required string FileName { get; init; }
    public required long Length { get; init; }
    public required Func<Stream> Open { get; init; }
    public string ContentType { get; init; } = "application/octet-stream";
    public string? Text { get; init; }  // for text only: the value for {input}

    public static UploadSource FromBytes(string fileName, byte[] bytes, string? text = null) => new()
    {
        FileName = fileName, Length = bytes.LongLength, Open = () => new MemoryStream(bytes, false), ContentType = TypeOf(fileName), Text = text,
    };

    public static UploadSource FromText(string text) => FromBytes("text.txt", Encoding.UTF8.GetBytes(text), text);

    public static UploadSource FromFile(string path)
    {
        var info = new FileInfo(path);
        return new UploadSource
        {
            FileName = info.Name, Length = info.Length, ContentType = TypeOf(info.Name),
            Open = () => new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 1 << 16, true),
        };
    }

    public static string TypeOf(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".png" => "image/png", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".bmp" => "image/bmp", ".webp" => "image/webp",
        ".mp4" => "video/mp4", ".mkv" => "video/x-matroska", ".webm" => "video/webm", ".mp3" => "audio/mpeg", ".wav" => "audio/wav",
        ".txt" or ".log" => "text/plain", ".json" => "application/json", ".pdf" => "application/pdf", ".zip" => "application/zip",
        _ => "application/octet-stream",
    };
}

internal sealed class UploadResult
{
    public string Url = "";
    public string ThumbnailUrl = "";
    public string DeletionUrl = "";
    public string Response = "";  // secrets masked
    public int Status;
}

internal static class CustomUploader
{
    private const int MaxResponse = 4 << 20, MaxRedirects = 10;

    /// <summary>This long nothing may move (neither sending nor response). Tests set it shorter.</summary>
    internal static TimeSpan IdleTimeout = TimeSpan.FromSeconds(100);

    private static readonly Lazy<HttpClient> Client = new(() => new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,  // follow ourselves: otherwise X-API-KEY and the like would travel along to other machines
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(20),
        AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    }) { Timeout = Timeout.InfiniteTimeSpan });

    private sealed class Request
    {
        public required Uri Url;
        public required HttpMethod Method;
        public List<KeyValuePair<string, string>> Headers = [];
        public List<(byte[]? Bytes, UploadSource? File)>? Body;
        public string? ContentType;
        public bool BodyHasSecrets;
    }

    /// <summary>
    /// Uploads and evaluates the response. Throws UploadException (ready-made message without secrets) or
    /// OperationCanceledException on cancel. Call from the UI thread if the uploader contains prompts.
    /// </summary>
    public static async Task<UploadResult> UploadAsync(UploaderItem item, UploadSource source, IUploadPrompts? prompts,
                                                      IProgress<double>? progress, CancellationToken ct)
    {
        var secrets = new List<string>();
        var syntax = new UploaderSyntax { FileName = source.FileName, Input = source.Text ?? "", Prompts = prompts };
        string host = item.Host;
        try
        {
            Request request = Build(item, source, syntax, secrets);
            host = request.Url.Host;
            DebugLog.Write("UPLOAD", $"Upload started: {request.Method} to {host}, body {item.Body}, {source.Length} bytes");

            using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var (status, response) = await SendAsync(request, progress, idle, ct);
            DebugLog.Write("UPLOAD", $"Upload answered: HTTP {status}, {response.Text.Length} characters");

            syntax.Response = response;
            var result = new UploadResult { Status = status, Response = Redact(response.Text, secrets) };
            if (status is < 200 or > 299) throw Failed(item, syntax, host, status, result.Response, secrets);
            try
            {
                result.Url = item.URL.Length > 0 ? syntax.Parse(item.URL).Trim() : response.Text.Trim();
                result.ThumbnailUrl = syntax.Parse(item.ThumbnailURL).Trim();
                result.DeletionUrl = syntax.Parse(item.DeletionURL).Trim();
            }
            catch (Exception e) when (e is JsonException or XmlException or System.Xml.XPath.XPathException or ArgumentException or RegexMatchTimeoutException)
            {
                throw new UploadException(L.F("Die Antwort von {0} lässt sich nicht auswerten. Prüfe die Felder „URL“ des Uploaders.", host)) { Status = status, Response = result.Response };
            }
            bool outputOnly = item.URL.Contains("{outputbox", StringComparison.OrdinalIgnoreCase);
            if (result.Url.Length > 2048 || result.Url.Any(char.IsWhiteSpace) || result.Url.Length == 0 && !outputOnly ||
                // without a template the response itself has to look like a link, not like a web page or data
                item.URL.Length == 0 && !Regex.IsMatch(result.Url, @"^(https?://)?[^<>""{}\s/]+\.[^<>""{}\s]+$|^https?://[^<>""{}\s]+$", RegexOptions.IgnoreCase))
                throw new UploadException(L.F("Die Antwort von {0} enthält keinen Link. Prüfe das Feld „URL“ des Uploaders.", host)) { Status = status, Response = result.Response };
            return result;
        }
        catch (UploadException e)
        {
            DebugLog.Write("UPLOAD", "Upload failed: " + Lang.ForLog(e.Message.Split('\n')[0]));
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            DebugLog.Write("UPLOAD", "Upload cancelled");
            throw;
        }
        catch (OperationCanceledException e) when (e.InnerException is TimeoutException || e is TaskCanceledException)
        {
            DebugLog.Write("UPLOAD", "Upload failed: timeout");
            throw new UploadException(L.F("{0} antwortet nicht (Zeitlimit überschritten).", host));
        }
        catch (HttpRequestException e)
        {
            string reason = e.InnerException is AuthenticationException ? L.T("Die verschlüsselte Verbindung ließ sich nicht aufbauen (Zertifikat).")
                : (e.InnerException as SocketException)?.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData ? L.T("Die Adresse wurde nicht gefunden.")
                : L.T("Prüfe deine Internetverbindung.");
            DebugLog.Write("UPLOAD", $"Upload failed: {e.HttpRequestError}, {Redact(e.InnerException?.GetType().Name ?? "", secrets)}");
            throw new UploadException(L.F("Keine Verbindung zu {0}. {1}", host, reason));
        }
        catch (IOException)
        {
            DebugLog.Write("UPLOAD", "Upload failed: connection or file error");
            throw new UploadException(L.F("Die Übertragung an {0} ist abgebrochen.", host));
        }
        catch (Exception e) when (e is UnauthorizedAccessException or InvalidOperationException or FormatException or ArgumentException or RegexMatchTimeoutException or JsonException or XmlException or System.Xml.XPath.XPathException)
        {
            DebugLog.Write("UPLOAD", "Upload failed: " + e.GetType().Name);
            throw new UploadException(L.T("Die Anfrage des Uploaders ließ sich nicht erstellen. Prüfe seine Felder."));
        }
    }

    // ------------------------------------------------------------------ Building the request

    private static Request Build(UploaderItem item, UploadSource source, UploaderSyntax syntax, List<string> secrets)
    {
        string Value(string raw) => syntax.Parse(UploaderSyntax.ExpandCodes(raw));
        void Secret(string value)
        {
            if (value.Length >= 4) secrets.Add(value);
            foreach (string part in value.Split(' '))
                if (part.Length >= 8 && part != value) secrets.Add(part);
        }

        syntax.UrlEncode = true;
        string url = syntax.Parse(item.RequestURL).Trim();
        syntax.UrlEncode = false;
        if (url.Length > 0 && !url.Contains("://")) url = "https://" + url;

        var query = new StringBuilder();
        foreach (var (name, raw) in item.Parameters)
        {
            string value = Value(raw);
            Secret(value);
            Secret(Uri.EscapeDataString(value));
            query.Append(query.Length > 0 ? "&" : "").Append(Uri.EscapeDataString(name)).Append('=').Append(Uri.EscapeDataString(value));
        }
        if (query.Length > 0) url += (url.Contains('?') ? "&" : "?") + query;
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? target) || target.Scheme != Uri.UriSchemeHttp && target.Scheme != Uri.UriSchemeHttps)
            throw new UploadException(L.T("Die Anfrage-URL des Uploaders ist keine gültige http- oder https-Adresse."));

        var request = new Request { Url = target, Method = new HttpMethod(item.Method) };
        foreach (var (name, raw) in item.Headers)
        {
            string value = Value(raw);
            if (name.Trim().Length == 0) continue;
            if (value.AsSpan().IndexOfAny('\r', '\n', '\0') >= 0 || name.AsSpan().IndexOfAny("\r\n\0: ") >= 0 || value.Any(c => c > 255))
                throw new UploadException(L.F("Der Header „{0}“ enthält Zeichen, die nicht gesendet werden können.", name.Trim()));
            if (!name.Equals("Accept", StringComparison.OrdinalIgnoreCase) && !name.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) && !name.Equals("User-Agent", StringComparison.OrdinalIgnoreCase))
                Secret(value);
            request.Headers.Add(new(name.Trim(), value));
        }

        var arguments = new List<KeyValuePair<string, string>>();
        if (item.Body is UploaderBody.MultipartFormData or UploaderBody.FormURLEncoded)
            foreach (var (name, raw) in item.Arguments)
            {
                string value = Value(raw);
                if (value != source.Text) Secret(value);
                arguments.Add(new(name, value));
            }

        bool isText = source.Text != null;
        if (!isText && item.Body is not (UploaderBody.MultipartFormData or UploaderBody.Binary))
            throw new UploadException(L.T("Für Bilder und Dateien braucht der Uploader als Inhalt „MultipartFormData“ oder „Binary“."));

        switch (item.Body)
        {
            case UploaderBody.MultipartFormData:
            {
                if (item.FileFormName.Length == 0) throw new UploadException(L.T("Dem Uploader fehlt der Feldname der Datei (FileFormName)."));
                string boundary = "----WrenClip" + Guid.NewGuid().ToString("N");
                static string Quote(string s) => s.Replace("\r", "%0D").Replace("\n", "%0A").Replace("\"", "%22");
                var head = new StringBuilder();
                foreach (var (name, value) in arguments)
                    head.Append($"--{boundary}\r\nContent-Disposition: form-data; name=\"{Quote(name)}\"\r\n\r\n{value}\r\n");
                head.Append($"--{boundary}\r\nContent-Disposition: form-data; name=\"{Quote(item.FileFormName)}\"; filename=\"{Quote(source.FileName)}\"\r\nContent-Type: {source.ContentType}\r\n\r\n");
                request.Body = [(Encoding.UTF8.GetBytes(head.ToString()), null), (null, source), (Encoding.UTF8.GetBytes($"\r\n--{boundary}--\r\n"), null)];
                request.ContentType = "multipart/form-data; boundary=" + boundary;
                request.BodyHasSecrets = arguments.Count > 0;
                break;
            }
            case UploaderBody.Binary:
                request.Body = [(null, source)];
                request.ContentType = "application/octet-stream";
                break;
            case UploaderBody.FormURLEncoded:
                request.Body = [(Encoding.UTF8.GetBytes(string.Join("&", arguments.Select(a => Uri.EscapeDataString(a.Key) + "=" + Uri.EscapeDataString(a.Value)))), null)];
                request.ContentType = "application/x-www-form-urlencoded";
                request.BodyHasSecrets = arguments.Count > 0;
                foreach (var (_, value) in arguments) Secret(Uri.EscapeDataString(value));
                break;
            case UploaderBody.JSON:
            case UploaderBody.XML:
                request.Body = [(Encoding.UTF8.GetBytes(syntax.Fill(item.Data, item.Body)), null)];
                request.ContentType = item.Body == UploaderBody.JSON ? "application/json" : "application/xml";
                request.BodyHasSecrets = item.Data.Length > 0;
                break;
        }
        return request;
    }

    // ------------------------------------------------------------------ Sending, redirects

    /// <summary>Own exception: HttpClient reports an IOException from the content as a connection error.</summary>
    private static UploadException Unreadable() => new(L.T("Die Datei lässt sich nicht lesen. Vielleicht wurde sie inzwischen gelöscht, verschoben oder geändert."));

    private static Stream Read(Func<Stream> open)
    {
        try { return open(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw Unreadable(); }
    }

    private sealed class Content(List<(byte[]? Bytes, UploadSource? File)> parts, IProgress<double>? progress, CancellationTokenSource idle) : HttpContent
    {
        private long Total => parts.Sum(p => p.Bytes?.LongLength ?? p.File!.Length);

        protected override bool TryComputeLength(out long length)
        {
            length = Total;
            return true;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => SerializeToStreamAsync(stream, context, idle.Token);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken ct)
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, idle.Token);
            long total = Math.Max(1, Total), sent = 0;
            double shown = 0;
            var buffer = new byte[1 << 16];
            foreach (var (bytes, file) in parts)
            {
                await using Stream input = bytes != null ? new MemoryStream(bytes, false) : Read(() => file!.Open());
                long left = bytes?.LongLength ?? file!.Length;
                while (left > 0)
                {
                    int read;
                    try { read = await input.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, left)), stop.Token); }
                    catch (IOException) { throw Unreadable(); }
                    if (read == 0) throw Unreadable();  // truncated during the upload
                    await stream.WriteAsync(buffer.AsMemory(0, read), stop.Token);
                    left -= read;
                    sent += read;
                    idle.CancelAfter(IdleTimeout);
                    double fraction = (double)sent / total;
                    if (fraction - shown >= 0.005 || sent == total) progress?.Report(shown = fraction);
                }
            }
        }
    }

    private static async Task<(int, UploadResponse)> SendAsync(Request request, IProgress<double>? progress, CancellationTokenSource idle, CancellationToken ct)
    {
        Uri url = request.Url;
        HttpMethod method = request.Method;
        var headers = request.Headers;
        var body = request.Body;
        string? contentType = request.ContentType;

        for (int hop = 0; ; hop++)
        {
            using var message = new HttpRequestMessage(method, url);
            if (body != null)
            {
                message.Content = new Content(body, progress, idle);
                if (contentType != null) message.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
            }
            if (!headers.Any(h => h.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)))
                message.Headers.TryAddWithoutValidation("User-Agent", "WrenClip/" + (typeof(CustomUploader).Assembly.GetName().Version?.ToString(3) ?? "0"));
            foreach (var (name, value) in headers)
            {
                if (name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
                if (message.Headers.TryAddWithoutValidation(name, value)) continue;
                if (message.Content == null) continue;  // content headers without content
                message.Content.Headers.Remove(name);
                message.Content.Headers.TryAddWithoutValidation(name, value);
            }

            idle.CancelAfter(IdleTimeout);
            HttpResponseMessage reply;
            try
            {
                reply = await Client.Value.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, idle.Token);
            }
            catch (Exception e) when (e is HttpRequestException or IOException && idle.IsCancellationRequested)
            {
                ct.ThrowIfCancellationRequested();
                throw new TaskCanceledException("Idle timeout", new TimeoutException());
            }
            using (reply)
            {
                int status = (int)reply.StatusCode;
                if (status is 301 or 302 or 303 or 307 or 308 && reply.Headers.Location is { } location)
                {
                    if (hop >= MaxRedirects) throw new UploadException(L.F("{0} leitet immer weiter um.", url.Host));
                    Uri next = location.IsAbsoluteUri ? location : new Uri(url, location);
                    if (next.Scheme != Uri.UriSchemeHttp && next.Scheme != Uri.UriSchemeHttps || url.Scheme == Uri.UriSchemeHttps && next.Scheme != Uri.UriSchemeHttps)
                        throw new UploadException(L.F("{0} leitet auf eine unverschlüsselte oder ungültige Adresse um. Dorthin wird nichts gesendet.", url.Host)) { Status = status };
                    // same = same host and port; switching from http to https on the default ports counts as that
                    bool same = next.Host.Equals(url.Host, StringComparison.OrdinalIgnoreCase) &&
                        (next.Scheme == url.Scheme && next.Port == url.Port || url.Scheme == "http" && next.Scheme == "https" && url.IsDefaultPort && next.IsDefaultPort);
                    if (status is 307 or 308)
                    {
                        if (!same && request.BodyHasSecrets && body != null)
                            throw new UploadException(L.F("{0} leitet auf eine andere Adresse um ({1}). Damit keine Zugangsdaten dorthin gelangen, wurde abgebrochen. Trag die neue Adresse im Uploader ein.", url.Host, next.Authority)) { Status = status };
                    }
                    else
                    {
                        if (method != HttpMethod.Head) method = HttpMethod.Get;
                        body = null;
                        contentType = null;
                    }
                    if (!same) headers = headers.Where(h => h.Key.Equals("Accept", StringComparison.OrdinalIgnoreCase) || h.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)).ToList();
                    url = next;
                    continue;
                }

                var response = new UploadResponse { Url = url.AbsoluteUri };
                foreach (var (name, values) in reply.Headers.Concat(reply.Content.Headers)) response.Headers[name] = string.Join(", ", values);
                await using var stream = await reply.Content.ReadAsStreamAsync(idle.Token);
                using var collected = new MemoryStream();
                var buffer = new byte[1 << 14];
                int read;
                while ((read = await stream.ReadAsync(buffer, idle.Token)) > 0)
                {
                    if (collected.Length + read > MaxResponse) throw new UploadException(L.F("Die Antwort von {0} ist zu groß.", url.Host)) { Status = status };
                    collected.Write(buffer, 0, read);
                    idle.CancelAfter(IdleTimeout);
                }
                Encoding encoding = Encoding.UTF8;
                try
                {
                    if (reply.Content.Headers.ContentType?.CharSet is { Length: > 0 } charset) encoding = Encoding.GetEncoding(charset.Trim('"'));
                }
                catch (ArgumentException) { }  // unknown charset: UTF-8
                response.Text = encoding.GetString(collected.ToArray()).TrimStart('\uFEFF');
                return (status, response);
            }
        }
    }

    private static UploadException Failed(UploaderItem item, UploaderSyntax syntax, string host, int status, string shown, List<string> secrets)
    {
        string detail = "";
        try
        {
            syntax.Prompts = null;
            detail = syntax.Parse(item.ErrorMessage).Trim();
        }
        catch (Exception e) when (e is JsonException or XmlException or System.Xml.XPath.XPathException or ArgumentException or RegexMatchTimeoutException or UploadException) { }
        if (detail.Length == 0 && !shown.TrimStart().StartsWith('<')) detail = shown.Trim();
        detail = Redact(detail, secrets);
        if (detail.Length > 300) detail = detail[..300] + "…";
        string hint = status switch
        {
            401 or 403 => L.T("Die Anmeldung wurde abgelehnt. Prüfe den API-Schlüssel."),
            404 => L.T("Die Adresse gibt es dort nicht. Prüfe die Anfrage-URL."),
            413 => L.T("Die Datei ist dem Server zu groß."),
            429 => L.T("Zu viele Anfragen. Versuch es später noch einmal."),
            >= 500 => L.T("Der Fehler liegt beim Server."),
            _ => "",
        };
        string message = L.F("{0} meldet den Fehler {1}.", host, status);
        if (hint.Length > 0) message += " " + hint;
        if (detail.Length > 0) message += "\n" + detail;
        return new UploadException(message) { Status = status, Response = shown };
    }

    /// <summary>Servers like to echo keys in error messages: never show or log them.</summary>
    internal static string Redact(string text, IEnumerable<string> secrets)
    {
        foreach (string secret in secrets.Where(s => s.Length >= 4).OrderByDescending(s => s.Length))
            text = text.Replace(secret, "•••", StringComparison.Ordinal);
        return text;
    }
}
