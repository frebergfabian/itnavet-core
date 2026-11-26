using Dapper;
using ITNavet.Core.Sessions;
using ITNavet.Infrastructure.Data;

namespace ITNavet.Infrastructure.Sessions;

public sealed record NewSession(Guid UserId, string AuthMethods, string? IpAddress, string? UserAgent);

public sealed record SessionInfo(
    Guid Id,
    DateTime CreatedAt,
    DateTime LastSeenAt,
    DateTime AbsoluteExpiresAt,
    string AuthMethods,
    string? IpAddress,
    string? UserAgent);

public static class SessionRevocationReasons
{
    public const string Logout = "logout";
    public const string UserRevoked = "user_revoked";
    public const string PasswordChanged = "password_changed";
    public const string MfaReset = "mfa_reset";
    public const string AccountDeactivated = "account_deactivated";
    public const string Expired = "expired";
}

public interface ISessionStore
{
    Task<Guid> CreateAsync(NewSession session, CancellationToken ct);

    Task<SessionSnapshot?> GetSnapshotAsync(Guid sessionId, Guid userId, CancellationToken ct);

    Task TouchAsync(Guid sessionId, CancellationToken ct);

    Task<bool> RevokeAsync(Guid sessionId, Guid userId, string reason, CancellationToken ct);

    Task<int> RevokeAllAsync(Guid userId, string reason, Guid? exceptSessionId, CancellationToken ct);

    Task<IReadOnlyList<SessionInfo>> ListActiveAsync(Guid userId, CancellationToken ct);

    Task<DateTime?> GetReauthenticatedAtAsync(Guid sessionId, CancellationToken ct);

    Task MarkReauthenticatedAsync(Guid sessionId, CancellationToken ct);
}

public sealed class SessionStore : ISessionStore
{
    private readonly IDbConnectionFactory _db;
    private readonly TimeProvider _time;
    private readonly SessionPolicyOptions _options;

    public SessionStore(IDbConnectionFactory db, TimeProvider time, Microsoft.Extensions.Options.IOptions<SessionPolicyOptions> options)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _time = time;
        _options = options.Value;
    }

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    public async Task<Guid> CreateAsync(NewSession session, CancellationToken ct)
    {
        // Guid.NewGuid använder OS:ets kryptografiska slumpkälla (122 slumpbitar).
        var id = Guid.NewGuid();
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        await c.ExecuteAsync(
            """
            INSERT INTO core_user_session (id, user_id, created_at, last_seen_at, absolute_expires_at, auth_methods, ip_address, user_agent)
            VALUES (@id, @UserId, @now, @now, @expires, @AuthMethods, @IpAddress, @UserAgent)
            """,
            new
            {
                id,
                session.UserId,
                now,
                expires = now + _options.AbsoluteTimeout,
                session.AuthMethods,
                session.IpAddress,
                UserAgent = session.UserAgent is { Length: > 300 } ua ? ua[..300] : session.UserAgent,
            });
        return id;
    }

    public async Task<SessionSnapshot?> GetSnapshotAsync(Guid sessionId, Guid userId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<SessionSnapshot>(
            """
            SELECT s.last_seen_at AS LastSeenAtUtc, s.absolute_expires_at AS AbsoluteExpiresAtUtc, s.revoked_at AS RevokedAtUtc,
                   u.is_active AS UserIsActive, u.security_stamp AS UserSecurityStamp
            FROM core_user_session s JOIN core_user u ON u.id = s.user_id
            WHERE s.id = @sessionId AND s.user_id = @userId
            """,
            new { sessionId, userId });
    }

    public async Task TouchAsync(Guid sessionId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        await c.ExecuteAsync(
            "UPDATE core_user_session SET last_seen_at = @now WHERE id = @sessionId AND revoked_at IS NULL",
            new { now = Now, sessionId });
    }

    public async Task<bool> RevokeAsync(Guid sessionId, Guid userId, string reason, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var rows = await c.ExecuteAsync(
            """
            UPDATE core_user_session SET revoked_at = @now, revoked_reason = @reason
            WHERE id = @sessionId AND user_id = @userId AND revoked_at IS NULL
            """,
            new { now = Now, reason, sessionId, userId });
        return rows > 0;
    }

    public async Task<int> RevokeAllAsync(Guid userId, string reason, Guid? exceptSessionId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.ExecuteAsync(
            """
            UPDATE core_user_session SET revoked_at = @now, revoked_reason = @reason
            WHERE user_id = @userId AND revoked_at IS NULL AND (@except IS NULL OR id <> @except)
            """,
            new { now = Now, reason, userId, except = exceptSessionId });
    }

    public async Task<DateTime?> GetReauthenticatedAtAsync(Guid sessionId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<DateTime?>(
            "SELECT reauthenticated_at FROM core_user_session WHERE id = @sessionId AND revoked_at IS NULL", new { sessionId });
    }

    public async Task MarkReauthenticatedAsync(Guid sessionId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        await c.ExecuteAsync("UPDATE core_user_session SET reauthenticated_at = @now WHERE id = @sessionId", new { now = Now, sessionId });
    }

    public async Task<IReadOnlyList<SessionInfo>> ListActiveAsync(Guid userId, CancellationToken ct)
    {
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        var rows = await c.QueryAsync<SessionInfo>(
            """
            SELECT id AS Id, created_at AS CreatedAt, last_seen_at AS LastSeenAt, absolute_expires_at AS AbsoluteExpiresAt,
                   auth_methods AS AuthMethods, ip_address AS IpAddress, user_agent AS UserAgent
            FROM core_user_session
            WHERE user_id = @userId AND revoked_at IS NULL AND absolute_expires_at > @now AND last_seen_at > @idleLimit
            ORDER BY last_seen_at DESC
            LIMIT 100
            """,
            new { userId, now, idleLimit = now - _options.IdleTimeout });
        return rows.ToList();
    }
}
