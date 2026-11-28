using Microsoft.AspNetCore.DataProtection;
using MimeKit;
using Npgsql;

namespace DauThau;

public sealed record SmtpSettings(bool Enabled, string Host, int Port, string Security, string AuthMode,
    string From, string Username, string TenantId, string ClientId, string AppBaseUrl, string? Secret = null)
{
    public object Public(bool saved) => new
    {
        Enabled, Host, Port, Security, AuthMode, From, Username, TenantId, ClientId, AppBaseUrl,
        hasSecret = !string.IsNullOrEmpty(Secret), saved
    };
}

public sealed class SmtpSettingsStore(NpgsqlDataSource database, IConfiguration config, IDataProtectionProvider protection)
{
    readonly IDataProtector protector = protection.CreateProtector("DauThau.SmtpSettings.v1");
    public const string MicrosoftHost = "smtp.office365.com";

    SmtpSettings Defaults()
    {
        var host = config["Smtp:Host"] ?? "";
        var from = config["Smtp:From"] ?? "";
        var user = config["Smtp:Username"] ?? "";
        var mode = config["Smtp:AuthMode"];
        if (string.IsNullOrEmpty(mode)) mode = string.IsNullOrWhiteSpace(user) ? "None" : "Password";
        var security = config["Smtp:Security"];
        if (string.IsNullOrEmpty(security)) security = config.GetValue("Smtp:StartTls", true) ? "StartTls" : "None";
        return new(!string.IsNullOrWhiteSpace(host) && !string.IsNullOrWhiteSpace(from), host,
            config.GetValue("Smtp:Port", 587), security, mode, from, user,
            config["Smtp:Microsoft365:TenantId"] ?? "", config["Smtp:Microsoft365:ClientId"] ?? "",
            config["Smtp:AppBaseUrl"] ?? "", mode == "Microsoft365" ? config["Smtp:Microsoft365:ClientSecret"] : config["Smtp:Password"]);
    }

    public async Task<(SmtpSettings Settings, bool Saved)> Read(NpgsqlConnection c, CancellationToken ct)
    {
        var blob = await c.Scalar<string>("SELECT protected_settings FROM smtp_settings", ct);
        return blob is null ? (Defaults(), false) : (Json.Read<SmtpSettings>(protector.Unprotect(blob)), true);
    }

    public async Task<(SmtpSettings Settings, bool Saved)> Read(CancellationToken ct)
    {
        await using var c = await database.OpenConnectionAsync(ct);
        return await Read(c, ct);
    }

    public async Task<SmtpSettings> Save(SmtpSettings request, CancellationToken ct)
    {
        await using var c = await database.OpenConnectionAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await c.Exec("SELECT pg_advisory_xact_lock(49203002)", ct);
        var (previous, _) = await Read(c, ct);
        var value = request with
        {
            Host = request.Host?.Trim() ?? "", From = request.From?.Trim() ?? "",
            Username = request.Username?.Trim() ?? "", TenantId = request.TenantId?.Trim() ?? "",
            ClientId = request.ClientId?.Trim() ?? "", AppBaseUrl = request.AppBaseUrl?.Trim() ?? ""
        };
        var reuse = value.AuthMode == previous.AuthMode && value.Security == previous.Security && value.Port == previous.Port &&
            value.Host.Equals(previous.Host, StringComparison.OrdinalIgnoreCase) && value.Username == previous.Username &&
            value.From == previous.From && value.TenantId == previous.TenantId && value.ClientId == previous.ClientId;
        value = value with { Secret = value.AuthMode == "None" ? null : value.Secret ?? (reuse ? previous.Secret : null) };
        Validate(value);
        await c.Exec("""
            INSERT INTO smtp_settings(singleton, protected_settings) VALUES (true, $1)
            ON CONFLICT (singleton) DO UPDATE SET protected_settings=EXCLUDED.protected_settings
            """, ct, protector.Protect(Json.Write(value)));
        await tx.CommitAsync(ct);
        return value;
    }

    public static void Validate(SmtpSettings value)
    {
        if (value.Port is < 1 or > 65535 || value.Security is not ("StartTls" or "SslOnConnect" or "None") ||
            value.AuthMode is not ("Microsoft365" or "Password" or "None"))
            throw new ArgumentException("Chọn cổng, chế độ mã hóa và cách xác thực SMTP hợp lệ.");
        if (value.AppBaseUrl.Length > 512 || (value.AppBaseUrl.Length > 0 &&
            (!Uri.TryCreate(value.AppBaseUrl, UriKind.Absolute, out var url) ||
                url.Scheme is not ("https" or "http") || url.UserInfo.Length > 0)))
            throw new ArgumentException("Địa chỉ website phải là một URL HTTP hoặc HTTPS.");
        if (value.Username.Length > 320 || value.Secret?.Length > 4096 || value.TenantId.Length > 64 || value.ClientId.Length > 64)
            throw new ArgumentException("Thông tin xác thực SMTP quá dài.");
        if (!value.Enabled) return;
        if (value.Host.Length > 253 || Uri.CheckHostName(value.Host) == UriHostNameType.Unknown ||
            value.From.Length > 320 || value.From.Contains('\r') || value.From.Contains('\n') || !MailboxAddress.TryParse(value.From, out _))
            throw new ArgumentException("Nhập máy chủ SMTP và địa chỉ người gửi hợp lệ.");
        if (value.AuthMode != "None" && value.Security == "None")
            throw new ArgumentException("Cần bật TLS khi máy chủ SMTP yêu cầu xác thực.");
        if (value.AuthMode == "Microsoft365" && (!value.Host.Equals(MicrosoftHost, StringComparison.OrdinalIgnoreCase) ||
            value.Port != 587 || value.Security != "StartTls" || !Guid.TryParse(value.TenantId, out _) ||
            !Guid.TryParse(value.ClientId, out _) || string.IsNullOrWhiteSpace(value.Secret)))
            throw new ArgumentException("Microsoft 365 cần smtp.office365.com, cổng 587, STARTTLS và thông tin ứng dụng Entra.");
        if (value.AuthMode == "Password" && (string.IsNullOrWhiteSpace(value.Username) || string.IsNullOrWhiteSpace(value.Secret)))
            throw new ArgumentException("Nhập tài khoản và mật khẩu SMTP.");
    }
}
