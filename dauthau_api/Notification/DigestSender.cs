using MailKit;
using MailKit.Net.Smtp;
using MimeKit;
using MimeKit.Utils;
using Npgsql;

namespace DauThau;

public sealed class DigestSender(IConfiguration config, SmtpSettingsStore settingsStore, SmtpTransport transport, ILogger<DigestSender> logger)
{
    static readonly byte[] Logo = ReadLogo();

    public string AllowedRecipient => config["Smtp:AllowedRecipient"]?.Trim().ToLowerInvariant() ?? "";

    public async Task<int> Send(NpgsqlConnection c, CancellationToken ct)
    {
        var (settings, _) = await settingsStore.Read(c, ct);
        if (!settings.Enabled) return 0;
        var from = MailboxAddress.Parse(settings.From);
        await c.Exec("""
            UPDATE notifications n SET status='CANCELLED',updated_at=now(),
              error_message='Địa chỉ nhận đã tắt hoặc bị xóa trước khi gửi.'
            WHERE n.status='PENDING' AND NOT EXISTS
              (SELECT 1 FROM recipients r WHERE r.email=n.recipient_email AND r.is_active)
            """, ct);
        var queued = await c.Read("""
            SELECT recipient_email,run_id FROM notifications WHERE status='PENDING'
            AND ($1 = '' OR recipient_email = $1)
            GROUP BY recipient_email,run_id ORDER BY run_id,recipient_email LIMIT 100
            """, r => (Email: r.GetString(0), Run: r.GetInt64(1)), ct, AllowedRecipient);
        var failures = 0;
        foreach (var target in queued)
        {
            var entries = await c.Read("""
                SELECT payload::text FROM notifications
                WHERE status='PENDING' AND recipient_email=$1 AND run_id=$2 ORDER BY package_id
                """, r => Json.Read<DigestEntry>(r.GetString(0)), ct, target.Email, target.Run);
            if (entries.Count == 0) continue;
            var digest = Guid.NewGuid();
            var logoContentId = MimeUtils.GenerateMessageId("plasma.vn");
            var content = DigestContent.Build(entries, settings.AppBaseUrl, logoContentId);
            using var message = new MimeMessage();
            message.From.Add(from);
            message.To.Add(MailboxAddress.Parse(target.Email));
            message.Subject = content.Subject;
            var body = new BodyBuilder { TextBody = content.Text, HtmlBody = content.Html };
            var logo = body.LinkedResources.Add("plasma-viet-nam.png", Logo);
            logo.ContentId = logoContentId;
            message.Body = body.ToMessageBody();
            message.Headers.Add("X-DauThau-Digest-Id", digest.ToString());

            using var connectionTimeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            connectionTimeout.CancelAfter(TimeSpan.FromSeconds(30));
            SmtpClient smtp;
            try
            {
                smtp = await transport.Connect(settings, from, connectionTimeout.Token);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                // No SMTP message was submitted. Leave the queue available for the next run.
                logger.LogWarning(ex, "Không kết nối hoặc xác thực được SMTP; email vẫn chờ gửi.");
                throw new InvalidOperationException($"Không kết nối hoặc xác thực được SMTP: {PollStore.Summary(ex)}", ex);
            }

            using (smtp)
            {
                await c.Exec("""
                    UPDATE notifications SET status='SENDING',digest_id=$3,updated_at=now()
                    WHERE recipient_email=$1 AND run_id=$2 AND status='PENDING'
                    """, ct, target.Email, target.Run, digest);
                string status = "SENT";
                string error = "";
                try
                {
                    using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    timeout.CancelAfter(TimeSpan.FromSeconds(30));
                    await smtp.SendAsync(message, timeout.Token);
                }
                catch (Exception ex)
                {
                    status = "UNCERTAIN";
                    error = PollStore.Summary(ex);
                    failures++;
                    logger.LogWarning(ex, "Cần đối soát SMTP cho digest {DigestId}", digest);
                }
                using var saveTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await c.Exec("""
                    UPDATE notifications SET status=$2,updated_at=now(),error_message=NULLIF($3,'') WHERE digest_id=$1
                    """, saveTimeout.Token, digest, status, error);
            }
            ct.ThrowIfCancellationRequested();
        }
        return failures;
    }

    static byte[] ReadLogo()
    {
        using var resource = typeof(DigestSender).Assembly.GetManifestResourceStream("DauThau.PlasmaLogo.png")
            ?? throw new InvalidOperationException("Thiếu logo Plasma trong bản dựng email.");
        using var buffer = new MemoryStream();
        resource.CopyTo(buffer);
        return buffer.ToArray();
    }
}

