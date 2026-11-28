using System.Text.Json;
using System.Text.RegularExpressions;

namespace DauThau;

internal static partial class EgpUnified
{
    [GeneratedRegex(@"^(IB|PL|RQ)[0-9]+(?:-([0-9]{2}))?$", RegexOptions.CultureInvariant)]
    private static partial Regex CodePattern();

    sealed record GoodsLine(string? Name, string? Specifications);
    sealed record Row(string? Code, string? Version, string? Title, string? Buyer, string? Description,
        DateTimeOffset? PublishedAt, DateTimeOffset? ClosesAt, string? DetailUrl, GoodsLine?[]? Goods,
        Attachment?[]? Attachments, bool DetailsComplete, bool DetailsRead, string[]? Issues);

    internal static void Read(byte[] bytes, Func<string, Uri> allowedUrl, bool hasAttachmentDirectory, bool acceptPartialDetails,
        List<IncomingTender> items, List<SourceError> errors, CancellationToken ct)
    {
        using var document = JsonDocument.Parse(bytes);
        if (document.RootElement.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("Tệp e-GP phải chứa một đối tượng JSON.");

        foreach (var (category, prefix) in new[] { ("tbmt", "IB"), ("khlcnt", "PL"), ("ycbg", "RQ") })
        {
            if (!document.RootElement.TryGetProperty(category, out var group) ||
                group.ValueKind != JsonValueKind.Object ||
                !group.TryGetProperty("items", out var rows) || rows.ValueKind != JsonValueKind.Array)
            {
                errors.Add(new("{}", $"Thiếu danh sách {category.ToUpperInvariant()} trong tệp e-GP."));
                continue;
            }
            if (!group.TryGetProperty("complete", out var complete) || complete.ValueKind != JsonValueKind.True)
                errors.Add(new("{}", $"Danh sách {category.ToUpperInvariant()} chưa được quét xong."));

            foreach (var raw in rows.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var row = raw.Deserialize<Row>(Json.Options) ?? throw new InvalidDataException("Bản ghi rỗng.");
                    var acceptPartial = acceptPartialDetails && row.DetailsRead;
                    var tender = ToTender(row, prefix, allowedUrl, hasAttachmentDirectory, acceptPartial);
                    items.Add(new(tender, raw.GetRawText()));
                    if (!row.DetailsComplete)
                    {
                        const int maxLength = 500;
                        var reason = string.Join(" | ", row.Issues ?? []);
                        errors.Add(new(raw.GetRawText(), $"{tender.ExternalId}: Chi tiết chưa đầy đủ. " +
                            reason[..Math.Min(reason.Length, maxLength)]));
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or JsonException)
                {
                    errors.Add(new(raw.GetRawText(), $"{category.ToUpperInvariant()}: {ex.Message}", true));
                }
            }
        }
    }

    static Tender ToTender(Row row, string prefix, Func<string, Uri> allowedUrl, bool hasAttachmentDirectory, bool acceptPartial)
    {
        var code = (row.Code ?? "").Trim().ToUpperInvariant();
        var match = CodePattern().Match(code);
        if (!match.Success || match.Groups[1].Value != prefix)
            throw new InvalidDataException($"Mã {code} không thuộc loại {prefix}.");
        var suffix = match.Groups[2].Value;
        var version = row.Version?.Trim() ?? "";
        if (version.Length > 0 && suffix.Length > 0 && version != suffix)
            throw new InvalidDataException($"Phiên bản không khớp với mã {code}.");
        var id = suffix.Length == 0 ? code : code[..^3];

        if ((!row.DetailsComplete && !acceptPartial) || row.Description is null || row.Goods is null || row.Attachments is null)
            throw new InvalidDataException($"Chưa có đủ mô tả, danh mục và danh sách hồ sơ cho {code}.");
        if (string.IsNullOrWhiteSpace(row.Title) ||
            row.Goods.Any(line => line is null || string.IsNullOrWhiteSpace(line.Name)))
            throw new InvalidDataException($"Thiếu tên bản tin hoặc tên hàng hóa cho {code}.");

        var files = new List<Attachment>();
        foreach (var file in row.Attachments)
        {
            if (file is null || string.IsNullOrWhiteSpace(file.Name) || string.IsNullOrWhiteSpace(file.Url))
                throw new InvalidDataException($"Hồ sơ của {code} thiếu tên hoặc địa chỉ.");
            if (!file.Name.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Hồ sơ {file.Name} của {code} cần được chuyển sang PDF để đọc.");
            var url = hasAttachmentDirectory && IsLocalPdf(file.Url) ? file.Url : allowedUrl(file.Url).AbsoluteUri;
            files.Add(new(file.Name, url));
        }

        var detailUrl = string.IsNullOrWhiteSpace(row.DetailUrl) ? null : allowedUrl(row.DetailUrl).AbsoluteUri;
        var goods = string.Join("\n", row.Goods.OfType<GoodsLine>().Select(line =>
            string.IsNullOrWhiteSpace(line.Specifications) ? line.Name : $"{line.Name} — {line.Specifications}"));
        var tender = new Tender(id, version.Length == 0 ? suffix : version, row.Title.Trim(), row.Buyer ?? "", goods,
            row.Description, row.PublishedAt, row.ClosesAt, detailUrl,
            files.DistinctBy(file => file.Url).OrderBy(file => file.Url, StringComparer.Ordinal).ToArray(),
            NoticeNumber: prefix == "IB" ? code : null,
            PlanNumber: prefix == "PL" ? code : null,
            QuotationRequestNumber: prefix == "RQ" ? code : null);
        return tender with { Version = SourceClient.VersionHash(tender) };
    }

    internal static bool IsLocalPdf(string path) =>
        path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) &&
        path.IndexOfAny(['/', '\\', ':']) < 0 && path.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
}
