using Dapper;
using ITNavet.Core.Audit;
using ITNavet.Core.Common;
using ITNavet.Infrastructure.Audit;
using ITNavet.Infrastructure.Data;
using Microsoft.AspNetCore.Identity;

namespace ITNavet.Infrastructure.Identity;

public enum GroupClaimState
{
    Complete,
    Missing,
    Incomplete,
}

/// <summary>Det Core behöver från en verifierad extern inloggning. Skapas av provider-adaptern.</summary>
public sealed record ExternalLogin(
    string ProviderKey,
    string Issuer,
    string Subject,
    string? DisplayName,
    GroupClaimState GroupState,
    IReadOnlyList<string> Groups);

public sealed record ExternalLoginResult(UserAccount? User, string? FailureReason);

/// <summary>
/// Länkar federerade inloggningar till konton. Nyckeln är verifierad issuer + stabilt subject;
/// e-post och namn används aldrig för att hitta eller länka konton, och konton länkas aldrig
/// automatiskt mellan olika IdP:er. Gruppmedlemskap ersätts helt vid varje inloggning och
/// rensas om anspråket saknas eller är ofullständigt – ett synkfel kan bara minska åtkomst.
/// </summary>
public sealed class ExternalLoginService
{
    private readonly IDbConnectionFactory _db;
    private readonly UserManager<UserAccount> _users;
    private readonly IAuditWriter _audit;
    private readonly TimeProvider _time;

    public ExternalLoginService(IDbConnectionFactory db, UserManager<UserAccount> users, IAuditWriter audit, TimeProvider time)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _users = users;
        _audit = audit;
        _time = time;
    }

    public async Task<ExternalLoginResult> SignInAsync(ExternalLogin login, bool allowAccountCreation, AuditActor actor, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(login.Issuer) || string.IsNullOrWhiteSpace(login.Subject) ||
            login.Issuer.Length > 500 || login.Subject.Length > 255)
        {
            return await FailAsync(login, null, "invalid_identity", actor, ct);
        }

        var now = _time.GetUtcNow().UtcDateTime;
        await using var c = await _db.OpenAsync(ct);
        var link = await c.QuerySingleOrDefaultAsync<(Guid Id, Guid UserId)?>(
            "SELECT id, user_id FROM core_external_identity WHERE issuer = @Issuer AND subject = @Subject", login);

        UserAccount? user;
        if (link is null)
        {
            if (!allowAccountCreation)
            {
                return await FailAsync(login, null, "no_linked_account", actor, ct);
            }

            user = new UserAccount
            {
                Id = Guid.NewGuid(),
                // Användarnamnet är tekniskt och unikt per IdP; det är inte en identitetsnyckel.
                UserName = $"ext-{Guid.NewGuid():N}",
                DisplayName = Guard.Text(login.DisplayName ?? "Extern användare", "displayName", 200),
            };
            var created = await _users.CreateAsync(user);
            if (!created.Succeeded)
            {
                return await FailAsync(login, null, "account_creation_failed", actor, ct);
            }

            await c.ExecuteAsync("UPDATE core_user SET account_kind = 'federated' WHERE id = @Id", user);
            await c.ExecuteAsync(
                """
                INSERT INTO core_external_identity (id, user_id, provider_key, issuer, subject, created_at)
                VALUES (UUID(), @userId, @ProviderKey, @Issuer, @Subject, @now)
                """,
                new { userId = user.Id, login.ProviderKey, login.Issuer, login.Subject, now });
        }
        else
        {
            user = await _users.FindByIdAsync(link.Value.UserId.ToString());
            if (user is null || !user.IsActive)
            {
                return await FailAsync(login, link.Value.UserId, "inactive_account", actor, ct);
            }
        }

        await using (var tx = await c.BeginTransactionAsync(ct))
        {
            await c.ExecuteAsync("DELETE FROM core_user_external_group WHERE user_id = @userId AND issuer = @Issuer",
                new { userId = user.Id, login.Issuer }, tx);
            if (login.GroupState == GroupClaimState.Complete)
            {
                var groups = login.Groups.Where(g => !string.IsNullOrWhiteSpace(g) && g.Length <= 255).Distinct(StringComparer.Ordinal)
                    .Select(g => new { userId = user.Id, login.Issuer, groupId = g, now });
                await c.ExecuteAsync(
                    "INSERT INTO core_user_external_group (user_id, issuer, group_id, observed_at) VALUES (@userId, @Issuer, @groupId, @now)", groups, tx);
            }

            await c.ExecuteAsync(
                """
                UPDATE core_external_identity SET last_login_at = @now, groups_state = @state, groups_synced_at = @now
                WHERE issuer = @Issuer AND subject = @Subject
                """,
                new { now, state = login.GroupState.ToString().ToLowerInvariant(), login.Issuer, login.Subject }, tx);
            await MySqlAuditWriter.WriteAsync(c, tx, actor.Event(AccessAuditOperations.ExternalLogin, "core.user", user.Id.ToString(),
                new Dictionary<string, string?>
                {
                    ["provider"] = login.ProviderKey,
                    ["groups_state"] = login.GroupState.ToString(),
                    ["groups"] = login.GroupState == GroupClaimState.Complete ? login.Groups.Count.ToString(System.Globalization.CultureInfo.InvariantCulture) : "0",
                    ["linked"] = link is null ? "new" : "existing",
                }) with { ActorUserId = user.Id, ActorKind = AuditActorKind.User }, now);
            await tx.CommitAsync(ct);
        }

        return new ExternalLoginResult(user, null);
    }

    private async Task<ExternalLoginResult> FailAsync(ExternalLogin login, Guid? userId, string reason, AuditActor actor, CancellationToken ct)
    {
        await _audit.WriteAsync(actor.Event(AccessAuditOperations.ExternalLogin, "core.external_identity", null,
            new Dictionary<string, string?> { ["provider"] = login.ProviderKey, ["reason"] = reason }, outcome: AuditOutcome.Failure)
            with { ActorUserId = userId }, ct);
        return new ExternalLoginResult(null, reason);
    }
}
