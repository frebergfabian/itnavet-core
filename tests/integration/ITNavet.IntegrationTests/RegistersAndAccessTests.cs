using System.Net;
using System.Text.Json;
using Dapper;
using ITNavet.Core.Security;
using ITNavet.Infrastructure.Security;
using ITNavet.TestSupport;

namespace ITNavet.IntegrationTests;

/// <summary>Leverans B: register, roller, matris, effektiv åtkomst och listfiltrets semantik.</summary>
public class RegistersAndAccessTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    private readonly TestData _data = new(app);

    [Fact]
    public async Task Admin_builds_municipality_company_and_unit_hierarchy()
    {
        var admin = await app.AdminAsync();
        var existing = await app.Database.ScalarAsync<Guid?>("SELECT id FROM core_organisation WHERE kind = 'municipality'");
        var municipality = existing ?? (await admin.PostOkAsync("/api/v1/organisations", new { name = "Exempelkommun", kind = "municipality" })).GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync("/api/v1/organisations", new { name = "Andra kommunen", kind = "municipality" })).StatusCode);

        var company = await admin.PostOkAsync("/api/v1/organisations", new { name = "Exempel Energi AB", kind = "company", organisationNumber = "556000-0000" });
        Assert.Equal(municipality, company.GetProperty("parentId").GetGuid());

        var root = await admin.PostOkAsync("/api/v1/organisation-units", new { organisationId = municipality, name = "Utbildning" });
        var child = await admin.PostOkAsync("/api/v1/organisation-units",
            new { organisationId = municipality, parentId = root.GetProperty("id").GetGuid(), name = "Grundskola", code = "GS" });
        Assert.EndsWith($"{root.GetProperty("id").GetGuid():D}/{child.GetProperty("id").GetGuid():D}/", child.GetProperty("path").GetString(), StringComparison.Ordinal);

        var foreign = await admin.PostAsync("/api/v1/organisation-units",
            new { organisationId = company.GetProperty("id").GetGuid(), parentId = root.GetProperty("id").GetGuid(), name = "Fel" });
        Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);

        var updated = await admin.PutAsync($"/api/v1/organisations/{company.GetProperty("id").GetGuid()}",
            new { name = "Exempel Energi AB", organisationNumber = "556000-0000", isActive = false }, "\"1\"");
        await ApiClient.EnsureAsync(updated, HttpStatusCode.OK);
        Assert.Equal("\"2\"", updated.Headers.ETag!.Tag);
        Assert.True(await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_audit_event WHERE operation LIKE 'org.%'") >= 4);
    }

    [Fact]
    public async Task Places_form_address_building_floor_room_hierarchy()
    {
        var admin = await app.AdminAsync();
        var address = await admin.PostOkAsync("/api/v1/places", new { kind = "address", name = "Storgatan 1" });
        var building = await admin.PostOkAsync("/api/v1/places", new { kind = "building", name = "Hus A", parentId = address.GetProperty("id").GetGuid() });
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/v1/places", new { kind = "room", name = "Rum 1", parentId = building.GetProperty("id").GetGuid() })).StatusCode);
        var floor = await admin.PostOkAsync("/api/v1/places", new { kind = "floor", name = "Plan 2", parentId = building.GetProperty("id").GetGuid() });
        await admin.PostOkAsync("/api/v1/places", new { kind = "room", name = "Rum 201", parentId = floor.GetProperty("id").GetGuid() });
        var roots = await admin.GetOkAsync("/api/v1/places");
        Assert.Contains(roots.EnumerateArray(), p => p.GetProperty("name").GetString() == "Storgatan 1");
    }

    [Fact]
    public async Task Directory_import_owns_directory_fields_and_keeps_local_fields()
    {
        var org = await _data.MunicipalityAsync();
        await _data.PersonAsync("Lokal Lisa", org, email: "lisa@example.invalid");
        var admin = await app.AdminAsync();
        var adminId = await _data.UserIdAsync(ItNavetApp.AdminUserName);
        await _data.GrantAsync(adminId, "core.people.import", "allow", "global", null);
        await _data.GrantAsync(adminId, "core.people.read", "allow", "global", null);
        await _data.GrantAsync(adminId, "core.people.manage", "allow", "global", null);

        object Row(string name, string? email) => new { source = "hr", people = new[] { new { externalId = "hr-1", displayName = name, email, homeOrganisationId = org, homeUnitId = (Guid?)null, isActive = true } } };
        var first = await admin.PostOkAsync("/api/v1/people/import", Row("Katalog Karin", "lisa@example.invalid"));
        Assert.Equal(1, first.GetProperty("created").GetInt32());
        Assert.Single(first.GetProperty("conflicts").EnumerateArray());

        var id = await app.Database.ScalarAsync<Guid>("SELECT id FROM core_person WHERE external_id = 'hr-1'");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsync($"/api/v1/people/{id}", new { displayName = "Lokalt namn" }, "\"1\"")).StatusCode);
        await ApiClient.EnsureAsync(await admin.PutAsync($"/api/v1/people/{id}", new { phone = "070-000" }, "\"1\""), HttpStatusCode.OK);

        var second = await admin.PostOkAsync("/api/v1/people/import", Row("Katalog Karin Andersson", "karin@example.invalid"));
        Assert.Equal(1, second.GetProperty("updated").GetInt32());
        var person = await admin.GetOkAsync($"/api/v1/people/{id}");
        Assert.Equal("Katalog Karin Andersson", person.GetProperty("displayName").GetString());
        Assert.Equal("070-000", person.GetProperty("phone").GetString());
        Assert.Equal("directory", person.GetProperty("source").GetString());

        var third = await admin.PostOkAsync("/api/v1/people/import", Row("Katalog Karin Andersson", "karin@example.invalid"));
        Assert.Equal(1, third.GetProperty("unchanged").GetInt32());
    }

    [Fact]
    public async Task Custom_role_change_is_previewed_and_versioned()
    {
        var admin = await app.AdminAsync();
        var role = await admin.PostOkAsync("/api/v1/admin/roles", new { roleKey = "kommun.handlaggare", name = "Handläggare", description = "Läser personer" });
        var roleId = role.GetProperty("id").GetGuid();
        var body = new { permissions = new[] { new { permissionKey = "core.people.read", effect = "allow", scope = new { type = "global" } } }, preview = true };

        var preview = await admin.SendAsync(HttpMethod.Put, $"/api/v1/admin/roles/{roleId}/permissions", body);
        var diff = await ApiPreview(preview);
        Assert.Single(diff.GetProperty("added").EnumerateArray());
        Assert.Equal(0, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_permission_grant WHERE role_id = @roleId", new { roleId }));

        var save = await admin.PutAsync($"/api/v1/admin/roles/{roleId}/permissions", body with { preview = false }, "\"1\"");
        await ApiClient.EnsureAsync(save, HttpStatusCode.OK);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await admin.PutAsync($"/api/v1/admin/roles/{roleId}/permissions", body with { preview = false }, "\"1\"")).StatusCode);

        var matrix = await admin.GetOkAsync("/api/v1/admin/matrix");
        var row = matrix.GetProperty("rows").EnumerateArray().Single(r => r.GetProperty("permissionKey").GetString() == "core.people.read");
        Assert.Contains(row.GetProperty("cells").EnumerateArray(), c => c.GetProperty("roleKey").GetString() == "kommun.handlaggare");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/v1/admin/roles", new { roleKey = "core.fake", name = "x", description = "" })).StatusCode);
    }

    private static async Task<JsonElement> ApiPreview(HttpResponseMessage response)
    {
        await ApiClient.EnsureAsync(response, HttpStatusCode.OK);
        return await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<JsonElement>(response.Content);
    }

    [Fact]
    public async Task Effective_access_explains_role_group_and_explicit_deny()
    {
        var org = await _data.MunicipalityAsync();
        var user = await app.CreateUserAsync("explain.me", "forklaring-12345");
        var role = await _data.RoleAsync("test.explain", "core.people.read", "core.places.read");
        await _data.AssignAsync(user.Id, role, "organisation", org);
        await _data.GrantAsync(user.Id, "core.places.read", "deny", "organisation", org);
        var admin = await app.AdminAsync();

        var access = await admin.GetOkAsync($"/api/v1/admin/users/{user.Id}/effective-access");
        var people = access.EnumerateArray().Single(p => p.GetProperty("permissionKey").GetString() == "core.people.read");
        Assert.True(people.GetProperty("allowedInSomeScope").GetBoolean());
        Assert.False(people.GetProperty("allowedGlobally").GetBoolean());
        Assert.Contains("roll test.explain", people.GetProperty("explanation")[0].GetString(), StringComparison.Ordinal);

        var evaluation = await admin.GetOkAsync($"/api/v1/admin/permissions/evaluate?userId={user.Id}&permission=core.places.read&organisationId={org}");
        Assert.False(evaluation.GetProperty("allowed").GetBoolean());
        Assert.Contains("Explicit avslag", evaluation.GetProperty("reason").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Admin_creates_user_who_must_enroll_and_can_be_deactivated()
    {
        var admin = await app.AdminAsync();
        var created = await admin.PostOkAsync("/api/v1/admin/users", new { userName = "ny.medarbetare", displayName = "Ny Medarbetare", password = "ett-startlosenord-99" });
        Assert.True(created.GetProperty("mfaEnrollmentRequired").GetBoolean());
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/v1/admin/users", new { userName = "kort", displayName = "K", password = "kort" })).StatusCode);

        using var user = await app.LoginAsync("ny.medarbetare", "ett-startlosenord-99");
        var id = created.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsync($"/api/v1/admin/users/{id}/deactivate")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await user.GetAsync("/api/v1/me")).StatusCode);

        var adminId = await _data.UserIdAsync(ItNavetApp.AdminUserName);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsync($"/api/v1/admin/users/{adminId}/deactivate")).StatusCode);
        var search = await admin.GetOkAsync("/api/v1/admin/users?q=medarbetare");
        Assert.Equal(1, search.GetProperty("total").GetInt32());
    }

    /// <summary>
    /// Listfiltret i SQL och detaljbeslutet i AccessRules ska ge exakt samma svar. Testet bygger
    /// slumpade kombinationer av Allow/Deny på organisationer och enheter och jämför per person.
    /// </summary>
    [Fact]
    public async Task Sql_list_filter_matches_detail_decisions()
    {
        var municipality = await _data.MunicipalityAsync();
        var company = await _data.CompanyAsync("Filterbolaget");
        var u1 = await _data.UnitAsync(municipality, null, "F1");
        var u2 = await _data.UnitAsync(municipality, u1, "F2");
        var u3 = await _data.UnitAsync(company, null, "F3");
        var homes = new (Guid Org, Guid? Unit)[] { (municipality, null), (municipality, u1), (municipality, u2), (company, null), (company, u3) };
        var people = new List<(Guid Id, Guid Org, Guid? Unit)>();
        foreach (var (org, unit) in homes)
        {
            people.Add((await _data.PersonAsync($"Filter {org}-{unit}", org, unit), org, unit));
        }

        var paths = new Dictionary<Guid, IReadOnlyList<Guid>> { [u1] = [u1], [u2] = [u1, u2], [u3] = [u3] };
        var scopes = new[]
        {
            Scope.Global, Scope.Organisation(municipality), Scope.Organisation(company),
            Scope.Unit(u1, false), Scope.Unit(u1, true), Scope.Unit(u2, false), Scope.Unit(u3, true),
        };
        var random = new Random(4711);
        for (var round = 0; round < 60; round++)
        {
            var grants = Enumerable.Range(0, random.Next(1, 4)).Select(_ => new MatchingGrant(
                random.Next(4) == 0 ? GrantEffect.Deny : GrantEffect.Allow,
                scopes[random.Next(scopes.Length)],
                GrantSourceKind.Role,
                "r",
                random.Next(3) == 0 ? scopes[random.Next(scopes.Length)] : null)).ToList();

            var p = new DynamicParameters();
            var filter = AccessSqlFilter.Build(grants, new AccessColumns("p.home_organisation_id", "p.home_unit_id", null, "p.id"), p);
            p.Add("ids", people.Select(x => x.Id).ToArray());
            await using var c = await app.Database.OpenAdminAsync();
            var visible = (await c.QueryAsync<Guid>($"SELECT p.id FROM core_person p WHERE p.id IN @ids AND {filter}", p)).ToHashSet();

            foreach (var person in people)
            {
                var ctx = new ResourceContext(person.Org, person.Unit, person.Unit is { } u ? paths[u] : null, null, person.Id);
                Assert.True(AccessRules.Decide(grants, ctx).Allowed == visible.Contains(person.Id),
                    $"Avvikelse i runda {round} för {person.Org}/{person.Unit}: {string.Join("; ", grants)}");
            }
        }
    }
}
