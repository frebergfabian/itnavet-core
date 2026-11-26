namespace ITNavet.Core.Security;

/// <summary>Information om en enhet som behövs för att avgöra om en avgränsning ryms i en annan.</summary>
public sealed record UnitInfo(Guid Id, Guid OrganisationId, IReadOnlyList<Guid> Path);

/// <summary>
/// Regler för vad en administratör får dela ut. En behörighetsadministratör får bara tilldela
/// permissions och avgränsningar som hen uttryckligen har delegering för. Att få redigera roller
/// ger ingen rätt att göra sig själv till Sysadmin.
/// </summary>
public static class DelegationRules
{
    /// <summary>
    /// Ryms <paramref name="inner"/> helt i <paramref name="outer"/>? Okända eller oberäkningsbara
    /// fall ger false (neka). Organisation omfattar enheter inom samma organisation men aldrig
    /// andra organisationer, inte heller bolag under kommunen.
    /// </summary>
    public static bool Contains(Scope outer, Scope inner, Func<Guid, UnitInfo?> unitLookup)
    {
        if (outer.Type == ScopeType.Global)
        {
            return true;
        }

        if (inner.Type == ScopeType.Global)
        {
            return false;
        }

        switch (outer.Type)
        {
            case ScopeType.Organisation:
                if (inner.Type == ScopeType.Organisation)
                {
                    return SameId(outer.Id, inner.Id);
                }

                if (inner.Type == ScopeType.OrganisationUnit && Guid.TryParse(inner.Id, out var u1))
                {
                    var unit = unitLookup(u1);
                    return unit is not null && SameId(outer.Id, unit.OrganisationId.ToString("D"));
                }

                return false;

            case ScopeType.OrganisationUnit:
                if (inner.Type != ScopeType.OrganisationUnit || !Guid.TryParse(inner.Id, out var u2) || !Guid.TryParse(outer.Id, out var o2))
                {
                    return false;
                }

                if (u2 == o2)
                {
                    // Samma enhet: utan underenheter ryms bara en tilldelning utan underenheter.
                    return outer.IncludeDescendants || !inner.IncludeDescendants;
                }

                var innerUnit = unitLookup(u2);
                return outer.IncludeDescendants && innerUnit is not null && innerUnit.Path.Contains(o2);

            case ScopeType.Module:
            case ScopeType.Resource:
                return inner.Type == outer.Type && SameId(outer.Id, inner.Id);

            default:
                return false;
        }
    }

    private static bool SameId(string? a, string? b) =>
        a is not null && b is not null && string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}

public enum AssignmentRefusal
{
    None,
    SelfModification,
    ProtectedRequiresGlobalRight,
    ReauthenticationRequired,
    NotDelegated,
    ProtectedRoleNotMappable,
    InvalidScope,
}

/// <summary>Begäran om att ge en uppsättning permissions inom en avgränsning.</summary>
public sealed record AssignmentRequest(
    Guid ActorUserId,
    Guid? TargetUserId,
    IReadOnlyCollection<string> Permissions,
    Scope Scope,
    bool TouchesProtected,
    bool ViaGroupMapping);

public sealed record DelegationGrant(string Permission, Scope Scope);

public static class AssignmentPolicy
{
    /// <summary>
    /// Avgör om en tilldelning får göras. Ordningen är medveten: självändring och skyddat innehåll
    /// stoppas innan delegering ens prövas.
    /// </summary>
    public static AssignmentRefusal Check(
        AssignmentRequest request,
        bool actorHasGlobalAccessRight,
        bool actorRecentlyReauthenticated,
        IReadOnlyList<DelegationGrant> actorDelegations,
        Func<Guid, UnitInfo?> unitLookup)
    {
        if (request.TargetUserId == request.ActorUserId)
        {
            return AssignmentRefusal.SelfModification;
        }

        if (request.Scope.Type != ScopeType.Global && string.IsNullOrWhiteSpace(request.Scope.Id))
        {
            return AssignmentRefusal.InvalidScope;
        }

        if (request.TouchesProtected && request.ViaGroupMapping)
        {
            return AssignmentRefusal.ProtectedRoleNotMappable;
        }

        var needsGlobalRight = request.TouchesProtected || request.Scope.Type == ScopeType.Global;
        if (needsGlobalRight || actorHasGlobalAccessRight)
        {
            if (!actorHasGlobalAccessRight)
            {
                return needsGlobalRight ? AssignmentRefusal.ProtectedRequiresGlobalRight : AssignmentRefusal.NotDelegated;
            }

            return actorRecentlyReauthenticated ? AssignmentRefusal.None : AssignmentRefusal.ReauthenticationRequired;
        }

        foreach (var permission in request.Permissions)
        {
            var covered = actorDelegations.Any(d =>
                string.Equals(d.Permission, permission, StringComparison.Ordinal) &&
                DelegationRules.Contains(d.Scope, request.Scope, unitLookup));
            if (!covered)
            {
                return AssignmentRefusal.NotDelegated;
            }
        }

        return AssignmentRefusal.None;
    }
}
