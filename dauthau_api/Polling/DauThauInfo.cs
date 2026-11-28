using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace DauThau;

internal sealed partial class DauThauInfo(IConfiguration config)
{
    static readonly Uri Endpoint = new("https://api.dauthau.asia/api.php");
    static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
    const string OldestPublishedDate = "2000-01-01T00:00:00+07:00";

    [GeneratedRegex(@"^(?<id>(?:IB|PL)?[0-9]{8,12})(?:-(?<version>[0-9]{2,}))?$", RegexOptions.CultureInvariant)]
    private static partial Regex NoticeCode();

    public async Task Read(string? samplePath,
        Func<Func<HttpRequestMessage>, CancellationToken, Task<byte[]>> download,
        List<IncomingTender> items, List<SourceError> errors, CancellationToken ct)
    {
        using var sample = samplePath is null ? null : JsonDocument.Parse(await File.ReadAllBytesAsync(samplePath, ct));
        var apiKey = config["Source:DauThauInfo:ApiKey"];
        var secret = config["Source:DauThauInfo:ApiSecret"];
        if (sample is null && (string.IsNullOrWhiteSpace(apiKey) || string.IsNullOrWhiteSpace(secret)))
            throw new InvalidOperationException("Cần cấu hình API key và API secret của DauThau.info.");

        var until = DateTimeOffset.UtcNow.ToOffset(VietnamOffset);
        var lookbackMinutes = Math.Clamp(config.GetValue("Source:DauThauInfo:LookbackMinutes", 30), 5, 10080);
        var from = Format(until.AddMinutes(-lookbackMinutes));
        var to = Format(until);
        var maxPages = Math.Clamp(config.GetValue("Source:MaxPages", 20), 1, 100);
        var failures = new List<string>();
        var requested = false;
        foreach (var (action, isPlan) in new[] { ("ListAllTbmt", false), ("ListAllKhlcnt", true) })
        {
            foreach (var changesOnly in sample is null ? new[] { false, true } : new[] { false })
            {
                try
                {
                    var pages = sample?.RootElement.GetProperty(action);
                    for (var page = 1; ; page++)
                    {
                        ct.ThrowIfCancellationRequested();
                        int lastPage;
                        if (pages is { } samplePages)
                        {
                            lastPage = ReadPage(samplePages[page - 1], action, isPlan, page, items, errors);
                            if (samplePages.GetArrayLength() != Math.Max(1, lastPage))
                                throw new InvalidDataException("Số trang trong mẫu khác total_pages.");
                        }
                        else
                        {
                            if (requested) await Task.Delay(TimeSpan.FromMilliseconds(1100), ct);
                            requested = true;
                            var raw = await download(() => Request(apiKey!, secret!, action, page, changesOnly, from, to), ct);
                            using var response = JsonDocument.Parse(raw);
                            lastPage = ReadPage(response.RootElement, action, isPlan, page, items, errors);
                        }
                        if (page >= lastPage) break;
                        if (page >= maxPages)
                            throw new InvalidDataException("Nguồn còn trang kết quả sau giới hạn Source:MaxPages.");
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested &&
                    ex is InvalidDataException or HttpRequestException or IOException or JsonException or
                        InvalidOperationException or KeyNotFoundException or IndexOutOfRangeException or OperationCanceledException)
                {
                    failures.Add($"{action} ({(changesOnly ? "cập nhật" : "đăng mới")}): {ex.Message}");
                }
            }
        }
        if (failures.Count > 0) throw new InvalidDataException(string.Join(" | ", failures));
    }

    static HttpRequestMessage Request(string key, string secret, string action, int page, bool changesOnly, string from, string to)
    {
        // md5_verify is the signing mode specified by the provider for non-PHP clients.
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var signature = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(secret + "_" + timestamp))).ToLowerInvariant();
        var form = new Dictionary<string, string>
        {
            ["apikey"] = key,
            ["timestamp"] = timestamp,
            ["hashsecret"] = signature,
            ["language"] = "vi",
            ["module"] = "",
            ["action"] = action,
            ["page"] = page.ToString(CultureInfo.InvariantCulture),
            ["is_change"] = changesOnly ? "1" : "0",
            ["public_time_from"] = changesOnly ? OldestPublishedDate : from,
            ["public_time_to"] = to
        };
        if (changesOnly)
        {
            form["change_time_from"] = from;
            form["change_time_to"] = to;
        }
        var request = new HttpRequestMessage(HttpMethod.Post, Endpoint) { Content = new FormUrlEncodedContent(form) };
        request.Headers.UserAgent.ParseAdd("NukeViet Remote API Lib");
        return request;
    }

    static int ReadPage(JsonElement root, string action, bool isPlan, int page, List<IncomingTender> items, List<SourceError> errors)
    {
        var code = Field(root, "code");
        if (page == 1 && code == "1002") return 0;
        if (Field(root, "status") != "success" || code != "0000")
        {
            var safeCode = code.Length is > 0 and <= 12 && code.All(char.IsAsciiDigit) ? code : "không xác định";
            throw new InvalidDataException($"DauThau.info trả lỗi API (mã {safeCode}).");
        }
        if (!int.TryParse(Field(root, "current_page"), NumberStyles.None, CultureInfo.InvariantCulture, out var current) ||
            !int.TryParse(Field(root, "total_pages"), NumberStyles.None, CultureInfo.InvariantCulture, out var total) ||
            !root.TryGetProperty("content", out var rows) || rows.ValueKind != JsonValueKind.Array ||
            current != page || (total < page && (total != 0 || page != 1 || rows.GetArrayLength() != 0)))
            throw new InvalidDataException($"Phản hồi phân trang không hợp lệ ở trang {page}.");

        foreach (var row in rows.EnumerateArray())
        {
            try
            {
                var number = Field(row, "notify_no").ToUpperInvariant();
                var match = NoticeCode().Match(number);
                var title = Field(row, "name");
                if (!match.Success || title.Length == 0 || number.StartsWith(isPlan ? "IB" : "PL", StringComparison.Ordinal))
                    throw new InvalidDataException("Thiếu tên hoặc mã bản ghi không hợp lệ.");
                var tender = new Tender(match.Groups["id"].Value, match.Groups["version"].Value, title,
                    Field(row, "bid_solicitor"), "", "", Date(row, "public_time"), isPlan ? null : Date(row, "close_time"),
                    null, [], NoticeNumber: isPlan ? null : number, PlanNumber: isPlan ? number : null);
                if (tender.Version.Length == 0) tender = tender with { Version = SourceClient.VersionHash(tender) };
                items.Add(new(tender, row.GetRawText()));
            }
            catch (InvalidDataException ex)
            {
                errors.Add(new(row.GetRawText(), $"{action}, trang {page}: {ex.Message}", true));
            }
        }
        return total;
    }

    static string Field(JsonElement row, string field) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(field, out var value)
            ? value.ValueKind switch
            {
                JsonValueKind.String => value.GetString()?.Trim() ?? "",
                JsonValueKind.Number => value.GetRawText(),
                _ => ""
            }
            : "";

    static DateTimeOffset? Date(JsonElement row, string field)
    {
        var value = Field(row, field);
        if (value.Length == 0) return null;
        if (!DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var date))
            throw new InvalidDataException($"Thời điểm {field} không hợp lệ.");
        return DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var local) &&
            local.Kind == DateTimeKind.Unspecified ? new DateTimeOffset(local, VietnamOffset) : date;
    }

    static string Format(DateTimeOffset time) => time.ToString("yyyy-MM-ddTHH:mm:sszzz", CultureInfo.InvariantCulture);
}
