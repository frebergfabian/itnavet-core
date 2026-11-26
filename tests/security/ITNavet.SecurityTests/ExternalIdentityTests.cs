using System.Net;
using System.Text.Json;
using ITNavet.TestSupport;

namespace ITNavet.SecurityTests;

/// <summary>SEC-05: förfalskad issuer, manipulerat callback och ofullständiga gruppanspråk ger ingen utökad åtkomst.</summary>
public class ExternalIdentityTests(OidcApp app) : IClassFixture<OidcApp>
{
    private readonly TestData _data = new(app);

    private async Task MapGroupAsync(string group)
    {
        var org = await _data.MunicipalityAsync();
        var role = await _data.RoleAsync("test.people-reader", "core.people.read");
        await app.Database.ExecuteAsync(
            """
            INSERT INTO core_group_mapping (id, issuer, group_id, description, role_id, scope_type, scope_id, created_at)
            VALUES (UUID(), @issuer, @group, 'test', @role, 'organisation', @org, UTC_TIMESTAMP(6))
            """, new { issuer = FakeOidcProvider.Issuer, group, role, org = org.ToString() });
    }

    private static async Task<bool> CanReadPeopleAsync(ApiClient client) =>
        (await client.GetAsync("/api/v1/people")).StatusCode == HttpStatusCode.OK;

    [Fact]
    public async Task Valid_login_creates_federated_session_with_group_access()
    {
        await MapGroupAsync("grp-readers");
        var (client, callback) = await app.ExternalLoginAsync(new FakeIdentity { Groups = ["grp-readers"] });
        Assert.Equal(HttpStatusCode.Redirect, callback.StatusCode);
        Assert.Equal("/", callback.Headers.Location!.OriginalString);
        var me = await client.GetOkAsync("/api/v1/me");
        Assert.Contains("core.people.read", me.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()));
        Assert.True(await CanReadPeopleAsync(client));
    }

    [Fact]
    public async Task Federated_session_never_reaches_admin()
    {
        var (client, _) = await app.ExternalLoginAsync(new FakeIdentity { Groups = [] });
        var userId = (await client.GetOkAsync("/api/v1/me")).GetProperty("id").GetGuid();
        var sysadmin = await app.Database.ScalarAsync<Guid>("SELECT id FROM core_role WHERE role_key = 'core.sysadmin'");
        await _data.AssignAsync(userId, sysadmin, "global", null);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/audit")).StatusCode);
    }

    [Fact]
    public async Task Forged_issuer_gives_no_session()
    {
        var (client, callback) = await app.ExternalLoginAsync(new FakeIdentity { ForgedIssuer = "https://evil.test", Groups = ["grp-readers"] });
        Assert.Equal("/login?error=external", callback.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Token_signed_with_unknown_key_or_wrong_audience_gives_no_session()
    {
        var (c1, r1) = await app.ExternalLoginAsync(new FakeIdentity { SignWithUnknownKey = true });
        Assert.Equal("/login?error=external", r1.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c1.GetAsync("/api/v1/me")).StatusCode);

        var (c2, r2) = await app.ExternalLoginAsync(new FakeIdentity { Audience = "another-client" });
        Assert.Equal("/login?error=external", r2.Headers.Location!.OriginalString);
        Assert.Equal(HttpStatusCode.Unauthorized, (await c2.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Manipulated_state_gives_no_session()
    {
        var (client, callback) = await app.ExternalLoginAsync(new FakeIdentity(),
            cb => System.Text.RegularExpressions.Regex.Replace(cb, "state=[^&]+", "state=manipulerad"));
        Assert.NotEqual("/", callback.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Callback_without_login_start_is_rejected()
    {
        // Ett callback som inte startats i samma webbläsare saknar korrelations- och nonce-cookie.
        var (_, _) = await app.ExternalLoginAsync(new FakeIdentity());
        using var other = app.CreateClient();
        var start = await app.CreateClient().GetAsync("/api/v1/auth/oidc/test/login");
        var callback = app.Provider.Authorize(start.Headers.Location!, new FakeIdentity());
        var result = await other.GetAsync(callback);
        Assert.NotEqual("/", result.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.Unauthorized, (await other.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Missing_or_incomplete_group_claims_remove_group_access()
    {
        await MapGroupAsync("grp-shrink");
        var identity = new FakeIdentity { Groups = ["grp-shrink"] };
        var (first, _) = await app.ExternalLoginAsync(identity);
        Assert.True(await CanReadPeopleAsync(first));

        identity.Groups = null;
        var (second, _) = await app.ExternalLoginAsync(identity);
        Assert.False(await CanReadPeopleAsync(second));
        Assert.False(await CanReadPeopleAsync(first));

        identity.Groups = ["grp-shrink"];
        identity.GroupsOverage = true;
        var (third, _) = await app.ExternalLoginAsync(identity);
        Assert.False(await CanReadPeopleAsync(third));
        Assert.Equal("incomplete", await app.Database.ScalarAsync<string>(
            "SELECT groups_state FROM core_external_identity WHERE subject = @s", new { s = identity.Subject }));
    }

    [Fact]
    public async Task Stale_group_claims_give_no_access()
    {
        await MapGroupAsync("grp-stale");
        var identity = new FakeIdentity { Groups = ["grp-stale"] };
        var (client, _) = await app.ExternalLoginAsync(identity);
        Assert.True(await CanReadPeopleAsync(client));
        await app.Database.ExecuteAsync(
            "UPDATE core_external_identity SET groups_synced_at = UTC_TIMESTAMP(6) - INTERVAL 13 HOUR WHERE subject = @s", new { s = identity.Subject });
        Assert.False(await CanReadPeopleAsync(client));
    }

    [Fact]
    public async Task Same_email_does_not_link_to_existing_local_account()
    {
        var local = await app.CreateUserAsync("same.email", "lokalt-konto-12345");
        await app.Database.ExecuteAsync("UPDATE core_user SET display_name = 'Delad Adress' WHERE id = @id", new { id = local.Id });
        var (client, _) = await app.ExternalLoginAsync(new FakeIdentity { Email = "delad@example.invalid", Name = "Delad Adress" });
        var me = await client.GetOkAsync("/api/v1/me");
        Assert.NotEqual(local.Id, me.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task Same_subject_from_other_issuer_is_a_different_identity()
    {
        var identity = new FakeIdentity();
        var (first, _) = await app.ExternalLoginAsync(identity);
        var firstId = (await first.GetOkAsync("/api/v1/me")).GetProperty("id").GetGuid();
        await app.Database.ExecuteAsync(
            "INSERT INTO core_external_identity (id, user_id, provider_key, issuer, subject, created_at) SELECT UUID(), id, 'other', 'https://other-idp', @s, UTC_TIMESTAMP(6) FROM core_user WHERE id = @firstId",
            new { s = identity.Subject, firstId });
        var (second, _) = await app.ExternalLoginAsync(identity);
        Assert.Equal(firstId, (await second.GetOkAsync("/api/v1/me")).GetProperty("id").GetGuid());
        Assert.Equal(2, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_external_identity WHERE subject = @s", new { s = identity.Subject }));
    }

    [Fact]
    public async Task Local_admin_login_works_alongside_idp()
    {
        var providers = await app.CreateClient().GetOkAsync("/api/v1/auth/providers");
        Assert.Equal("test", providers[0].GetProperty("key").GetString());
        using var admin = await app.LoginAdminAsync();
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/admin/system/status")).StatusCode);
    }

    [Fact]
    public async Task Unknown_provider_returns_not_found()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await app.CreateClient().GetAsync("/api/v1/auth/oidc/okand/login")).StatusCode);
        _ = JsonSerializer.Serialize(new { });
    }
}
