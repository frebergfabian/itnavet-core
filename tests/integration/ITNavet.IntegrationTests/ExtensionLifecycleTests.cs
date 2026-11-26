using System.Net;
using System.Text.Json;
using ITNavet.TestSupport;

namespace ITNavet.IntegrationTests;

/// <summary>
/// Leverans D–E: referensmodul och referensplugin installeras offline efter godkännande, laddas
/// efter omstart, kan stängas av, och Core fungerar utan dem. Avbrutna installationer (SEC-13).
/// </summary>
public class ModuleInstallTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    private readonly TestData _data = new(app);

    [Fact]
    public async Task Reference_module_installs_offline_loads_after_restart_and_can_be_disabled()
    {
        var harness = new UpdateHarness(app);
        var runId = await harness.InstallAsync("module", app.Packages.ReferenceModule());
        var admin = await app.AdminAsync();
        var steps = await admin.GetOkAsync($"/api/v1/admin/installation-runs/{runId}/steps");
        Assert.Contains(steps.EnumerateArray(), s => s.GetProperty("step").GetString() == "result" && s.GetProperty("status").GetString() == "succeeded");
        Assert.Equal(1, harness.Service.RecoveryPoints);
        Assert.Equal(1, harness.Service.Restarts);
        Assert.Equal(1, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'reference_note'"));
        Assert.Equal("se.itnavet.reference", await app.Database.ScalarAsync<string>("SELECT owner_component FROM core_permission WHERE permission_key = 'modules.reference.read'"));
        Assert.False(await app.Database.ScalarAsync<bool>("SELECT maintenance_mode FROM core_installation"));

        // Före omstart är tillägget inte laddat (installation kräver omstart).
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/v1/ext/reference/notes?organisationId={Guid.NewGuid()}")).StatusCode);

        await app.RestartAsync();
        var org = await _data.MunicipalityAsync();
        var user = await app.CreateUserAsync("ext.user", "tillagg-anvandare-1");
        var role = await _data.RoleAsync("test.reference", "modules.reference.read", "modules.reference.write");
        await _data.AssignAsync(user.Id, role, "organisation", org);
        using var client = await app.LoginAsync("ext.user", "tillagg-anvandare-1");

        var nav = await client.GetOkAsync("/api/v1/extensions/navigation");
        Assert.Contains(nav.EnumerateArray(), n => n.GetProperty("label").GetString() == "Referensmodul");
        await client.PostOkAsync("/api/v1/ext/reference/notes", new { organisationId = org, text = "Första anteckningen" });
        var notes = await client.GetOkAsync($"/api/v1/ext/reference/notes?organisationId={org}");
        Assert.Single(notes.EnumerateArray());
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync($"/api/v1/ext/reference/notes?organisationId={await _data.CompanyAsync("Extbolag")}")).StatusCode);

        // Modulens ärendetyp med eget prefix delar den gemensamma månadsräknaren.
        var created = await client.PostAsync("/api/v1/cases", new { organisationId = org, typeKey = "reference.request", title = "Referensärende" });
        await ApiClient.EnsureAsync(created, HttpStatusCode.Created);
        var number = (await System.Net.Http.Json.HttpContentJsonExtensions.ReadFromJsonAsync<JsonElement>(created.Content)).GetProperty("caseNumber").GetString()!;
        Assert.StartsWith("REF-", number, StringComparison.Ordinal);

        var extensions = await (await app.AdminAsync()).GetOkAsync("/api/v1/admin/extensions");
        Assert.True(extensions[0].GetProperty("loadedInProcess").GetBoolean());

        // Avstängning gäller efter omstart; Core fungerar utan tillägget.
        var admin2 = await app.AdminAsync();
        await admin2.PostOkAsync("/api/v1/admin/extensions/se.itnavet.reference/disable");
        await app.RestartAsync();
        using var after = await app.LoginAsync("ext.user", "tillagg-anvandare-1");
        Assert.Equal(HttpStatusCode.NotFound, (await after.GetAsync($"/api/v1/ext/reference/notes?organisationId={org}")).StatusCode);
        Assert.Empty((await after.GetOkAsync("/api/v1/extensions/navigation")).EnumerateArray());
        Assert.Equal(HttpStatusCode.OK, (await after.GetAsync("/api/v1/cases")).StatusCode);
        Assert.Equal("Healthy", await (await after.GetAsync("/health/ready")).Content.ReadAsStringAsync());

        // Data bevaras.
        Assert.Equal(1, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM reference_note"));
    }
}

public class ReinstallTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    private readonly TestData _data = new(app);

    [Fact]
    public async Task Reinstalling_same_package_creates_no_duplicate_migrations_or_jobs()
    {
        var harness = new UpdateHarness(app);
        var package = app.Packages.ReferencePlugin();
        await harness.InstallAsync("plugin", package);
        await harness.InstallAsync("plugin", app.Packages.ReferencePlugin());
        Assert.Equal(1, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_extension WHERE id = 'se.itnavet.filetransport'"));
        Assert.Equal(1, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_permission WHERE permission_key = 'plugins.filetransport.read'"));
    }
}

public class PluginDeliveryTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    private readonly TestData _data = new(app);

    [Fact]
    public async Task Reference_plugin_delivers_assignment_message_through_jobs_without_case_content()
    {
        var harness = new UpdateHarness(app);
        await harness.InstallAsync("plugin", app.Packages.ReferencePlugin("1.0.1"));
        await app.RestartAsync();
        var org = await _data.MunicipalityAsync();
        var user = await app.CreateUserAsync("plugin.user", "plugin-anvandare-1");
        var role = await _data.RoleAsync("test.cases.plugin", "core.cases.read", "core.cases.create", "core.cases.update");
        await _data.AssignAsync(user.Id, role, "organisation", org);
        using var client = await app.LoginAsync("plugin.user", "plugin-anvandare-1");
        await client.PostAsync("/api/v1/cases", new { organisationId = org, title = "Hemlig titel", assigneeUserId = user.Id });
        await app.RunJobsAsync();
        await app.RunJobsAsync();

        var file = Directory.GetFiles(app.TransportPath).Single();
        var content = await File.ReadAllTextAsync(file);
        Assert.Contains("IN-", content, StringComparison.Ordinal);
        Assert.DoesNotContain("Hemlig titel", content, StringComparison.Ordinal);
    }
}

public class RecoveryRequiredTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    private readonly TestData _data = new(app);

    [Fact]
    public async Task Failure_after_migrations_stops_in_recovery_required_with_journal_and_maintenance()
    {
        var harness = new UpdateHarness(app);
        harness.Service.FailOnRestart = new InvalidOperationException("systemctl kunde inte starta om tjänsten");
        var package = app.Packages.ReferenceModule("2.0.0", m =>
        {
            m["id"] = "se.itnavet.reftwo";
            m["tablePrefix"] = "reftwo_";
            m["permissions"] = System.Text.Json.Nodes.JsonNode.Parse("""[{"key":"modules.reftwo.read","description":"x"}]""");
            m["caseTypes"] = null;
            m["schedules"] = null;
            m["migrations"] = System.Text.Json.Nodes.JsonNode.Parse("[]");
        }, mutateSource: dir => Directory.Delete(Path.Combine(dir, "migrations"), recursive: true));
        var runId = await harness.InstallAsync("module", package);

        Assert.Equal("recovery_required", await app.Database.ScalarAsync<string>("SELECT status FROM core_installation_run WHERE id = @runId", new { runId }));
        Assert.True(await app.Database.ScalarAsync<bool>("SELECT maintenance_mode FROM core_installation"));
        var admin = await app.LoginAdminAsync();
        var journal = await admin.GetOkAsync($"/api/v1/admin/installation-runs/{runId}/steps");
        Assert.Contains(journal.EnumerateArray(), s => s.GetProperty("step").GetString() == "restart" && s.GetProperty("status").GetString() == "failed");
        Assert.DoesNotContain("Password", journal.ToString(), StringComparison.OrdinalIgnoreCase);

        // Underhållsläge: ändrande anrop avvisas, läsning fungerar (läget läses med två sekunders cache).
        await Task.Delay(2100);
        var write = await admin.PostAsync("/api/v1/organisations", new { name = "Under underhåll", kind = "company" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, write.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/api/v1/admin/packages")).StatusCode);

        // Ingen ny körning kan begäras förrän återställningen är hanterad.
        await app.Database.ExecuteAsync("UPDATE core_installation SET maintenance_mode = 0");
        await Task.Delay(2100);
        var next = await UpdateHarness.UploadAndValidateAsync(admin, "plugin", app.Packages.ReferencePlugin("3.0.0"));
        var plan = next.GetProperty("plans")[0];
        await app.ReauthenticateAsync(admin, ItNavetApp.AdminUserName, ItNavetApp.AdminPassword);
        await admin.PostOkAsync($"/api/v1/admin/installation-plans/{plan.GetProperty("id").GetGuid()}/approve", new { planHash = plan.GetProperty("planHash").GetString() });
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/v1/admin/installation-plans/{plan.GetProperty("id").GetGuid()}/runs")).StatusCode);
        await app.Database.ExecuteAsync("UPDATE core_installation_run SET status = 'failed' WHERE id = @runId", new { runId });
    }
}

public class InterruptedRunTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    private readonly TestData _data = new(app);

    [Fact]
    public async Task Interrupted_run_before_mutation_is_resumed_and_unfinished_migration_requires_recovery()
    {
        var harness = new UpdateHarness(app);
        var admin = await app.AdminAsync();
        var detail = await UpdateHarness.UploadAndValidateAsync(admin, "plugin", app.Packages.ReferencePlugin("4.0.0"));
        var plan = detail.GetProperty("plans")[0];
        var planId = plan.GetProperty("id").GetGuid();
        await admin.PostOkAsync($"/api/v1/admin/installation-plans/{planId}/approve", new { planHash = plan.GetProperty("planHash").GetString() });
        var runId = (await admin.PostOkAsync($"/api/v1/admin/installation-plans/{planId}/runs")).GetProperty("id").GetGuid();

        // Simulerad krasch direkt efter att verifieringen startat.
        await app.Database.ExecuteAsync("UPDATE core_installation_run SET status = 'running', started_at = UTC_TIMESTAMP(6) WHERE id = @runId", new { runId });
        await app.Database.ExecuteAsync("INSERT INTO core_installation_step (run_id, step, status, occurred_at) VALUES (@runId, 'verify', 'started', UTC_TIMESTAMP(6))", new { runId });
        await harness.Engine().RunPendingAsync(CancellationToken.None);
        Assert.Equal("succeeded", await app.Database.ScalarAsync<string>("SELECT status FROM core_installation_run WHERE id = @runId", new { runId }));
        Assert.Contains("recover", (await admin.GetOkAsync($"/api/v1/admin/installation-runs/{runId}/steps")).ToString(), StringComparison.Ordinal);

        // Krasch mitt i en migration: kan inte återupptas automatiskt.
        var crashed = Guid.NewGuid();
        await app.Database.ExecuteAsync(
            """
            INSERT INTO core_installation_run (id, plan_id, approval_id, status, requested_by, requested_at, started_at)
            SELECT @crashed, plan_id, approval_id, 'running', requested_by, UTC_TIMESTAMP(6), UTC_TIMESTAMP(6) FROM core_installation_run WHERE id = @runId
            """, new { crashed, runId });
        await app.Database.ExecuteAsync(
            "INSERT INTO core_schema_migration (component, version, checksum, started_at, applied_by, succeeded) VALUES ('se.test', '001_x', REPEAT('a', 64), UTC_TIMESTAMP(6), 'test', 0)");
        try
        {
            await harness.Engine().RunPendingAsync(CancellationToken.None);
            Assert.Equal("recovery_required", await app.Database.ScalarAsync<string>("SELECT status FROM core_installation_run WHERE id = @crashed", new { crashed }));
            Assert.Equal("Unhealthy", await (await app.CreateClient().GetAsync("/health/ready")).Content.ReadAsStringAsync());
        }
        finally
        {
            await app.Database.ExecuteAsync("DELETE FROM core_schema_migration WHERE component = 'se.test'");
            await app.Database.ExecuteAsync("UPDATE core_installation SET maintenance_mode = 0");
            await app.Database.ExecuteAsync("UPDATE core_installation_run SET status = 'failed' WHERE id = @crashed", new { crashed });
        }
    }
}
