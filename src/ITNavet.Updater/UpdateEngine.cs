using System.Diagnostics;
using System.Text.Json;
using Dapper;
using ITNavet.Core.Extensions;
using ITNavet.Core.Security;
using ITNavet.Infrastructure.Data;
using ITNavet.Infrastructure.Migrations;
using ITNavet.Infrastructure.Packages;
using ITNavet.Infrastructure.Security;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace ITNavet.Updater;

public sealed class UpdaterOptions
{
    /// <summary>Migreringskontot. Uppdateraren är den enda komponent som har det i drift.</summary>
    public string MigrationConnectionString { get; set; } = "";

    public string? RuntimeAccount { get; set; }

    public string QuarantinePath { get; set; } = "";

    public string TrustStorePath { get; set; } = "";

    public string ExtensionsRoot { get; set; } = "";

    /// <summary>Katalog för Core-releaser (en underkatalog per version) och symbolisk länk "current".</summary>
    public string ReleasesRoot { get; set; } = "";

    public bool AllowDevelopmentKeys { get; set; }

    /// <summary>Fast kommando för återställningspunkt (DB, bilagor, konfiguration, nycklar). Aldrig från klienten.</summary>
    public string[] BackupCommand { get; set; } = [];

    /// <summary>Fast kommando för omstart, t.ex. ["systemctl", "restart", "itnavet.service"].</summary>
    public string[] RestartCommand { get; set; } = [];

    public string HealthUrl { get; set; } = "http://127.0.0.1:5000/health/ready";

    public int HealthTimeoutSeconds { get; set; } = 120;

    /// <summary>Lokal journalkatalog som går att läsa även om databasen inte svarar.</summary>
    public string JournalPath { get; set; } = "";
}

/// <summary>Kontroll av tjänsten: omstart och readiness. Bytbar i tester.</summary>
public interface IServiceControl
{
    Task RestartAsync(CancellationToken ct);

    Task<bool> IsReadyAsync(CancellationToken ct);
}

public interface IRecoveryPoint
{
    /// <summary>Tar en återställningspunkt och returnerar en beskrivning (sökväg/ID) för journalen.</summary>
    Task<string> CreateAsync(Guid runId, CancellationToken ct);
}

/// <summary>Kör de fasta kommandon som driften har konfigurerat. Inga argument kommer från klienten.</summary>
public sealed class CommandServiceControl(IOptions<UpdaterOptions> options, HttpClient http) : IServiceControl, IRecoveryPoint
{
    public async Task RestartAsync(CancellationToken ct) => await RunAsync(options.Value.RestartCommand, null, ct);

    public async Task<bool> IsReadyAsync(CancellationToken ct)
    {
        try
        {
            var response = await http.GetAsync(options.Value.HealthUrl, ct);
            return response.IsSuccessStatusCode && (await response.Content.ReadAsStringAsync(ct)).Trim() == "Healthy";
        }
        catch (HttpRequestException)
        {
            return false;
        }
    }

    public Task<string> CreateAsync(Guid runId, CancellationToken ct) => RunAsync(options.Value.BackupCommand, runId.ToString("N"), ct);

    private static async Task<string> RunAsync(string[] command, string? argument, CancellationToken ct)
    {
        if (command.Length == 0)
        {
            throw new InvalidOperationException("Kommandot är inte konfigurerat.");
        }

        var psi = new ProcessStartInfo(command[0]) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in command.Skip(1))
        {
            psi.ArgumentList.Add(a);
        }

        if (argument is not null)
        {
            psi.ArgumentList.Add(argument);
        }

        using var process = Process.Start(psi) ?? throw new InvalidOperationException("Kommandot kunde inte startas.");
        var output = await process.StandardOutput.ReadToEndAsync(ct);
        await process.WaitForExitAsync(ct);
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"Kommandot {command[0]} avslutades med kod {process.ExitCode}.");
        }

        return output.Trim().Split('\n').LastOrDefault() ?? "";
    }
}

/// <summary>
/// Utför en godkänd installationskörning enligt ett begränsat protokoll. Uppdateraren
/// verifierar själv signatur, plan, godkännande, godkännarens aktuella rättighet och filer innan
/// något ändras. Varje steg journalförs i databasen och i en lokal fil.
/// <para>
/// Ordning: lås → verifiera → underhållsläge → återställningspunkt → installera (uppackning,
/// migrationer, registrering) → omstart → readiness → underhållsläge av → resultat.
/// Fel före migrationer ger 'failed' utan ändring av data. Fel under eller efter migrationer ger
/// 'recovery_required' och underhållsläget ligger kvar.
/// </para>
/// </summary>
public sealed class UpdateEngine(
    IOptions<UpdaterOptions> options,
    ExtensionInstaller installer,
    MigrationRunner migrations,
    IServiceControl service,
    IRecoveryPoint recovery,
    ILogger<UpdateEngine> logger)
{
    private const string LockName = "itnavet_installation";
    private static readonly string[] MutatingSteps = ["migrations", "register", "switch", "restart", "readiness"];

    private UpdaterOptions O => options.Value;

    public async Task<MySqlConnection> OpenAsync(CancellationToken ct)
    {
        DapperConfiguration.EnsureConfigured();
        var c = new MySqlConnection(MySqlConnectionFactory.Normalize(O.MigrationConnectionString));
        await c.OpenAsync(ct);
        return c;
    }

    /// <summary>Tar nästa begärda körning och utför den. Returnerar körningens ID eller null.</summary>
    public async Task<Guid?> RunPendingAsync(CancellationToken ct)
    {
        await using var c = await OpenAsync(ct);
        if (await c.ExecuteScalarAsync<long?>("SELECT GET_LOCK(@n, 0)", new { n = LockName }) != 1)
        {
            logger.LogInformation("En annan installation pågår");
            return null;
        }

        try
        {
            await RecoverAsync(c, ct);
            var runId = await c.ExecuteScalarAsync<Guid?>("SELECT id FROM core_installation_run WHERE status = 'requested' ORDER BY requested_at LIMIT 1");
            if (runId is null)
            {
                return null;
            }

            await c.ExecuteAsync("UPDATE core_installation_run SET status = 'running', started_at = UTC_TIMESTAMP(6) WHERE id = @runId AND status = 'requested'", new { runId });
            await ExecuteAsync(c, runId.Value, resume: false, ct);
            return runId;
        }
        finally
        {
            await c.ExecuteAsync("SELECT RELEASE_LOCK(@n)", new { n = LockName });
        }
    }

    /// <summary>
    /// Efter krasch: en körning i 'running' återupptas om inget muterande steg påbörjats eller om
    /// migreringsjournalen visar att alla migrationer avslutats. Annars sätts recovery_required.
    /// </summary>
    public async Task RecoverAsync(MySqlConnection c, CancellationToken ct)
    {
        var interrupted = (await c.QueryAsync<Guid>("SELECT id FROM core_installation_run WHERE status = 'running'")).ToList();
        foreach (var runId in interrupted)
        {
            var started = (await c.QueryAsync<string>(
                "SELECT DISTINCT step FROM core_installation_step WHERE run_id = @runId AND status = 'started'", new { runId })).ToHashSet();
            var unfinishedMigration = await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core_schema_migration WHERE succeeded = 0");
            if (unfinishedMigration > 0)
            {
                await FinishAsync(c, runId, "recovery_required", "Avbruten under migration. Återställ enligt recovery-and-upgrade-failure.md.", keepMaintenance: true);
                continue;
            }

            var resumable = !started.Intersect(MutatingSteps).Any() || !started.Contains("migrations") || started.Contains("register");
            await StepAsync(c, runId, "recover", "succeeded", resumable ? "Återupptar avbruten körning" : "Kan inte återupptas säkert");
            if (resumable)
            {
                await ExecuteAsync(c, runId, resume: true, ct);
            }
            else
            {
                await FinishAsync(c, runId, "recovery_required", "Avbruten efter migrationer men före registrering.", keepMaintenance: true);
            }
        }
    }

    private async Task ExecuteAsync(MySqlConnection c, Guid runId, bool resume, CancellationToken ct)
    {
        var step = "verify";
        var mutated = false;
        try
        {
            await StepAsync(c, runId, step, "started", resume ? "Verifierar igen efter avbrott" : "Verifierar paket, plan och godkännande");
            var (package, path, kind) = await VerifyAsync(c, runId, ct);
            await StepAsync(c, runId, step, "succeeded", $"{package.ComponentId} {package.Version}");

            step = "maintenance";
            await StepAsync(c, runId, step, "started", null);
            await c.ExecuteAsync("UPDATE core_installation SET maintenance_mode = 1, maintenance_reason = @reason WHERE id = 1",
                new { reason = $"Installation av {package.ComponentId} {package.Version} pågår." });
            await StepAsync(c, runId, step, "succeeded", null);

            step = "recovery_point";
            await StepAsync(c, runId, step, "started", null);
            var point = await recovery.CreateAsync(runId, ct);
            await StepAsync(c, runId, step, "succeeded", point);

            mutated = true;
            if (kind == "core")
            {
                await InstallCoreAsync(c, runId, package, path, ct);
            }
            else
            {
                step = "migrations";
                await StepAsync(c, runId, step, "started", null);
                await installer.InstallAsync(package, path, new InstallTarget(O.MigrationConnectionString, O.RuntimeAccount, O.ExtensionsRoot),
                    enable: true, (s, m) => StepAsync(c, runId, s, "succeeded", m), ct);
                await StepAsync(c, runId, "register", "succeeded", "Katalogen uppdaterad");
            }

            step = "restart";
            await StepAsync(c, runId, step, "started", null);
            await service.RestartAsync(ct);
            await StepAsync(c, runId, step, "succeeded", null);

            step = "readiness";
            await StepAsync(c, runId, step, "started", null);
            if (!await WaitReadyAsync(ct))
            {
                throw new InvalidOperationException("Tjänsten blev inte redo efter omstart.");
            }

            await StepAsync(c, runId, step, "succeeded", "Readiness: Healthy");
            await c.ExecuteAsync("UPDATE core_installation SET config_revision = config_revision + 1 WHERE id = 1");
            await c.ExecuteAsync(
                "UPDATE core_package p JOIN core_installation_plan pl ON pl.package_id = p.id JOIN core_installation_run r ON r.plan_id = pl.id SET p.status = 'installed', p.updated_at = UTC_TIMESTAMP(6) WHERE r.id = @runId",
                new { runId });
            await FinishAsync(c, runId, "succeeded", null, keepMaintenance: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Installationskörning {RunId} misslyckades i steget {Step}", runId, step);
            await StepAsync(c, runId, step, "failed", Safe(ex.Message));
            var status = mutated ? "recovery_required" : "failed";
            await c.ExecuteAsync(
                "UPDATE core_package p JOIN core_installation_plan pl ON pl.package_id = p.id JOIN core_installation_run r ON r.plan_id = pl.id SET p.status = @status, p.updated_at = UTC_TIMESTAMP(6) WHERE r.id = @runId",
                new { runId, status });
            await FinishAsync(c, runId, status, Safe(ex.Message), keepMaintenance: mutated);
        }
    }

    /// <summary>
    /// Uppdateraren litar inte på webbappen: den läser plan, godkännande och paket ur databasen,
    /// kontrollerar hasharna, verifierar signaturen mot sin egen tillitslista och prövar att
    /// godkännaren fortfarande har rätten och att konfigurationen inte ändrats sedan planen gjordes.
    /// </summary>
    private async Task<(VerifiedPackage Package, string Path, string Kind)> VerifyAsync(MySqlConnection c, Guid runId, CancellationToken ct)
    {
        var row = await c.QuerySingleAsync<(Guid PackageId, string Kind, string Sha, string Key, string PlanHash, string Plan, int PlanRevision,
            DateTime? Superseded, string ApprovalPlanHash, string ApprovalSha, Guid Approver, DateTime? Revoked, int CurrentRevision)>(
            """
            SELECT p.id, p.kind, p.sha256, p.storage_key, pl.plan_hash, pl.plan, pl.config_revision, pl.superseded_at,
                   a.plan_hash, a.package_sha256, a.approved_by, a.revoked_at, i.config_revision
            FROM core_installation_run r
            JOIN core_installation_plan pl ON pl.id = r.plan_id
            JOIN core_package p ON p.id = pl.package_id
            JOIN core_approval a ON a.id = r.approval_id
            CROSS JOIN core_installation i
            WHERE r.id = @runId AND i.id = 1
            """, new { runId });

        if (row.Superseded is not null || row.Revoked is not null)
        {
            throw new InvalidOperationException("Planen eller godkännandet är inte längre giltigt.");
        }

        if (PlanHashing.Hash(row.Plan) != row.PlanHash || row.ApprovalPlanHash != row.PlanHash)
        {
            throw new InvalidOperationException("Planen har ändrats efter godkännandet.");
        }

        if (row.PlanRevision != row.CurrentRevision)
        {
            throw new InvalidOperationException("Konfigurationen har ändrats sedan planen gjordes. Gör en ny plan och ett nytt godkännande.");
        }

        var path = Path.Combine(O.QuarantinePath, $"{row.Key}.itnpkg");
        if (!File.Exists(path) || PackageReader.HashFile(path) != row.Sha || row.ApprovalSha != row.Sha)
        {
            throw new InvalidOperationException("Paketfilen stämmer inte med det godkända paketet.");
        }

        var grants = new MySqlGrantSource(new FixedConnection(O.MigrationConnectionString), TimeProvider.System, Options.Create(new IdentityProviderPolicyOptions()));
        var approverCan = AccessRules.Decide(await grants.GetMatchingGrantsAsync(PrincipalRef.User(row.Approver), $"core.packages.{row.Kind}.approve", ct), null).Allowed;
        if (!approverCan)
        {
            throw new InvalidOperationException("Godkännaren har inte längre rätt att godkänna paketet.");
        }

        var package = PackageReader.Verify(path, TrustStore.Load(O.TrustStorePath, O.AllowDevelopmentKeys), new PackageLimits(), CoreVersion());
        using var plan = JsonDocument.Parse(row.Plan);
        if (plan.RootElement.GetProperty("package").GetProperty("sha256").GetString() != row.Sha)
        {
            throw new InvalidOperationException("Planen avser ett annat paket.");
        }

        return (package, path, row.Kind);
    }

    private async Task InstallCoreAsync(MySqlConnection c, Guid runId, VerifiedPackage package, string path, CancellationToken ct)
    {
        var release = ExtensionInstaller.Extract(package, path, O.ReleasesRoot) ;
        await StepAsync(c, runId, "extract", "succeeded", release);
        await StepAsync(c, runId, "migrations", "started", null);
        var scripts = (package.CoreRelease!.Migrations).Select(m => MigrationScript.Create("core", Path.GetFileNameWithoutExtension(m),
            File.ReadAllText(Path.Combine(release, m)))).ToList();
        await migrations.ApplyAsync(O.MigrationConnectionString, scripts, ct);
        if (!string.IsNullOrWhiteSpace(O.RuntimeAccount))
        {
            await RuntimeGrants.ApplyAsync(O.MigrationConnectionString, O.RuntimeAccount, ct);
        }

        await StepAsync(c, runId, "migrations", "succeeded", $"{scripts.Count} migrationer kontrollerade");
        await StepAsync(c, runId, "switch", "started", null);
        var current = Path.Combine(O.ReleasesRoot, "current");
        var temp = Path.Combine(O.ReleasesRoot, $".current-{Guid.NewGuid():N}");
        File.CreateSymbolicLink(temp, Path.Combine(release, "app"));
        File.Move(temp, current, overwrite: true);
        await c.ExecuteAsync("UPDATE core_installation SET core_version = @v WHERE id = 1", new { v = package.Version });
        await StepAsync(c, runId, "switch", "succeeded", $"current → {package.Version}");
    }

    private async Task<bool> WaitReadyAsync(CancellationToken ct)
    {
        var deadline = DateTime.UtcNow.AddSeconds(O.HealthTimeoutSeconds);
        while (DateTime.UtcNow < deadline)
        {
            if (await service.IsReadyAsync(ct))
            {
                return true;
            }

            await Task.Delay(TimeSpan.FromSeconds(2), ct);
        }

        return false;
    }

    private async Task StepAsync(MySqlConnection c, Guid runId, string step, string status, string? message)
    {
        await c.ExecuteAsync(
            "INSERT INTO core_installation_step (run_id, step, status, message, occurred_at) VALUES (@runId, @step, @status, @message, UTC_TIMESTAMP(6))",
            new { runId, step, status, message = message is null ? null : Safe(message) });
        if (status == "succeeded")
        {
            await c.ExecuteAsync("UPDATE core_installation_run SET last_verified_step = @step WHERE id = @runId", new { runId, step });
        }

        if (!string.IsNullOrWhiteSpace(O.JournalPath))
        {
            Directory.CreateDirectory(O.JournalPath);
            await File.AppendAllTextAsync(Path.Combine(O.JournalPath, $"{runId:N}.log"),
                $"{DateTime.UtcNow:O}\t{step}\t{status}\t{message}\n");
        }
    }

    private async Task FinishAsync(MySqlConnection c, Guid runId, string status, string? error, bool keepMaintenance)
    {
        await c.ExecuteAsync(
            "UPDATE core_installation_run SET status = @status, finished_at = UTC_TIMESTAMP(6), error_message = @error WHERE id = @runId",
            new { runId, status, error });
        if (!keepMaintenance)
        {
            await c.ExecuteAsync("UPDATE core_installation SET maintenance_mode = 0, maintenance_reason = NULL WHERE id = 1");
        }

        await StepAsync(c, runId, "result", status == "succeeded" ? "succeeded" : "failed", status);
    }

    private static string Safe(string message) => message.Length <= 900 ? message : message[..900];

    private static SemVersion CoreVersion() => PackageService.CoreVersion;

    private sealed class FixedConnection(string connectionString) : IDbConnectionFactory
    {
        public async Task<MySqlConnection> OpenAsync(CancellationToken ct)
        {
            var c = new MySqlConnection(MySqlConnectionFactory.Normalize(connectionString));
            await c.OpenAsync(ct);
            return c;
        }
    }
}
