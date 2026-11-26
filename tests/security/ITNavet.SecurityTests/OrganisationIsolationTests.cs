using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ITNavet.TestSupport;

namespace ITNavet.SecurityTests;

/// <summary>SEC-01 (register), SEC-02, SEC-03 och SEC-18: dataseparering mellan kommun och bolag.</summary>
public class OrganisationIsolationTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    private readonly TestData _data = new(app);

    private async Task<(ApiClient Client, Guid UserId, Guid Municipality, Guid Company, Guid PersonA, Guid PersonB)> SetupAsync(string name)
    {
        var municipality = await _data.MunicipalityAsync();
        var company = await _data.CompanyAsync($"Bolag {name}");
        var personA = await _data.PersonAsync($"Anna i kommunen {name}", municipality);
        var personB = await _data.PersonAsync($"Bertil i bolaget {name}", company);
        var password = $"isolering-{name}-1234";
        var user = await app.CreateUserAsync(name, password);
        var reader = await _data.RoleAsync("test.people-reader", "core.people.read", "core.people.manage");
        await _data.AssignAsync(user.Id, reader, "organisation", municipality);
        return (await app.LoginAsync(name, password), user.Id, municipality, company, personA, personB);
    }

    [Fact]
    public async Task Municipality_user_cannot_read_update_or_find_company_person_by_id()
    {
        var (client, _, _, _, personA, personB) = await SetupAsync("iso.read");

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/v1/people/{personA}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/people/{personB}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PutAsync($"/api/v1/people/{personB}", new { phone = "123" }, "\"1\"")).StatusCode);

        var search = await client.GetOkAsync("/api/v1/people?q=Bertil");
        Assert.Equal(0, search.GetProperty("total").GetInt32());
        Assert.Empty(search.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task Hidden_people_do_not_affect_counts_or_pages()
    {
        var (client, _, municipality, company, _, _) = await SetupAsync("iso.count");
        for (var i = 0; i < 5; i++)
        {
            await _data.PersonAsync($"Zeta dold {i}", company);
        }

        await _data.PersonAsync("Zeta synlig", municipality);
        var page = await client.GetOkAsync("/api/v1/people?q=Zeta&pageSize=2");
        Assert.Equal(1, page.GetProperty("total").GetInt32());
        Assert.Equal("Zeta synlig", page.GetProperty("items")[0].GetProperty("displayName").GetString());
    }

    [Fact]
    public async Task Company_membership_under_municipality_gives_no_access_to_company_organisation()
    {
        var (client, _, municipality, company, _, _) = await SetupAsync("iso.org");
        var orgRole = await _data.RoleAsync("test.org-reader", "core.organisations.read");
        var userId = await _data.UserIdAsync("iso.org");
        await _data.AssignAsync(userId, orgRole, "organisation", municipality);

        var orgs = (await client.GetOkAsync("/api/v1/organisations")).EnumerateArray().Select(o => o.GetProperty("id").GetGuid()).ToList();
        Assert.Contains(municipality, orgs);
        Assert.DoesNotContain(company, orgs);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/organisations/{company}")).StatusCode);
    }

    [Fact]
    public async Task Role_allow_and_direct_user_deny_on_same_scope_denies_in_list_and_detail()
    {
        var (client, userId, municipality, _, personA, _) = await SetupAsync("iso.deny");
        await _data.GrantAsync(userId, "core.people.read", "deny", "organisation", municipality);

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/people/{personA}")).StatusCode);
        var list = await client.GetAsync("/api/v1/people");
        if (list.StatusCode == HttpStatusCode.OK)
        {
            Assert.Equal(0, (await list.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("total").GetInt32());
        }
        else
        {
            Assert.Equal(HttpStatusCode.Forbidden, list.StatusCode);
        }
    }

    [Fact]
    public async Task Deny_on_subunit_hides_only_that_subunit()
    {
        var municipality = await _data.MunicipalityAsync();
        var school = await _data.UnitAsync(municipality, null, "Skolförvaltningen");
        var secret = await _data.UnitAsync(municipality, school, "Elevhälsan");
        var visible = await _data.PersonAsync("Synlig lärare", municipality, school);
        var hidden = await _data.PersonAsync("Dold kurator", municipality, secret);
        var user = await app.CreateUserAsync("iso.unit", "enhetsavslag-1234");
        var role = await _data.RoleAsync("test.people-reader", "core.people.read", "core.people.manage");
        await _data.AssignAsync(user.Id, role, "organisation_unit", school, includeDescendants: true);
        await _data.GrantAsync(user.Id, "core.people.read", "deny", "organisation_unit", secret);
        using var client = await app.LoginAsync("iso.unit", "enhetsavslag-1234");

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/v1/people/{visible}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/people/{hidden}")).StatusCode);
        var ids = (await client.GetOkAsync("/api/v1/people?pageSize=100")).GetProperty("items").EnumerateArray().Select(p => p.GetProperty("id").GetGuid()).ToList();
        Assert.Contains(visible, ids);
        Assert.DoesNotContain(hidden, ids);
    }

    [Fact]
    public async Task Removed_assignment_stops_access_on_next_request()
    {
        var (client, userId, _, _, personA, _) = await SetupAsync("iso.revoke");
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/v1/people/{personA}")).StatusCode);
        await app.Database.ExecuteAsync("DELETE FROM core_role_assignment WHERE user_id = @userId", new { userId });
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/v1/people/{personA}")).StatusCode);
    }

    [Fact]
    public async Task Unit_cannot_be_moved_to_another_organisation()
    {
        var municipality = await _data.MunicipalityAsync();
        var company = await _data.CompanyAsync("Bolag flytt");
        var unit = await _data.UnitAsync(municipality, null, "Flyttbar");
        var foreign = await _data.UnitAsync(company, null, "Bolagets enhet");
        var admin = await app.AdminAsync();

        var response = await admin.PostAsync($"/api/v1/organisation-units/{unit}/move", new { parentId = foreign, preview = false });
        Assert.Equal(HttpStatusCode.PreconditionRequired, response.StatusCode);
        response = await admin.SendAsync(HttpMethod.Post, $"/api/v1/organisation-units/{unit}/move", new { parentId = foreign, preview = false }, ifMatch: "\"1\"");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal($"/{unit:D}/", await app.Database.ScalarAsync<string>("SELECT path FROM core_organisation_unit WHERE id = @unit", new { unit }));
    }

    [Fact]
    public async Task Moving_unit_previews_inherited_rights_before_changing_access()
    {
        var municipality = await _data.MunicipalityAsync();
        var social = await _data.UnitAsync(municipality, null, "Socialförvaltningen");
        var moving = await _data.UnitAsync(municipality, null, "Flyttande enhet");
        var person = await _data.PersonAsync("Person i flyttande enhet", municipality, moving);
        var user = await app.CreateUserAsync("iso.move", "enhetsflytt-12345");
        var role = await _data.RoleAsync("test.people-reader", "core.people.read", "core.people.manage");
        await _data.AssignAsync(user.Id, role, "organisation_unit", social, includeDescendants: true);
        using var client = await app.LoginAsync("iso.move", "enhetsflytt-12345");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/people/{person}")).StatusCode);

        var admin = await app.AdminAsync();
        var preview = await admin.SendAsync(HttpMethod.Post, $"/api/v1/organisation-units/{moving}/move", new { parentId = social, preview = true }, ifMatch: "\"1\"");
        var body = await preview.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(body.GetProperty("applied").GetBoolean());
        Assert.Contains(body.GetProperty("impacts").EnumerateArray(), i => i.GetProperty("principal").GetString() == "iso.move");
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync($"/api/v1/people/{person}")).StatusCode);

        var apply = await admin.SendAsync(HttpMethod.Post, $"/api/v1/organisation-units/{moving}/move", new { parentId = social, preview = false }, ifMatch: "\"1\"");
        Assert.Equal(HttpStatusCode.OK, apply.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/v1/people/{person}")).StatusCode);
        Assert.True(await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_audit_event WHERE operation = 'org.unit.moved'") >= 1);
    }

    [Fact]
    public async Task Person_update_rejects_unknown_fields_and_requires_current_version()
    {
        var (client, _, _, _, personA, _) = await SetupAsync("iso.mass");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsync($"/api/v1/people/{personA}", new { homeOrganisationId = Guid.NewGuid() }, "\"1\"")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PutAsync($"/api/v1/people/{personA}", new { id = Guid.NewGuid() }, "\"1\"")).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionRequired, (await client.PutAsync($"/api/v1/people/{personA}", new { phone = "1" }, null)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.PutAsync($"/api/v1/people/{personA}", new { phone = "010-123" }, "\"1\"")).StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, (await client.PutAsync($"/api/v1/people/{personA}", new { phone = "010-456" }, "\"1\"")).StatusCode);
    }

    [Fact]
    public async Task Search_input_with_sql_metacharacters_is_treated_as_text()
    {
        var (client, _, _, _, _, _) = await SetupAsync("iso.sqli");
        foreach (var q in new[] { "' OR '1'='1", "%", "_", "\\", "'; DROP TABLE core_person; --" })
        {
            var result = await client.GetOkAsync($"/api/v1/people?q={Uri.EscapeDataString(q)}");
            Assert.Equal(0, result.GetProperty("total").GetInt32());
        }

        Assert.True(await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_person") > 0);
    }
}
