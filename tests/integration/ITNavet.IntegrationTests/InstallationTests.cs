using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ITNavet.Infrastructure.Bootstrap;
using ITNavet.Infrastructure.Migrations;
using ITNavet.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace ITNavet.IntegrationTests;

/// <summary>Etablering: migrationer, bootstrap, hälsokontroller och audit.</summary>
public class InstallationTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    [Fact]
    public async Task Bootstrap_works_only_once()
    {
        using var scope = app.Factory.Services.CreateScope();
        var bootstrap = scope.ServiceProvider.GetRequiredService<BootstrapService>();
        Assert.True(await bootstrap.IsBootstrapCompletedAsync(CancellationToken.None));

        await Assert.ThrowsAsync<BootstrapException>(() =>
            bootstrap.CreateFirstSysadminAsync("intruder", "Intrång", "ett-langt-losenord-9", "test", CancellationToken.None));

        Assert.Equal(1, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_role_assignment"));
        Assert.Equal(0, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_user WHERE user_name = 'intruder'"));
        Assert.Equal(1, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_audit_event WHERE operation = 'bootstrap.rejected'"));
    }

    [Fact]
    public async Task Bootstrapped_admin_gets_mfa_only_through_enrollment()
    {
        Assert.Equal(1, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_audit_event WHERE operation = 'bootstrap.admin_created'"));
        var adminId = await app.Database.ScalarAsync<Guid>("SELECT id FROM core_user WHERE user_name = @u", new { u = ItNavetApp.AdminUserName });
        var mfaEnabled = await app.Database.ScalarAsync<bool>("SELECT two_factor_enabled FROM core_user WHERE id = @adminId", new { adminId });
        var enrolled = await app.Database.ScalarAsync<long>(
            "SELECT COUNT(*) FROM core_audit_event WHERE operation = 'auth.mfa.enrolled' AND outcome = 'success' AND actor_user_id = @adminId", new { adminId });
        // Bootstrap skapar kontot utan MFA; MFA kan bara ha slagits på genom registreringsflödet.
        Assert.Equal(mfaEnabled, enrolled == 1);
    }

    [Fact]
    public async Task Readiness_is_healthy_and_public_health_shows_only_status()
    {
        using var client = app.CreateClient();
        var ready = await client.GetAsync("/health/ready");
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal("Healthy", await ready.Content.ReadAsStringAsync());
        Assert.Equal("Healthy", await (await client.GetAsync("/health/live")).Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Admin_sees_detailed_system_status()
    {
        using var admin = await app.LoginAdminAsync();
        var response = await admin.GetAsync("/api/v1/admin/system/status");
        await ApiClient.EnsureAsync(response, HttpStatusCode.OK);
        var status = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Healthy", status.GetProperty("status").GetString());
        Assert.True(status.GetProperty("bootstrapCompleted").GetBoolean());
        var checks = status.GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("name").GetString()).ToList();
        Assert.Equal(["database", "schema", "runtime-privileges"], checks);
    }

    [Fact]
    public async Task Admin_reads_audit_with_login_events_and_without_secrets()
    {
        using var admin = await app.LoginAdminAsync();
        var response = await admin.GetAsync("/api/v1/admin/audit?limit=200");
        await ApiClient.EnsureAsync(response, HttpStatusCode.OK);
        var events = (await response.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray().ToList();
        Assert.Contains(events, e => e.GetProperty("operation").GetString() == "auth.login.mfa" || e.GetProperty("operation").GetString() == "auth.mfa.enrolled");

        var all = await app.Database.ScalarAsync<string>("SELECT GROUP_CONCAT(COALESCE(CAST(details AS CHAR), '')) FROM core_audit_event");
        Assert.DoesNotContain(ItNavetApp.AdminPassword, all ?? "", StringComparison.Ordinal);
        Assert.DoesNotContain(app.KeyFor(ItNavetApp.AdminUserName).Replace(" ", "", StringComparison.Ordinal), (all ?? "").ToLowerInvariant(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Audit_page_size_is_capped()
    {
        using var admin = await app.LoginAdminAsync();
        var response = await admin.GetAsync("/api/v1/admin/audit?limit=100000");
        await ApiClient.EnsureAsync(response, HttpStatusCode.OK);
        Assert.True((await response.Content.ReadFromJsonAsync<JsonElement>()).GetArrayLength() <= 200);
    }

    [Fact]
    public async Task Migrations_are_idempotent()
    {
        var executed = await new MigrationRunner(NullLogger<MigrationRunner>.Instance)
            .ApplyAsync(app.Database.MigrationConnectionString, MigrationRunner.LoadCoreScripts(), CancellationToken.None);
        Assert.Empty(executed);
    }
}

/// <summary>Migreringsjournalens skydd. Egen databas eftersom testerna manipulerar journalen.</summary>
public class MigrationJournalTests : IAsyncLifetime
{
    private TestDatabase _db = null!;

    public async ValueTask InitializeAsync() => _db = await TestDatabase.CreateAsync();

    public async ValueTask DisposeAsync() => await _db.DisposeAsync();

    private Task<IReadOnlyList<string>> MigrateAsync() => new MigrationRunner(NullLogger<MigrationRunner>.Instance)
        .ApplyAsync(_db.MigrationConnectionString, MigrationRunner.LoadCoreScripts(), CancellationToken.None);

    [Fact]
    public async Task Journal_records_checksum_and_executor()
    {
        var checksum = await _db.ScalarAsync<string>("SELECT checksum FROM core_schema_migration WHERE version = '0001_initial'");
        Assert.Equal(MigrationRunner.LoadCoreScripts()[0].Checksum, checksum);
        Assert.StartsWith(_db.MigratorUser, await _db.ScalarAsync<string>("SELECT applied_by FROM core_schema_migration"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Changed_checksum_stops_migration()
    {
        await _db.ExecuteAsync("UPDATE core_schema_migration SET checksum = REPEAT('0', 64)");
        var ex = await Assert.ThrowsAsync<MigrationException>(MigrateAsync);
        Assert.Contains("Checksumman", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unfinished_migration_requires_recovery()
    {
        await _db.ExecuteAsync("UPDATE core_schema_migration SET succeeded = 0");
        var ex = await Assert.ThrowsAsync<MigrationException>(MigrateAsync);
        Assert.Contains("recovery_required", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Failing_migration_is_journaled_as_unfinished()
    {
        var broken = MigrationScript.Create("core", "9999_broken", "CREATE TABLE core_broken (id INT); THIS IS NOT SQL;");
        var scripts = MigrationRunner.LoadCoreScripts().Append(broken).ToList();
        await Assert.ThrowsAsync<MigrationException>(() => new MigrationRunner(NullLogger<MigrationRunner>.Instance)
            .ApplyAsync(_db.MigrationConnectionString, scripts, CancellationToken.None));

        Assert.False(await _db.ScalarAsync<bool>("SELECT succeeded FROM core_schema_migration WHERE version = '9999_broken'"));
        Assert.NotNull(await _db.ScalarAsync<string>("SELECT error_message FROM core_schema_migration WHERE version = '9999_broken'"));
    }
}
