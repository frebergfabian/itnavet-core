using ITNavet.Core.Audit;
using ITNavet.Core.Common;
using ITNavet.Core.Security;
using ITNavet.Infrastructure.Access;
using ITNavet.Infrastructure.Sessions;

namespace ITNavet.Host.Security;

/// <summary>
/// Behörighetskontroll för aktuellt anrop. Samma <see cref="IAccessEvaluator"/> används för
/// enskilda resurser, listor och åtgärder. Principalen kommer alltid från den validerade
/// sessionen eller nyckeln, aldrig från klientens indata.
/// </summary>
internal sealed class AccessContext(
    IHttpContextAccessor accessor,
    IAccessEvaluator evaluator,
    IAuditWriter audit,
    ISessionStore sessions,
    TimeProvider time)
{
    /// <summary>Hur länge en förnyad inloggning räcker för skyddade åtgärder.</summary>
    public static readonly TimeSpan ReauthenticationWindow = TimeSpan.FromMinutes(10);

    private HttpContext Http => accessor.HttpContext ?? throw new InvalidOperationException("Ingen HTTP-kontext.");

    public PrincipalRef Principal => Http.User.GetPrincipal() ?? throw new ForbiddenException();

    /// <summary>Stabil aktörsnyckel för historik och författarskap: "user:&lt;id&gt;" eller "service:&lt;id&gt;".</summary>
    public string ActorKey => Principal.Kind == PrincipalKind.User ? $"user:{Principal.Id}" : $"service:{Principal.Id}";

    public CancellationToken Aborted => Http.RequestAborted;

    public async Task<bool> CanAnyScopeAsync(string permission) =>
        Http.User.GetPrincipal() is { } p && await evaluator.AllowedInAnyScopeAsync(p, permission, Http.RequestAborted);

    public async Task<IReadOnlyList<MatchingGrant>?> GrantsIfAnyAsync(string permission)
    {
        var grants = await evaluator.GetGrantsAsync(Principal, permission, Http.RequestAborted);
        return AccessRules.AllowedInAnyScope(grants) ? grants : null;
    }

    public Guid UserId => Http.User.GetUserId() ?? throw new ForbiddenException("Åtgärden kräver ett inloggat konto.");

    public AuditActor Actor
    {
        get
        {
            var p = Http.User.GetPrincipal();
            return new AuditActor(
                p?.Kind == PrincipalKind.Service ? AuditActorKind.Service : p is null ? AuditActorKind.Anonymous : AuditActorKind.User,
                p?.Kind == PrincipalKind.User ? p.Id : null,
                p?.Kind == PrincipalKind.Service ? $"service:{p.Id}" : null,
                Http.TraceIdentifier,
                Http.Connection.RemoteIpAddress?.ToString());
        }
    }

    public async Task<bool> CanAsync(string permission, ResourceContext? resource) =>
        Http.User.GetPrincipal() is { } p && (await evaluator.EvaluateAsync(p, permission, resource, Http.RequestAborted)).Allowed;

    /// <summary>
    /// Kräver rättigheten på resursen. Med <paramref name="hideAsNotFound"/> svarar vi 404 så att
    /// ett ID i en annan organisation inte bekräftar att objektet finns.
    /// </summary>
    public async Task RequireAsync(string permission, ResourceContext? resource, bool hideAsNotFound = false)
    {
        var principal = Principal;
        var decision = await evaluator.EvaluateAsync(principal, permission, resource, Http.RequestAborted);
        if (decision.Allowed)
        {
            return;
        }

        await audit.WriteAsync(Actor.Event(AuditOperations.AccessDenied, "endpoint", Http.Request.Path.Value,
            new Dictionary<string, string?> { ["permission"] = permission, ["reason"] = decision.Reason },
            resource?.OrganisationId, AuditOutcome.Denied), Http.RequestAborted);
        throw hideAsNotFound ? new NotFoundException() : new ForbiddenException();
    }

    /// <summary>Rättigheter för listfiltrering. Saknas rättigheten helt nekas anropet.</summary>
    public async Task<IReadOnlyList<MatchingGrant>> GrantsForListingAsync(string permission)
    {
        var grants = await evaluator.GetGrantsAsync(Principal, permission, Http.RequestAborted);
        if (!AccessRules.AllowedInAnyScope(grants))
        {
            throw new ForbiddenException();
        }

        return grants;
    }

    public async Task<bool> RecentlyReauthenticatedAsync()
    {
        var sid = Http.User.GetSessionId();
        if (sid is null || !Http.User.IsInteractiveMfaSession())
        {
            return false;
        }

        var at = await sessions.GetReauthenticatedAtAsync(sid.Value, Http.RequestAborted);
        return at is not null && time.GetUtcNow().UtcDateTime - at.Value <= ReauthenticationWindow;
    }

    public async Task<AdminActor> AdminActorAsync() => new(UserId, await RecentlyReauthenticatedAsync(), Actor);
}
