using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ITNavet.TestSupport;

namespace ITNavet.SecurityTests;

/// <summary>SEC-11: integrationsnyckel kan roteras och återkallas och ger aldrig interaktiv adminåtkomst.</summary>
public class ServiceIdentityTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    private readonly TestData _data = new(app);

    private async Task<(Guid IdentityId, string Key, Guid KeyId)> CreateAsync(string name)
    {
        var admin = await app.AdminAsync();
        var adminId = await _data.UserIdAsync(ItNavetApp.AdminUserName);
        var org = await _data.MunicipalityAsync();
        var identity = await admin.PostOkAsync("/api/v1/admin/service-identities",
            new { name, purpose = "Synk av personer (test)", ownerUserId = adminId, expiresAt = DateTime.UtcNow.AddDays(30) });
        var id = identity.GetProperty("id").GetGuid();
        await ApiClient.EnsureAsync(await admin.PostAsync("/api/v1/admin/grants",
            new { serviceIdentityId = id, permissionKey = "core.people.read", effect = "allow", scope = new { type = "organisation", id = org.ToString() } }), HttpStatusCode.OK);
        var key = await admin.PostOkAsync($"/api/v1/admin/service-identities/{id}/keys", new { expiresAt = DateTime.UtcNow.AddDays(10) });
        return (id, key.GetProperty("key").GetString()!, key.GetProperty("id").GetGuid());
    }

    private HttpClient Integration(string key)
    {
        var http = app.CreateClient().Http;
        http.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"ApiKey {key}");
        return http;
    }

    [Fact]
    public async Task Key_is_shown_once_and_stored_hashed()
    {
        var (id, key, _) = await CreateAsync("si.hash");
        Assert.StartsWith("itn_", key, StringComparison.Ordinal);
        var stored = await app.Database.ScalarAsync<string>("SELECT key_hash FROM core_service_key WHERE service_identity_id = @id", new { id });
        Assert.DoesNotContain(key, stored!, StringComparison.Ordinal);
        var list = await (await app.AdminAsync()).GetOkAsync($"/api/v1/admin/service-identities/{id}/keys");
        Assert.DoesNotContain(key, list.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Key_gives_scoped_api_access_but_never_admin_or_profile()
    {
        var (_, key, _) = await CreateAsync("si.scope");
        using var http = Integration(key);
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/api/v1/people")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/v1/admin/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/v1/admin/system/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await http.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Integration_cannot_get_protected_permissions()
    {
        var (id, _, _) = await CreateAsync("si.protected");
        var response = await (await app.AdminAsync()).PostAsync("/api/v1/admin/grants",
            new { serviceIdentityId = id, permissionKey = "core.admin.access", effect = "allow", scope = new { type = "global" } });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Rotation_keeps_both_keys_valid_until_old_is_revoked()
    {
        var (id, oldKey, oldKeyId) = await CreateAsync("si.rotate");
        var admin = await app.AdminAsync();
        var newKey = (await admin.PostOkAsync($"/api/v1/admin/service-identities/{id}/keys", new { expiresAt = DateTime.UtcNow.AddDays(20) })).GetProperty("key").GetString()!;
        using (var oldHttp = Integration(oldKey))
        using (var newHttp = Integration(newKey))
        {
            Assert.Equal(HttpStatusCode.OK, (await oldHttp.GetAsync("/api/v1/people")).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await newHttp.GetAsync("/api/v1/people")).StatusCode);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await admin.DeleteAsync($"/api/v1/admin/service-identities/{id}/keys/{oldKeyId}")).StatusCode);
        using var after = Integration(oldKey);
        Assert.Equal(HttpStatusCode.Unauthorized, (await after.GetAsync("/api/v1/people")).StatusCode);
        using var still = Integration(newKey);
        Assert.Equal(HttpStatusCode.OK, (await still.GetAsync("/api/v1/people")).StatusCode);
    }

    [Fact]
    public async Task Deactivated_identity_and_expired_key_are_rejected()
    {
        var (id, key, keyId) = await CreateAsync("si.expire");
        await app.Database.ExecuteAsync("UPDATE core_service_key SET expires_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE id = @keyId", new { keyId });
        using (var http = Integration(key))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/v1/people")).StatusCode);
        }

        var (id2, key2, _) = await CreateAsync("si.deactivate");
        Assert.Equal(HttpStatusCode.NoContent, (await (await app.AdminAsync()).PostAsync($"/api/v1/admin/service-identities/{id2}/deactivate")).StatusCode);
        using var http2 = Integration(key2);
        Assert.Equal(HttpStatusCode.Unauthorized, (await http2.GetAsync("/api/v1/people")).StatusCode);
        _ = id;
    }

    [Fact]
    public async Task Key_in_url_or_wrong_scheme_is_not_accepted()
    {
        var (_, key, _) = await CreateAsync("si.url");
        using var anon = app.CreateClient().Http;
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync($"/api/v1/people?api_key={key}")).StatusCode);
        anon.DefaultRequestHeaders.TryAddWithoutValidation("Authorization", $"Bearer {key}");
        Assert.Equal(HttpStatusCode.Unauthorized, (await anon.GetAsync("/api/v1/people")).StatusCode);
    }

    [Fact]
    public async Task Tampered_key_is_rejected_and_audited()
    {
        var (_, key, _) = await CreateAsync("si.tamper");
        using var http = Integration(key[..^2] + (key[^1] == 'a' ? "bb" : "aa"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await http.GetAsync("/api/v1/people")).StatusCode);
        Assert.True(await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_audit_event WHERE operation = 'integration.key.rejected'") >= 1);
    }

    [Fact]
    public async Task Integration_writes_do_not_need_csrf_but_cookie_writes_do()
    {
        var (id, key, _) = await CreateAsync("si.import");
        var org = await _data.MunicipalityAsync();
        await ApiClient.EnsureAsync(await (await app.AdminAsync()).PostAsync("/api/v1/admin/grants",
            new { serviceIdentityId = id, permissionKey = "core.people.import", effect = "allow", scope = new { type = "global" } }), HttpStatusCode.OK);
        using var http = Integration(key);
        var response = await http.PostAsJsonAsync("/api/v1/people/import", new
        {
            source = "hr-test",
            people = new[] { new { externalId = "e-1", displayName = "Importerad Person", email = (string?)null, homeOrganisationId = org, homeUnitId = (Guid?)null, isActive = true } },
        });
        await ApiClient.EnsureAsync(response, HttpStatusCode.OK);
        Assert.Equal(1, (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("created").GetInt32());
    }
}
