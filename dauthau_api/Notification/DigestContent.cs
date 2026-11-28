using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace DauThau;

internal static partial class DigestContent
{
    const string Portal = "https://muasamcong.mof.gov.vn/web/guest/contractor-selection?render=search";
    const string Company = "Công ty Cổ phần Công nghệ Plasma Việt Nam";
    const string Missing = "Chưa có dữ liệu từ nguồn";
    static readonly CultureInfo Vietnamese = CultureInfo.GetCultureInfo("vi-VN");
    static readonly TimeSpan VietnamOffset = TimeSpan.FromHours(7);
    static readonly string EmailTemplate = ReadTemplate("DauThau.DigestEmail.html");
    static readonly string TenderTemplate = ReadTemplate("DauThau.DigestTender.html");

    [GeneratedRegex(@"^[0-9]+(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?$", RegexOptions.CultureInvariant)]
    private static partial Regex Number();

    [GeneratedRegex(@"\{\{([A-Za-z]+)\}\}", RegexOptions.CultureInvariant)]
    private static partial Regex Placeholder();

    internal static (string Subject, string Text, string Html) Build(
        IReadOnlyList<DigestEntry> entries, string? applicationUrl, string logoContentId)
    {
        var now = DateTimeOffset.UtcNow;
        var day = now.ToOffset(VietnamOffset).ToString("dd/MM/yyyy", Vietnamese);
        var ordered = entries.OrderBy(entry => entry.Tender.ClosesAt is null ? 2 : entry.Tender.ClosesAt < now ? 1 : 0)
            .ThenBy(entry => entry.Tender.ClosesAt).ThenBy(entry => entry.Tender.ExternalId, StringComparer.Ordinal).ToArray();
        var groups = entries.SelectMany(entry => entry.Matches).Select(match => match.GroupId).Distinct().Count();
        var nearest = ordered.Select(entry => entry.Tender.ClosesAt).FirstOrDefault(deadline => deadline >= now);
        var subject = $"Thông báo gói thầu phù hợp ngày {day} · {entries.Count} gói";
        var closestDate = nearest?.ToOffset(VietnamOffset).ToString("dd/MM/yyyy", Vietnamese) ?? "Chưa xác định";
        var text = new StringBuilder(subject).AppendLine()
            .AppendLine($"{entries.Count} gói phù hợp · {groups} nhóm từ khóa · Hạn gần nhất: {closestDate}");
        var tenders = new StringBuilder();
        foreach (var entry in ordered)
            tenders.Append(RenderTender(text, entry, applicationUrl, now));

        text.AppendLine().AppendLine(Company).AppendLine("https://plasma.vn/");
        var html = Render(EmailTemplate, new()
        {
            ["Day"] = H(day), ["PackageCount"] = entries.Count.ToString(Vietnamese),
            ["GroupCount"] = groups.ToString(Vietnamese), ["ClosestDate"] = H(closestDate),
            ["Tenders"] = tenders.ToString(), ["LogoSrc"] = H("cid:" + logoContentId), ["Company"] = H(Company)
        });
        return (subject, text.ToString(), html);
    }

    static string RenderTender(StringBuilder text, DigestEntry entry, string? applicationUrl, DateTimeOffset now)
    {
        var tender = entry.Tender;
        var hasPlanBudget = string.IsNullOrWhiteSpace(tender.BidPrice) && !string.IsNullOrWhiteSpace(tender.PlanBudget);
        var priceLabel = hasPlanBudget ? "Dự toán mua sắm" : "Giá gói thầu";
        var price = Price(hasPlanBudget ? tender.PlanBudget : tender.BidPrice, tender.Currency);
        var closing = VietnamTime(tender.ClosesAt);
        var (deadlineStatus, deadlineColor) = Deadline(tender.ClosesAt, now);
        var appDetail = AppLink(applicationUrl, tender.ExternalId);
        var officialDetail = PortalDetail(tender.DetailUrl);
        var detail = officialDetail ?? Portal;
        var detailLabel = officialDetail is null ? "Tra cứu trên e-GP" : "Mở gói thầu trên e-GP";
        text.AppendLine().AppendLine(tender.Title)
            .AppendLine($"{priceLabel}: {price}").AppendLine($"Hạn đóng thầu: {closing} · {deadlineStatus}");

        var identifiers = new (string Label, string? Value)[]
        {
            ("Số TBMT", tender.NoticeNumber),
            ("Mã KHLCNT", tender.PlanNumber),
            ("Mã yêu cầu báo giá", tender.QuotationRequestNumber)
        }.Where(item => !string.IsNullOrWhiteSpace(item.Value)).ToArray();
        var fields = identifiers.Select(item => (item.Label, item.Value!)).ToList();
        fields.AddRange([
            ("Thời gian đăng tải", VietnamTime(tender.PublishedAt)),
            ("Chủ đầu tư", Available(tender.Investor)),
            ("Bên mời thầu", Available(tender.Buyer)),
            ("Tên dự án", Available(tender.ProjectName)),
            ("Địa điểm", Available(tender.Location))
        ]);
        if (!string.IsNullOrWhiteSpace(tender.Version) && tender.Version.Length <= 24) fields.Add(("Phiên bản", tender.Version));
        if (!string.IsNullOrWhiteSpace(tender.Scope)) fields.Add(("Phạm vi", tender.Scope));
        if (!string.IsNullOrWhiteSpace(tender.Description) && tender.Description != tender.Scope)
            fields.Add(("Mô tả", tender.Description));
        if (tender.Attachments.Length > 0)
            fields.Add(("Hồ sơ đính kèm", string.Join(" · ", tender.Attachments.Select(file => file.Name))));

        var rows = new StringBuilder();
        foreach (var (label, value) in fields)
        {
            text.AppendLine($"{label}: {value}");
            rows.Append("<tr><th scope=\"row\" width=\"35%\" align=\"left\" valign=\"top\" style=\"padding:6px 8px 6px 0;border-bottom:1px solid #edf1f6;color:#4f627d\">")
                .Append(H(label)).Append("</th><td valign=\"top\" style=\"padding:6px 0;border-bottom:1px solid #edf1f6;overflow-wrap:anywhere\">")
                .Append(H(value)).Append("</td></tr>");
        }
        var evidence = new StringBuilder();
        foreach (var match in entry.Matches)
        {
            var score = $"{match.GroupName} · {match.Score.ToString("0.##", Vietnamese)} điểm";
            text.AppendLine(score);
            evidence.Append("<p style=\"font-size:13px;margin:0;color:#196597;font-weight:bold\">").Append(H(score)).Append("</p>")
                .Append("<ul style=\"font-size:13px;line-height:1.55;margin:4px 0 10px;padding-left:20px\">");
            foreach (var item in match.Evidence)
            {
                var location = Location(item);
                text.AppendLine($"- {item.Keyword} · {location}: {item.Snippet}");
                evidence.Append("<li style=\"margin:0 0 4px\"><strong>").Append(H(item.Keyword))
                    .Append("</strong> · ").Append(H(location)).Append("<br><span style=\"color:#4f627d\">")
                    .Append(H(item.Snippet)).Append("</span></li>");
            }
            evidence.Append("</ul>");
        }

        text.AppendLine($"{detailLabel}: {detail}");
        var appAction = "";
        if (appDetail is not null)
        {
            text.AppendLine($"Xem bản ghi trong tool Plasma: {appDetail}");
            appAction = $"<td style=\"padding:9px 0 9px 12px\"><a href=\"{H(appDetail)}\" style=\"font-size:13px;font-weight:bold;line-height:1.35;color:#1c386a\">Xem trên DauThau</a></td>";
        }
        var identifier = "";
        if (identifiers.Length > 0)
        {
            var first = identifiers[0];
            identifier = $"<p style=\"margin:0 0 5px;color:#196597;font-size:12px;font-weight:bold;overflow-wrap:anywhere\">{H(first.Label)} · {H(first.Value!)}</p>";
        }
        return Render(TenderTemplate, new()
        {
            ["Identifier"] = identifier, ["Title"] = H(tender.Title), ["DetailUrl"] = H(detail), ["DetailLabel"] = H(detailLabel),
            ["PriceLabel"] = H(priceLabel), ["Price"] = H(price), ["Closing"] = H(closing), ["DeadlineStatus"] = H(deadlineStatus), ["DeadlineColor"] = deadlineColor,
            ["Fields"] = rows.ToString(), ["Evidence"] = evidence.ToString(), ["AppLink"] = appAction
        });
    }

    static string ReadTemplate(string name)
    {
        using var resource = typeof(DigestContent).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Thiếu mẫu email {name}.");
        using var reader = new StreamReader(resource, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    static string Render(string template, Dictionary<string, string> values) =>
        Placeholder().Replace(template, placeholder => values[placeholder.Groups[1].Value]);

    static (string Label, string Color) Deadline(DateTimeOffset? deadline, DateTimeOffset now)
    {
        if (!deadline.HasValue) return ("Chưa xác định", "#4f627d");
        var remaining = deadline.Value - now;
        if (remaining < TimeSpan.Zero) return ("Đã đóng thầu", "#734248");
        if (remaining <= TimeSpan.FromDays(1)) return ("Còn trong 24 giờ", "#9a3516");
        var days = Math.Ceiling(remaining.TotalDays);
        return ($"Còn khoảng {days.ToString("0", Vietnamese)} ngày", days <= 7 ? "#88551b" : "#176963");
    }

    static string Location(Evidence evidence) => evidence.Scope switch
    {
        "TITLE" => "Tên gói thầu",
        "SCOPE" => "Phạm vi",
        "DESCRIPTION" => "Mô tả",
        _ => $"{evidence.Attachment}, trang {evidence.Page} ({evidence.Method})"
    };

    static string Price(string? amount, string? currency)
    {
        if (string.IsNullOrWhiteSpace(amount)) return Missing;
        var formatted = Number().IsMatch(amount) && decimal.TryParse(amount, NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
            CultureInfo.InvariantCulture, out var value) ? value.ToString("#,0.################", Vietnamese) : amount;
        return string.IsNullOrWhiteSpace(currency) || formatted.EndsWith(currency, StringComparison.OrdinalIgnoreCase)
            ? formatted : $"{formatted} {currency}";
    }

    static string VietnamTime(DateTimeOffset? time)
        => time?.ToOffset(VietnamOffset).ToString("dd/MM/yyyy HH:mm 'UTC+7'", Vietnamese) ?? Missing;

    static string? PortalDetail(string? value)
        => Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.Host == "muasamcong.mof.gov.vn" && uri.IsDefaultPort && uri.UserInfo.Length == 0 ? uri.AbsoluteUri : null;

    static string? AppLink(string? baseUrl, string code)
    {
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || uri.UserInfo.Length > 0 ||
            (uri.Scheme != Uri.UriSchemeHttps && !(uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback)))
            return null;
        var link = new UriBuilder(uri) { Query = "", Fragment = $"tenders?code={Uri.EscapeDataString(code)}&detail=1" };
        return link.Uri.AbsoluteUri;
    }

    static string Available(string? value) => string.IsNullOrWhiteSpace(value) ? Missing : value;
    static string H(string value) => WebUtility.HtmlEncode(value);
}

