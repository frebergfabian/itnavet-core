using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ITNavet.Infrastructure.Bootstrap;
using ITNavet.TestSupport;
using Microsoft.Extensions.DependencyInjection;

namespace ITNavet.IntegrationTests;

/// <summary>Återkallelse av åtkomst: sessioner, tidsgränser, lösenordsbyte och MFA-återställning.</summary>
public class SessionTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    private async Task<(Guid UserId, string Password)> UserAsync(string name)
    {
        var password = $"sessionstest-{name}-1";
        var user = await app.CreateUserAsync(name, password);
        return (user.Id, password);
    }

    [Fact]
    public async Task User_can_list_and_revoke_own_other_session()
    {
        var (_, password) = await UserAsync("two.devices");
        using var laptop = await app.LoginAsync("two.devices", password);
        using var phone = await app.LoginAsync("two.devices", password);

        var sessions = await (await laptop.GetAsync("/api/v1/me/sessions")).Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, sessions.GetArrayLength());
        var other = sessions.EnumerateArray().Single(s => !s.GetProperty("current").GetBoolean()).GetProperty("id").GetGuid();

        Assert.Equal(HttpStatusCode.NoContent, (await laptop.DeleteAsync($"/api/v1/me/sessions/{other}")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await phone.GetAsync("/api/v1/me")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await laptop.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Cannot_revoke_another_users_session()
    {
        var (_, password) = await UserAsync("victim");
        using var victim = await app.LoginAsync("victim", password);
        var victimSession = (await (await victim.GetAsync("/api/v1/me/sessions")).Content.ReadFromJsonAsync<JsonElement>())[0].GetProperty("id").GetGuid();

        using var admin = await app.LoginAdminAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await admin.DeleteAsync($"/api/v1/me/sessions/{victimSession}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await victim.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Idle_session_expires_after_thirty_minutes()
    {
        var (id, password) = await UserAsync("idle.user");
        using var client = await app.LoginAsync("idle.user", password);
        await app.Database.ExecuteAsync(
            "UPDATE core_user_session SET last_seen_at = UTC_TIMESTAMP(6) - INTERVAL 31 MINUTE WHERE user_id = @id", new { id });

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/me")).StatusCode);
        Assert.Equal("expired", await app.Database.ScalarAsync<string>(
            "SELECT revoked_reason FROM core_user_session WHERE user_id = @id", new { id }));
    }

    [Fact]
    public async Task Activity_keeps_session_alive_within_idle_timeout()
    {
        var (id, password) = await UserAsync("active.user");
        using var client = await app.LoginAsync("active.user", password);
        await app.Database.ExecuteAsync(
            "UPDATE core_user_session SET last_seen_at = UTC_TIMESTAMP(6) - INTERVAL 29 MINUTE WHERE user_id = @id", new { id });

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/me")).StatusCode);
        var lastSeen = await app.Database.ScalarAsync<DateTime>("SELECT last_seen_at FROM core_user_session WHERE user_id = @id", new { id });
        Assert.True(DateTime.UtcNow - lastSeen < TimeSpan.FromMinutes(1));
    }

    [Fact]
    public async Task Absolute_lifetime_is_enforced()
    {
        var (id, password) = await UserAsync("absolute.user");
        using var client = await app.LoginAsync("absolute.user", password);
        var expires = await app.Database.ScalarAsync<DateTime>("SELECT absolute_expires_at FROM core_user_session WHERE user_id = @id", new { id });
        Assert.InRange(expires, DateTime.UtcNow.AddHours(8).AddMinutes(-1), DateTime.UtcNow.AddHours(8).AddMinutes(1));

        await app.Database.ExecuteAsync(
            "UPDATE core_user_session SET absolute_expires_at = UTC_TIMESTAMP(6) - INTERVAL 1 SECOND WHERE user_id = @id", new { id });
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Password_change_revokes_all_sessions()
    {
        var (_, password) = await UserAsync("pw.change");
        using var a = await app.LoginAsync("pw.change", password);
        using var b = await app.LoginAsync("pw.change", password);

        var bad = await a.PostAsync("/api/v1/me/password", new { currentPassword = "fel-lösenord", newPassword = "ett-helt-nytt-losenord" });
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);

        var ok = await a.PostAsync("/api/v1/me/password", new { currentPassword = password, newPassword = "ett-helt-nytt-losenord" });
        Assert.Equal(HttpStatusCode.NoContent, ok.StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await a.GetAsync("/api/v1/me")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await b.GetAsync("/api/v1/me")).StatusCode);

        using var again = app.CreateClient();
        Assert.Equal("mfa", await again.LoginPasswordAsync("pw.change", "ett-helt-nytt-losenord"));
    }

    [Fact]
    public async Task Short_passwords_are_rejected()
    {
        var (_, password) = await UserAsync("short.pw");
        using var client = await app.LoginAsync("short.pw", password);
        var response = await client.PostAsync("/api/v1/me/password", new { currentPassword = password, newPassword = "kort" });
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/v1/me")).StatusCode);
    }

    [Fact]
    public async Task Deactivated_account_loses_access_on_next_request()
    {
        var (id, password) = await UserAsync("deactivated");
        using var client = await app.LoginAsync("deactivated", password);
        await app.Database.ExecuteAsync("UPDATE core_user SET is_active = 0 WHERE id = @id", new { id });

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/me")).StatusCode);
        using var again = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await again.PostAsync("/api/v1/auth/login", new { userName = "deactivated", password })).StatusCode);
    }

    [Fact]
    public async Task Server_local_mfa_reset_revokes_sessions_and_forces_new_enrollment()
    {
        var (id, password) = await UserAsync("lost.phone");
        using var client = await app.LoginAsync("lost.phone", password);

        using (var scope = app.Factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<BootstrapService>()
                .ResetMfaAsync("lost.phone", "ÄRENDE-2611-00001 förlorad telefon", "test-operator", CancellationToken.None);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/me")).StatusCode);
        using var again = app.CreateClient();
        Assert.Equal("enroll", await again.LoginPasswordAsync("lost.phone", password));
        Assert.Equal(0, await app.Database.ScalarAsync<long>(
            "SELECT COUNT(*) FROM core_user_recovery_code WHERE user_id = @id", new { id }));
        Assert.Equal("ÄRENDE-2611-00001 förlorad telefon", await app.Database.ScalarAsync<string>(
            "SELECT details->>'$.reason' FROM core_audit_event WHERE operation = 'auth.mfa.reset' AND resource_id = @id", new { id = id.ToString() }));
    }

    [Fact]
    public async Task Mfa_reset_requires_reason()
    {
        await UserAsync("no.reason");
        using var scope = app.Factory.Services.CreateScope();
        await Assert.ThrowsAsync<BootstrapException>(() => scope.ServiceProvider.GetRequiredService<BootstrapService>()
            .ResetMfaAsync("no.reason", " ", "test-operator", CancellationToken.None));
    }
}
