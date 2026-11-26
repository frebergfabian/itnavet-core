using Dapper;
using ITNavet.Core.Audit;
using ITNavet.Core.Security;
using ITNavet.Infrastructure.Audit;
using ITNavet.Infrastructure.Data;
using ITNavet.Infrastructure.Identity;
using ITNavet.Infrastructure.Sessions;
using Microsoft.AspNetCore.Identity;

namespace ITNavet.Infrastructure.Bootstrap;

public sealed class BootstrapException(string message) : Exception(message);

public sealed record BootstrapResult(Guid UserId, string UserName);

/// <summary>
/// Serverlokala engångs- och nödförfaranden. Körs endast från kommandoraden på servern av
/// någon som redan har åtkomst till konfiguration och databasanslutning – det finns ingen
/// webbväg till dessa funktioner.
/// </summary>
public sealed class BootstrapService
{
    private const string LockName = "itnavet_bootstrap";

    private readonly IDbConnectionFactory _db;
    private readonly UserManager<UserAccount> _users;
    private readonly ISessionStore _sessions;
    private readonly TotpReplayGuard _totp;
    private readonly IAuditWriter _audit;
    private readonly TimeProvider _time;

    public BootstrapService(
        IDbConnectionFactory db,
        UserManager<UserAccount> users,
        ISessionStore sessions,
        TotpReplayGuard totp,
        IAuditWriter audit,
        TimeProvider time)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _users = users;
        _sessions = sessions;
        _totp = totp;
        _audit = audit;
        _time = time;
    }

    public async Task<bool> IsBootstrapCompletedAsync(CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<DateTime?>("SELECT bootstrap_completed_at FROM core_installation WHERE id = 1") is not null;
    }

    /// <summary>
    /// Skapar första Sysadmin. Fungerar exakt en gång per installation. Kontot får ett
    /// personligt lösenord från operatören och måste registrera TOTP vid första inloggningen
    /// innan det får någon åtkomst.
    /// </summary>
    public async Task<BootstrapResult> CreateFirstSysadminAsync(string userName, string displayName, string password, string operatorName, CancellationToken ct)
    {
        await using var lockConnection = await _db.OpenAsync(ct);
        if (await lockConnection.ExecuteScalarAsync<long?>("SELECT GET_LOCK(@n, 10)", new { n = LockName }) != 1)
        {
            throw new BootstrapException("En annan etablering pågår.");
        }

        try
        {
            if (await IsBootstrapCompletedAsync(ct))
            {
                await _audit.WriteAsync(new AuditEvent(AuditOperations.BootstrapRejected, AuditOutcome.Denied, AuditActorKind.ServerCli,
                    TechnicalIdentity: operatorName, Details: new Dictionary<string, string?> { ["reason"] = "already_completed" }), ct);
                throw new BootstrapException("Etableringen är redan slutförd. Bootstrap kan inte köras igen; använd ordinarie administration.");
            }

            var user = new UserAccount
            {
                Id = Guid.NewGuid(),
                UserName = userName.Trim(),
                DisplayName = displayName.Trim(),
            };
            var created = await _users.CreateAsync(user, password);
            if (!created.Succeeded)
            {
                throw new BootstrapException(string.Join(" ", created.Errors.Select(e => e.Description)));
            }

            var now = _time.GetUtcNow().UtcDateTime;
            await using var c = await _db.OpenAsync(ct);
            await using var tx = await c.BeginTransactionAsync(ct);
            await c.ExecuteAsync(
                """
                INSERT INTO core_role_assignment (id, role_id, user_id, scope_type, scope_id, created_at, created_by)
                SELECT @id, r.id, @userId, 'global', NULL, @now, NULL FROM core_role r WHERE r.role_key = @role
                """,
                new { id = Guid.NewGuid(), userId = user.Id, now, role = CoreRoles.Sysadmin }, tx);
            var updated = await c.ExecuteAsync(
                "UPDATE core_installation SET bootstrap_completed_at = @now, bootstrap_user_id = @userId WHERE id = 1 AND bootstrap_completed_at IS NULL",
                new { now, userId = user.Id }, tx);
            if (updated != 1)
            {
                throw new BootstrapException("Etableringen slutfördes av en annan process.");
            }

            await MySqlAuditWriter.WriteAsync(c, tx, new AuditEvent(
                AuditOperations.BootstrapAdminCreated, AuditOutcome.Success, AuditActorKind.ServerCli,
                TechnicalIdentity: operatorName, ResourceType: "core.user", ResourceId: user.Id.ToString(),
                Details: new Dictionary<string, string?> { ["user_name"] = user.UserName, ["role"] = CoreRoles.Sysadmin }), now);
            await tx.CommitAsync(ct);

            return new BootstrapResult(user.Id, user.UserName);
        }
        finally
        {
            await lockConnection.ExecuteAsync("SELECT RELEASE_LOCK(@n)", new { n = LockName });
        }
    }

    /// <summary>
    /// Nödförfarande för förlorad Authenticator. Stänger av MFA, tar bort TOTP-hemlighet och
    /// återställningskoder, byter säkerhetsstämpel och återkallar alla sessioner. Kontot måste
    /// registrera ny TOTP vid nästa inloggning. Kräver ett dokumenterat ärende (reason).
    /// </summary>
    public async Task ResetMfaAsync(string userName, string reason, string operatorName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 5)
        {
            throw new BootstrapException("Ange en orsak med ärendereferens (--reason).");
        }

        var user = await _users.FindByNameAsync(userName) ?? throw new BootstrapException("Kontot finns inte.");
        await _users.SetTwoFactorEnabledAsync(user, false);
        user.AuthenticatorKeyProtected = null;
        await _users.UpdateAsync(user);
        await _users.UpdateSecurityStampAsync(user);
        await _users.GenerateNewTwoFactorRecoveryCodesAsync(user, 0);
        await _users.ResetAccessFailedCountAsync(user);
        await _users.SetLockoutEndDateAsync(user, null);
        await _totp.ClearAsync(user.Id, ct);
        var revoked = await _sessions.RevokeAllAsync(user.Id, SessionRevocationReasons.MfaReset, null, ct);

        await _audit.WriteAsync(new AuditEvent(AuditOperations.MfaReset, AuditOutcome.Success, AuditActorKind.ServerCli,
            TechnicalIdentity: operatorName, ResourceType: "core.user", ResourceId: user.Id.ToString(),
            Details: new Dictionary<string, string?> { ["reason"] = reason.Trim(), ["sessions_revoked"] = revoked.ToString(System.Globalization.CultureInfo.InvariantCulture) }), ct);
    }
}
