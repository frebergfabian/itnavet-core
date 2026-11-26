using ITNavet.Core.Security;

namespace ITNavet.UnitTests;

public class AccessRulesTests
{
    private static readonly Guid OrgA = Guid.NewGuid();
    private static readonly Guid OrgB = Guid.NewGuid();
    private static readonly Guid UnitRoot = Guid.NewGuid();
    private static readonly Guid UnitChild = Guid.NewGuid();

    private static MatchingGrant Allow(Scope? scope = null, Scope? assignment = null) =>
        new(GrantEffect.Allow, scope ?? Scope.Global, GrantSourceKind.Role, "role", assignment);

    private static MatchingGrant Deny(Scope? scope = null) =>
        new(GrantEffect.Deny, scope ?? Scope.Global, GrantSourceKind.DirectUser, "");

    private static ResourceContext InChild => new(OrgA, UnitChild, [UnitRoot, UnitChild]);

    [Fact]
    public void No_grants_means_deny() => Assert.False(AccessRules.Decide([], null).Allowed);

    [Fact]
    public void Global_allow_allows() => Assert.True(AccessRules.Decide([Allow()], null).Allowed);

    [Fact]
    public void Matching_deny_wins_over_allow_regardless_of_order()
    {
        Assert.False(AccessRules.Decide([Allow(), Deny()], null).Allowed);
        Assert.False(AccessRules.Decide([Deny(), Allow()], null).Allowed);
    }

    [Fact]
    public void Deny_reason_names_the_source() =>
        Assert.Contains("direkt tilldelning", AccessRules.Decide([Allow(), Deny()], null).Reason, StringComparison.Ordinal);

    [Fact]
    public void Organisation_scoped_allow_never_applies_to_operation_without_resource() =>
        Assert.False(AccessRules.Decide([Allow(Scope.Organisation(OrgA))], null).Allowed);

    [Fact]
    public void Organisation_scope_applies_only_to_same_organisation()
    {
        Assert.True(AccessRules.Decide([Allow(Scope.Organisation(OrgA))], new ResourceContext(OrgA)).Allowed);
        Assert.False(AccessRules.Decide([Allow(Scope.Organisation(OrgA))], new ResourceContext(OrgB)).Allowed);
    }

    [Fact]
    public void Deny_in_other_organisation_does_not_affect_allowed_organisation()
    {
        var grants = new[] { Allow(Scope.Organisation(OrgA)), Deny(Scope.Organisation(OrgB)) };
        Assert.True(AccessRules.Decide(grants, new ResourceContext(OrgA)).Allowed);
        Assert.False(AccessRules.Decide(grants, new ResourceContext(OrgB)).Allowed);
    }

    [Fact]
    public void Unit_scope_without_descendants_covers_only_the_unit()
    {
        Assert.False(AccessRules.Decide([Allow(Scope.Unit(UnitRoot, false))], InChild).Allowed);
        Assert.True(AccessRules.Decide([Allow(Scope.Unit(UnitChild, false))], InChild).Allowed);
    }

    [Fact]
    public void Unit_scope_with_descendants_covers_subunits()
    {
        Assert.True(AccessRules.Decide([Allow(Scope.Unit(UnitRoot, true))], InChild).Allowed);
        Assert.False(AccessRules.Decide([Allow(Scope.Unit(UnitChild, true))], new ResourceContext(OrgA, UnitRoot, [UnitRoot])).Allowed);
    }

    [Fact]
    public void Role_grant_applies_in_intersection_with_assignment_scope()
    {
        // Rollens rättighet är global men tilldelningen gäller organisation A.
        var grant = Allow(Scope.Global, Scope.Organisation(OrgA));
        Assert.True(AccessRules.Decide([grant], new ResourceContext(OrgA)).Allowed);
        Assert.False(AccessRules.Decide([grant], new ResourceContext(OrgB)).Allowed);
        Assert.False(AccessRules.Decide([grant], null).Allowed);
    }

    [Fact]
    public void Module_and_resource_scopes_match_exactly()
    {
        var id = Guid.NewGuid();
        Assert.True(AccessRules.Decide([Allow(Scope.Module("goods"))], new ResourceContext(OrgA, ModuleId: "goods")).Allowed);
        Assert.False(AccessRules.Decide([Allow(Scope.Module("goods"))], new ResourceContext(OrgA, ModuleId: "orders")).Allowed);
        Assert.True(AccessRules.Decide([Allow(Scope.ForResource(id))], new ResourceContext(OrgA, ResourceId: id)).Allowed);
        Assert.False(AccessRules.Decide([Allow(Scope.ForResource(id))], new ResourceContext(OrgA, ResourceId: Guid.NewGuid())).Allowed);
    }

    [Fact]
    public void Any_scope_is_closed_by_global_deny()
    {
        Assert.True(AccessRules.AllowedInAnyScope([Allow(Scope.Organisation(OrgA))]));
        Assert.False(AccessRules.AllowedInAnyScope([Allow(Scope.Organisation(OrgA)), Deny()]));
        Assert.False(AccessRules.AllowedInAnyScope([]));
    }
}
