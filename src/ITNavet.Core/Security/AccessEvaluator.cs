namespace ITNavet.Core.Security;

public enum GrantEffect
{
    Allow,
    Deny,
}

/// <summary>
/// Avgränsningstyper. Global är ett uttryckligt scope – en rättighet utan avgränsning tolkas
/// aldrig som global. Organisation omfattar aldrig andra organisationer: ett bolag under
/// kommunen nås inte via kommunens scope.
/// </summary>
public enum ScopeType
{
    Global,
    Organisation,
    OrganisationUnit,
    Module,
    Resource,
}

public enum GrantSourceKind
{
    Role,
    DirectUser,
    GroupMapping,
    ServiceIdentity,
}

public enum PrincipalKind
{
    User,
    Service,
}

public sealed record PrincipalRef(PrincipalKind Kind, Guid Id)
{
    public static PrincipalRef User(Guid id) => new(PrincipalKind.User, id);

    public static PrincipalRef Service(Guid id) => new(PrincipalKind.Service, id);
}

/// <summary>En avgränsning. Id är GUID ("D"-format) för organisation, enhet och resurs; modul-ID annars.</summary>
public sealed record Scope(ScopeType Type, string? Id = null, bool IncludeDescendants = false)
{
    public static readonly Scope Global = new(ScopeType.Global);

    public static Scope Organisation(Guid id) => new(ScopeType.Organisation, Ids.Format(id));

    public static Scope Unit(Guid id, bool includeDescendants) => new(ScopeType.OrganisationUnit, Ids.Format(id), includeDescendants);

    public static Scope Module(string moduleId) => new(ScopeType.Module, moduleId);

    public static Scope ForResource(Guid id) => new(ScopeType.Resource, Ids.Format(id));

    public override string ToString() => Type == ScopeType.Global
        ? "Global"
        : $"{Type}:{Id}{(IncludeDescendants ? " (inkl. underenheter)" : "")}";
}

public static class Ids
{
    public static string Format(Guid id) => id.ToString("D");
}

/// <summary>
/// En rättighet som matchar principal och permission. För en roll gäller rättigheten i snittet
/// av rättighetens avgränsning (<see cref="Scope"/>) och tilldelningens (<see cref="AssignmentScope"/>).
/// </summary>
public sealed record MatchingGrant(
    GrantEffect Effect,
    Scope Scope,
    GrantSourceKind Source,
    string SourceKey,
    Scope? AssignmentScope = null);

/// <summary>
/// Resursen som operationen gäller. UnitPath är enhetens kedja från rot till enheten själv,
/// hämtad från servern – aldrig från klienten.
/// </summary>
public sealed record ResourceContext(
    Guid OrganisationId,
    Guid? OrganisationUnitId = null,
    IReadOnlyList<Guid>? UnitPath = null,
    string? ModuleId = null,
    Guid? ResourceId = null);

public sealed record AccessDecision(bool Allowed, string Reason, IReadOnlyList<MatchingGrant> Considered)
{
    public static AccessDecision Deny(string reason, IReadOnlyList<MatchingGrant>? considered = null) =>
        new(false, reason, considered ?? []);
}

/// <summary>
/// Ren beslutslogik. Samma funktion används för detaljoperationer; listfiltrering i SQL byggs
/// från samma scoperegler (se AccessSqlFilter) och jämförs mot denna i tester.
/// </summary>
public static class AccessRules
{
    /// <summary>
    /// Matchande Deny vinner över matchande Allow. Utan matchande Allow nekas åtkomst.
    /// <paramref name="resource"/> = null betyder en operation utan resurs; då gäller bara Global.
    /// </summary>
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

    /// <summary>
    /// Har principalen rättigheten i minst en avgränsning? Används för att öppna en vy eller lista;
    /// varje resurs i vyn kontrolleras sedan för sig. Ett globalt avslag stänger allt.
    /// </summary>
    public static bool AllowedInAnyScope(IEnumerable<MatchingGrant> grants)
    {
        var list = grants.ToList();
        if (list.Any(g => g.Effect == GrantEffect.Deny && IsGlobal(g)))
        {
            return false;
        }

        return list.Any(g => g.Effect == GrantEffect.Allow);
    }

    public static bool Applies(MatchingGrant grant, ResourceContext? resource) =>
        ScopeApplies(grant.Scope, resource) && (grant.AssignmentScope is null || ScopeApplies(grant.AssignmentScope, resource));

    public static bool IsGlobal(MatchingGrant g) =>
        g.Scope.Type == ScopeType.Global && (g.AssignmentScope is null || g.AssignmentScope.Type == ScopeType.Global);

    public static bool ScopeApplies(Scope scope, ResourceContext? resource)
    {
        if (scope.Type == ScopeType.Global)
        {
            return true;
        }

        if (resource is null)
        {
            return false;
        }

        return scope.Type switch
        {
            ScopeType.Organisation => Matches(scope.Id, resource.OrganisationId),
            ScopeType.OrganisationUnit => resource.OrganisationUnitId is { } unit &&
                (Matches(scope.Id, unit) ||
                 (scope.IncludeDescendants && resource.UnitPath is not null && resource.UnitPath.Any(u => Matches(scope.Id, u)))),
            ScopeType.Module => resource.ModuleId is not null && string.Equals(scope.Id, resource.ModuleId, StringComparison.Ordinal),
            ScopeType.Resource => resource.ResourceId is { } id && Matches(scope.Id, id),
            _ => false,
        };
    }

    private static bool Matches(string? scopeId, Guid id) =>
        Guid.TryParse(scopeId, out var parsed) && parsed == id;

    private static string Describe(MatchingGrant g)
    {
        var source = g.Source switch
        {
            GrantSourceKind.Role => $"roll {g.SourceKey}",
            GrantSourceKind.DirectUser => "direkt tilldelning",
            GrantSourceKind.GroupMapping => $"gruppmappning {g.SourceKey}",
            GrantSourceKind.ServiceIdentity => "integrationsidentitetens rättighet",
            _ => g.SourceKey,
        };
        return g.AssignmentScope is null ? $"{source} ({g.Scope})" : $"{source} ({g.Scope} ∩ {g.AssignmentScope})";
    }
}

/// <summary>Hämtar de rättigheter som matchar en principal och en permission.</summary>
public interface IGrantSource
{
    Task<IReadOnlyList<MatchingGrant>> GetMatchingGrantsAsync(PrincipalRef principal, string permission, CancellationToken ct);

    Task<IReadOnlyDictionary<string, IReadOnlyList<MatchingGrant>>> GetAllGrantsAsync(PrincipalRef principal, CancellationToken ct);

    /// <summary>Kedjan från rotenhet till enheten själv, eller tom lista om enheten saknas.</summary>
    Task<IReadOnlyList<Guid>> GetUnitPathAsync(Guid unitId, CancellationToken ct);
}

/// <summary>Central tjänst som besvarar om en principal får utföra en permission på en resurs.</summary>
public interface IAccessEvaluator
{
    Task<AccessDecision> EvaluateAsync(PrincipalRef principal, string permission, ResourceContext? resource, CancellationToken ct);

    Task<bool> AllowedInAnyScopeAsync(PrincipalRef principal, string permission, CancellationToken ct);

    Task<IReadOnlyList<MatchingGrant>> GetGrantsAsync(PrincipalRef principal, string permission, CancellationToken ct);
}

public sealed class AccessEvaluator(IGrantSource grants) : IAccessEvaluator
{
    public async Task<AccessDecision> EvaluateAsync(PrincipalRef principal, string permission, ResourceContext? resource, CancellationToken ct)
    {
        var matching = await grants.GetMatchingGrantsAsync(principal, permission, ct);
        if (resource is { OrganisationUnitId: { } unit, UnitPath: null })
        {
            resource = resource with { UnitPath = await grants.GetUnitPathAsync(unit, ct) };
        }

        return AccessRules.Decide(matching, resource);
    }

    public async Task<bool> AllowedInAnyScopeAsync(PrincipalRef principal, string permission, CancellationToken ct) =>
        AccessRules.AllowedInAnyScope(await grants.GetMatchingGrantsAsync(principal, permission, ct));

    public Task<IReadOnlyList<MatchingGrant>> GetGrantsAsync(PrincipalRef principal, string permission, CancellationToken ct) =>
        grants.GetMatchingGrantsAsync(principal, permission, ct);
}
