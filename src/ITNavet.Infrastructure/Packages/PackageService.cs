using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Dapper;
using ITNavet.Core.Audit;
using ITNavet.Core.Common;
using ITNavet.Core.Extensions;
using ITNavet.Infrastructure.Audit;
using ITNavet.Infrastructure.Data;
using ITNavet.Infrastructure.Work;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace ITNavet.Infrastructure.Packages;

public sealed record PackageSummary(
    Guid Id, string Kind, string? ComponentId, string? Version, string Sha256, long SizeBytes, string OriginalName, string Status,
    string? PublisherKeyId, string UploadedBy, DateTime UploadedAt, DateTime UpdatedAt);

public sealed record PlanView(Guid Id, Guid PackageId, string PlanHash, JsonElement Plan, int ConfigRevision, DateTime CreatedAt, DateTime? SupersededAt);

public sealed record ApprovalView(Guid Id, Guid PlanId, string PlanHash, Guid ApprovedBy, DateTime ApprovedAt, string? Comment, DateTime? RevokedAt);

public sealed record RunView(Guid Id, Guid PlanId, string Status, DateTime RequestedAt, DateTime? StartedAt, DateTime? FinishedAt, string? LastVerifiedStep, string? ErrorMessage);

public sealed record StepView(string Step, string Status, string? Message, DateTime OccurredAt);

public sealed record ExtensionView(string Id, string Kind, string Name, string Publisher, string? InstalledVersion, bool IsEnabled, string State, DateTime? InstalledAt);

public sealed record PackageDetail(PackageSummary Package, JsonElement? ValidationReport, IReadOnlyList<PlanView> Plans, IReadOnlyList<ApprovalView> Approvals, IReadOnlyList<RunView> Runs);

/// <summary>Kanonisk JSON och hash för en installationsplan. Godkännandet binds till hashen.</summary>
public static class PlanHashing
{
    public static string Hash(string canonicalJson) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonicalJson)));
}

/// <summary>
/// Lokal paketkatalog och godkännandeflöde i webbappen: uppladdning till karantän, verifiering
/// utan kodladdning, installationsplan, godkännande bundet till exakt plan och paket, och begäran
/// om körning. Själva installationen görs av den separata uppdateraren.
/// </summary>
public sealed class PackageService
{
    private readonly IDbConnectionFactory _db;
    private readonly PackageLimits _limits;
    private readonly IAttachmentScanner _scanner;
    private readonly AttachmentOptions _scanOptions;
    private readonly TimeProvider _time;
    private readonly bool _allowDevelopmentKeys;

    public PackageService(
        IDbConnectionFactory db, IOptions<PackageLimits> limits, IAttachmentScanner scanner, IOptions<AttachmentOptions> scanOptions,
        TimeProvider time, IHostEnvironment env)
    {
        DapperConfiguration.EnsureConfigured();
        _db = db;
        _limits = limits.Value;
        _scanner = scanner;
        _scanOptions = scanOptions.Value;
        _time = time;
        _allowDevelopmentKeys = !env.IsProduction();
    }

    public static SemVersion CoreVersion { get; } =
        SemVersion.Parse((typeof(PackageService).Assembly.GetName().Version ?? new Version(0, 1, 0)).ToString(3));

    private DateTime Now => _time.GetUtcNow().UtcDateTime;

    private string QuarantineFile(string key) => Path.Combine(_limits.QuarantinePath, $"{key}.itnpkg");

    // ---- Uppladdning ----

    public async Task<PackageSummary> UploadAsync(string kind, string fileName, Stream content, string actor, AuditActor audit, CancellationToken ct)
    {
        if (kind is not ("module" or "plugin" or "core"))
        {
            throw ValidationException.For("kind", "Okänd pakettyp.");
        }

        var name = AttachmentService.SanitizeFileName(fileName);
        if (!name.EndsWith(".itnpkg", StringComparison.OrdinalIgnoreCase))
        {
            throw ValidationException.For("file", "Paketet måste ha ändelsen .itnpkg.");
        }

        Directory.CreateDirectory(_limits.QuarantinePath);
        var free = new DriveInfo(Path.GetFullPath(_limits.QuarantinePath)).AvailableFreeSpace;
        if (free < 512L * 1024 * 1024)
        {
            throw new ConflictException("För lite ledigt diskutrymme för karantänen.");
        }

        var key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var path = QuarantineFile(key);
        long size = 0;
        string sha;
        try
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            await using (var target = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 81920, useAsync: true))
            {
                var buffer = new byte[81920];
                int read;
                while ((read = await content.ReadAsync(buffer, ct)) > 0)
                {
                    size += read;
                    if (size > _limits.MaxCompressedBytes || size > free - (256L * 1024 * 1024))
                    {
                        throw ValidationException.For("file", "Paketet är för stort eller får inte plats.");
                    }

                    hash.AppendData(buffer, 0, read);
                    await target.WriteAsync(buffer.AsMemory(0, read), ct);
                }
            }

            sha = Convert.ToHexStringLower(hash.GetHashAndReset());
            // Paketfiler är oföränderliga efter uppladdning.
            File.SetAttributes(path, FileAttributes.ReadOnly);
        }
        catch
        {
            if (File.Exists(path))
            {
                File.SetAttributes(path, FileAttributes.Normal);
                File.Delete(path);
            }

            throw;
        }

        var id = Guid.NewGuid();
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync(
            """
            INSERT INTO core_package (id, kind, sha256, size_bytes, original_name, storage_key, status, uploaded_by, uploaded_at, updated_at)
            VALUES (@id, @kind, @sha, @size, @name, @key, 'uploaded', @actor, @now, @now)
            """,
            new { id, kind, sha, size, name, key, actor, now }, tx);
        await MySqlAuditWriter.WriteAsync(c, tx, audit.Event("packages.uploaded", "core.package", id.ToString(),
            new Dictionary<string, string?> { ["kind"] = kind, ["sha256"] = sha, ["size"] = size.ToString(System.Globalization.CultureInfo.InvariantCulture) }), now);
        await tx.CommitAsync(ct);
        return (await GetAsync(id, ct))!;
    }

    // ---- Validering och plan ----

    /// <summary>
    /// Verifierar paketet (arkiv, signatur, checksummor, manifest), skannar det och kontrollerar
    /// beroenden och migrationer. Ingen kod från paketet laddas. Resultatet är antingen 'rejected'
    /// med en rapport eller en installationsplan som väntar på godkännande.
    /// </summary>
    public async Task<PackageDetail> ValidateAsync(Guid packageId, string trustStorePath, string actor, AuditActor audit, CancellationToken ct)
    {
        var package = await GetAsync(packageId, ct) ?? throw new NotFoundException();
        if (package.Status is not ("uploaded" or "validated" or "awaiting_approval"))
        {
            throw new ConflictException($"Paketet har status {package.Status} och kan inte valideras.");
        }

        var key = await StorageKeyAsync(packageId, ct);
        var path = QuarantineFile(key);
        var report = new Dictionary<string, object?>();
        VerifiedPackage verified;
        try
        {
            if (PackageReader.HashFile(path) != package.Sha256)
            {
                throw new PackageRejectedException("Filen i karantänen har ändrats sedan uppladdningen.");
            }

            verified = PackageReader.Verify(path, TrustStore.Load(trustStorePath, _allowDevelopmentKeys), _limits, CoreVersion);
            if (verified.Kind != package.Kind)
            {
                throw new PackageRejectedException($"Paketet är av typen {verified.Kind} men laddades upp som {package.Kind}.");
            }

            if (!string.Equals(_scanOptions.ScanMode, "Disabled", StringComparison.OrdinalIgnoreCase))
            {
                var scan = await _scanner.ScanAsync(path, ct);
                report["scan"] = scan.Detail;
                if (scan.Verdict == ScanVerdict.Infected)
                {
                    throw new PackageRejectedException($"Skanningen hittade skadlig kod: {scan.Detail}");
                }

                if (scan.Verdict == ScanVerdict.Unavailable)
                {
                    throw new ConflictException("Skannern är otillgänglig. Försök validera igen senare.");
                }
            }

            if (verified.Manifest is not null)
            {
                await using var check = await _db.OpenAsync(ct);
                var errors = await ExtensionInstaller.PreflightAsync(check, verified, path);
                if (errors.Count > 0)
                {
                    throw new PackageRejectedException(string.Join(" ", errors));
                }
            }
        }
        catch (PackageRejectedException ex)
        {
            report["error"] = ex.Message;
            await SetStatusAsync(packageId, "rejected", report, null, null, null, ct);
            await WriteAuditAsync(audit.Event("packages.rejected", "core.package", packageId.ToString(),
                new Dictionary<string, string?> { ["reason"] = Truncate(ex.Message, 500) }, outcome: AuditOutcome.Failure), ct);
            return (await GetDetailAsync(packageId, ct))!;
        }

        var plan = await BuildPlanAsync(packageId, verified, ct);
        var planJson = JsonSerializer.Serialize(plan);
        var planHash = PlanHashing.Hash(planJson);
        report["publisher"] = verified.Publisher.Publisher;
        report["signature"] = "giltig";
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        var revision = await c.ExecuteScalarAsync<int>("SELECT config_revision FROM core_installation WHERE id = 1", transaction: tx);
        await c.ExecuteAsync("UPDATE core_installation_plan SET superseded_at = @now WHERE package_id = @packageId AND superseded_at IS NULL", new { now, packageId }, tx);
        await c.ExecuteAsync(
            """
            INSERT INTO core_installation_plan (id, package_id, plan_hash, plan, config_revision, created_at, created_by)
            VALUES (UUID(), @packageId, @planHash, @planJson, @revision, @now, @actor)
            """,
            new { packageId, planHash, planJson, revision, now, actor }, tx);
        await c.ExecuteAsync(
            """
            UPDATE core_package SET status = 'awaiting_approval', component_id = @component, version = @version, publisher_key_id = @keyId,
                manifest = @manifest, validation_report = @report, updated_at = @now WHERE id = @packageId
            """,
            new
            {
                packageId,
                component = verified.ComponentId,
                version = verified.Version,
                keyId = verified.Publisher.KeyId,
                manifest = Encoding.UTF8.GetString(verified.ManifestBytes),
                report = JsonSerializer.Serialize(report),
                now,
            }, tx);
        await MySqlAuditWriter.WriteAsync(c, tx, audit.Event("packages.validated", "core.package", packageId.ToString(),
            new Dictionary<string, string?> { ["plan_hash"] = planHash, ["component"] = verified.ComponentId, ["version"] = verified.Version }), now);
        await tx.CommitAsync(ct);
        return (await GetDetailAsync(packageId, ct))!;
    }

    private async Task<object> BuildPlanAsync(Guid packageId, VerifiedPackage p, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var installed = await ExtensionInstaller.InstalledAsync(c);
        var current = installed.FirstOrDefault(i => i.Id == p.ComponentId);
        var existingPermissions = (await c.QueryAsync<string>("SELECT permission_key FROM core_permission")).ToHashSet(StringComparer.Ordinal);
        var nodes = installed.Select(n => new ExtensionNode(n.Id, SemVersion.Parse(n.Version), n.Dependencies)).ToList();
        var m = p.Manifest;
        return new
        {
            package = new { id = packageId, sha256 = p.PackageSha256, kind = p.Kind, component = p.ComponentId, version = p.Version, publisher = p.Publisher.Publisher, keyId = p.Publisher.KeyId },
            currentVersion = p.Kind == "core" ? CoreVersion.ToString() : current?.Version,
            action = current is null && p.Kind != "core" ? "install" : "upgrade",
            newPermissions = (m?.Permissions ?? []).Where(x => !existingPermissions.Contains(x.Key)).Select(x => new { x.Key, x.Description }).ToList(),
            caseTypes = (m?.CaseTypes ?? []).Select(t => new { t.TypeKey, t.Prefix, t.Name }).ToList(),
            schedules = (m?.Schedules ?? []).Select(s => new { s.Key, s.IntervalSeconds }).ToList(),
            migrations = (m?.Migrations ?? p.CoreRelease?.Migrations ?? []).Select(x => new { name = x, sha256 = p.Checksums.Files.GetValueOrDefault(x) }).ToList(),
            dependencies = (m?.Dependencies ?? []).Select(d => new { d.Id, d.Version }).ToList(),
            affectedExtensions = m is null ? [] : DependencyRules.Dependents(nodes, m.Id),
            restartRequired = true,
            maintenanceMode = true,
            recovery = "Uppdateraren tar en återställningspunkt för databas, bilagor, konfiguration och nyckelmaterial före ändring. " +
                       "Misslyckas en migration stannar installationen i recovery_required och återställs genom kontrollerad restore.",
        };
    }

    // ---- Godkännande och körning ----

    /// <summary>
    /// Godkänner exakt den plan som visas. Godkännandet binds till planens hash, paketets hash och
    /// konfigurationsrevisionen; ändras något krävs ett nytt godkännande.
    /// </summary>
    public async Task<ApprovalView> ApproveAsync(Guid planId, string expectedPlanHash, Guid approver, string? comment, AuditActor audit, CancellationToken ct)
    {
        var (plan, package) = await PlanAndPackageAsync(planId, ct);
        if (plan.SupersededAt is not null || package.Status != "awaiting_approval")
        {
            throw new ConflictException("Planen är inte längre aktuell.");
        }

        if (!string.Equals(plan.PlanHash, expectedPlanHash, StringComparison.Ordinal) || PlanHashing.Hash(plan.Plan.GetRawText()) != plan.PlanHash)
        {
            throw new ConflictException("Planen har ändrats sedan den visades. Granska den nya planen.");
        }

        await EnsurePackageUnchangedAsync(package, ct);
        var id = Guid.NewGuid();
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        await c.ExecuteAsync(
            """
            INSERT INTO core_approval (id, plan_id, plan_hash, package_sha256, approved_by, approved_at, comment)
            VALUES (@id, @planId, @hash, @sha, @approver, @now, @comment)
            """,
            new { id, planId, hash = plan.PlanHash, sha = package.Sha256, approver, now, comment = Guard.OptionalText(comment, "comment", 1000) }, tx);
        await c.ExecuteAsync("UPDATE core_package SET status = 'approved', updated_at = @now WHERE id = @PackageId", new { now, plan.PackageId }, tx);
        await MySqlAuditWriter.WriteAsync(c, tx, audit.Event("packages.approved", "core.installation_plan", planId.ToString(),
            new Dictionary<string, string?> { ["plan_hash"] = plan.PlanHash, ["package_sha256"] = package.Sha256 }), now);
        await tx.CommitAsync(ct);
        return (await ApprovalsAsync(plan.PackageId, ct)).Single(a => a.Id == id);
    }

    /// <summary>Begär att uppdateraren kör den godkända planen. Endast en körning åt gången.</summary>
    public async Task<RunView> RequestRunAsync(Guid planId, Guid requester, AuditActor audit, CancellationToken ct)
    {
        var (plan, package) = await PlanAndPackageAsync(planId, ct);
        var approval = (await ApprovalsAsync(plan.PackageId, ct)).FirstOrDefault(a => a.PlanId == planId && a.RevokedAt is null)
            ?? throw new ConflictException("Planen är inte godkänd.");
        if (approval.PlanHash != plan.PlanHash || plan.SupersededAt is not null || package.Status != "approved")
        {
            throw new ConflictException("Godkännandet gäller inte längre planen.");
        }

        await EnsurePackageUnchangedAsync(package, ct);
        var id = Guid.NewGuid();
        var now = Now;
        await using var c = await _db.OpenAsync(ct);
        await using var tx = await c.BeginTransactionAsync(ct);
        if (await c.ExecuteScalarAsync<int>("SELECT COUNT(*) FROM core_installation_run WHERE status IN ('requested', 'running', 'recovery_required') FOR UPDATE", transaction: tx) > 0)
        {
            throw new ConflictException("En annan installation pågår eller kräver återställning.");
        }

        await c.ExecuteAsync(
            "INSERT INTO core_installation_run (id, plan_id, approval_id, status, requested_by, requested_at) VALUES (@id, @planId, @approvalId, 'requested', @requester, @now)",
            new { id, planId, approvalId = approval.Id, requester, now }, tx);
        await MySqlAuditWriter.WriteAsync(c, tx, audit.Event("packages.run_requested", "core.installation_run", id.ToString(),
            new Dictionary<string, string?> { ["plan"] = planId.ToString() }), now);
        await tx.CommitAsync(ct);
        return (await RunsAsync(plan.PackageId, ct)).Single(r => r.Id == id);
    }

    private async Task EnsurePackageUnchangedAsync(PackageSummary package, CancellationToken ct)
    {
        var path = QuarantineFile(await StorageKeyAsync(package.Id, ct));
        if (!File.Exists(path) || PackageReader.HashFile(path) != package.Sha256)
        {
            await SetStatusAsync(package.Id, "rejected", new Dictionary<string, object?> { ["error"] = "Paketfilen har ändrats efter validering." }, null, null, null, ct);
            throw new ConflictException("Paketfilen har ändrats efter validering. Godkännandet är ogiltigt.");
        }
    }

    // ---- Tillägg ----

    public async Task<IReadOnlyList<ExtensionView>> ListExtensionsAsync(CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<ExtensionView>(
            """
            SELECT id AS Id, kind AS Kind, name AS Name, publisher AS Publisher, installed_version AS InstalledVersion, is_enabled AS IsEnabled,
                   state AS State, installed_at AS InstalledAt FROM core_extension ORDER BY kind, name
            """)).ToList();
    }

    /// <summary>
    /// Stänger av eller slår på ett tillägg. Avstängning visar vilka tillägg som beror på det och
    /// nekas om något beroende tillägg fortfarande är aktivt. Gäller efter omstart.
    /// </summary>
    public async Task<IReadOnlyList<string>> SetEnabledAsync(string id, bool enabled, AuditActor audit, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var installed = await ExtensionInstaller.InstalledAsync(c);
        var nodes = installed.Select(n => new ExtensionNode(n.Id, SemVersion.Parse(n.Version), n.Dependencies)).ToList();
        if (!enabled)
        {
            var dependents = DependencyRules.Dependents(nodes, id).Where(d => installed.First(i => i.Id == d).Enabled).ToList();
            if (dependents.Count > 0)
            {
                throw new ConflictException($"Stäng först av tillägg som beror på {id}: {string.Join(", ", dependents)}.");
            }
        }
        else
        {
            var target = installed.FirstOrDefault(i => i.Id == id) ?? throw new NotFoundException();
            var missing = target.Dependencies.Where(d => !installed.Any(i => i.Id == d.Id && i.Enabled)).Select(d => d.Id).ToList();
            if (missing.Count > 0)
            {
                throw new ConflictException($"Slå först på beroenden: {string.Join(", ", missing)}.");
            }
        }

        var rows = await c.ExecuteAsync("UPDATE core_extension SET is_enabled = @enabled, updated_at = @now WHERE id = @id AND state = 'installed'", new { id, enabled, now = Now });
        if (rows == 0)
        {
            throw new NotFoundException();
        }

        await WriteAuditAsync(audit.Event(enabled ? "extensions.enabled" : "extensions.disabled", "core.extension", id), ct);
        return ["Ändringen gäller efter omstart av IT-NAVET."];
    }

    public async Task<string?> ExtensionKindAsync(string id, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<string?>("SELECT kind FROM core_extension WHERE id = @id", new { id });
    }

    // ---- Läsning ----

    private const string PackageColumns =
        """
        id AS Id, kind AS Kind, component_id AS ComponentId, version AS Version, sha256 AS Sha256, size_bytes AS SizeBytes,
        original_name AS OriginalName, status AS Status, publisher_key_id AS PublisherKeyId, uploaded_by AS UploadedBy,
        uploaded_at AS UploadedAt, updated_at AS UpdatedAt
        """;

    public async Task<IReadOnlyList<PackageSummary>> ListAsync(CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<PackageSummary>($"SELECT {PackageColumns} FROM core_package ORDER BY uploaded_at DESC LIMIT 200")).ToList();
    }

    public async Task<PackageSummary?> GetAsync(Guid id, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.QuerySingleOrDefaultAsync<PackageSummary>($"SELECT {PackageColumns} FROM core_package WHERE id = @id", new { id });
    }

    public async Task<PackageDetail?> GetDetailAsync(Guid id, CancellationToken ct)
    {
        var package = await GetAsync(id, ct);
        if (package is null)
        {
            return null;
        }

        await using var c = await _db.OpenAsync(ct);
        var report = await c.ExecuteScalarAsync<string?>("SELECT CAST(validation_report AS CHAR) FROM core_package WHERE id = @id", new { id });
        var plans = (await c.QueryAsync<(Guid Id, Guid PackageId, string PlanHash, string Plan, int Rev, DateTime CreatedAt, DateTime? SupersededAt)>(
            "SELECT id, package_id, plan_hash, CAST(plan AS CHAR), config_revision, created_at, superseded_at FROM core_installation_plan WHERE package_id = @id ORDER BY created_at DESC",
            new { id })).Select(p => new PlanView(p.Id, p.PackageId, p.PlanHash, JsonDocument.Parse(p.Plan).RootElement.Clone(), p.Rev, p.CreatedAt, p.SupersededAt)).ToList();
        return new PackageDetail(package, report is null ? null : JsonDocument.Parse(report).RootElement.Clone(), plans,
            await ApprovalsAsync(id, ct), await RunsAsync(id, ct));
    }

    public async Task<IReadOnlyList<ApprovalView>> ApprovalsAsync(Guid packageId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<ApprovalView>(
            """
            SELECT a.id AS Id, a.plan_id AS PlanId, a.plan_hash AS PlanHash, a.approved_by AS ApprovedBy, a.approved_at AS ApprovedAt,
                   a.comment AS Comment, a.revoked_at AS RevokedAt
            FROM core_approval a JOIN core_installation_plan p ON p.id = a.plan_id WHERE p.package_id = @packageId ORDER BY a.approved_at DESC
            """, new { packageId })).ToList();
    }

    public async Task<IReadOnlyList<RunView>> RunsAsync(Guid? packageId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<RunView>(
            """
            SELECT r.id AS Id, r.plan_id AS PlanId, r.status AS Status, r.requested_at AS RequestedAt, r.started_at AS StartedAt,
                   r.finished_at AS FinishedAt, r.last_verified_step AS LastVerifiedStep, r.error_message AS ErrorMessage
            FROM core_installation_run r JOIN core_installation_plan p ON p.id = r.plan_id
            WHERE (@packageId IS NULL OR p.package_id = @packageId) ORDER BY r.requested_at DESC LIMIT 100
            """, new { packageId })).ToList();
    }

    public async Task<IReadOnlyList<StepView>> StepsAsync(Guid runId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return (await c.QueryAsync<StepView>(
            "SELECT step AS Step, status AS Status, message AS Message, occurred_at AS OccurredAt FROM core_installation_step WHERE run_id = @runId ORDER BY id",
            new { runId })).ToList();
    }

    public async Task<string> PackageKindForPlanAsync(Guid planId, CancellationToken ct) => (await PlanAndPackageAsync(planId, ct)).Package.Kind;

    private async Task<(PlanView Plan, PackageSummary Package)> PlanAndPackageAsync(Guid planId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        var packageId = await c.ExecuteScalarAsync<Guid?>("SELECT package_id FROM core_installation_plan WHERE id = @planId", new { planId }) ?? throw new NotFoundException();
        var detail = await GetDetailAsync(packageId, ct) ?? throw new NotFoundException();
        return (detail.Plans.Single(p => p.Id == planId), detail.Package);
    }

    private async Task<string> StorageKeyAsync(Guid id, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        return await c.ExecuteScalarAsync<string>("SELECT storage_key FROM core_package WHERE id = @id", new { id }) ?? throw new NotFoundException();
    }

    private async Task SetStatusAsync(Guid id, string status, object? report, string? component, string? version, string? keyId, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        await c.ExecuteAsync(
            """
            UPDATE core_package SET status = @status, validation_report = @report, component_id = COALESCE(@component, component_id),
                version = COALESCE(@version, version), publisher_key_id = COALESCE(@keyId, publisher_key_id), updated_at = @now
            WHERE id = @id
            """,
            new { id, status, report = report is null ? null : JsonSerializer.Serialize(report), component, version, keyId, now = Now });
        if (status == "rejected")
        {
            await c.ExecuteAsync("UPDATE core_installation_plan SET superseded_at = @now WHERE package_id = @id AND superseded_at IS NULL", new { id, now = Now });
        }
    }

    private async Task WriteAuditAsync(AuditEvent e, CancellationToken ct)
    {
        await using var c = await _db.OpenAsync(ct);
        await MySqlAuditWriter.WriteAsync(c, null, e, Now);
    }

    private static string Truncate(string v, int max) => v.Length <= max ? v : v[..max];
}
