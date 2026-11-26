using ITNavet.Core.Security;

namespace ITNavet.UnitTests;

public class DelegationTests
{
    private static readonly Guid Actor = Guid.NewGuid();
    private static readonly Guid Target = Guid.NewGuid();
    private static readonly Guid OrgA = Guid.NewGuid();
    private static readonly Guid OrgB = Guid.NewGuid();
    private static readonly Guid Root = Guid.NewGuid();
    private static readonly Guid Child = Guid.NewGuid();

    private static UnitInfo? Units(Guid id) =>
        id == Root ? new UnitInfo(Root, OrgA, [Root]) : id == Child ? new UnitInfo(Child, OrgA, [Root, Child]) : null;

    private static AssignmentRefusal Check(Scope scope, IReadOnlyList<DelegationGrant> delegations, bool hasGlobal = false,
        bool reauth = false, bool isProtected = false, Guid? target = null, bool viaGroup = false, params string[] permissions) =>
        AssignmentPolicy.Check(
            new AssignmentRequest(Actor, viaGroup ? null : target ?? Target, permissions.Length == 0 ? ["core.people.read"] : permissions, scope, isProtected, viaGroup),
            hasGlobal, reauth, delegations, Units);

    [Fact]
    public void Delegated_permission_within_delegated_organisation_is_allowed() =>
        Assert.Equal(AssignmentRefusal.None, Check(Scope.Organisation(OrgA), [new("core.people.read", Scope.Organisation(OrgA))]));

    [Fact]
    public void Other_organisation_is_refused_even_if_company_is_under_municipality() =>
        Assert.Equal(AssignmentRefusal.NotDelegated, Check(Scope.Organisation(OrgB), [new("core.people.read", Scope.Organisation(OrgA))]));

    [Fact]
    public void Permission_outside_delegation_is_refused() =>
        Assert.Equal(AssignmentRefusal.NotDelegated,
            Check(Scope.Organisation(OrgA), [new("core.people.read", Scope.Organisation(OrgA))], permissions: ["core.people.read", "core.people.manage"]));

    [Fact]
    public void Self_assignment_is_always_refused() =>
        Assert.Equal(AssignmentRefusal.SelfModification,
            Check(Scope.Organisation(OrgA), [new("core.people.read", Scope.Organisation(OrgA))], hasGlobal: true, reauth: true, target: Actor));

    [Fact]
    public void Global_scope_requires_global_right() =>
        Assert.Equal(AssignmentRefusal.ProtectedRequiresGlobalRight, Check(Scope.Global, [new("core.people.read", Scope.Global)]));

    [Fact]
    public void Protected_role_requires_global_right_and_reauthentication()
    {
        Assert.Equal(AssignmentRefusal.ProtectedRequiresGlobalRight, Check(Scope.Organisation(OrgA), [], isProtected: true));
        Assert.Equal(AssignmentRefusal.ReauthenticationRequired, Check(Scope.Organisation(OrgA), [], hasGlobal: true, isProtected: true));
        Assert.Equal(AssignmentRefusal.None, Check(Scope.Organisation(OrgA), [], hasGlobal: true, reauth: true, isProtected: true));
    }

    [Fact]
    public void Protected_role_can_never_be_group_mapped() =>
        Assert.Equal(AssignmentRefusal.ProtectedRoleNotMappable, Check(Scope.Global, [], hasGlobal: true, reauth: true, isProtected: true, viaGroup: true));

    [Fact]
    public void Group_mapping_follows_same_delegation_limits()
    {
        Assert.Equal(AssignmentRefusal.None, Check(Scope.Organisation(OrgA), [new("core.people.read", Scope.Organisation(OrgA))], viaGroup: true));
        Assert.Equal(AssignmentRefusal.NotDelegated, Check(Scope.Organisation(OrgB), [new("core.people.read", Scope.Organisation(OrgA))], viaGroup: true));
    }

    [Fact]
    public void Unit_delegation_with_descendants_covers_subunit_but_not_parent()
    {
        var delegations = new[] { new DelegationGrant("core.people.read", Scope.Unit(Root, true)) };
        Assert.Equal(AssignmentRefusal.None, Check(Scope.Unit(Child, false), delegations));
        Assert.Equal(AssignmentRefusal.None, Check(Scope.Unit(Child, true), delegations));
        Assert.Equal(AssignmentRefusal.NotDelegated, Check(Scope.Organisation(OrgA), delegations));
    }

    [Fact]
    public void Unit_delegation_without_descendants_cannot_grant_descendants()
    {
        var delegations = new[] { new DelegationGrant("core.people.read", Scope.Unit(Root, false)) };
        Assert.Equal(AssignmentRefusal.None, Check(Scope.Unit(Root, false), delegations));
        Assert.Equal(AssignmentRefusal.NotDelegated, Check(Scope.Unit(Root, true), delegations));
        Assert.Equal(AssignmentRefusal.NotDelegated, Check(Scope.Unit(Child, false), delegations));
    }

    [Fact]
    public void Organisation_delegation_covers_its_units() =>
        Assert.Equal(AssignmentRefusal.None, Check(Scope.Unit(Child, true), [new("core.people.read", Scope.Organisation(OrgA))]));

    [Fact]
    public void Unknown_unit_is_never_contained() =>
        Assert.Equal(AssignmentRefusal.NotDelegated, Check(Scope.Unit(Guid.NewGuid(), false), [new("core.people.read", Scope.Organisation(OrgA))]));
}
