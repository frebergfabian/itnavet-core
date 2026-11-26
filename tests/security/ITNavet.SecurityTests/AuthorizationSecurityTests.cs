using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ITNavet.TestSupport;

namespace ITNavet.SecurityTests;

/// <summary>Administration kräver uttrycklig rättighet; Deny vinner; ändringar slår igenom direkt.</summary>
public class AuthorizationSecurityTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    [Theory]
    [InlineData("/api/v1/admin/audit")]
    [InlineData("/api/v1/admin/system/status")]
    [InlineData("/api/v1/me")]
    public async Task Anonymous_requests_are_rejected(string url)
    {
        using var client = app.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(url)).StatusCode);
    }

    [Fact]
    public async Task Logged_in_user_without_admin_permission_is_denied_and_audited()
    {
        const string password = "vanlig-anvandare-11";
        var user = await app.CreateUserAsync("plain.user", password);
        using var client = await app.LoginAsync("plain.user", password);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/audit")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/system/status")).StatusCode);
        Assert.True(await app.Database.ScalarAsync<long>(
            "SELECT COUNT(*) FROM core_audit_event WHERE operation = 'authz.denied' AND actor_user_id = @id", new { id = user.Id }) >= 2);
    }

    [Fact]
    public async Task Specific_permission_without_admin_access_is_not_enough()
    {
        const string password = "bara-auditlasning-12";
        var user = await app.CreateUserAsync("audit.only", password);
        await GrantDirectAsync(user.Id, "core.audit.read", "allow");
        using var client = await app.LoginAsync("audit.only", password);

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/audit")).StatusCode);
    }

    [Fact]
    public async Task Direct_user_deny_wins_over_role_allow()
    {
        using var admin = await app.LoginAdminAsync();
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/admin/audit")).StatusCode);

        var adminId = await AdminIdAsync();
        await GrantDirectAsync(adminId, "core.audit.read", "deny");
        try
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/v1/admin/audit")).StatusCode);
            // Andra rättigheter påverkas inte.
            Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/admin/system/status")).StatusCode);
            var me = await (await admin.GetAsync("/api/v1/me")).Content.ReadFromJsonAsync<JsonElement>();
            Assert.DoesNotContain("core.audit.read", me.GetProperty("permissions").EnumerateArray().Select(p => p.GetString()));
        }
        finally
        {
            await app.Database.ExecuteAsync("DELETE FROM core_permission_grant WHERE user_id = @adminId", new { adminId });
        }
    }

    [Fact]
    public async Task Removed_role_assignment_takes_effect_on_next_request_with_active_session()
    {
        using var admin = await app.LoginAdminAsync();
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/admin/system/status")).StatusCode);

        await using var c = await app.Database.OpenAdminAsync();
        await using var tx = await c.BeginTransactionAsync();
        await using (var cmd = c.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "CREATE TEMPORARY TABLE saved_assignment AS SELECT * FROM core_role_assignment";
            await cmd.ExecuteNonQueryAsync();
            cmd.CommandText = "DELETE FROM core_role_assignment";
            await cmd.ExecuteNonQueryAsync();
        }

        await tx.CommitAsync();
        try
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync("/api/v1/admin/system/status")).StatusCode);
        }
        finally
        {
            await using var restore = c.CreateCommand();
            restore.CommandText = "INSERT INTO core_role_assignment SELECT * FROM saved_assignment";
            await restore.ExecuteNonQueryAsync();
        }

        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/admin/system/status")).StatusCode);
    }

    [Fact]
    public async Task Expired_role_assignment_grants_nothing()
    {
        const string password = "utgangen-tilldelning-13";
        var user = await app.CreateUserAsync("expired.admin", password);
        await app.Database.ExecuteAsync(
            """
            INSERT INTO core_role_assignment (id, role_id, user_id, scope_type, created_at, expires_at)
            SELECT UUID(), id, @id, 'global', UTC_TIMESTAMP(6), UTC_TIMESTAMP(6) - INTERVAL 1 MINUTE FROM core_role WHERE role_key = 'core.sysadmin'
            """,
            new { id = user.Id });
        using var client = await app.LoginAsync("expired.admin", password);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/system/status")).StatusCode);
    }

    [Fact]
    public async Task Organisation_scoped_assignment_does_not_grant_global_admin()
    {
        const string password = "avgransad-tilldelning-14";
        var user = await app.CreateUserAsync("scoped.admin", password);
        await app.Database.ExecuteAsync(
            """
            INSERT INTO core_role_assignment (id, role_id, user_id, scope_type, scope_id, created_at)
            SELECT UUID(), id, @id, 'organisation', UUID(), UTC_TIMESTAMP(6) FROM core_role WHERE role_key = 'core.sysadmin'
            """,
            new { id = user.Id });
        using var client = await app.LoginAsync("scoped.admin", password);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync("/api/v1/admin/system/status")).StatusCode);
    }

    private Task<Guid> AdminIdAsync() => app.Database.ScalarAsync<Guid>(
        "SELECT id FROM core_user WHERE user_name = @u", new { u = ItNavetApp.AdminUserName });

    private Task GrantDirectAsync(Guid userId, string permission, string effect) => app.Database.ExecuteAsync(
        """
        INSERT INTO core_permission_grant (id, permission_key, user_id, effect, scope_type, created_at)
        VALUES (UUID(), @permission, @userId, @effect, 'global', UTC_TIMESTAMP(6))
        """,
        new { userId, permission, effect });
}
