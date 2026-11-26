using System.Security.Cryptography;
using System.Text;
using Dapper;
using ITNavet.Infrastructure.Data;
using MySqlConnector;

namespace ITNavet.Infrastructure.Identity;

/// <summary>
/// Hindrar att samma TOTP-kod används två gånger. Identitys verifiering accepterar en kod
/// inom ett tidsfönster på flera 30-sekundersteg; en avlyssnad eller kopierad kod får inte
/// kunna återanvändas inom det fönstret. Unik nyckel i databasen gör kontrollen atomär.
/// </summary>
public sealed class TotpReplayGuard
{
    /// <summary>Längre än Identitys valideringsfönster (±2 steg à 30 sekunder enligt nuvarande implementation, se ADR 0004).</summary>
    private static readonly TimeSpan Retention = TimeSpan.FromMinutes(5);

    private readonly IDbConnectionFactory _db;
    private readonly TimeProvider _time;

    public TotpReplayGuard(IDbConnectionFactory db, TimeProvider time)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _time = time;
    }

    /// <summary>Returnerar <c>false</c> om koden redan har använts för kontot inom fönstret.</summary>
    public async Task<bool> TryConsumeAsync(Guid userId, string code, CancellationToken ct)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{userId:N}:{code.Trim()}")));

        await using var c = await _db.OpenAsync(ct);
        await c.ExecuteAsync(
            "DELETE FROM core_user_totp_use WHERE user_id = @userId AND used_at < @limit",
            new { userId, limit = now - Retention });
        try
        {
            await c.ExecuteAsync(
                "INSERT INTO core_user_totp_use (user_id, code_hash, used_at) VALUES (@userId, @hash, @now)",
                new { userId, hash, now });
            return true;
        }
        catch (MySqlException ex) when (ex.ErrorCode == MySqlErrorCode.DuplicateKeyEntry)
        {
            return false;
        }
    }

    public async Task ClearAsync(Guid userId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        await c.ExecuteAsync("DELETE FROM core_user_totp_use WHERE user_id = @userId", new { userId });
    }
}
