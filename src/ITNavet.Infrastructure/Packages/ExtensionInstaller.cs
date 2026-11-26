using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using ITNavet.Core.Extensions;
using ITNavet.Infrastructure.Data;
using ITNavet.Infrastructure.Migrations;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace ITNavet.Infrastructure.Packages;

/// <summary>
/// Försvar på djupet för tilläggens SQL-migrationer. Paketet är signerat och granskat, men
/// migrationer får ändå bara röra tabeller med tilläggets prefix och inte ändra konton,
/// rättigheter, globala inställningar eller filer på servern.
/// </summary>
public static partial class SqlMigrationGuard
{
    public static IReadOnlyList<string> Check(string sql, string tablePrefix)
    {
        var errors = new List<string>();
        var text = Comments().Replace(sql, " ");
        foreach (Match m in Forbidden().Matches(text))
        {
            errors.Add($"Otillåten konstruktion i migration: {m.Value.Trim()}");
        }

        foreach (Match m in TableReference().Matches(text))
        {
            var table = m.Groups["t"].Value.Trim('`');
            if (!table.StartsWith(tablePrefix, StringComparison.Ordinal))
            {
                errors.Add($"Migrationen rör tabellen {table} utanför prefixet {tablePrefix}.");
            }
        }

        return errors;
    }

    [GeneratedRegex(@"(--[^\n]*|/\*.*?\*/)", RegexOptions.Singleline)]
    private static partial Regex Comments();

    [GeneratedRegex(@"\b(GRANT|REVOKE|CREATE\s+USER|DROP\s+USER|ALTER\s+USER|SET\s+(GLOBAL|PERSIST|PASSWORD)|DROP\s+DATABASE|CREATE\s+DATABASE|INTO\s+(OUT|DUMP)FILE|LOAD\s+DATA|LOAD_FILE|DELIMITER|CREATE\s+(DEFINER\S*\s+)?(PROCEDURE|FUNCTION|TRIGGER|EVENT)|INSTALL\s+PLUGIN|SHUTDOWN|USE\s+\w+)\b", RegexOptions.IgnoreCase)]
    private static partial Regex Forbidden();

    [GeneratedRegex(@"\b(?:CREATE\s+TABLE(?:\s+IF\s+NOT\s+EXISTS)?|ALTER\s+TABLE|DROP\s+TABLE(?:\s+IF\s+EXISTS)?|TRUNCATE(?:\s+TABLE)?|INSERT\s+(?:IGNORE\s+)?INTO|(?<!ON\s)UPDATE|DELETE\s+FROM|RENAME\s+TABLE|CREATE\s+(?:UNIQUE\s+)?INDEX\s+\S+\s+ON|REFERENCES|JOIN|FROM)\s+(?<t>`?[A-Za-z0-9_$]+`?)", RegexOptions.IgnoreCase)]
    private static partial Regex TableReference();
}

/// <summary>Var installeraren skriver och med vilka konton. Används av uppdateraren, aldrig av webbappen.</summary>
public sealed record InstallTarget(string MigrationConnectionString, string? RuntimeAccount, string ExtensionsRoot);

/// <summary>
/// Installerar ett verifierat tilläggspaket: beroenden, uppackning med hashkontroll, migrationer
/// med checksumma och journal, registrering i katalogen. Varje steg är idempotent så att en
/// avbruten installation kan återupptas utan dubbla migrationer eller jobb.
/// </summary>
public sealed class ExtensionInstaller(MigrationRunner migrations, ILogger<ExtensionInstaller> logger)
{
    public sealed record InstalledNode(string Id, string Version, IReadOnlyList<ManifestDependency> Dependencies, bool Enabled, string TablePrefix);

    public static async Task<IReadOnlyList<InstalledNode>> InstalledAsync(MySqlConnection c, MySqlTransaction? tx = null)
    {
        DapperConfiguration.EnsureConfigured();
        var rows = await c.QueryAsync<(string Id, string Version, string Manifest, bool Enabled, string Prefix)>(
            """
            SELECT e.id, e.installed_version, CAST(v.manifest AS CHAR), e.is_enabled, e.table_prefix
            FROM core_extension e JOIN core_extension_version v ON v.extension_id = e.id AND v.version = e.installed_version
            WHERE e.state <> 'uninstalled'
            """, transaction: tx);
        return rows.Select(r => new InstalledNode(r.Id, r.Version, ManifestRules.Parse(Encoding.UTF8.GetBytes(r.Manifest)).Dependencies ?? [], r.Enabled, r.Prefix)).ToList();
    }

    /// <summary>Kontroller som gör en plan: beroenden, cykler, prefix, permissions och migrationer.</summary>
    public static async Task<IReadOnlyList<string>> PreflightAsync(MySqlConnection c, VerifiedPackage package, string packagePath)
    {
        var m = package.Manifest ?? throw new InvalidOperationException("Inget tilläggsmanifest.");
        var errors = new List<string>();
        var installed = await InstalledAsync(c);
        var nodes = installed.Where(n => n.Id != m.Id).Select(n => new ExtensionNode(n.Id, SemVersion.Parse(n.Version), n.Dependencies))
            .Append(new ExtensionNode(m.Id, SemVersion.Parse(m.Version), m.Dependencies ?? [])).ToList();
        errors.AddRange(DependencyRules.Check(nodes));

        if (installed.FirstOrDefault(n => n.TablePrefix == m.TablePrefix && n.Id != m.Id) is { } clash)
        {
            errors.Add($"Tabellprefixet {m.TablePrefix} används redan av {clash.Id}.");
        }

        if (installed.FirstOrDefault(n => n.Id == m.Id) is { } current && SemVersion.Parse(m.Version) < SemVersion.Parse(current.Version))
        {
            errors.Add($"Nedgradering från {current.Version} till {m.Version} stöds inte; använd kontrollerad återställning.");
        }

        var owners = (await c.QueryAsync<(string Key, string Owner)>(
            "SELECT permission_key, owner_component FROM core_permission WHERE permission_key IN @keys",
            new { keys = (m.Permissions ?? []).Select(p => p.Key).DefaultIfEmpty("").ToArray() })).ToList();
        errors.AddRange(owners.Where(o => o.Owner != m.Id).Select(o => $"Permission {o.Key} ägs redan av {o.Owner}."));

        var prefixes = (await c.QueryAsync<(string Prefix, string Owner)>(
            "SELECT prefix, owner_component FROM core_case_prefix WHERE prefix IN @p",
            new { p = (m.CaseTypes ?? []).Select(t => t.Prefix).DefaultIfEmpty("").ToArray() })).ToList();
        errors.AddRange(prefixes.Where(p => p.Owner != m.Id).Select(p => $"Ärendeprefixet {p.Prefix} ägs redan av {p.Owner}."));

        foreach (var migration in m.Migrations ?? [])
        {
            var sql = Encoding.UTF8.GetString(PackageReader.ReadEntry(packagePath, migration));
            errors.AddRange(SqlMigrationGuard.Check(sql, m.TablePrefix).Select(e => $"{migration}: {e}"));
        }

        return errors;
    }

    public async Task InstallAsync(VerifiedPackage package, string packagePath, InstallTarget target, bool enable, Func<string, string, Task> journal, CancellationToken ct)
    {
        var m = package.Manifest ?? throw new InvalidOperationException("Inget tilläggsmanifest.");
        await using var c = new MySqlConnection(MySqlConnectionFactory.Normalize(target.MigrationConnectionString));
        await c.OpenAsync(ct);

        await journal("preflight", "Kontrollerar beroenden, prefix och migrationer");
        var errors = await PreflightAsync(c, package, packagePath);
        if (errors.Count > 0)
        {
            throw new PackageRejectedException(string.Join(" ", errors));
        }

        await journal("extract", "Packar upp och verifierar filer");
        var installPath = Extract(package, packagePath, target.ExtensionsRoot);

        await journal("migrations", $"Kör {m.Migrations?.Count ?? 0} migrationer");
        var scripts = (m.Migrations ?? []).Select(path => MigrationScript.Create(m.Id, Path.GetFileNameWithoutExtension(path),
            File.ReadAllText(Path.Combine(installPath, path)))).ToList();
        if (scripts.Count > 0)
        {
            await migrations.ApplyAsync(target.MigrationConnectionString, scripts, ct);
        }

        if (!string.IsNullOrWhiteSpace(target.RuntimeAccount))
        {
            await RuntimeGrants.ApplyAsync(target.MigrationConnectionString, target.RuntimeAccount, ct);
        }

        await journal("register", "Registrerar permissions, ärendetyper, scheman och version");
        await RegisterAsync(c, package, installPath, enable, ct);
        logger.LogInformation("Tillägget {Id} {Version} är installerat", m.Id, m.Version);
    }

    /// <summary>
    /// Packar upp till en staging-katalog med hashkontroll per fil och flyttar sedan till
    /// versionskatalogen. Finns versionen redan och är oförändrad återanvänds den.
    /// </summary>
    public static string Extract(VerifiedPackage package, string packagePath, string extensionsRoot)
    {
        var root = Path.GetFullPath(extensionsRoot);
        var target = Path.Combine(root, package.ComponentId, package.Version);
        if (Directory.Exists(target))
        {
            if (VerifyInstalledFiles(target, package.Checksums).Count == 0)
            {
                return target;
            }

            throw new PackageRejectedException($"Versionskatalogen {target} finns men stämmer inte med paketet.");
        }

        var staging = Path.Combine(root, package.ComponentId, $".staging-{Guid.NewGuid():N}");
        Directory.CreateDirectory(staging);
        try
        {
            using var archive = ZipFile.OpenRead(packagePath);
            foreach (var (name, expected) in package.Checksums.Files)
            {
                var destination = Path.GetFullPath(Path.Combine(staging, name));
                if (!destination.StartsWith(staging + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    throw new PackageRejectedException($"Otillåten sökväg {name}.");
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using (var input = archive.GetEntry(name)!.Open())
                using (var output = File.Create(destination))
                {
                    input.CopyTo(output);
                }

                if (HashOf(destination) != expected)
                {
                    throw new PackageRejectedException($"Filen {name} ändrades under uppackningen.");
                }
            }

            File.WriteAllBytes(Path.Combine(staging, PackageFormat.Checksums), JsonSerializer.SerializeToUtf8Bytes(package.Checksums, PackageFormat.Json));
            Directory.Move(staging, target);
            return target;
        }
        catch
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }

            throw;
        }
    }

    /// <summary>Jämför filerna på disk med checksummorna. Returnerar avvikelser (tom = oförändrat).</summary>
    public static IReadOnlyList<string> VerifyInstalledFiles(string directory, ChecksumCatalog checksums)
    {
        var problems = new List<string>();
        foreach (var (name, expected) in checksums.Files)
        {
            var path = Path.Combine(directory, name);
            if (!File.Exists(path))
            {
                problems.Add($"{name} saknas");
            }
            else if (HashOf(path) != expected)
            {
                problems.Add($"{name} är ändrad");
            }
        }

        return problems;
    }

    private static string HashOf(string path)
    {
        using var s = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(s));
    }

    private static async Task RegisterAsync(MySqlConnection c, VerifiedPackage package, string installPath, bool enable, CancellationToken ct)
    {
        var m = package.Manifest!;
        await using var tx = await c.BeginTransactionAsync(ct);
        var now = DateTime.UtcNow;
        await c.ExecuteAsync(
            """
            INSERT INTO core_extension (id, kind, name, publisher, table_prefix, installed_version, is_enabled, state, installed_at, updated_at)
            VALUES (@Id, @Kind, @Name, @Publisher, @TablePrefix, @Version, @enable, 'installed', @now, @now)
            ON DUPLICATE KEY UPDATE name = VALUES(name), publisher = VALUES(publisher), installed_version = VALUES(installed_version),
                state = 'installed', is_enabled = VALUES(is_enabled), installed_at = VALUES(installed_at), updated_at = VALUES(updated_at)
            """,
            new { m.Id, m.Kind, m.Name, m.Publisher, m.TablePrefix, m.Version, enable, now }, tx);
        await c.ExecuteAsync(
            """
            INSERT INTO core_extension_version (extension_id, version, manifest, checksums, install_path, installed_at)
            VALUES (@Id, @Version, @manifest, @checksums, @installPath, @now)
            ON DUPLICATE KEY UPDATE manifest = VALUES(manifest), checksums = VALUES(checksums), install_path = VALUES(install_path)
            """,
            new { m.Id, m.Version, manifest = Encoding.UTF8.GetString(package.ManifestBytes), checksums = JsonSerializer.Serialize(package.Checksums), installPath, now }, tx);

        foreach (var p in m.Permissions ?? [])
        {
            await c.ExecuteAsync(
                """
                INSERT INTO core_permission (permission_key, owner_component, description, is_protected, created_at)
                VALUES (@Key, @owner, @Description, 0, @now)
                ON DUPLICATE KEY UPDATE description = IF(owner_component = VALUES(owner_component), VALUES(description), description)
                """,
                new { p.Key, owner = m.Id, p.Description, now }, tx);
        }

        foreach (var t in m.CaseTypes ?? [])
        {
            await c.ExecuteAsync(
                "INSERT INTO core_case_prefix (prefix, owner_component, description) VALUES (@Prefix, @owner, @Name) ON DUPLICATE KEY UPDATE description = VALUES(description)",
                new { t.Prefix, owner = m.Id, t.Name }, tx);
            await c.ExecuteAsync(
                """
                INSERT INTO core_resource_type (type_key, owner_component, read_permission, write_permission) VALUES (@TypeKey, @owner, @ReadPermission, @UpdatePermission)
                ON DUPLICATE KEY UPDATE read_permission = VALUES(read_permission), write_permission = VALUES(write_permission)
                """,
                new { t.TypeKey, owner = m.Id, t.ReadPermission, t.UpdatePermission }, tx);
            await c.ExecuteAsync(
                """
                INSERT INTO core_case_type (type_key, owner_component, module_id, prefix, name, read_permission, create_permission, update_permission, initial_status, is_active)
                VALUES (@TypeKey, @owner, @owner, @Prefix, @Name, @ReadPermission, @CreatePermission, @UpdatePermission, @InitialStatus, 1)
                ON DUPLICATE KEY UPDATE name = VALUES(name), read_permission = VALUES(read_permission), create_permission = VALUES(create_permission),
                    update_permission = VALUES(update_permission), initial_status = VALUES(initial_status), is_active = 1
                """,
                new { t.TypeKey, owner = m.Id, t.Prefix, t.Name, t.ReadPermission, t.CreatePermission, t.UpdatePermission, t.InitialStatus }, tx);
            await c.ExecuteAsync("DELETE FROM core_case_transition WHERE type_key = @TypeKey", t, tx);
            var order = 0;
            foreach (var s in t.Statuses)
            {
                await c.ExecuteAsync(
                    """
                    INSERT INTO core_case_status (type_key, status_key, label, is_closed, sort_order) VALUES (@type, @Key, @Label, @Closed, @order)
                    ON DUPLICATE KEY UPDATE label = VALUES(label), is_closed = VALUES(is_closed), sort_order = VALUES(sort_order)
                    """,
                    new { type = t.TypeKey, s.Key, s.Label, s.Closed, order = ++order }, tx);
            }

            foreach (var tr in t.Transitions)
            {
                await c.ExecuteAsync(
                    "INSERT INTO core_case_transition (type_key, from_status, to_status, requires_resolution) VALUES (@type, @From, @To, @RequiresResolution)",
                    new { type = t.TypeKey, tr.From, tr.To, tr.RequiresResolution }, tx);
            }
        }

        foreach (var s in m.Schedules ?? [])
        {
            await c.ExecuteAsync(
                """
                INSERT INTO core_schedule (schedule_key, job_kind, owner_component, interval_seconds, next_run_at, is_enabled)
                VALUES (@Key, @JobKind, @owner, @IntervalSeconds, @now, 1)
                ON DUPLICATE KEY UPDATE job_kind = VALUES(job_kind), interval_seconds = VALUES(interval_seconds)
                """,
                new { s.Key, s.JobKind, owner = m.Id, s.IntervalSeconds, now }, tx);
        }

        await tx.CommitAsync(ct);
    }
}
