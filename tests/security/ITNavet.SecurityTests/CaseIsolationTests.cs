using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ITNavet.TestSupport;

namespace ITNavet.SecurityTests;

/// <summary>
/// SEC-01 och SEC-06 för ärenden: en användare i organisation A kan inte läsa, ändra, exportera,
/// söka fram, kommentera eller hämta bilagor till ett ärende i B genom att byta ID.
/// </summary>
public class CaseIsolationTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    private readonly TestData _data = new(app);

    private async Task<ApiClient> HandlerInAsync(string name, Guid org)
    {
        var user = await app.CreateUserAsync(name, $"isolering-{name}-1");
        var role = await _data.RoleAsync("test.case-handler", "core.cases.read", "core.cases.create", "core.cases.update", "core.cases.export", "core.comments.internal");
        await _data.AssignAsync(user.Id, role, "organisation", org);
        return await app.LoginAsync(name, $"isolering-{name}-1");
    }

    private static async Task<(Guid Id, Guid AttachmentId, Guid CommentId)> CaseWithFileAsync(ApiClient client, Guid org, string title)
    {
        var created = await client.PostAsync("/api/v1/cases", new { organisationId = org, title });
        await ApiClient.EnsureAsync(created, HttpStatusCode.Created);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var file = await (await client.UploadAsync($"/api/v1/resources/{id}/attachments", "hemlig.txt", "hemligt innehåll"u8.ToArray())).Content.ReadFromJsonAsync<JsonElement>();
        var comment = await client.PostOkAsync($"/api/v1/resources/{id}/comments", new { body = "hemlig kommentar", format = "text" });
        return (id, file.GetProperty("id").GetGuid(), comment.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Company_case_is_invisible_to_municipality_handler_on_every_path()
    {
        var municipality = await _data.MunicipalityAsync();
        var company = await _data.CompanyAsync("Bolaget AB");
        using var a = await HandlerInAsync("sec01.a", municipality);
        using var b = await HandlerInAsync("sec01.b", company);
        var (own, ownFile, _) = await CaseWithFileAsync(a, municipality, "Kommunens ärende");
        var (other, otherFile, otherComment) = await CaseWithFileAsync(b, company, "Bolagets hemliga ärende");

        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync($"/api/v1/cases/{other}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync($"/api/v1/cases/{other}/history")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.PutAsync($"/api/v1/cases/{other}", new { title = "kapad" }, "\"1\"")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.SendAsync(HttpMethod.Post, $"/api/v1/cases/{other}/status", new { status = "in_progress" }, ifMatch: "\"1\"")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync($"/api/v1/resources/{other}/comments")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.PostAsync($"/api/v1/resources/{other}/comments", new { body = "x", format = "text" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.PutAsync($"/api/v1/resources/{other}/comments/{otherComment}", new { body = "x" }, "\"1\"")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync($"/api/v1/resources/{other}/attachments")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.UploadAsync($"/api/v1/resources/{other}/attachments", "x.txt", "x"u8.ToArray())).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync($"/api/v1/resources/{other}/attachments/{otherFile}/content")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await a.DeleteAsync($"/api/v1/resources/{other}/attachments/{otherFile}")).StatusCode);

        // Fil-ID från bolaget under en egen resurs ger ingenting.
        Assert.Equal(HttpStatusCode.NotFound, (await a.GetAsync($"/api/v1/resources/{own}/attachments/{otherFile}/content")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await a.GetAsync($"/api/v1/resources/{own}/attachments/{ownFile}/content")).StatusCode);

        var list = await a.GetOkAsync("/api/v1/cases?q=hemliga");
        Assert.Equal(0, list.GetProperty("total").GetInt32());
        var search = await a.GetOkAsync("/api/v1/search?q=hemliga");
        Assert.Equal(0, search.GetProperty("caseTotal").GetInt32());
        var csv = await (await a.GetAsync("/api/v1/cases/export")).Content.ReadAsStringAsync();
        Assert.DoesNotContain("Bolagets", csv, StringComparison.Ordinal);
        var byOrg = await a.GetOkAsync($"/api/v1/cases?organisationId={company}");
        Assert.Equal(0, byOrg.GetProperty("total").GetInt32());

        Assert.Equal("Bolagets hemliga ärende", await app.Database.ScalarAsync<string>("SELECT title FROM core_case WHERE id = @other", new { other }));
    }

    [Fact]
    public async Task Case_cannot_be_created_in_organisation_without_rights_or_with_hidden_person()
    {
        var municipality = await _data.MunicipalityAsync();
        var company = await _data.CompanyAsync("Skapabolaget");
        using var a = await HandlerInAsync("sec01.create", municipality);
        Assert.Equal(HttpStatusCode.Forbidden, (await a.PostAsync("/api/v1/cases", new { organisationId = company, title = "x" })).StatusCode);

        var hiddenPerson = await _data.PersonAsync("Dold person", company);
        var response = await a.PostAsync("/api/v1/cases", new { organisationId = municipality, title = "x", personId = hiddenPerson });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Mutating_case_endpoints_require_csrf_token()
    {
        var municipality = await _data.MunicipalityAsync();
        using var a = await HandlerInAsync("sec06.csrf", municipality);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.PostAsync("/api/v1/cases", new { organisationId = municipality, title = "x" }, withCsrf: false)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await a.UploadAsync($"/api/v1/resources/{Guid.NewGuid()}/attachments", "x.txt", "x"u8.ToArray(), withCsrf: false)).StatusCode);
    }

    [Fact]
    public async Task Read_only_user_cannot_change_comment_or_upload()
    {
        var municipality = await _data.MunicipalityAsync();
        using var writer = await HandlerInAsync("sec06.writer", municipality);
        var reader = await app.CreateUserAsync("sec06.reader", "bara-lasare-12345");
        var role = await _data.RoleAsync("test.case-reader", "core.cases.read");
        await _data.AssignAsync(reader.Id, role, "organisation", municipality);
        using var r = await app.LoginAsync("sec06.reader", "bara-lasare-12345");
        var (id, _, _) = await CaseWithFileAsync(writer, municipality, "Läsbart ärende");

        Assert.Equal(HttpStatusCode.OK, (await r.GetAsync($"/api/v1/cases/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await r.PutAsync($"/api/v1/cases/{id}", new { title = "x" }, "\"1\"")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await r.PostAsync($"/api/v1/resources/{id}/comments", new { body = "x", format = "text" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await r.UploadAsync($"/api/v1/resources/{id}/attachments", "x.txt", "x"u8.ToArray())).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await r.GetAsync("/api/v1/cases/export")).StatusCode);
        Assert.DoesNotContain((await r.GetOkAsync($"/api/v1/resources/{id}/comments")).EnumerateArray(), c => c.GetProperty("isInternal").GetBoolean());
    }

    [Fact]
    public async Task Integration_key_without_case_rights_sees_nothing()
    {
        var admin = await app.AdminAsync();
        var adminId = await _data.UserIdAsync(ItNavetApp.AdminUserName);
        var identity = await admin.PostOkAsync("/api/v1/admin/service-identities",
            new { name = "sec01.si", purpose = "test", ownerUserId = adminId, expiresAt = DateTime.UtcNow.AddDays(5) });
        var key = (await admin.PostOkAsync($"/api/v1/admin/service-identities/{identity.GetProperty("id").GetGuid()}/keys", new { expiresAt = DateTime.UtcNow.AddDays(2) }))
            .GetProperty("key").GetString();
        using var http = app.CreateClient().Http;
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"ApiKey {key}");
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/v1/cases")).StatusCode);
    }
}
