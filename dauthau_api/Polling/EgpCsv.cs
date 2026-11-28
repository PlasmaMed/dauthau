using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;

namespace DauThau;

internal static partial class EgpCsv
{
    static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
    static readonly string[] DateFormats = ["d/M/yyyy H:mm:ss", "d/M/yyyy H:mm", "d/M/yyyy"];

    [GeneratedRegex(@"^(?<id>(?:IB|PL|RQ)[0-9]+)(?:-(?<version>[0-9]+))?$", RegexOptions.CultureInvariant)]
    private static partial Regex OfficialCode();

    public static void Read(string path, List<IncomingTender> items, List<SourceError> errors, CancellationToken ct)
    {
        using var stream = File.OpenRead(path);
        Read(stream, items, errors, ct);
    }

    internal static void Read(Stream stream, List<IncomingTender> items, List<SourceError> errors, CancellationToken ct,
        bool includeQuotations = true)
    {
        if (stream.Length > 10 * 1024 * 1024) throw new InvalidDataException("Tệp CSV vượt giới hạn 10 MB.");
        using var parser = new TextFieldParser(stream, new UTF8Encoding(false, true), detectEncoding: true);
        parser.SetDelimiters(",");
        var headers = parser.ReadFields()?.Select(value => value.Normalize()).ToArray() ?? [];

        var notice = Column(headers, "Mã TBMT", "Số TBMT");
        var plan = Column(headers, "Mã KHLCNT", "Số KHLCNT");
        var quote = includeQuotations ? Column(headers, "Mã YCBG", "Mã yêu cầu báo giá") : -1;
        var title = Column(headers, "Tên gói thầu", "Tên KHLCNT", "Tên yêu cầu báo giá");
        var buyer = Column(headers, "Tên bên mời thầu", "Bên mời thầu");
        var investor = Column(headers, "Tên chủ đầu tư", "Chủ đầu tư");
        var published = Column(headers, "Ngày đăng tải", "Thời gian đăng tải");
        var closes = Column(headers, "Ngày đóng thầu", "Hạn đóng thầu", "Hạn nhận báo giá");
        var detail = Column(headers, "Link chi tiết", "URL chi tiết");
        if (title < 0 || (notice < 0 && plan < 0 && quote < 0))
            throw new InvalidDataException("CSV e-GP cần hàng tiêu đề có cột tên và ít nhất một cột mã TBMT, KHLCNT hoặc YCBG.");

        while (!parser.EndOfData)
        {
            ct.ThrowIfCancellationRequested();
            var line = parser.LineNumber;
            var raw = Json.Write(new { line });
            try
            {
                var cells = parser.ReadFields() ?? [];
                raw = Json.Write(new { line, headers, cells });
                if (cells.Length != headers.Length) throw new InvalidDataException("Số cột CSV khác hàng tiêu đề.");
                string Get(int column) => column < 0 ? "" : cells[column].Trim();

                var noticeCode = ReadCode(Get(notice), "IB");
                var planCode = ReadCode(Get(plan), "PL");
                var quoteCode = ReadCode(Get(quote), "RQ");
                var primary = noticeCode ?? quoteCode ?? planCode;
                var name = Get(title);
                if (primary is null || name.Length == 0)
                    throw new InvalidDataException("Thiếu mã hoặc tên bản ghi.");

                var detailUrl = Get(detail);
                if (detailUrl.Length != 0 && (!Uri.TryCreate(detailUrl, UriKind.Absolute, out var uri) ||
                        uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                        uri.IdnHost != "muasamcong.mof.gov.vn"))
                    throw new InvalidDataException("Link chi tiết CSV phải dùng HTTPS trên cổng Mua sắm công.");

                var tender = new Tender(primary.Groups["id"].Value, primary.Groups["version"].Value, name,
                    Get(buyer), "", "", Date(Get(published)), Date(Get(closes)), detailUrl.Length == 0 ? null : detailUrl,
                    [], noticeCode?.Value, Get(investor), PlanNumber: planCode?.Value, QuotationRequestNumber: quoteCode?.Value);
                if (tender.Version.Length == 0) tender = tender with { Version = SourceClient.VersionHash(tender) };
                items.Add(new(tender, raw));
            }
            catch (Exception ex) when (ex is MalformedLineException or InvalidDataException or ArgumentException)
            {
                errors.Add(new(raw, $"Dòng {line}: {ex.Message}", true));
            }
        }
    }

    static int Column(string[] headers, params string[] names) =>
        Array.FindIndex(headers, header => names.Contains(header, StringComparer.OrdinalIgnoreCase));

    static Match? ReadCode(string value, string prefix)
    {
        if (value.Length == 0) return null;
        var match = OfficialCode().Match(value.ToUpperInvariant());
        if (value.Length > 200 || !match.Success || !match.Value.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException($"Mã {prefix} không hợp lệ.");
        return match;
    }

    static DateTimeOffset? Date(string value)
    {
        if (value.Length == 0) return null;
        if (!DateTime.TryParseExact(value, DateFormats, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new InvalidDataException("Ngày CSV cần có định dạng ngày/tháng/năm, có thể kèm giờ.");
        return new DateTimeOffset(date, VietnamOffset);
    }
}
