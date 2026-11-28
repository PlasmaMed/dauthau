using System.Net.Http.Json;
using System.Text.Json.Serialization;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace DauThau;

public sealed class SmtpTransport(IHttpClientFactory clients)
{
    CachedToken? currentToken;

    public async Task<SmtpClient> Connect(SmtpSettings settings, MailboxAddress from, CancellationToken ct)
    {
        SmtpSettingsStore.Validate(settings);
        var tls = settings.Security switch
        {
            "StartTls" => SecureSocketOptions.StartTls,
            "SslOnConnect" => SecureSocketOptions.SslOnConnect,
            _ => SecureSocketOptions.None
        };
        var client = new SmtpClient();
        try
        {
            await client.ConnectAsync(settings.Host, settings.Port, tls, ct);
            if (settings.AuthMode == "Microsoft365")
                await client.AuthenticateAsync(new SaslMechanismOAuth2(from.Address, await AccessToken(settings, ct)), ct);
            if (settings.AuthMode == "Password")
                await client.AuthenticateAsync(settings.Username, settings.Secret!, ct);
            return client;
        }
        catch
        {
            client.Dispose();
            throw;
        }
    }

    async Task<string> AccessToken(SmtpSettings settings, CancellationToken ct)
    {
        var tenantId = Guid.Parse(settings.TenantId);
        var clientId = Guid.Parse(settings.ClientId);
        var key = (tenantId, clientId, settings.Secret!);
        var cached = Volatile.Read(ref currentToken);
        if (cached is not null && cached.Key == key && DateTimeOffset.UtcNow < cached.RefreshAt)
            return cached.Value;

        using var client = clients.CreateClient("smtp-oauth");
        using var data = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["client_id"] = clientId.ToString(),
            ["client_secret"] = settings.Secret!,
            ["grant_type"] = "client_credentials",
            ["scope"] = "https://outlook.office365.com/.default"
        });
        using var response = await client.PostAsync($"https://login.microsoftonline.com/{tenantId}/oauth2/v2.0/token", data, ct);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException($"Microsoft Entra từ chối cấp token SMTP (HTTP {(int)response.StatusCode}).");
        var value = await response.Content.ReadFromJsonAsync<TokenResponse>(cancellationToken: ct);
        if (string.IsNullOrWhiteSpace(value?.AccessToken) || value.ExpiresIn <= 0)
            throw new InvalidOperationException("Microsoft Entra trả dữ liệu token SMTP không hợp lệ.");
        Volatile.Write(ref currentToken,
            new CachedToken(key, value.AccessToken, DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, value.ExpiresIn - 90))));
        return value.AccessToken;
    }

    sealed record CachedToken((Guid Tenant, Guid Client, string Secret) Key, string Value, DateTimeOffset RefreshAt);
    sealed record TokenResponse([property: JsonPropertyName("access_token")] string AccessToken,
        [property: JsonPropertyName("expires_in")] int ExpiresIn);
}

