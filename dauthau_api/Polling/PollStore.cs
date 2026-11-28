using Npgsql;

namespace DauThau;

internal static class PollStore
{
    internal static async Task<long> Start(NpgsqlConnection c, CancellationToken ct)
    {
        await c.Exec("""
            UPDATE poll_runs SET status='INTERRUPTED',finished_at=now(),
              error_message='Tiến trình trước dừng khi chu kỳ chưa kết thúc.' WHERE status='RUNNING';
            UPDATE notifications SET status='UNCERTAIN',updated_at=now(),
              error_message='Tiến trình dừng trước khi lưu xác nhận SMTP.' WHERE status='SENDING';
            """, ct);
        return await c.Scalar<long>("INSERT INTO poll_runs(status) VALUES ('RUNNING') RETURNING id", ct);
    }

    internal static async Task Stage(NpgsqlConnection c, long run, SourceBatch batch, CancellationToken ct)
    {
        await using var tx = await c.BeginTransactionAsync(ct);
        var added = 0;
        foreach (var item in batch.Items)
        {
            await c.Exec("INSERT INTO packages(external_id) VALUES ($1) ON CONFLICT DO NOTHING", ct, item.Tender.ExternalId);
            await using var write = c.Sql("""
                INSERT INTO package_versions(package_id,version_key,content,raw_payload)
                SELECT id,$2,$3,$4::jsonb FROM packages WHERE external_id=$1
                ON CONFLICT (package_id,version_key) DO NOTHING
                """, item.Tender.ExternalId, item.Tender.Version);
            write.AddJson(item.Tender);
            write.Parameters.AddWithValue(item.RawPayload);
            added += await write.ExecuteNonQueryAsync(ct);
        }
        foreach (var error in batch.Errors)
            await c.Exec("INSERT INTO source_errors(run_id,raw_payload,error_message) VALUES ($1,$2,$3)", ct,
                run, error.Payload, error.Message);
        await c.Exec("UPDATE poll_runs SET fetched_count=$2,new_count=$3 WHERE id=$1", ct,
            run, batch.Items.Count + batch.Errors.Count(e => e.IsItem), added);
        await tx.CommitAsync(ct);
    }

    internal static Task<List<PendingTender>> Pending(NpgsqlConnection c, int limit, CancellationToken ct) =>
        c.Read("""
            SELECT id,package_id,content::text FROM package_versions
            WHERE processed_at IS NULL AND next_attempt_at <= now()
            ORDER BY next_attempt_at,id LIMIT $1
            """, r => new PendingTender(r.GetInt64(0), r.GetInt64(1), Json.Read<Tender>(r.GetString(2))), ct, limit);

    internal static async Task SaveResult(NpgsqlConnection c, long run, PendingTender item, List<PageText> pages,
        GroupMatch[] matches, Matcher.Plan[] plans, CancellationToken ct)
    {
        await using var tx = await c.BeginTransactionAsync(ct);
        foreach (var page in pages)
            await c.Exec("""
                INSERT INTO document_pages(version_id,attachment_key,attachment_name,page_number,method,content)
                VALUES ($1,$2,$3,$4,$5,$6)
                """, ct, item.VersionId, page.AttachmentKey, page.AttachmentName, page.Page, page.Method, page.Text);

        var emails = new Dictionary<string, List<GroupMatch>>(StringComparer.Ordinal);
        foreach (var match in matches)
        {
            await using var saveMatch = c.Sql("INSERT INTO matches(version_id,group_id,group_name,score,evidence) VALUES ($1,$2,$3,$4,$5)",
                item.VersionId, match.GroupId, match.GroupName, match.Score);
            saveMatch.AddJson(match.Evidence);
            await saveMatch.ExecuteNonQueryAsync(ct);
            foreach (var email in plans.First(p => p.Group.Id == match.GroupId).Emails)
            {
                if (!emails.TryGetValue(email, out var results)) emails.Add(email, results = []);
                results.Add(match);
            }
        }
        foreach (var recipient in emails)
        {
            await using var queue = c.Sql("""
                INSERT INTO notifications(package_id,recipient_email,version_id,run_id,payload)
                VALUES ($1,$2,$3,$4,$5) ON CONFLICT (package_id,recipient_email) DO NOTHING
                """, item.PackageId, recipient.Key, item.VersionId, run);
            queue.AddJson(new DigestEntry(item.Tender, recipient.Value.ToArray()));
            await queue.ExecuteNonQueryAsync(ct);
        }
        await c.Exec("UPDATE package_versions SET processed_at=now(),last_error=NULL WHERE id=$1", ct, item.VersionId);
        if (matches.Length > 0)
            await c.Exec("UPDATE poll_runs SET matched_count=matched_count+1 WHERE id=$1", ct, run);
        await tx.CommitAsync(ct);
    }

    internal static Task Retry(NpgsqlConnection c, PendingTender item, string error, CancellationToken ct)
        => c.Exec("""
            UPDATE package_versions SET attempt_count=attempt_count+1,last_error=$2,
              next_attempt_at=now()+interval '5 min'*power(2,least(attempt_count,8)) WHERE id=$1
            """, ct, item.VersionId, error);

    internal static Task Finish(NpgsqlConnection c, long run, string status, string? error, CancellationToken ct)
        => c.Exec("UPDATE poll_runs SET status=$2,finished_at=now(),error_message=NULLIF($3,'') WHERE id=$1",
            ct, run, status, error ?? "");

    internal static string Summary(Exception ex) => ex.Message[..Math.Min(500, ex.Message.Length)];
}

