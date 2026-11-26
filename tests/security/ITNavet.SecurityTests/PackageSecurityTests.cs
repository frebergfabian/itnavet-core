using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ITNavet.TestSupport;

namespace ITNavet.SecurityTests;

/// <summary>
/// SEC-07: manipulerat, osignerat, okänd utgivare, zip-slip och överstort paket avvisas före kodladdning.
/// SEC-08: ändrat paket eller ändrad plan ogiltigförklarar godkännandet.
/// SEC-10: uppladdning utan installrätt kör inga migrationer eller assemblies.
/// </summary>
public class PackageSecurityTests(ItNavetApp app) : IClassFixture<ItNavetApp>
{
    private readonly TestData _data = new(app);

    private static bool ExtensionCodeLoaded() =>
        AppDomain.CurrentDomain.GetAssemblies().Any(a => a.GetName().Name is "ITNavet.Reference" or "ITNavet.ReferencePlugin") ||
        System.Runtime.Loader.AssemblyLoadContext.All.Any(c => c.Name?.StartsWith("ext:", StringComparison.Ordinal) == true);

    private async Task<string> StatusAfterValidationAsync(string package, string kind = "module")
    {
        var detail = await UpdateHarness.UploadAndValidateAsync(await app.AdminAsync(), kind, package);
        return detail.GetProperty("package").GetProperty("status").GetString()!;
    }

    private static string ZipWith(string directory, params (string Name, byte[] Content)[] entries)
    {
        var path = Path.Combine(directory, $"raw-{Guid.NewGuid():N}.itnpkg");
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, content) in entries)
        {
            using var s = zip.CreateEntry(name).Open();
            s.Write(content);
        }

        return path;
    }

    [Fact]
    public async Task Tampered_unsigned_unknown_publisher_and_zip_slip_packages_are_rejected_without_loading_code()
    {
        var good = app.Packages.ReferenceModule();
        var tampered = app.Packages.Tamper(good, "lib/ITNavet.Reference.dll", "MZ ondsint kod"u8.ToArray());
        var unsigned = app.Packages.Tamper(good, "signature.json", [], removeSignature: true);
        var unknown = app.Packages.SignedWithUnknownKey();
        var slip = app.Packages.Tamper(good, "../../../../tmp/evil.dll", "x"u8.ToArray());
        var extra = app.Packages.Tamper(good, "lib/extra.dll", "x"u8.ToArray());
        var badType = ZipWith(app.Packages.WorkDirectory, ("manifest.json", "{}"u8.ToArray()), ("run.sh", "rm -rf /"u8.ToArray()));
        var notZip = Path.Combine(app.Packages.WorkDirectory, "inte-zip.itnpkg");
        await File.WriteAllTextAsync(notZip, "detta är ingen zip");

        foreach (var package in new[] { tampered, unsigned, unknown, slip, extra, badType })
        {
            Assert.Equal("rejected", await StatusAfterValidationAsync(package));
        }

        await Assert.ThrowsAnyAsync<Exception>(() => StatusAfterValidationAsync(notZip));
        Assert.False(ExtensionCodeLoaded());
        Assert.Equal(0, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_extension"));
        Assert.False(Directory.Exists(app.ExtensionsRoot) && Directory.EnumerateFileSystemEntries(app.ExtensionsRoot).Any());
        var report = await app.Database.ScalarAsync<string>("SELECT CAST(validation_report AS CHAR) FROM core_package WHERE status = 'rejected' LIMIT 1");
        Assert.Contains("error", report!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Package_declaring_core_permission_or_wrong_kind_is_rejected()
    {
        // Byggaren nekar redan; servern ska neka även om en betrodd utgivare signerar ett sådant paket.
        Assert.ThrowsAny<Exception>(() => app.Packages.ReferenceModule(mutateManifest: m =>
            m["permissions"] = System.Text.Json.Nodes.JsonNode.Parse("""[{"key":"core.admin.access","description":"x"}]""")));
        var corePermission = app.Packages.ResignWithManifest(app.Packages.ReferenceModule(), m =>
            m["permissions"] = System.Text.Json.Nodes.JsonNode.Parse("""[{"key":"modules.reference.read","description":"x"},{"key":"modules.reference.write","description":"x"},{"key":"core.admin.access","description":"x"}]"""));
        Assert.Equal("rejected", await StatusAfterValidationAsync(corePermission));
        var coreTable = app.Packages.ResignWithManifest(app.Packages.ReferenceModule(), m => m["tablePrefix"] = "core_");
        Assert.Equal("rejected", await StatusAfterValidationAsync(coreTable));
        Assert.Null(await app.Database.ScalarAsync<string>("SELECT owner_component FROM core_permission WHERE permission_key = 'modules.reference.read'"));
        Assert.Equal("rejected", await StatusAfterValidationAsync(app.Packages.ReferenceModule(), kind: "plugin"));
    }

    [Fact]
    public async Task Package_with_dependency_cycle_or_missing_dependency_is_rejected()
    {
        var missing = app.Packages.ResignWithManifest(app.Packages.ReferenceModule(), m =>
            m["dependencies"] = System.Text.Json.Nodes.JsonNode.Parse("""[{"id":"se.itnavet.saknas","version":">=1.0.0"}]"""));
        Assert.Equal("rejected", await StatusAfterValidationAsync(missing));
        var self = app.Packages.ResignWithManifest(app.Packages.ReferenceModule(), m =>
            m["dependencies"] = System.Text.Json.Nodes.JsonNode.Parse("""[{"id":"se.itnavet.reference","version":">=1.0.0"}]"""));
        Assert.Equal("rejected", await StatusAfterValidationAsync(self));
    }

    [Fact]
    public async Task Oversized_upload_is_rejected_before_storage()
    {
        await app.Database.ExecuteAsync("SELECT 1");
        var admin = await app.AdminAsync();
        var big = new byte[3 * 1024 * 1024];
        using var limited = new LimitedApp();
        await limited.InitializeAsync();
        try
        {
            var client = await limited.AdminAsync();
            var response = await client.UploadAsync("/api/v1/admin/packages/module/upload", "stort.itnpkg", big);
            Assert.True(response.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge, response.StatusCode.ToString());
            Assert.Equal(0, await limited.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_package"));
            Assert.Empty(Directory.Exists(limited.QuarantinePath) ? Directory.GetFiles(limited.QuarantinePath) : []);
        }
        finally
        {
            await limited.DisposeAsync();
        }

        _ = admin;
    }

    [Fact]
    public async Task Changed_plan_or_package_invalidates_approval()
    {
        var admin = await app.AdminAsync();
        var detail = await UpdateHarness.UploadAndValidateAsync(admin, "plugin", app.Packages.ReferencePlugin());
        var plan = detail.GetProperty("plans")[0];
        var planId = plan.GetProperty("id").GetGuid();
        var hash = plan.GetProperty("planHash").GetString();

        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/v1/admin/installation-plans/{planId}/approve", new { planHash = new string('0', 64) })).StatusCode);
        await admin.PostOkAsync($"/api/v1/admin/installation-plans/{planId}/approve", new { planHash = hash });

        // Planen ändras i databasen efter godkännandet: uppdateraren vägrar.
        await app.Database.ExecuteAsync("UPDATE core_installation_plan SET plan = REPLACE(plan, 'restartRequired', 'restartrequired') WHERE id = @planId", new { planId });
        var runId = (await admin.PostOkAsync($"/api/v1/admin/installation-plans/{planId}/runs")).GetProperty("id").GetGuid();
        await new UpdateHarness(app).Engine().RunPendingAsync(CancellationToken.None);
        Assert.Equal("failed", await app.Database.ScalarAsync<string>("SELECT status FROM core_installation_run WHERE id = @runId", new { runId }));
        Assert.Equal(0, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_extension"));

        // Paketfilen ändras efter validering: godkännande nekas och paketet underkänns.
        var second = await UpdateHarness.UploadAndValidateAsync(admin, "plugin", app.Packages.ReferencePlugin("1.0.2"));
        var packageId = second.GetProperty("package").GetProperty("id").GetGuid();
        var key = await app.Database.ScalarAsync<string>("SELECT storage_key FROM core_package WHERE id = @packageId", new { packageId });
        var file = Path.Combine(app.QuarantinePath, $"{key}.itnpkg");
        File.SetAttributes(file, FileAttributes.Normal);
        await File.AppendAllTextAsync(file, "manipulerad");
        var plan2 = second.GetProperty("plans")[0];
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsync($"/api/v1/admin/installation-plans/{plan2.GetProperty("id").GetGuid()}/approve",
            new { planHash = plan2.GetProperty("planHash").GetString() })).StatusCode);
        Assert.Equal("rejected", await app.Database.ScalarAsync<string>("SELECT status FROM core_package WHERE id = @packageId", new { packageId }));
    }

    [Fact]
    public async Task Approval_and_install_require_their_own_rights_and_reauthentication()
    {
        var moduleAdmin = await app.CreateUserAsync("pkg.moduleadmin", "moduladmin-12345");
        var role = await app.Database.ScalarAsync<Guid>("SELECT id FROM core_role WHERE role_key = 'core.moduleadmin'");
        await _data.AssignAsync(moduleAdmin.Id, role, "global", null);
        using var client = await app.LoginAsync("pkg.moduleadmin", "moduladmin-12345");

        // Moduladmin får ladda upp och validera modul men inte plugin, och inte godkänna eller installera.
        Assert.Equal(HttpStatusCode.Forbidden, (await client.UploadAsync("/api/v1/admin/packages/plugin/upload", "p.itnpkg", "x"u8.ToArray())).StatusCode);
        var detail = await UpdateHarness.UploadAndValidateAsync(client, "module", app.Packages.ReferenceModule());
        Assert.Equal("awaiting_approval", detail.GetProperty("package").GetProperty("status").GetString());
        var plan = detail.GetProperty("plans")[0];
        var planId = plan.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync($"/api/v1/admin/installation-plans/{planId}/approve", new { planHash = plan.GetProperty("planHash").GetString() })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.PostAsync($"/api/v1/admin/installation-plans/{planId}/runs")).StatusCode);

        // Uppladdning och validering har inte kört migrationer eller laddat kod.
        Assert.Equal(0, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM information_schema.tables WHERE table_schema = DATABASE() AND table_name = 'reference_note'"));
        Assert.Equal(0, await app.Database.ScalarAsync<long>("SELECT COUNT(*) FROM core_schema_migration WHERE component = 'se.itnavet.reference'"));
        Assert.False(ExtensionCodeLoaded());

        // Sysadmin utan förnyad inloggning får 403 reauthentication_required.
        using var fresh = await app.LoginAdminAsync();
        var response = await fresh.PostAsync($"/api/v1/admin/installation-plans/{planId}/approve", new { planHash = plan.GetProperty("planHash").GetString() });
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        Assert.Contains("reauthentication_required", (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("type").GetString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Approval_is_rechecked_against_approvers_current_rights_at_run_time()
    {
        var approver = await app.CreateUserAsync("pkg.approver", "godkannare-123456");
        var role = await app.Database.ScalarAsync<Guid>("SELECT id FROM core_role WHERE role_key = 'core.update_approver'");
        await _data.AssignAsync(approver.Id, role, "global", null);
        using var client = await app.LoginAsync("pkg.approver", "godkannare-123456");
        await app.ReauthenticateAsync(client, "pkg.approver", "godkannare-123456");

        var detail = await UpdateHarness.UploadAndValidateAsync(await app.AdminAsync(), "plugin", app.Packages.ReferencePlugin("1.0.3"));
        var plan = detail.GetProperty("plans")[0];
        var planId = plan.GetProperty("id").GetGuid();
        await client.PostOkAsync($"/api/v1/admin/installation-plans/{planId}/approve", new { planHash = plan.GetProperty("planHash").GetString() });
        var runId = (await client.PostOkAsync($"/api/v1/admin/installation-plans/{planId}/runs")).GetProperty("id").GetGuid();

        await app.Database.ExecuteAsync("DELETE FROM core_role_assignment WHERE user_id = @id", new { id = approver.Id });
        await new UpdateHarness(app).Engine().RunPendingAsync(CancellationToken.None);
        Assert.Equal("failed", await app.Database.ScalarAsync<string>("SELECT status FROM core_installation_run WHERE id = @runId", new { runId }));
        Assert.Contains("Godkännaren", await app.Database.ScalarAsync<string>("SELECT error_message FROM core_installation_run WHERE id = @runId", new { runId }), StringComparison.Ordinal);
    }
}

/// <summary>Installation med låg paketgräns för storlekstestet.</summary>
public sealed class LimitedApp : ItNavetApp, IDisposable
{
    public LimitedApp() => Settings["Packages:MaxCompressedBytes"] = (2 * 1024 * 1024).ToString(System.Globalization.CultureInfo.InvariantCulture);

    public void Dispose()
    {
    }
}
