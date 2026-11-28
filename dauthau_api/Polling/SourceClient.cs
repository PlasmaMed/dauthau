using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace DauThau;

public sealed class SourceClient(IConfiguration config, IWebHostEnvironment environment, IHttpClientFactory clients,
    ILogger<SourceClient>? logger = null)
{
    const int MaxFeedBytes = 10 * 1024 * 1024;
    readonly EgpMail mail = new(config, clients);
    public string Mode => config["Source:Mode"] ?? "Disabled";
    string DemoDirectory => Path.Combine(environment.ContentRootPath, "Demo");

    public async Task<SourceBatch> Fetch(CancellationToken ct)
    {
        var items = new List<IncomingTender>();
        var errors = new List<SourceError>();
        if (Mode == "Disabled") return new(items, errors, null);
        try
        {
            if (Mode == "Demo")
            {
                Parse(await File.ReadAllTextAsync(Path.Combine(DemoDirectory, "feed.json"), ct), null, items, errors);
                return new(items, errors, null);
            }

            if (Mode is "EgpJsonFile" or "EgpUnifiedFile")
            {
                var bytes = await ReadExport(ct);
                if (Mode == "EgpUnifiedFile")
                    EgpUnified.Read(bytes, value => Allowed(value, null),
                        !string.IsNullOrWhiteSpace(config["Source:AttachmentDirectory"]),
                        config.GetValue("Source:AcceptPartialDetails", false), items, errors, ct);
                else
                    Parse(Encoding.UTF8.GetString(bytes), Allowed("https://muasamcong.mof.gov.vn/", null),
                        items, errors, expectedPageNumber: 0);
                return new(items, errors, null);
            }

            if (Mode == "EgpCsv")
            {
                var exportPath = config["Source:ExportPath"];
                if (string.IsNullOrWhiteSpace(exportPath)) throw new InvalidOperationException("Cần cấu hình Source:ExportPath.");
                EgpCsv.Read(Path.GetFullPath(exportPath, environment.ContentRootPath), items, errors, ct);
                return new(items, errors, null);
            }

            if (Mode == "EgpEml")
            {
                var sample = config["Source:Mail:SamplePath"];
                if (string.IsNullOrWhiteSpace(sample)) throw new InvalidOperationException("Cần cấu hình Source:Mail:SamplePath.");
                await mail.ReadSample(Path.GetFullPath(sample, environment.ContentRootPath), items, errors, ct);
                return new(items, errors, null);
            }

            if (Mode == "EgpMail")
            {
                await mail.ReadMailbox(items, errors, ct);
                return new(items, errors, null);
            }

            if (Mode is "DauThauInfo" or "DauThauInfoSample")
            {
                var sample = Mode == "DauThauInfoSample" ? Path.Combine(DemoDirectory, "dauthau-info-api.json") : null;
                var provider = new DauThauInfo(config);
                await provider.Read(sample, (createRequest, token) => Download(createRequest, MaxFeedBytes, token), items, errors, ct);
                return new(items, errors, null);
            }

            if (Mode != "HttpJson") throw new InvalidOperationException("Source:Mode phải là Demo, Disabled, EgpJsonFile, EgpUnifiedFile, EgpCsv, EgpEml, EgpMail, DauThauInfo, DauThauInfoSample hoặc HttpJson.");
            var url = Allowed(config["Source:Endpoint"], null);
            var method = config["Source:Method"] switch
            {
                "POST" => HttpMethod.Post,
                "GET" or null => HttpMethod.Get,
                _ => throw new InvalidOperationException("Source:Method chỉ hỗ trợ GET và POST.")
            };
            var maxPages = Math.Clamp(config.GetValue("Source:MaxPages", 20), 1, 100);
            if (config.GetSection("Source:NumberedPagination").Exists())
            {
                await FetchNumberedPages(url, method, maxPages, items, errors, ct);
                return new(items, errors, null);
            }

            var visited = new HashSet<Uri>();
            do
            {
                if (!visited.Add(url) || visited.Count > maxPages)
                    throw new InvalidDataException("Nguồn trả liên kết phân trang lặp hoặc vượt Source:MaxPages.");

                var pageNumber = visited.Count - 1;
                var raw = await Download(url, method, config["Source:Body"], MaxFeedBytes, ct, pageNumber);
                var previousCount = items.Count;
                url = Parse(Encoding.UTF8.GetString(raw), url, items, errors).Next;
                LogPage(pageNumber, items.Count - previousCount, url is null);
                method = HttpMethod.Get;
                if (url is not null) await Task.Delay(TimeSpan.FromSeconds(1), ct);
            } while (url is not null);

            return new(items, errors, null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return new(items, errors, ex);
        }
    }

    async Task FetchNumberedPages(Uri url, HttpMethod method, int maxPages, List<IncomingTender> items,
        List<SourceError> errors, CancellationToken ct)
    {
        const string marker = "{{pageNumber}}";
        var body = config["Source:Body"] ?? "";
        var markerIndex = body.IndexOf(marker, StringComparison.Ordinal);
        if (method != HttpMethod.Post || markerIndex < 0 || markerIndex != body.LastIndexOf(marker, StringComparison.Ordinal) ||
            !string.IsNullOrWhiteSpace(config["Source:NextPath"]) ||
            string.IsNullOrWhiteSpace(config["Source:NumberedPagination:CurrentPagePath"]) ||
            string.IsNullOrWhiteSpace(config["Source:NumberedPagination:LastPagePath"]))
            throw new InvalidDataException("Phân trang theo số cần POST, một biến {{pageNumber}}, và đường dẫn trang hiện tại/trang cuối.");

        using var firstBody = JsonDocument.Parse(body.Replace(marker, "0", StringComparison.Ordinal));
        for (var pageNumber = 0; pageNumber < maxPages; pageNumber++)
        {
            if (pageNumber > 0) await Task.Delay(TimeSpan.FromSeconds(1), ct);
            var request = body.Replace(marker, pageNumber.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
            var raw = await Download(url, method, request, MaxFeedBytes, ct, pageNumber);
            var previousCount = items.Count;
            var last = Parse(Encoding.UTF8.GetString(raw), url, items, errors, pageNumber).Last;
            LogPage(pageNumber, items.Count - previousCount, last);
            if (last) return;
        }

        throw new InvalidDataException("Nguồn còn trang kết quả sau giới hạn Source:MaxPages.");
    }

    void LogPage(int pageNumber, int accepted, bool last) =>
        logger?.LogInformation("Trang nguồn {PageNumber} đọc được {AcceptedCount} bản ghi, {PaginationStatus}.",
            pageNumber, accepted, last ? "kết thúc phân trang" : "còn trang tiếp theo");

    (Uri? Next, bool Last) Parse(string raw, Uri? url, List<IncomingTender> items, List<SourceError> errors,
        int? expectedPageNumber = null)
    {
        try
        {
            using var page = JsonDocument.Parse(raw);
            var root = page.RootElement;
            var last = false;
            if (expectedPageNumber is int expected)
            {
                var current = At(root, config["Source:NumberedPagination:CurrentPagePath"]);
                var lastPage = At(root, config["Source:NumberedPagination:LastPagePath"]);
                if (current.ValueKind != JsonValueKind.Number || !current.TryGetInt32(out var number) || number != expected ||
                    lastPage.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException($"Nguồn trả số trang hoặc trạng thái trang cuối không hợp lệ ở trang {expected}.");
                last = lastPage.GetBoolean();
            }

            var rows = At(root, url is null ? "" : config["Source:ItemsPath"]);
            if (rows.ValueKind != JsonValueKind.Array) throw new InvalidDataException("Không tìm thấy mảng gói thầu.");
            foreach (var row in rows.EnumerateArray())
            {
                try
                {
                    var tender = ParseTender(row, url);
                    items.Add(new(tender, row.GetRawText()));
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException or ArgumentException)
                {
                    errors.Add(new(row.GetRawText(), ex.Message, true));
                }
            }

            var nextPath = config["Source:NextPath"];
            var next = url is null || string.IsNullOrWhiteSpace(nextPath) ? null : Text(At(root, nextPath));
            return (string.IsNullOrWhiteSpace(next) ? null : Allowed(next, url), last);
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            errors.Add(new(raw, ex.Message));
            throw;
        }
    }

    Tender ParseTender(JsonElement row, Uri? url)
    {
        JsonElement Field(string field)
        {
            var path = url is null ? field : config["Source:Fields:" + field];
            return string.IsNullOrWhiteSpace(path) ? default : At(row, path);
        }

        string Get(string field) => Text(Field(field))?.Trim() ?? "";
        if (url is not null && config["Source:ExpectedItemType"] is { Length: > 0 } expectedType && Get("type") != expectedType)
            throw new InvalidDataException($"Loại bản ghi không khớp cấu hình nguồn ({expectedType}).");

        var defaultOffsetMinutes = url is null ? null : config.GetValue<int?>("Source:DefaultUtcOffsetMinutes");
        DateTimeOffset? Date(string field)
        {
            var value = Get(field);
            if (value.Length == 0) return null;
            if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var date))
                throw new InvalidDataException($"Ngày không hợp lệ ở trường {field}.");
            if (defaultOffsetMinutes is int minutes &&
                DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var localTime) &&
                localTime.Kind == DateTimeKind.Unspecified)
                return new DateTimeOffset(localTime, TimeSpan.FromMinutes(minutes));
            return date;
        }

        var externalId = Get("externalId").ToUpperInvariant();
        var title = Get("title");
        if (externalId.Length is 0 or > 200 || title.Length == 0)
            throw new InvalidDataException("Gói thầu phải có mã ổn định (tối đa 200 ký tự) và tiêu đề.");

        var files = new List<Attachment>();
        var attachments = Field("attachments");
        if (attachments.ValueKind is not (JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Array))
            throw new InvalidDataException("Trường tệp đính kèm phải là một mảng.");
        if (attachments.ValueKind == JsonValueKind.Array)
        {
            var namePath = url is null ? "name" : config["Source:Fields:attachmentName"] ?? "name";
            var urlPath = url is null ? "url" : config["Source:Fields:attachmentUrl"] ?? "url";
            foreach (var file in attachments.EnumerateArray())
            {
                var name = Text(At(file, namePath))?.Trim();
                var fileUrl = Text(At(file, urlPath))?.Trim();
                if (string.IsNullOrWhiteSpace(fileUrl)) throw new InvalidDataException("Tệp đính kèm thiếu URL.");
                name = string.IsNullOrWhiteSpace(name) ? "Hồ sơ.pdf" : name;
                files.Add(new(name, url is null ? fileUrl : Allowed(fileUrl, url).AbsoluteUri));
            }
        }

        var detail = Get("detailUrl");
        string? detailUrl = detail.Length == 0 ? null :
            url is not null ? Allowed(detail, url).AbsoluteUri :
            Uri.TryCreate(detail, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps ? uri.AbsoluteUri : null;
        var version = Get("version");
        if (version.Length > 200) throw new InvalidDataException("Mã phiên bản dài quá 200 ký tự.");
        var quotationNumber = Get("quotationRequestNumber");
        if (url is not null && quotationNumber.Length > 0 && version.Length > 0 &&
            config.GetValue<bool>("Source:AppendVersionToQuotationRequestNumber"))
            quotationNumber = $"{quotationNumber}-{version}";

        var tender = new Tender(externalId, version, title, Get("buyer"), Get("scope"), Get("description"),
            Date("publishedAt"), Date("closesAt"), detailUrl,
            files.DistinctBy(f => f.Url).OrderBy(f => f.Url, StringComparer.Ordinal).ToArray(),
            Get("noticeNumber"), Get("investor"), Get("bidPrice"), Get("projectName"), Get("location"), Get("currency"),
            Get("planNumber"), quotationNumber, Get("planBudget"));
        return tender.Version.Length > 0 ? tender : tender with
        {
            Version = VersionHash(tender)
        };
    }

    internal static string VersionHash(Tender tender)
    {
        // Preserve the existing key for sources that do not provide the optional metadata.
        var payload = new Dictionary<string, object?>
        {
            ["externalId"] = tender.ExternalId, ["version"] = tender.Version, ["title"] = tender.Title,
            ["buyer"] = tender.Buyer, ["scope"] = tender.Scope, ["description"] = tender.Description,
            ["publishedAt"] = tender.PublishedAt, ["closesAt"] = tender.ClosesAt, ["detailUrl"] = tender.DetailUrl,
            ["attachments"] = tender.Attachments
        };
        foreach (var (key, value) in new (string, string?)[]
        {
            ("noticeNumber", tender.NoticeNumber), ("investor", tender.Investor), ("bidPrice", tender.BidPrice),
            ("projectName", tender.ProjectName), ("location", tender.Location), ("currency", tender.Currency),
            ("planNumber", tender.PlanNumber), ("quotationRequestNumber", tender.QuotationRequestNumber), ("planBudget", tender.PlanBudget)
        })
            if (!string.IsNullOrEmpty(value)) payload[key] = value;
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Json.Write(payload))));
    }

    async Task<byte[]> ReadExport(CancellationToken ct)
    {
        var exportPath = config["Source:ExportPath"];
        if (string.IsNullOrWhiteSpace(exportPath)) throw new InvalidOperationException("Cần cấu hình Source:ExportPath.");
        var path = Path.GetFullPath(exportPath, environment.ContentRootPath);
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var maxAgeMinutes = Math.Clamp(config.GetValue("Source:ExportMaxAgeMinutes", 15), 1, 1440);
        if (DateTime.UtcNow - File.GetLastWriteTimeUtc(input.SafeFileHandle) > TimeSpan.FromMinutes(maxAgeMinutes))
            throw new InvalidDataException("Tệp kết quả e-GP đã quá thời hạn cho phép.");
        if (input.Length > MaxFeedBytes) throw new InvalidDataException("Tệp kết quả e-GP vượt giới hạn dung lượng.");
        var bytes = new byte[(int)input.Length];
        await input.ReadExactlyAsync(bytes, ct);
        return bytes;
    }

    public async Task<byte[]> AttachmentBytes(Attachment attachment, int maxBytes, CancellationToken ct)
    {
        if (Mode == "EgpUnifiedFile" && EgpUnified.IsLocalPdf(attachment.Url) &&
            config["Source:AttachmentDirectory"] is { Length: > 0 } attachmentDirectory)
        {
            var root = Path.GetFullPath(attachmentDirectory, environment.ContentRootPath);
            var path = Path.Combine(root, attachment.Url);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Hồ sơ PDF trong thư mục nguồn phải là tệp thông thường.");
            await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (input.Length > maxBytes) throw new InvalidDataException("Tệp PDF vượt giới hạn dung lượng.");
            var bytes = new byte[(int)input.Length];
            await input.ReadExactlyAsync(bytes, ct);
            return bytes;
        }

        if (Mode != "Demo")
        {
            await Task.Delay(TimeSpan.FromMilliseconds(350), ct);
            return await Download(Allowed(attachment.Url, null), HttpMethod.Get, null, maxBytes, ct);
        }

        if (Path.GetFileName(attachment.Url) != attachment.Url || !attachment.Url.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Tên tệp demo không hợp lệ.");
        var file = new FileInfo(Path.Combine(DemoDirectory, attachment.Url));
        if (file.Length > maxBytes) throw new InvalidDataException("Tệp PDF vượt giới hạn dung lượng.");
        return await File.ReadAllBytesAsync(file.FullName, ct);
    }

    Uri Allowed(string? value, Uri? baseUrl)
    {
        Uri? uri;
        var valid = baseUrl is null ? Uri.TryCreate(value, UriKind.Absolute, out uri) : Uri.TryCreate(baseUrl, value, out uri);
        var hosts = config.GetSection("Source:AllowedHosts").Get<string[]>() ?? [];
        if (!valid || uri is null || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || !hosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase))
            throw new InvalidDataException("URL nguồn hoặc tệp nằm ngoài danh sách HTTPS được cấu hình.");
        return uri;
    }

    Task<byte[]> Download(Uri uri, HttpMethod method, string? body, int limit, CancellationToken ct, int? pageNumber = null) =>
        Download(() =>
        {
            var request = new HttpRequestMessage(method, uri);
            if (method == HttpMethod.Post && !string.IsNullOrWhiteSpace(body))
                request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            if (uri.Host.Equals(config["Source:BearerHost"], StringComparison.OrdinalIgnoreCase) &&
                config["Source:BearerToken"] is { Length: > 0 } secret)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", secret);
            return request;
        }, limit, ct, pageNumber);

    async Task<byte[]> Download(Func<HttpRequestMessage> createRequest, int limit, CancellationToken ct, int? pageNumber = null)
    {
        using var client = clients.CreateClient("source");
        for (var attempt = 0; ; attempt++)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(30));
            var token = timeout.Token;
            TimeSpan pause = TimeSpan.FromSeconds(1 << attempt) + TimeSpan.FromMilliseconds(Random.Shared.Next(250));
            try
            {
                using var request = createRequest();
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
                if (pageNumber is int page)
                    logger?.LogInformation("HTTP {HttpStatus} từ nguồn trang {PageNumber}, lần gọi {Attempt}.",
                        (int)response.StatusCode, page, attempt + 1);
                if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
                    throw new HttpRequestException($"Nguồn từ chối quyền truy cập (HTTP {(int)response.StatusCode}).",
                        null, response.StatusCode);
                if (response.Headers.RetryAfter is { } retryAfter)
                {
                    var requested = retryAfter.Delta ?? retryAfter.Date - DateTimeOffset.UtcNow;
                    if (requested is { } delay && delay > pause) pause = delay;
                }
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > limit) throw new InvalidDataException("Phản hồi vượt giới hạn dung lượng.");
                await using var input = await response.Content.ReadAsStreamAsync(token);
                using var output = new MemoryStream();
                var buffer = new byte[32 * 1024];
                int n;
                while ((n = await input.ReadAsync(buffer, token)) > 0)
                {
                    if (output.Length + n > limit) throw new InvalidDataException("Phản hồi vượt giới hạn dung lượng.");
                    output.Write(buffer, 0, n);
                }
                return output.ToArray();
            }
            catch (HttpRequestException ex) when (attempt < 3 && !ct.IsCancellationRequested && Transient(ex.StatusCode)) { }
            catch (IOException) when (attempt < 3 && !ct.IsCancellationRequested) { }
            catch (OperationCanceledException) when (attempt < 3 && !ct.IsCancellationRequested) { }
            await Task.Delay(pause, ct);
        }
    }

    static bool Transient(HttpStatusCode? code) => code is null or HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests || (int?)code >= 500;
    static string? Text(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number => value.GetRawText(),
        _ => null
    };
    static JsonElement At(JsonElement root, string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return root;
        foreach (var part in path.Split('.'))
        {
            if (root.ValueKind == JsonValueKind.Object && root.TryGetProperty(part, out var property))
                root = property;
            else if (root.ValueKind == JsonValueKind.Array &&
                int.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < root.GetArrayLength())
                root = root[index];
            else
                return default;
        }
        return root;
    }
}
