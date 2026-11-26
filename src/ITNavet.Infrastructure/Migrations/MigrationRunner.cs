using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Dapper;
using ITNavet.Infrastructure.Data;
using Microsoft.Extensions.Logging;
using MySqlConnector;

namespace ITNavet.Infrastructure.Migrations;

public sealed record MigrationScript(string Component, string Version, string Sql, string Checksum)
{
    public static MigrationScript Create(string component, string version, string sql)
    {
        // Normalisera radslut så att checksumman inte beror på utcheckningens plattform.
        var normalized = sql.Replace("\r\n", "\n", StringComparison.Ordinal);
        var checksum = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(normalized)));
        return new MigrationScript(component, version, normalized, checksum);
    }
}

public sealed record AppliedMigration(string Component, string Version, string Checksum, bool Succeeded);

public sealed class MigrationException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Kör versionsstyrda SQL-migrationer med checksumma och journal (ADR 0003).
/// MySQL-DDL är inte transaktionell: varje migration journalförs som påbörjad innan den körs.
/// En påbörjad men inte avslutad migration stoppar alla vidare körningar tills driften
/// har återställt eller avslutat den enligt docs/operations/recovery-and-upgrade-failure.md.
/// </summary>
public sealed class MigrationRunner(ILogger<MigrationRunner> logger)
{
    public const string CoreComponent = "core";
    private const string LockName = "itnavet_schema_migration";

    public static IReadOnlyList<MigrationScript> LoadCoreScripts()
    {
        var assembly = typeof(MigrationRunner).Assembly;
        const string prefix = "ITNavet.Migrations.core.";
        // Resursnamnet innehåller katalogavskiljare från RecursiveDir; normalisera före jämförelse.
        static string Normalized(string name) => name.Replace('/', '.').Replace('\\', '.');
        var scripts = assembly.GetManifestResourceNames()
            .Where(n => Normalized(n).StartsWith(prefix, StringComparison.Ordinal) && n.EndsWith(".sql", StringComparison.Ordinal))
            .OrderBy(Normalized, StringComparer.Ordinal)
            .Select(n => MigrationScript.Create(CoreComponent, Path.GetFileNameWithoutExtension(Normalized(n)[prefix.Length..]), ReadResource(assembly, n)))
            .ToList();
        if (scripts.Count == 0)
        {
            throw new MigrationException("Inga Core-migrationer hittades i releasen.");
        }

        return scripts;
    }

    public async Task<IReadOnlyList<string>> ApplyAsync(string migrationConnectionString, IReadOnlyList<MigrationScript> scripts, CancellationToken ct)
    {
        DapperConfiguration.EnsureConfigured();
        // Migreringar får köra flera satser per skript; runtimeanslutningen tillåter aldrig det i appkod.
        var builder = new MySqlConnectionStringBuilder(MySqlConnectionFactory.Normalize(migrationConnectionString))
        {
            AllowUserVariables = true,
        };
        await using var connection = new MySqlConnection(builder.ConnectionString);
        await connection.OpenAsync(ct);

        var locked = await connection.ExecuteScalarAsync<long?>("SELECT GET_LOCK(@name, 30)", new { name = LockName });
        if (locked != 1)
        {
            throw new MigrationException("Kunde inte ta migreringslåset. Körs en annan installation samtidigt?");
        }

        try
        {
            await EnsureJournalAsync(connection);
            var applied = (await connection.QueryAsync<AppliedMigration>(
                "SELECT component, version, checksum, succeeded FROM core_schema_migration")).ToList();

            var unfinished = applied.FirstOrDefault(a => !a.Succeeded);
            if (unfinished is not null)
            {
                throw new MigrationException(
                    $"Migration {unfinished.Component}/{unfinished.Version} påbörjades men avslutades inte. " +
                    "Status: recovery_required. Följ återställningsförfarandet innan nya migrationer körs.");
            }

            VerifyChecksums(applied, scripts);

            var executed = new List<string>();
            foreach (var script in scripts)
            {
                if (applied.Any(a => a.Component == script.Component && a.Version == script.Version))
                {
                    continue;
                }

                await RunAsync(connection, script, ct);
                executed.Add($"{script.Component}/{script.Version}");
            }

            return executed;
        }
        finally
        {
            await connection.ExecuteAsync("SELECT RELEASE_LOCK(@name)", new { name = LockName });
        }
    }

    /// <summary>Jämför körda migrationer med de som följer med releasen. Används även av readiness.</summary>
    public static void VerifyChecksums(IReadOnlyList<AppliedMigration> applied, IReadOnlyList<MigrationScript> scripts)
    {
        foreach (var a in applied)
        {
            var script = scripts.FirstOrDefault(s => s.Component == a.Component && s.Version == a.Version);
            if (script is not null && !string.Equals(script.Checksum, a.Checksum, StringComparison.Ordinal))
            {
                throw new MigrationException(
                    $"Checksumman för redan körd migration {a.Component}/{a.Version} stämmer inte med releasen. " +
                    "En körd migration får aldrig ändras; skapa en ny migration i stället.");
            }
        }
    }

    private async Task RunAsync(MySqlConnection connection, MigrationScript script, CancellationToken ct)
    {
        logger.LogInformation("Kör migration {Component}/{Version}", script.Component, script.Version);
        await connection.ExecuteAsync(
            """
            INSERT INTO core_schema_migration (component, version, checksum, started_at, applied_by, succeeded)
            VALUES (@Component, @Version, @Checksum, UTC_TIMESTAMP(6), CURRENT_USER(), 0)
            """,
            script);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            await using var command = new MySqlCommand(script.Sql, connection) { CommandTimeout = 0 };
            await command.ExecuteNonQueryAsync(ct);
        }
        catch (Exception ex)
        {
            await connection.ExecuteAsync(
                "UPDATE core_schema_migration SET error_message = @message WHERE component = @Component AND version = @Version",
                new { message = Truncate(ex.Message, 1000), script.Component, script.Version });
            throw new MigrationException($"Migration {script.Component}/{script.Version} misslyckades: {ex.Message}", ex);
        }

        await connection.ExecuteAsync(
            """
            UPDATE core_schema_migration
            SET succeeded = 1, completed_at = UTC_TIMESTAMP(6), duration_ms = @ms
            WHERE component = @Component AND version = @Version
            """,
            new { ms = stopwatch.ElapsedMilliseconds, script.Component, script.Version });
    }

    private static Task<int> EnsureJournalAsync(MySqlConnection connection) => connection.ExecuteAsync(
        """
        CREATE TABLE IF NOT EXISTS core_schema_migration (
            id BIGINT UNSIGNED NOT NULL AUTO_INCREMENT,
            component VARCHAR(150) CHARACTER SET ascii NOT NULL,
            version VARCHAR(100) CHARACTER SET ascii NOT NULL,
            checksum CHAR(64) CHARACTER SET ascii NOT NULL,
            started_at DATETIME(6) NOT NULL,
            completed_at DATETIME(6) NULL,
            duration_ms BIGINT NULL,
            applied_by VARCHAR(300) NOT NULL,
            succeeded TINYINT(1) NOT NULL,
            error_message VARCHAR(1000) NULL,
            PRIMARY KEY (id),
            UNIQUE KEY ux_core_schema_migration (component, version)
        ) ENGINE=InnoDB DEFAULT CHARSET=utf8mb4 COLLATE=utf8mb4_0900_ai_ci
        """);

    private static string ReadResource(Assembly assembly, string name)
    {
        using var stream = assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"Saknad migrationsresurs {name}");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max];
}
