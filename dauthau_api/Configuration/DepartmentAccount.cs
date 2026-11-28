using Microsoft.AspNetCore.Identity;
using Npgsql;

namespace DauThau;

public sealed class DepartmentAccount(NpgsqlDataSource database)
{
    public const string Username = "phongdauthau";
    public const string SessionClaim = "DauThau.DepartmentVersion";
    static readonly PasswordHasher<DepartmentAccount> Hasher = new();

    public async Task<bool> Active(CancellationToken ct)
    {
        await using var c = await database.OpenConnectionAsync(ct);
        return await c.Scalar<bool>("SELECT password_hash IS NOT NULL FROM tender_department_account", ct);
    }

    public async Task<Guid?> Authenticate(string? password, CancellationToken ct)
    {
        if (password is null || password.Length is < 12 or > 128) return null;
        await using var c = await database.OpenConnectionAsync(ct);
        var rows = await c.Read("SELECT password_hash,session_version FROM tender_department_account",
            r => (Hash: r.OptionalString(0), Version: r.GetGuid(1)), ct);
        var account = rows.Single();
        return account.Hash is { } hash && Hasher.VerifyHashedPassword(this, hash, password) != PasswordVerificationResult.Failed
            ? account.Version : null;
    }

    public async Task<bool> IsCurrent(Guid version, CancellationToken ct)
    {
        await using var c = await database.OpenConnectionAsync(ct);
        return await c.Scalar<bool>("SELECT EXISTS(SELECT 1 FROM tender_department_account WHERE password_hash IS NOT NULL AND session_version=$1)", ct, version);
    }

    public async Task SetPassword(string? password, CancellationToken ct)
    {
        if (password is null || password.Length is < 12 or > 128 || string.IsNullOrWhiteSpace(password))
            throw new ArgumentException("Mật khẩu phải có từ 12 đến 128 ký tự.");
        var hash = Hasher.HashPassword(this, password);
        await using var c = await database.OpenConnectionAsync(ct);
        await c.Exec("UPDATE tender_department_account SET password_hash=$1, session_version=$2", ct, hash, Guid.NewGuid());
    }
}
