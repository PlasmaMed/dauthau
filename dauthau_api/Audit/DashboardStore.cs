using Npgsql;

namespace DauThau;

public sealed class DashboardStore(NpgsqlDataSource database, SourceClient source, PollWorker worker, SmtpSettingsStore smtp)
{
    public async Task<object> Summary(bool includeErrors, CancellationToken ct)
    {
        await using var c = await database.OpenConnectionAsync(ct);
        var rows = await c.Read("""
            SELECT
              (SELECT count(*) FROM packages),
              (SELECT count(*) FROM packages WHERE created_at >= date_trunc('day',now(),'Asia/Ho_Chi_Minh')),
              (SELECT count(DISTINCT v.package_id) FROM package_versions v JOIN matches m ON m.version_id=v.id),
              (SELECT count(*) FROM notifications WHERE status='SENT'),
              (SELECT count(*) FROM package_versions WHERE processed_at IS NULL),
              (SELECT count(*) FROM keywords WHERE is_active),
              (SELECT count(*) FROM recipients WHERE is_active),
              (SELECT count(*) FROM keyword_groups WHERE is_active)
            """, r => new
        {
            totalPackages = r.GetInt64(0), todayPackages = r.GetInt64(1), matchedPackages = r.GetInt64(2),
            sentNotifications = r.GetInt64(3), pendingPackages = r.GetInt64(4), activeKeywords = r.GetInt64(5),
            activeRecipients = r.GetInt64(6), activeGroups = r.GetInt64(7)
        }, ct);
        var runs = await ReadRuns(c, 12, 0, ct);
        if (!includeErrors) runs = runs.ConvertAll(run => run with { ErrorMessage = null });
        var (mail, _) = await smtp.Read(c, ct);
        return new { counts = rows[0], runs, sourceMode = source.Mode, pollingEnabled = worker.Enabled,
            scheduledPollingEnabled = worker.ScheduledEnabled,
            intervalSeconds = worker.IntervalSeconds, smtpEnabled = mail.Enabled };
    }

    public async Task<object> Matches(string? query, int? page, int? pageSize, CancellationToken ct)
    {
        var (take, skip) = Pagination(page, pageSize);
        await using var c = await database.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, ct);
        const string filtered = """
            WITH matching AS (
                SELECT DISTINCT ON (v.package_id) v.id,v.package_id,v.content
                FROM package_versions v WHERE EXISTS(SELECT 1 FROM matches m WHERE m.version_id=v.id)
                ORDER BY v.package_id,v.id DESC
            ), filtered AS (
                SELECT * FROM matching WHERE $1='' OR strpos(lower(concat_ws(' ',content->>'title',
                    content->>'externalId',content->>'noticeNumber',content->>'planNumber',
                    content->>'quotationRequestNumber',content->>'buyer')),lower($1)) > 0
            )
            """;
        var search = query?.Trim() ?? "";
        var total = await c.Scalar<long>(filtered + " SELECT count(*) FROM filtered", ct, search);
        var items = await c.Read(filtered + """
             SELECT f.package_id,f.id,f.content::text, (
               SELECT jsonb_agg(jsonb_build_object('groupId',m.group_id,'groupName',m.group_name,
                 'score',m.score,'evidence',m.evidence) ORDER BY m.score DESC,m.group_id)::text
               FROM matches m WHERE m.version_id=f.id)
             FROM filtered f ORDER BY (f.content->>'publishedAt')::timestamptz DESC NULLS LAST,f.id DESC LIMIT $2 OFFSET $3
            """, r => new MatchedTender(r.GetInt64(0), r.GetInt64(1), Json.Read<Tender>(r.GetString(2)),
                Json.Read<GroupMatch[]>(r.GetString(3))), ct, search, take, skip);
        await tx.CommitAsync(ct);
        return new { total, items };
    }

    public async Task<object> Runs(int? page, int? pageSize, CancellationToken ct)
    {
        var (take, skip) = Pagination(page, pageSize);
        await using var c = await database.OpenConnectionAsync(ct);
        var total = await c.Scalar<long>("SELECT count(*) FROM poll_runs", ct);
        return new { total, items = await ReadRuns(c, take, skip, ct) };
    }

    public async Task<object> Notifications(int? page, int? pageSize, CancellationToken ct)
    {
        var (take, skip) = Pagination(page, pageSize);
        await using var c = await database.OpenConnectionAsync(ct);
        var total = await c.Scalar<long>("SELECT count(*) FROM notifications", ct);
        var items = await c.Read("""
            SELECT package_id,recipient_email,run_id,digest_id,status,updated_at,error_message
            FROM notifications ORDER BY updated_at DESC,package_id DESC,recipient_email LIMIT $1 OFFSET $2
            """, r => new NotificationView(r.GetInt64(0), r.GetString(1), r.GetInt64(2),
                r.IsDBNull(3) ? null : r.GetGuid(3), r.GetString(4), r.GetDateTime(5), r.OptionalString(6)), ct, take, skip);
        return new { total, items };
    }

    public async Task<object> Errors(long id, CancellationToken ct)
    {
        await using var c = await database.OpenConnectionAsync(ct);
        return await c.Read("""
            SELECT id,left(raw_payload,20000),error_message FROM source_errors WHERE run_id=$1 ORDER BY id LIMIT 50
            """, r => new { id = r.GetInt64(0), rawPayload = r.GetString(1), error = r.GetString(2) }, ct, id);
    }

    static Task<List<PollRun>> ReadRuns(NpgsqlConnection c, int take, int skip, CancellationToken ct) => c.Read("""
        SELECT id,started_at,finished_at,fetched_count,new_count,matched_count,status,error_message
        FROM poll_runs ORDER BY started_at DESC,id DESC LIMIT $1 OFFSET $2
        """, r => new PollRun(r.GetInt64(0), r.GetDateTime(1), r.IsDBNull(2) ? null : r.GetDateTime(2),
            r.GetInt32(3), r.GetInt32(4), r.GetInt32(5), r.GetString(6), r.OptionalString(7)), ct, take, skip);

    static (int Take, int Skip) Pagination(int? page, int? size)
    {
        var take = Math.Clamp(size ?? 12, 1, 100);
        return (take, (Math.Clamp(page ?? 1, 1, 1_000_000) - 1) * take);
    }
}

