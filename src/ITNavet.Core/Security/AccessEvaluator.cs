namespace ITNavet.Core.Security;

public enum GrantEffect
{
    Allow,
    Deny,
}

/// <summary>
/// Avgränsningstyper. Global är ett uttryckligt scope – en rättighet utan avgränsning
/// tolkas aldrig som global. Leverans A utvärderar endast Global; organisations- och
/// resursavgränsningar tillkommer i leverans B med samma beslutsordning.
/// </summary>
public enum ScopeType
{
    Global,
    Organisation,
    OrganisationUnit,
    Module,
    Resource,
}

/// <summary>Var en matchande rättighet kommer ifrån, för förklaring av effektiv åtkomst.</summary>
public enum GrantSourceKind
{
    Role,
    DirectUser,
    GroupMapping,
}

/// <summary>En rättighet som matchar principal och permission, med sitt scope och sin källa.</summary>
public sealed record MatchingGrant(
    GrantEffect Effect,
    ScopeType ScopeType,
    Guid? ScopeId,
    GrantSourceKind Source,
    string SourceKey);

/// <summary>Resursen som operationen gäller. <c>null</c> betyder en operation utan resurs (t.ex. öppna /admin).</summary>
public sealed record ResourceContext(Guid OrganisationId, string? ResourceType = null, Guid? ResourceId = null);

public sealed record AccessDecision(bool Allowed, string Reason, IReadOnlyList<MatchingGrant> Considered)
{
    public static AccessDecision Deny(string reason, IReadOnlyList<MatchingGrant>? considered = null) =>
        new(false, reason, considered ?? []);
}

/// <summary>
/// Ren beslutslogik enligt specifikationens beslutsordning: matchande Deny vinner över
/// matchande Allow, och utan matchande Allow blir resultatet Deny. Samma funktion ska
/// användas av API, listfiltrering, filer och jobb så att semantiken aldrig skiljer sig.
/// </summary>
public static class AccessRules
{
    public static AccessDecision Decide(IEnumerable<MatchingGrant> grants, ResourceContext? resource)
    {
        var applicable = grants.Where(g => Applies(g, resource)).ToList();

        var deny = applicable.FirstOrDefault(g => g.Effect == GrantEffect.Deny);
        if (deny is not null)
        {
            return new AccessDecision(false, $"Explicit avslag via {Describe(deny)}", applicable);
        }

        var allow = applicable.FirstOrDefault(g => g.Effect == GrantEffect.Allow);
        return allow is null
            ? AccessDecision.Deny("Ingen matchande rättighet", applicable)
            : new AccessDecision(true, $"Tillåtet via {Describe(allow)}", applicable);
    }

    private static bool Applies(MatchingGrant grant, ResourceContext? resource) => grant.ScopeType switch
    {
        ScopeType.Global => true,
        // Ett avgränsat scope kan aldrig ge åtkomst till en operation utan resurs, och
        // matchar bara exakt samma organisation/resurs. Hierarkiskt arv (underenheter)
        // införs i leverans B tillsammans med organisationsmodellen och dess tester.
        ScopeType.Organisation => resource is not null && grant.ScopeId == resource.OrganisationId,
        ScopeType.Resource => resource?.ResourceId is not null && grant.ScopeId == resource.ResourceId,
        _ => false,
    };

    private static string Describe(MatchingGrant g) => g.Source switch
    {
        GrantSourceKind.Role => $"roll {g.SourceKey}",
        GrantSourceKind.DirectUser => "direkt användartilldelning",
        GrantSourceKind.GroupMapping => $"gruppmappning {g.SourceKey}",
        _ => g.SourceKey,
    };
}

/// <summary>Hämtar de rättigheter som matchar en användare och en permission.</summary>
public interface IGrantSource
{
    Task<IReadOnlyList<MatchingGrant>> GetMatchingGrantsAsync(Guid userId, string permission, CancellationToken ct);

    Task<IReadOnlyList<string>> GetGloballyAllowedPermissionsAsync(Guid userId, CancellationToken ct);
}

/// <summary>Central tjänst som besvarar om en principal får utföra en permission på en resurs.</summary>
public interface IAccessEvaluator
{
    Task<AccessDecision> EvaluateAsync(Guid userId, string permission, ResourceContext? resource, CancellationToken ct);
}

public sealed class AccessEvaluator(IGrantSource grants) : IAccessEvaluator
{
    public async Task<AccessDecision> EvaluateAsync(Guid userId, string permission, ResourceContext? resource, CancellationToken ct)
    {
        var matching = await grants.GetMatchingGrantsAsync(userId, permission, ct);
        return AccessRules.Decide(matching, resource);
    }
}
