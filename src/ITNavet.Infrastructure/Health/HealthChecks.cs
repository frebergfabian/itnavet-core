using Dapper;
using ITNavet.Infrastructure.Data;
using ITNavet.Infrastructure.Migrations;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace ITNavet.Infrastructure.Health;

/// <summary>Grundläggande databasåtkomst med runtimekontot.</summary>
public sealed class DatabaseHealthCheck(IDbConnectionFactory db) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            await using var c = await db.OpenAsync(cancellationToken);
            await c.ExecuteScalarAsync<int>("SELECT 1");
            return HealthCheckResult.Healthy("Databasen svarar.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Databasen svarar inte.", ex);
        }
    }
}

/// <summary>
/// Kontrollerar att databasschemat motsvarar releasen: alla Core-migrationer körda, inga
/// påbörjade men oavslutade migrationer och inga avvikande checksummor.
/// </summary>
public sealed class SchemaHealthCheck(IDbConnectionFactory db) : IHealthCheck
{
    private static readonly Lazy<IReadOnlyList<MigrationScript>> Scripts = new(MigrationRunner.LoadCoreScripts);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            DapperConfiguration.EnsureConfigured();
            await using var c = await db.OpenAsync(cancellationToken);
            var applied = (await c.QueryAsync<AppliedMigration>(
                "SELECT component, version, checksum, succeeded FROM core_schema_migration")).ToList();

            if (applied.Any(a => !a.Succeeded))
            {
                return HealthCheckResult.Unhealthy("En migration är påbörjad men inte avslutad (recovery_required).");
            }

            MigrationRunner.VerifyChecksums(applied, Scripts.Value);
            var missing = Scripts.Value.Where(s => !applied.Any(a => a.Component == s.Component && a.Version == s.Version)).ToList();
            return missing.Count == 0
                ? HealthCheckResult.Healthy($"Schemat är aktuellt ({applied.Count(a => a.Component == MigrationRunner.CoreComponent)} Core-migrationer).")
                : HealthCheckResult.Unhealthy($"Migrationer saknas: {string.Join(", ", missing.Select(m => m.Version))}. Kör migrate.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Schemat kunde inte kontrolleras.", ex);
        }
    }
}

/// <summary>Runtimekontot får inte ha DDL eller andra rättigheter på databas- eller servernivå.</summary>
public sealed class RuntimePrivilegesHealthCheck(Microsoft.Extensions.Options.IOptions<DatabaseOptions> options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            var broad = await RuntimeGrants.FindBroadRuntimePrivilegesAsync(options.Value.ConnectionString, cancellationToken);
            return broad.Count == 0
                ? HealthCheckResult.Healthy("Runtimekontot har endast tabellrättigheter.")
                : HealthCheckResult.Unhealthy("Runtimekontot har rättigheter på databas- eller servernivå. Se docs/development/database-and-migrations.md.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Runtimekontots rättigheter kunde inte kontrolleras.", ex);
        }
    }
}
