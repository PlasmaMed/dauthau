using System.Data;
using System.Net.Mail;
using Npgsql;

namespace DauThau;

public sealed class ConfigStore(NpgsqlDataSource database)
{
    (long Revision, Matcher.Plan[] Plans)? cache;

    public async Task<ConfigurationData> Read(CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var revision = await Revision(connection, ct);
        var groups = await connection.Read("""
            SELECT g.id, g.name, g.min_score, g.weights::text, g.is_active,
              ARRAY(SELECT recipient_id FROM group_recipients r WHERE r.group_id = g.id ORDER BY recipient_id)
            FROM keyword_groups g ORDER BY g.id
            """, r => new KeywordGroup(r.GetInt64(0), r.GetString(1), r.GetDecimal(2),
                Json.Read<Dictionary<string, decimal>>(r.GetString(3)), r.GetBoolean(4), r.GetFieldValue<long[]>(5)), ct);
        var keywords = await connection.Read("""
            SELECT id, group_id, keyword_text, match_mode, required_keywords, exclude_keywords, search_scopes,
              weight_score, is_active FROM keywords ORDER BY id
            """, r => new Keyword(r.GetInt64(0), r.GetInt64(1), r.GetString(2), r.GetString(3), r.GetFieldValue<string[]>(4),
                r.GetFieldValue<string[]>(5), r.GetFieldValue<string[]>(6), r.GetDecimal(7), r.GetBoolean(8)), ct);
        var recipients = await connection.Read("SELECT id, name, email, is_active FROM recipients ORDER BY id",
            r => new Recipient(r.GetInt64(0), r.GetString(1), r.GetString(2), r.GetBoolean(3)), ct);
        await tx.CommitAsync(ct);
        return new(revision, groups.ToArray(), keywords.ToArray(), recipients.ToArray());
    }

    public async Task<Matcher.Plan[]> Plans(NpgsqlConnection connection, CancellationToken ct)
    {
        if (cache is { } current && current.Revision == await Revision(connection, ct)) return current.Plans;
        var data = await Read(ct);
        var plans = Matcher.Compile(data);
        cache = (data.Revision, plans);
        return plans;
    }

    static Task<long> Revision(NpgsqlConnection connection, CancellationToken ct)
        => connection.Scalar<long>("SELECT revision FROM configuration_revision WHERE singleton", ct);

    public Task<long> SaveRecipient(long? id, Recipient recipient, CancellationToken ct)
    {
        var name = Name(recipient.Name, "Tên người nhận");
        var email = recipient.Email?.Trim().ToLowerInvariant();
        if (email is null || email.Length > 254 || !MailAddress.TryCreate(email, out var address) || address.Address != email)
            throw new ArgumentException("Địa chỉ email không hợp lệ.");
        return Change(async c =>
        {
            if (id is null)
                return await c.Scalar<long>("INSERT INTO recipients(name,email,is_active) VALUES ($1,$2,$3) RETURNING id",
                    ct, name, email, recipient.IsActive);
            return await c.Scalar<long>("UPDATE recipients SET name=$1,email=$2,is_active=$3 WHERE id=$4 RETURNING id",
                ct, name, email, recipient.IsActive, id.Value);
        }, ct);
    }

    public Task<long> SaveGroup(long? id, KeywordGroup group, CancellationToken ct)
    {
        var name = Name(group.Name, "Tên nhóm");
        if (group.MinScore is <= 0 or > 100000 || group.Weights is null || group.RecipientIds is null ||
            group.Weights.Count != Matcher.Scopes.Length ||
            Matcher.Scopes.Any(s => !group.Weights.TryGetValue(s, out var value) || value is < 0 or > 1000) ||
            group.Weights.Values.All(v => v == 0))
            throw new ArgumentException("Điểm ngưỡng phải dương và trọng số các vùng từ 0–1000, có ít nhất một vùng dương.");
        return Change(async c =>
        {
            var sql = id is null
                ? "INSERT INTO keyword_groups(name,min_score,is_active,weights) VALUES ($1,$2,$3,$4) RETURNING id"
                : "UPDATE keyword_groups SET name=$1,min_score=$2,is_active=$3,weights=$5 WHERE id=$4 RETURNING id";
            var values = id is null ? new object[] { name, group.MinScore, group.IsActive }
                : [name, group.MinScore, group.IsActive, id.Value];
            await using var command = c.Sql(sql, values);
            command.AddJson(group.Weights);
            var groupId = await command.ExecuteScalarAsync(ct) as long? ?? throw new KeyNotFoundException();
            await c.Exec("DELETE FROM group_recipients WHERE group_id=$1", ct, groupId);
            foreach (var recipientId in group.RecipientIds.Distinct())
                await c.Exec("INSERT INTO group_recipients(group_id,recipient_id) VALUES ($1,$2)", ct, groupId, recipientId);
            return groupId;
        }, ct);
    }

    public Task<long> SaveKeyword(long? id, Keyword keyword, CancellationToken ct)
    {
        var text = Name(keyword.KeywordText, "Từ khóa");
        if (keyword.GroupId <= 0 || !Matcher.Modes.Contains(keyword.MatchMode) || keyword.WeightScore is <= 0 or > 1000 ||
            keyword.SearchScopes is not { Length: > 0 } || keyword.SearchScopes.Any(s => !Matcher.Scopes.Contains(s)) ||
            Matcher.Terms(text).Length == 0)
            throw new ArgumentException("Kiểm tra nhóm, từ khóa, kiểu khớp, vùng tìm và trọng số.");
        var required = Phrases(keyword.RequiredKeywords);
        var excluded = Phrases(keyword.ExcludeKeywords);
        var sql = id is null
            ? """
              INSERT INTO keywords(group_id,keyword_text,match_mode,required_keywords,exclude_keywords,search_scopes,weight_score,is_active)
              VALUES ($1,$2,$3,$4,$5,$6,$7,$8) RETURNING id
              """
            : """
              UPDATE keywords SET group_id=$1,keyword_text=$2,match_mode=$3,required_keywords=$4,exclude_keywords=$5,
              search_scopes=$6,weight_score=$7,is_active=$8 WHERE id=$9 RETURNING id
              """;
        var values = new List<object> { keyword.GroupId, text, keyword.MatchMode, required, excluded,
            keyword.SearchScopes.Distinct().ToArray(), keyword.WeightScore, keyword.IsActive };
        if (id is not null) values.Add(id.Value);
        return Change(c => c.Scalar<long>(sql, ct, values.ToArray()), ct);
    }

    public Task<long> Delete(string table, long id, CancellationToken ct)
    {
        var query = table switch
        {
            "groups" => "DELETE FROM keyword_groups WHERE id=$1 RETURNING id",
            "keywords" => "DELETE FROM keywords WHERE id=$1 RETURNING id",
            "recipients" => "DELETE FROM recipients WHERE id=$1 RETURNING id",
            _ => throw new ArgumentException("Loại cấu hình không hợp lệ.")
        };
        return Change(c => c.Scalar<long>(query, ct, id), ct);
    }

    async Task<long> Change(Func<NpgsqlConnection, Task<long>> write, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        var id = await write(connection);
        if (id == 0) throw new KeyNotFoundException();
        await connection.Exec("UPDATE configuration_revision SET revision=revision+1 WHERE singleton", ct);
        await tx.CommitAsync(ct);
        return id;
    }

    static string Name(string? value, string field)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Trim().Length > 250)
            throw new ArgumentException($"{field} phải có từ 1–250 ký tự.");
        return value.Trim();
    }

    static string[] Phrases(string[]? values)
    {
        var phrases = (values ?? []).Select(s => Name(s, "Cụm từ AND/NOT")).Distinct().ToArray();
        if (phrases.Any(p => Matcher.Terms(p).Length == 0)) throw new ArgumentException("Cụm từ AND/NOT phải chứa chữ hoặc số.");
        return phrases;
    }
}

