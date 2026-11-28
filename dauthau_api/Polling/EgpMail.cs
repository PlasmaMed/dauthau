using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using MimeKit;

namespace DauThau;

internal sealed partial class EgpMail(IConfiguration config, IHttpClientFactory clients)
{
    const int MaxCsvBytes = 10 * 1024 * 1024;
    const int MaxMessageBytes = 16 * 1024 * 1024;
    const int MaxMessages = 25;
    readonly Dictionary<string, SourceBatch> cachedReports = new(StringComparer.Ordinal);

    public async Task ReadSample(string path, List<IncomingTender> items, List<SourceError> errors, CancellationToken ct)
    {
        var inbox = InboxSettings();
        await using var stream = File.OpenRead(path);
        if (stream.Length > MaxMessageBytes) throw new InvalidDataException("Tệp EML vượt giới hạn 16 MB.");
        using var message = await MimeMessage.LoadAsync(stream, ct);
        if (!Matches(Sender(message), message.Subject, inbox))
            throw new InvalidDataException("Người gửi hoặc tiêu đề EML không khớp bộ lọc bản tin.");

        using var client = clients.CreateClient("egp-mail");
        var batch = await ReadReport(message, client, inbox.LinkText, ct);
        items.AddRange(batch.Items);
        errors.AddRange(batch.Errors);
    }

    public async Task ReadMailbox(List<IncomingTender> items, List<SourceError> errors, CancellationToken ct)
    {
        var inbox = InboxSettings();
        var mailbox = Required("Mailbox");
        var folder = Required("FolderId");
        using var client = clients.CreateClient("egp-mail");
        var token = await GetToken(client, ct);
        var userUrl = "https://graph.microsoft.com/v1.0/users/" + Uri.EscapeDataString(mailbox);
        var since = DateTimeOffset.UtcNow.AddDays(-Math.Clamp(config.GetValue("Source:Mail:LookbackDays", 2), 1, 14));
        var filter = "receivedDateTime ge " + since.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        var url = $"{userUrl}/mailFolders/{Uri.EscapeDataString(folder)}/messages?$top={MaxMessages}&$select=id,from,subject&$filter={Uri.EscapeDataString(filter)}&$orderby=receivedDateTime%20desc";
        using var listing = await GetGraph(client, url, token, ct);
        using var body = await ReadLimited(listing, 1024 * 1024, ct);
        using var document = await JsonDocument.ParseAsync(body, cancellationToken: ct);
        var root = document.RootElement;
        if (!root.TryGetProperty("value", out var rows) || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > MaxMessages)
            throw new InvalidDataException("Microsoft Graph trả danh sách email không hợp lệ.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            if (!Matches(Text(row, "from", "emailAddress", "address"), Text(row, "subject"), inbox)) continue;
            var id = Text(row, "id");
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
            try
            {
                if (!cachedReports.TryGetValue(id, out var batch))
                {
                    using var result = await GetGraph(client, $"{userUrl}/messages/{Uri.EscapeDataString(id)}/$value", token, ct);
                    using var mime = await ReadLimited(result, MaxMessageBytes, ct);
                    using var message = await MimeMessage.LoadAsync(mime, ct);
                    if (!Matches(Sender(message), message.Subject, inbox))
                        throw new InvalidDataException("Bản MIME không khớp bộ lọc bản tin.");
                    batch = await ReadReport(message, client, inbox.LinkText, ct);
                    cachedReports[id] = batch;
                }
                items.AddRange(batch.Items);
                errors.AddRange(batch.Errors);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or InvalidDataException or FormatException or
                       HttpRequestException or OperationCanceledException or RegexMatchTimeoutException)
            {
                errors.Add(new("{}", ex is InvalidDataException ? ex.Message : "Không thể đọc bản tin hoặc tải danh sách e-GP."));
            }
        }
        foreach (var id in cachedReports.Keys.Where(id => !seen.Contains(id)).ToArray()) cachedReports.Remove(id);
        if (Text(root, "@odata.nextLink") is { Length: > 0 })
            throw new InvalidDataException("Thư mục bản tin có hơn 25 email trong khoảng đọc. Dùng thư mục thử riêng hoặc giảm khoảng đọc.");
    }

    async Task<SourceBatch> ReadReport(MimeMessage message, HttpClient client, string linkText, CancellationToken ct)
    {
        var items = new List<IncomingTender>();
        var errors = new List<SourceError>();
        var attachments = message.Attachments.OfType<MimePart>()
            .Where(part => part.ContentType.MimeType.Equals("text/csv", StringComparison.OrdinalIgnoreCase) || IsCsv(part.FileName)).ToArray();
        if (attachments.Length > 0)
        {
            foreach (var attachment in attachments)
            {
                using var csv = new MemoryStream();
                var content = attachment.Content ?? throw new InvalidDataException("Tệp CSV trong bản tin không có nội dung.");
                await content.DecodeToAsync(csv, ct);
                csv.Position = 0;
                EgpCsv.Read(csv, items, errors, ct, includeQuotations: false);
            }
            return new(items, errors, null);
        }

        var links = ReportAnchor().Matches(message.HtmlBody ?? "")
            .Where(match => WebUtility.HtmlDecode(HtmlTag().Replace(match.Groups["text"].Value, ""))
                .Trim().Normalize().Equals(linkText, StringComparison.OrdinalIgnoreCase))
            .Select(match => WebUtility.HtmlDecode(match.Groups["url"].Value)).Distinct(StringComparer.Ordinal).ToArray();
        if (links.Length != 1 || !Uri.TryCreate(links[0], UriKind.Absolute, out var uri) ||
            uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 || uri.IdnHost != "muasamcong.mof.gov.vn")
            throw new InvalidDataException("Không tìm thấy đúng một link tải báo cáo HTTPS trên Cổng Mua sắm công.");

        using var response = await client.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidDataException($"Tải danh sách e-GP thất bại (HTTP {(int)response.StatusCode}).");
        var contentType = response.Content.Headers.ContentType?.MediaType;
        var disposition = response.Content.Headers.ContentDisposition;
        if (!string.Equals(contentType, "text/csv", StringComparison.OrdinalIgnoreCase) && !IsCsv(disposition?.FileNameStar ?? disposition?.FileName))
            throw new InvalidDataException("Danh sách e-GP tải về chưa được nhận diện là CSV. Cần kiểm tra tệp thật.");
        using var downloaded = await ReadLimited(response, MaxCsvBytes, ct);
        EgpCsv.Read(downloaded, items, errors, ct, includeQuotations: false);
        return new(items, errors, null);
    }

    async Task<string> GetToken(HttpClient client, CancellationToken ct)
    {
        if (!Guid.TryParse(Required("TenantId"), out var tenant) || !Guid.TryParse(Required("ClientId"), out var app))
            throw new InvalidOperationException("TenantId hoặc ClientId của cấu hình nhận thư không hợp lệ.");
        using var data = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = app.ToString(), ["client_secret"] = Required("ClientSecret"),
            ["grant_type"] = "client_credentials", ["scope"] = "https://graph.microsoft.com/.default"
        });
        using var response = await client.PostAsync($"https://login.microsoftonline.com/{tenant}/oauth2/v2.0/token", data, ct);
        if (!response.IsSuccessStatusCode) throw new InvalidDataException($"Microsoft Entra từ chối cấp token đọc thư (HTTP {(int)response.StatusCode}).");
        using var body = await ReadLimited(response, 1024 * 1024, ct);
        using var json = await JsonDocument.ParseAsync(body, cancellationToken: ct);
        return Text(json.RootElement, "access_token") is { Length: > 0 } token ? token : throw new InvalidDataException("Microsoft Entra trả token không hợp lệ.");
    }

    static async Task<HttpResponseMessage> GetGraph(HttpClient client, string url, string token, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.TryAddWithoutValidation("Prefer", "IdType=\"ImmutableId\"");
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.IsSuccessStatusCode) return response;
        var status = (int)response.StatusCode;
        response.Dispose();
        throw new InvalidDataException($"Microsoft Graph từ chối đọc bản tin (HTTP {status}).");
    }

    static async Task<MemoryStream> ReadLimited(HttpResponseMessage response, int max, CancellationToken ct)
    {
        if (response.Content.Headers.ContentLength > max) throw new InvalidDataException("Phản hồi nhận bản tin vượt giới hạn dung lượng.");
        await using var input = await response.Content.ReadAsStreamAsync(ct);
        var output = new MemoryStream();
        try
        {
            var buffer = new byte[32 * 1024];
            int count;
            while ((count = await input.ReadAsync(buffer, ct)) > 0)
            {
                if (output.Length + count > max) throw new InvalidDataException("Phản hồi nhận bản tin vượt giới hạn dung lượng.");
                output.Write(buffer, 0, count);
            }
            output.Position = 0;
            return output;
        }
        catch { output.Dispose(); throw; }
    }

    (string Sender, string Subject, string LinkText) InboxSettings() => (Required("SenderAddress"), Required("SubjectPrefix").Normalize(),
        (config["Source:Mail:ReportLinkText"] ?? "Tại đây").Trim().Normalize());
    string Required(string key) => config[$"Source:Mail:{key}"]?.Trim() is { Length: > 0 } value ? value :
        throw new InvalidOperationException($"Cần cấu hình Source:Mail:{key}.");
    static bool Matches(string? from, string? subject, (string Sender, string Subject, string LinkText) inbox) =>
        string.Equals(from, inbox.Sender, StringComparison.OrdinalIgnoreCase) &&
        subject?.Normalize().StartsWith(inbox.Subject, StringComparison.OrdinalIgnoreCase) == true;
    static string? Sender(MimeMessage message) => message.From.Count == 1 && message.From[0] is MailboxAddress mailbox ? mailbox.Address : null;
    static bool IsCsv(string? name) => name?.Trim('"').EndsWith(".csv", StringComparison.OrdinalIgnoreCase) == true;
    static string? Text(JsonElement value, params string[] path)
    {
        foreach (var part in path)
            if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(part, out value)) return null;
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    [GeneratedRegex("<a\\b[^>]*?\\shref\\s*=\\s*(?<quote>['\"])(?<url>.*?)\\k<quote>[^>]*>(?<text>.*?)</a\\s*>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant, 1000)]
    private static partial Regex ReportAnchor();

    [GeneratedRegex("<[^>]+>", RegexOptions.CultureInvariant, 1000)]
    private static partial Regex HtmlTag();
}
