using System.Diagnostics;
using System.Threading.Channels;
using Npgsql;

namespace DauThau;

public sealed class PollWorker(NpgsqlDataSource database, SourceClient source, PdfExtractor pdf,
    ConfigStore configs, DigestSender sender, IConfiguration config, ILogger<PollWorker> logger) : BackgroundService
{
    const long JobLock = 49_203_007;
    readonly Channel<bool> manual = Channel.CreateBounded<bool>(1);
    public bool Enabled => source.Mode != "Disabled" && config.GetValue("Polling:Enabled", true);
    public bool ScheduledEnabled => Enabled && config.GetValue("Polling:ScheduledEnabled", true);
    public int IntervalSeconds => Math.Clamp(config.GetValue("Polling:IntervalSeconds", 300), 30, 86_400);
    public bool Request() => Enabled && manual.Writer.TryWrite(true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!Enabled) return;
        var scheduled = ScheduledEnabled;
        var isManual = !scheduled;
        while (!stoppingToken.IsCancellationRequested)
        {
            if (!scheduled)
            {
                try { await manual.Reader.ReadAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            }
            var started = Stopwatch.GetTimestamp();
            try
            {
                await Run(isManual, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Không thể chạy chu kỳ polling.");
            }
            if (!scheduled) continue;
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            var remaining = TimeSpan.FromSeconds(IntervalSeconds) - Stopwatch.GetElapsedTime(started);
            wait.CancelAfter(remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero);
            try { isManual = await manual.Reader.ReadAsync(wait.Token); }
            catch (OperationCanceledException) { isManual = false; }
        }
    }

    async Task Run(bool isManual, CancellationToken stoppingToken)
    {
        await using var c = await database.OpenConnectionAsync(stoppingToken);
        if (!await c.Scalar<bool>("SELECT pg_try_advisory_lock($1)", stoppingToken, JobLock)) return;
        try
        {
            if (!isManual && await c.Scalar<bool>("""
                SELECT EXISTS(SELECT 1 FROM poll_runs
                WHERE started_at > now()-make_interval(secs => $1) AND status <> 'RUNNING')
                """, stoppingToken, IntervalSeconds - 2)) return;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(Math.Clamp(config.GetValue("Polling:MaxRunSeconds", 900), 60, 3600)));
            var ct = deadline.Token;
            var run = await PollStore.Start(c, ct);
            var runStarted = Stopwatch.GetTimestamp();
            logger.LogInformation("Bắt đầu chu kỳ {Run}, nguồn {SourceMode}, quét thủ công {Manual}, khoảng quét {IntervalSeconds} giây.",
                run, source.Mode, isManual, IntervalSeconds);
            var status = "SUCCESS";
            var errors = new List<string>();
            try
            {
                var feed = await source.Fetch(ct);
                await PollStore.Stage(c, run, feed, ct);
                if (feed.Errors.Count > 0) errors.Add($"{feed.Errors.Count} lỗi đọc dữ liệu nguồn.");
                if (feed.Failure is not null)
                {
                    errors.Add(PollStore.Summary(feed.Failure));
                    logger.LogWarning(feed.Failure, "Lỗi tải nguồn ở chu kỳ {Run}", run);
                }

                var plans = await configs.Plans(c, ct);
                var allowedRecipient = sender.AllowedRecipient;
                if (allowedRecipient.Length > 0)
                    plans = plans.Select(plan => plan with
                    {
                        Emails = plan.Emails.Where(email => email == allowedRecipient).ToArray()
                    }).ToArray();
                var limit = Math.Clamp(config.GetValue("Polling:WorkBatchSize", 100), 1, 1000);
                var pending = await PollStore.Pending(c, limit, ct);
                var failedDocuments = 0;
                foreach (var item in pending)
                {
                    List<PageText> pages;
                    GroupMatch[] matches;
                    try
                    {
                        using var documentTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                        documentTimeout.CancelAfter(TimeSpan.FromSeconds(
                            Math.Clamp(config.GetValue("Pdf:MaxTenderSeconds", 240), 30, 1800)));
                        pages = await pdf.Extract(item.Tender, documentTimeout.Token);
                        matches = Matcher.Match(item.Tender, pages, plans);
                    }
                    catch (Exception ex) when (!ct.IsCancellationRequested)
                    {
                        failedDocuments++;
                        logger.LogWarning(ex, "Không xử lý được hồ sơ {ExternalId} phiên bản {Version}",
                            item.Tender.ExternalId, item.Tender.Version);
                        var message = ex is OperationCanceledException
                            ? "Hồ sơ vượt giới hạn thời gian xử lý." : PollStore.Summary(ex);
                        await PollStore.Retry(c, item, message, ct);
                        if (failedDocuments <= 3) errors.Add($"{item.Tender.ExternalId}: {message}");
                        continue;
                    }
                    await PollStore.SaveResult(c, run, item, pages, matches, plans, ct);
                }
                if (failedDocuments > 3) errors.Add($"Tổng cộng {failedDocuments} hồ sơ chờ xử lý lại.");
                var failedEmails = await sender.Send(c, ct);
                if (failedEmails > 0) errors.Add($"{failedEmails} digest cần đối soát SMTP.");
                if (errors.Count > 0)
                    status = feed.Failure is not null && feed.Items.Count == 0 ? "FAILED" : "PARTIAL";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                status = "INTERRUPTED";
                errors.Add(stoppingToken.IsCancellationRequested ? "Dịch vụ đang dừng." : "Chu kỳ vượt giới hạn thời gian.");
            }
            catch (Exception ex)
            {
                status = "FAILED";
                errors.Add(PollStore.Summary(ex));
                logger.LogError(ex, "Chu kỳ {Run} thất bại.", run);
            }
            using var final = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await PollStore.Finish(c, run, status, string.Join(" | ", errors), final.Token);
            logger.LogInformation("Kết thúc chu kỳ {Run}, trạng thái {Status}, {ErrorCount} lỗi, mất {ElapsedMs} ms.",
                run, status, errors.Count, (long)Stopwatch.GetElapsedTime(runStarted).TotalMilliseconds);
        }
        finally
        {
            using var unlock = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            if (c.State == System.Data.ConnectionState.Open)
                await c.Scalar<bool>("SELECT pg_advisory_unlock($1)", unlock.Token, JobLock);
        }
    }
}

