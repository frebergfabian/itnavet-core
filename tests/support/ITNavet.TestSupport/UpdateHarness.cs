using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using ITNavet.Infrastructure.Migrations;
using ITNavet.Infrastructure.Packages;
using ITNavet.Updater;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace ITNavet.TestSupport;

/// <summary>Tjänstekontroll för tester: ingen riktig omstart; readiness och fel styrs av testet.</summary>
public sealed class FakeServiceControl : IServiceControl, IRecoveryPoint
{
    public bool Ready { get; set; } = true;

    public Exception? FailOnRestart { get; set; }

    public int Restarts { get; private set; }

    public int RecoveryPoints { get; private set; }

    public Task RestartAsync(CancellationToken ct)
    {
        Restarts++;
        return FailOnRestart is null ? Task.CompletedTask : Task.FromException(FailOnRestart);
    }

    public Task<bool> IsReadyAsync(CancellationToken ct) => Task.FromResult(Ready);

    public Task<string> CreateAsync(Guid runId, CancellationToken ct)
    {
        RecoveryPoints++;
        return Task.FromResult($"testpunkt-{runId:N}");
    }
}

/// <summary>Kör hela offlineflödet: uppladdning → validering → godkännande → körbegäran → uppdaterare.</summary>
public sealed class UpdateHarness(ItNavetApp app)
{
    public FakeServiceControl Service { get; } = new();

    public UpdateEngine Engine(int healthTimeoutSeconds = 2) => new(
        Options.Create(new UpdaterOptions
        {
            MigrationConnectionString = app.Database.MigrationConnectionString,
            RuntimeAccount = app.Database.RuntimeAccount,
            QuarantinePath = app.QuarantinePath,
            TrustStorePath = app.Packages.TrustStorePath,
            ExtensionsRoot = app.ExtensionsRoot,
            AllowDevelopmentKeys = true,
            HealthTimeoutSeconds = healthTimeoutSeconds,
            JournalPath = Path.Combine(app.ExtensionsRoot, "..", "journal"),
        }),
        new ExtensionInstaller(new MigrationRunner(NullLogger<MigrationRunner>.Instance), NullLogger<ExtensionInstaller>.Instance),
        new MigrationRunner(NullLogger<MigrationRunner>.Instance),
        Service,
        Service,
        NullLogger<UpdateEngine>.Instance);

    public static async Task<JsonElement> UploadAsync(ApiClient client, string kind, string packagePath)
    {
        var response = await client.UploadAsync($"/api/v1/admin/packages/{kind}/upload", Path.GetFileName(packagePath), await File.ReadAllBytesAsync(packagePath));
        await ApiClient.EnsureAsync(response, HttpStatusCode.OK);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    /// <summary>Laddar upp och validerar. Returnerar paketdetaljen (status, plan).</summary>
    public static async Task<JsonElement> UploadAndValidateAsync(ApiClient client, string kind, string packagePath)
    {
        var uploaded = await UploadAsync(client, kind, packagePath);
        return await client.PostOkAsync($"/api/v1/admin/packages/{uploaded.GetProperty("id").GetGuid()}/validate");
    }

    /// <summary>Hela flödet som Sysadmin (förnyat inloggad). Returnerar körningens ID.</summary>
    public async Task<Guid> InstallAsync(string kind, string packagePath)
    {
        var admin = await app.AdminAsync();
        var detail = await UploadAndValidateAsync(admin, kind, packagePath);
        if (detail.GetProperty("package").GetProperty("status").GetString() != "awaiting_approval")
        {
            throw new InvalidOperationException($"Valideringen misslyckades: {detail}");
        }

        var plan = detail.GetProperty("plans")[0];
        var planId = plan.GetProperty("id").GetGuid();
        await admin.PostOkAsync($"/api/v1/admin/installation-plans/{planId}/approve", new { planHash = plan.GetProperty("planHash").GetString(), comment = "test" });
        var run = await admin.PostOkAsync($"/api/v1/admin/installation-plans/{planId}/runs");
        var runId = run.GetProperty("id").GetGuid();
        await Engine().RunPendingAsync(CancellationToken.None);
        return runId;
    }
}
