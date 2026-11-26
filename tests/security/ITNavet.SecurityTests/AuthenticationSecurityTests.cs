using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ITNavet.TestSupport;

namespace ITNavet.SecurityTests;

/// <summary>Negativa tester för inloggning, CSRF, delsteg och lagring av autentiseringshemligheter.</summary>
public class AuthenticationSecurityTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    [Fact]
    public async Task Login_without_csrf_token_is_rejected()
    {
        using var client = app.CreateClient();
        var response = await client.PostAsync("/api/v1/auth/login",
            new { userName = ItNavetApp.AdminUserName, password = ItNavetApp.AdminPassword }, withCsrf: false);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.DoesNotContain(client.Cookies.Keys, k => k.Contains("partial", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Csrf_token_from_another_browser_is_rejected()
    {
        using var attacker = app.CreateClient();
        await attacker.RefreshCsrfAsync();
        using var victim = await app.LoginAdminAsync();
        victim.CsrfToken = attacker.CsrfToken;

        var response = await victim.PostAsync("/api/v1/me/password", new { currentPassword = ItNavetApp.AdminPassword, newPassword = "angripar-losenord-1" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await victim.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Logout_without_csrf_token_keeps_the_session()
    {
        using var client = await app.LoginAdminAsync();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/api/v1/auth/logout", withCsrf: false)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Unknown_account_and_wrong_password_give_identical_responses()
    {
        using var client = app.CreateClient();
        var unknown = await client.PostAsync("/api/v1/auth/login", new { userName = "finns.inte", password = "nagot-losenord-123" });
        var wrong = await client.PostAsync("/api/v1/auth/login", new { userName = ItNavetApp.AdminUserName, password = "nagot-losenord-123" });

        Assert.Equal(unknown.StatusCode, wrong.StatusCode);
        var a = await unknown.Content.ReadFromJsonAsync<JsonElement>();
        var b = await wrong.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(a.GetProperty("title").GetString(), b.GetProperty("title").GetString());
        Assert.Equal(a.GetProperty("detail").GetString(), b.GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Password_step_gives_no_access_to_protected_api()
    {
        const string password = "delsteg-testkonto-55";
        await app.CreateUserAsync("partial.user", password);
        (await app.LoginAsync("partial.user", password)).Dispose();

        using var client = app.CreateClient();
        Assert.Equal("mfa", await client.LoginPasswordAsync("partial.user", password));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/admin/audit")).StatusCode);
        // Ett konto som redan har MFA kan inte starta en ny registrering och få se en ny hemlighet.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/v1/auth/enrollment")).StatusCode);
    }

    [Fact]
    public async Task Partial_cookie_cannot_be_used_as_session_cookie()
    {
        const string password = "forfalskad-cookie-66";
        await app.CreateUserAsync("cookie.swap", password);
        using var client = app.CreateClient();
        await client.LoginPasswordAsync("cookie.swap", password);
        var partial = client.Cookies["__Host-itnavet-partial"];

        using var forged = app.CreateClient();
        forged.SetCookie("__Host-itnavet-session", partial);
        Assert.Equal(HttpStatusCode.Unauthorized, (await forged.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Brute_forcing_totp_locks_the_account()
    {
        const string password = "totp-gissning-77";
        await app.CreateUserAsync("totp.guess", password);
        (await app.LoginAsync("totp.guess", password)).Dispose();

        using var client = app.CreateClient();
        await client.LoginPasswordAsync("totp.guess", password);
        for (var i = 0; i < 5; i++)
        {
            await client.PostAsync("/api/v1/auth/mfa", new { code = $"00000{i}" });
        }

        // Även en korrekt kod avvisas när kontot är tillfälligt spärrat.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/v1/auth/mfa", new { code = app.NextCode("totp.guess") })).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Totp_secret_and_recovery_codes_are_not_stored_in_plain_text()
    {
        const string password = "lagring-av-hemlighet-88";
        var user = await app.CreateUserAsync("secret.storage", password);
        using var client = await app.LoginAsync("secret.storage", password);
        var key = app.KeyFor("secret.storage").Replace(" ", "", StringComparison.Ordinal).ToUpperInvariant();

        var stored = await app.Database.ScalarAsync<string>("SELECT authenticator_key_protected FROM core_user WHERE id = @id", new { id = user.Id });
        Assert.NotNull(stored);
        Assert.DoesNotContain(key, stored!.ToUpperInvariant(), StringComparison.Ordinal);

        var hashes = await app.Database.ScalarAsync<string>(
            "SELECT GROUP_CONCAT(code_hash) FROM core_user_recovery_code WHERE user_id = @id", new { id = user.Id });
        foreach (var code in client.RecoveryCodes)
        {
            Assert.DoesNotContain(code.Replace("-", "", StringComparison.Ordinal), hashes!, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task Session_cookie_has_secure_attributes()
    {
        const string password = "cookie-attribut-99";
        await app.CreateUserAsync("cookie.attrs", password);
        (await app.LoginAsync("cookie.attrs", password)).Dispose();

        using var fresh = app.CreateClient();
        await fresh.LoginPasswordAsync("cookie.attrs", password);
        var mfa = await fresh.PostAsync("/api/v1/auth/mfa", new { code = app.NextCode("cookie.attrs") });
        await ApiClient.EnsureAsync(mfa, HttpStatusCode.NoContent);
        var cookie = fresh.LastSetCookieHeaders.Single(h => h.StartsWith("__Host-itnavet-session=", StringComparison.Ordinal)).ToLowerInvariant();

        Assert.Contains("secure", cookie, StringComparison.Ordinal);
        Assert.Contains("httponly", cookie, StringComparison.Ordinal);
        Assert.Contains("samesite=strict", cookie, StringComparison.Ordinal);
        Assert.Contains("path=/", cookie, StringComparison.Ordinal);
        Assert.DoesNotContain("domain=", cookie, StringComparison.Ordinal);
        // Ingen beständig cookie: den försvinner när webbläsaren stängs.
        Assert.DoesNotContain("expires=", cookie, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Overlong_input_is_rejected_without_server_error()
    {
        using var client = app.CreateClient();
        var response = await client.PostAsync("/api/v1/auth/login", new { userName = new string('a', 5000), password = new string('b', 5000) });
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
