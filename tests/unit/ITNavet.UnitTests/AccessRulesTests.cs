using ITNavet.Core.Security;

namespace ITNavet.UnitTests;

public class AccessRulesTests
{
    private static readonly Guid OrgA = Guid.NewGuid();
    private static readonly Guid OrgB = Guid.NewGuid();

    private static MatchingGrant Allow(ScopeType scope = ScopeType.Global, Guid? id = null) =>
        new(GrantEffect.Allow, scope, id, GrantSourceKind.Role, "role");

    private static MatchingGrant Deny(ScopeType scope = ScopeType.Global, Guid? id = null) =>
        new(GrantEffect.Deny, scope, id, GrantSourceKind.DirectUser, "");

    [Fact]
    public void No_grants_means_deny()
    {
        Assert.False(AccessRules.Decide([], null).Allowed);
    }

    [Fact]
    public void Global_allow_allows()
    {
        Assert.True(AccessRules.Decide([Allow()], null).Allowed);
    }

    [Fact]
    public void Matching_deny_wins_over_allow_regardless_of_order()
    {
        Assert.False(AccessRules.Decide([Allow(), Deny()], null).Allowed);
        Assert.False(AccessRules.Decide([Deny(), Allow()], null).Allowed);
    }

    [Fact]
    public void Deny_reason_names_the_source()
    {
        var decision = AccessRules.Decide([Allow(), Deny()], null);
        Assert.Contains("direkt användartilldelning", decision.Reason, StringComparison.Ordinal);
    }

    [Fact]
    public void Organisation_scoped_allow_never_applies_to_operation_without_resource()
    {
        Assert.False(AccessRules.Decide([Allow(ScopeType.Organisation, OrgA)], null).Allowed);
    }

    [Fact]
    public void Organisation_scoped_allow_applies_only_to_same_organisation()
    {
        Assert.True(AccessRules.Decide([Allow(ScopeType.Organisation, OrgA)], new ResourceContext(OrgA)).Allowed);
        Assert.False(AccessRules.Decide([Allow(ScopeType.Organisation, OrgA)], new ResourceContext(OrgB)).Allowed);
    }

    [Fact]
    public void Deny_in_other_organisation_does_not_affect_allowed_organisation()
    {
        var grants = new[] { Allow(ScopeType.Organisation, OrgA), Deny(ScopeType.Organisation, OrgB) };
        Assert.True(AccessRules.Decide(grants, new ResourceContext(OrgA)).Allowed);
        Assert.False(AccessRules.Decide(grants, new ResourceContext(OrgB)).Allowed);
    }

    [Theory]
    [InlineData(ScopeType.OrganisationUnit)]
    [InlineData(ScopeType.Module)]
    public void Scopes_not_yet_supported_never_allow(ScopeType scope)
    {
        // Leverans A: oimplementerade scopes får inte tolkas tillåtande.
        Assert.False(AccessRules.Decide([Allow(scope, OrgA)], new ResourceContext(OrgA)).Allowed);
    }
}
