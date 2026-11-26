using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ITNavet.TestSupport;

namespace ITNavet.SecurityTests;

/// <summary>SEC-04: en delegerad behörighetsadministratör kan inte ge sig själv, andra eller en grupp mer än delegeringen.</summary>
public class DelegationSecurityTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    private readonly TestData _data = new(app);
    private const string Password = "delegerad-admin-1234";

    private async Task<(ApiClient Admin, Guid AdminId, Guid Target, Guid OrgA, Guid OrgB, Guid ReaderRole, Guid WiderRole)> SetupAsync(string name)
    {
        var orgA = await _data.MunicipalityAsync();
        var orgB = await _data.CompanyAsync($"Bolag {name}");
        var reader = await _data.RoleAsync("test.reader", "core.people.read");
        var wider = await _data.RoleAsync("test.wider", "core.people.read", "core.people.manage");
        var permAdmin = await app.Database.ScalarAsync<Guid>("SELECT id FROM core_role WHERE role_key = 'core.permission_admin'");
        var admin = await app.CreateUserAsync(name, Password);
        await _data.AssignAsync(admin.Id, permAdmin, "organisation", orgA);
        await _data.DelegateAsync(admin.Id, "core.people.read", "organisation", orgA);
        var target = await app.CreateUserAsync($"{name}.target", Password);
        return (await app.LoginAsync(name, Password), admin.Id, target.Id, orgA, orgB, reader, wider);
    }

    private static object Assignment(Guid user, Guid role, string type, Guid? id, bool preview = false) =>
        new { userId = user, roleId = role, scope = new { type, id = id?.ToString(), includeDescendants = false }, preview };

    [Fact]
    public async Task Delegated_admin_can_assign_within_delegation()
    {
        var (admin, _, target, orgA, _, reader, _) = await SetupAsync("deleg.ok");
        var response = await admin.PostAsync("/api/v1/admin/role-assignments", Assignment(target, reader, "organisation", orgA));
        await ApiClient.EnsureAsync(response, HttpStatusCode.OK);
        Assert.Equal(1, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_audit_event WHERE operation = 'access.assignment.added' AND resource_id = @t", new { t = target.ToString() }));
    }

    [Fact]
    public async Task Delegated_admin_cannot_assign_in_other_organisation_or_globally()
    {
        var (admin, _, target, _, orgB, reader, _) = await SetupAsync("deleg.scope");
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync("/api/v1/admin/role-assignments", Assignment(target, reader, "organisation", orgB))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync("/api/v1/admin/role-assignments", Assignment(target, reader, "global", null))).StatusCode);
        Assert.Equal(0, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_role_assignment WHERE user_id = @target", new { target }));
        Assert.True(await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_audit_event WHERE operation = 'access.assignment.refused'") >= 2);
    }

    [Fact]
    public async Task Delegated_admin_cannot_assign_role_with_more_permissions_than_delegated()
    {
        var (admin, _, target, orgA, _, _, wider) = await SetupAsync("deleg.wider");
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync("/api/v1/admin/role-assignments", Assignment(target, wider, "organisation", orgA))).StatusCode);
        var preview = await admin.PostOkAsync("/api/v1/admin/role-assignments", Assignment(target, wider, "organisation", orgA, preview: true));
        Assert.Equal("NotDelegated", preview.GetProperty("refusal").GetString());
    }

    [Fact]
    public async Task Delegated_admin_cannot_give_self_anything()
    {
        var (admin, adminId, _, orgA, _, reader, _) = await SetupAsync("deleg.self");
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync("/api/v1/admin/role-assignments", Assignment(adminId, reader, "organisation", orgA))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync("/api/v1/admin/grants",
            new { userId = adminId, permissionKey = "core.people.read", effect = "allow", scope = new { type = "organisation", id = orgA.ToString() } })).StatusCode);
    }

    [Fact]
    public async Task Delegated_admin_cannot_make_anyone_sysadmin()
    {
        var (admin, adminId, target, orgA, _, _, _) = await SetupAsync("deleg.sys");
        var sysadmin = await app.Database.ScalarAsync<Guid>("SELECT id FROM core_role WHERE role_key = 'core.sysadmin'");
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync("/api/v1/admin/role-assignments", Assignment(target, sysadmin, "organisation", orgA))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync("/api/v1/admin/role-assignments", Assignment(adminId, sysadmin, "global", null))).StatusCode);
    }

    [Fact]
    public async Task Delegated_admin_cannot_map_a_group_beyond_delegation()
    {
        var (admin, _, _, orgA, orgB, reader, wider) = await SetupAsync("deleg.group");
        object Mapping(Guid role, Guid org) => new { issuer = "https://idp", groupId = "g-1", description = "test", roleId = role, scope = new { type = "organisation", id = org.ToString() } };

        // Saknar core.group_mappings.manage helt.
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync("/api/v1/admin/group-mappings", Mapping(reader, orgA))).StatusCode);

        var adminId = await _data.UserIdAsync("deleg.group");
        await _data.GrantAsync(adminId, "core.group_mappings.manage", "allow", "organisation", orgA);
        await ApiClient.EnsureAsync(await admin.PostAsync("/api/v1/admin/group-mappings", Mapping(reader, orgA)), HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync("/api/v1/admin/group-mappings", Mapping(reader, orgB))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync("/api/v1/admin/group-mappings", Mapping(wider, orgA))).StatusCode);
    }

    [Fact]
    public async Task Sysadmin_global_assignment_requires_reauthentication()
    {
        var target = await app.CreateUserAsync("deleg.reauth.target", Password);
        var reader = await _data.RoleAsync("test.reader", "core.people.read");
        using var fresh = await app.LoginAdminAsync();
        var response = await fresh.PostAsync("/api/v1/admin/role-assignments", Assignment(target.Id, reader, "global", null));
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("reauthentication_required", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString(), StringComparison.Ordinal);

        await app.ReauthenticateAsync(fresh, ItNavetApp.AdminUserName, ItNavetApp.AdminPassword);
        await ApiClient.EnsureAsync(await fresh.PostAsync("/api/v1/admin/role-assignments", Assignment(target.Id, reader, "global", null)), HttpStatusCode.OK);
    }

    [Fact]
    public async Task Sysadmin_cannot_map_group_to_protected_role()
    {
        var admin = await app.AdminAsync();
        var sysadmin = await app.Database.ScalarAsync<Guid>("SELECT id FROM core_role WHERE role_key = 'core.sysadmin'");
        var response = await admin.PostAsync("/api/v1/admin/group-mappings",
            new { issuer = "https://idp", groupId = "it-admins", description = "test", roleId = sysadmin, scope = new { type = "global" } });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task System_roles_cannot_be_edited_through_api()
    {
        var admin = await app.AdminAsync();
        var sysadmin = await app.Database.ScalarAsync<Guid>("SELECT id FROM core_role WHERE role_key = 'core.sysadmin'");
        var response = await admin.PutAsync($"/api/v1/admin/roles/{sysadmin}/permissions", new { permissions = Array.Empty<object>(), preview = false }, "\"1\"");
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task Delegation_cannot_be_created_by_permission_admin()
    {
        var (admin, _, target, orgA, _, _, _) = await SetupAsync("deleg.chain");
        var response = await admin.PostAsync("/api/v1/admin/delegations",
            new { userId = target, permissionKey = "core.people.read", scope = new { type = "organisation", id = orgA.ToString() } });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }
}
