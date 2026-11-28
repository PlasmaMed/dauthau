using System.Text.Json;

namespace DauThau;

public sealed record Attachment(string Name, string Url);
public sealed record Tender(string ExternalId, string Version, string Title, string Buyer, string Scope,
    string Description, DateTimeOffset? PublishedAt, DateTimeOffset? ClosesAt, string? DetailUrl,
    Attachment[] Attachments, string? NoticeNumber = null, string? Investor = null, string? BidPrice = null,
    string? ProjectName = null, string? Location = null, string? Currency = null,
    string? PlanNumber = null, string? QuotationRequestNumber = null, string? PlanBudget = null);
public sealed record IncomingTender(Tender Tender, string RawPayload);
public sealed record SourceError(string Payload, string Message, bool IsItem = false);
public sealed record SourceBatch(List<IncomingTender> Items, List<SourceError> Errors, Exception? Failure);
public sealed record PendingTender(long VersionId, long PackageId, Tender Tender);
public sealed record PageText(string AttachmentKey, string AttachmentName, int Page, string Method, string Text);
public sealed record Recipient(long Id, string Name, string Email, bool IsActive);
public sealed record KeywordGroup(long Id, string Name, decimal MinScore, Dictionary<string, decimal> Weights,
    bool IsActive, long[] RecipientIds);
public sealed record Keyword(long Id, long GroupId, string KeywordText, string MatchMode, string[] RequiredKeywords,
    string[] ExcludeKeywords, string[] SearchScopes, decimal WeightScore, bool IsActive);
public sealed record ConfigurationData(long Revision, KeywordGroup[] Groups, Keyword[] Keywords, Recipient[] Recipients);
public sealed record Evidence(string Keyword, string Scope, string? Attachment, int? Page, string Snippet,
    decimal Score, string? Method);
public sealed record GroupMatch(long GroupId, string GroupName, decimal Score, Evidence[] Evidence);
public sealed record MatchedTender(long PackageId, long VersionId, Tender Tender, GroupMatch[] Matches);
public sealed record PollRun(long Id, DateTime StartedAt, DateTime? FinishedAt, int FetchedCount, int NewCount,
    int MatchedCount, string Status, string? ErrorMessage);
public sealed record NotificationView(long PackageId, string RecipientEmail, long RunId, Guid? DigestId,
    string Status, DateTime UpdatedAt, string? ErrorMessage);
public sealed record DigestEntry(Tender Tender, GroupMatch[] Matches);

internal static class Json
{
    internal static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web);
    internal static string Write<T>(T item) => JsonSerializer.Serialize(item, Options);
    internal static T Read<T>(string value) => JsonSerializer.Deserialize<T>(value, Options)
        ?? throw new InvalidDataException("Dữ liệu JSON rỗng.");
}

