using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ITNavet.TestSupport;

namespace ITNavet.IntegrationTests;

/// <summary>Lokal admininloggning med lösenord och Authenticator, från första inloggning till utloggning.</summary>
public class AuthenticationFlowTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    [Fact]
    public async Task First_login_requires_mfa_enrollment_before_any_access()
    {
        var user = await app.CreateUserAsync("first.login", "forsta-inloggningen-1");
        using var client = app.CreateClient();

        Assert.Equal("enroll", await client.LoginPasswordAsync(user.UserName, "forsta-inloggningen-1"));

        // Lösenordssteget ensamt ger ingen åtkomst.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/me")).StatusCode);

        var enrollment = await client.StartEnrollmentAsync();
        Assert.StartsWith("data:image/svg+xml;base64,", enrollment.QrCodeDataUri, StringComparison.Ordinal);
        Assert.Matches("^[a-z2-7]{4}( [a-z2-7]{1,4})+$", enrollment.SharedKey);

        var wrong = await client.PostAsync("/api/v1/auth/enrollment/confirm", new { code = "000000" });
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);

        await client.ConfirmEnrollmentAsync(Totp.Code(enrollment.SharedKey));
        Assert.Equal(10, client.RecoveryCodes.Count);

        var me = await (await client.GetAsync("/api/v1/me")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(me.GetProperty("mfaEnabled").GetBoolean());
        Assert.Equal(10, me.GetProperty("remainingRecoveryCodes").GetInt32());
        // Ett vanligt konto har inga rättigheter förrän någon uttryckligen beviljar dem.
        Assert.Empty(me.GetProperty("permissions").EnumerateArray());
    }

    [Fact]
    public async Task Bootstrapped_sysadmin_gets_admin_permissions_after_mfa()
    {
        using var client = await app.LoginAdminAsync();
        var me = await (await client.GetAsync("/api/v1/me")).Content.ReadFromJsonAsync<JsonElement>();
        var permissions = me.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()).ToList();
        Assert.Contains("core.admin.access", permissions);
        Assert.Contains("core.audit.read", permissions);
        Assert.Equal(30, me.GetProperty("idleTimeoutMinutes").GetInt32());
    }

    [Fact]
    public async Task Second_login_requires_totp_and_rejects_reused_code()
    {
        const string password = "andra-inloggningen-2";
        var user = await app.CreateUserAsync("second.login", password);
        (await app.LoginAsync(user.UserName, password)).Dispose();

        using var client = app.CreateClient();
        Assert.Equal("mfa", await client.LoginPasswordAsync(user.UserName, password));
        var code = app.NextCode(user.UserName);
        await client.VerifyMfaAsync(code);

        // Samma kod en gång till, i en ny inloggning inom giltighetsfönstret, avvisas.
        using var replay = app.CreateClient();
        Assert.Equal("mfa", await replay.LoginPasswordAsync(user.UserName, password));
        var response = await replay.PostAsync("/api/v1/auth/mfa", new { code });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await replay.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Recovery_code_works_exactly_once()
    {
        const string password = "aterstallning-kod-3";
        var user = await app.CreateUserAsync("recovery.user", password);
        using var first = await app.LoginAsync(user.UserName, password);
        var code = first.RecoveryCodes[0];

        using var second = app.CreateClient();
        await second.LoginPasswordAsync(user.UserName, password);
        var ok = await second.PostAsync("/api/v1/auth/recovery", new { code });
        await ApiClient.EnsureAsync(ok, HttpStatusCode.OK);
        Assert.Equal(9, (await ok.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("remainingRecoveryCodes").GetInt32());
        Assert.Equal(HttpStatusCode.OK, (await second.GetAsync("/api/v1/me")).StatusCode);

        using var third = app.CreateClient();
        await third.LoginPasswordAsync(user.UserName, password);
        Assert.Equal(HttpStatusCode.Unauthorized, (await third.PostAsync("/api/v1/auth/recovery", new { code })).StatusCode);
    }

    [Fact]
    public async Task Five_failures_lock_the_account_temporarily_without_revealing_it()
    {
        const string password = "spärr-testkonto-44";
        var user = await app.CreateUserAsync("lockout.user", password);
        using var client = app.CreateClient();

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/v1/auth/login", new { userName = user.UserName, password = "fel" })).StatusCode);
        }

        var locked = await client.PostAsync("/api/v1/auth/login", new { userName = user.UserName, password });
        Assert.Equal(HttpStatusCode.Unauthorized, locked.StatusCode);
        var body = await locked.Content.ReadFromJsonAsync<JsonElement>();
        Assert.DoesNotContain("spärr", body.GetProperty("detail").GetString()!, StringComparison.OrdinalIgnoreCase);

        var lockoutEnd = await app.Database.ScalarAsync<DateTime?>("SELECT lockout_end FROM core_user WHERE id = @id", new { id = user.Id });
        Assert.NotNull(lockoutEnd);
        Assert.InRange(lockoutEnd!.Value, DateTime.UtcNow.AddMinutes(14), DateTime.UtcNow.AddMinutes(16));
        Assert.True(await app.Database.ScalarAsync<long>(
            "SELECT COUNT(*) FROM core_audit_event WHERE operation = 'auth.account.locked_out' AND actor_user_id = @id", new { id = user.Id }) >= 1);
    }

    [Fact]
    public async Task Logout_revokes_the_session_on_the_server()
    {
        using var client = await app.LoginAdminAsync();
        using var stolen = app.CreateClient();
        client.CopyCookiesTo(stolen);
        Assert.Equal(HttpStatusCode.OK, (await stolen.GetAsync("/api/v1/me")).StatusCode);

        var logout = await client.PostAsync("/api/v1/auth/logout");
        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Contains("\"cache\"", logout.Headers.GetValues("Clear-Site-Data").Single(), StringComparison.Ordinal);

        // En kopia av cookien från före utloggningen ger ingen åtkomst.
        Assert.Equal(HttpStatusCode.Unauthorized, (await stolen.GetAsync("/api/v1/me")).StatusCode);
    }
}
