using System.Text.RegularExpressions;
using Dapper;
using ITNavet.Infrastructure.Data;
using MySqlConnector;

namespace ITNavet.Infrastructure.Migrations;

/// <summary>
/// Sätter tabellrättigheter för runtimekontot efter migrering. Runtimekontot får aldrig DDL.
/// Audit och migreringsjournal är skrivskyddade för appen utöver INSERT respektive SELECT.
/// Kräver att migreringskontot har GRANT OPTION på databasen (se docs/development/database-and-migrations.md).
/// </summary>
public static partial class RuntimeGrants
{
    private static readonly Dictionary<string, string> Special = new(StringComparer.Ordinal)
    {
        ["core_audit_event"] = "SELECT, INSERT",
        ["core_schema_migration"] = "SELECT",
        ["core_installation"] = "SELECT, UPDATE",
        ["core_permission"] = "SELECT",
        // Verksamhetshistorik och kommentarsrevisioner skrivs men ändras aldrig av appen.
        ["core_case_history"] = "SELECT, INSERT",
        ["core_comment_revision"] = "SELECT, INSERT",
        ["core_case_sequence"] = "SELECT, INSERT, UPDATE",
        // Installationer utförs av uppdateraren med eget konto. Appen läser journal och installerade versioner.
        ["core_installation_step"] = "SELECT",
        ["core_extension_version"] = "SELECT",
        ["core_extension"] = "SELECT, UPDATE",
    };

    private const string DefaultPrivileges = "SELECT, INSERT, UPDATE, DELETE";

    public static async Task<IReadOnlyList<string>> ApplyAsync(string migrationConnectionString, string runtimeAccount, CancellationToken ct)
    {
        var account = ParseAccount(runtimeAccount);
        await using var connection = new MySqlConnection(MySqlConnectionFactory.Normalize(migrationConnectionString));
        await connection.OpenAsync(ct);

        var database = connection.Database;
        if (string.IsNullOrEmpty(database))
        {
            throw new MigrationException("Migreringsanslutningen måste ange databas.");
        }

        var tables = (await connection.QueryAsync<string>(
            "SELECT table_name FROM information_schema.tables WHERE table_schema = DATABASE() AND table_type = 'BASE TABLE'")).ToList();

        var statements = new List<string>();
        foreach (var table in tables.Order(StringComparer.Ordinal))
        {
            if (!SafeIdentifier().IsMatch(table))
            {
                throw new MigrationException($"Oväntat tabellnamn {table}");
            }

            var privileges = Special.TryGetValue(table, out var p) ? p : DefaultPrivileges;
            // Börja från noll per tabell så att en tidigare för bred rättighet inte ligger kvar.
            statements.Add($"REVOKE IF EXISTS ALL PRIVILEGES ON `{database}`.`{table}` FROM {account} IGNORE UNKNOWN USER");
            statements.Add($"GRANT {privileges} ON `{database}`.`{table}` TO {account}");
        }

        foreach (var statement in statements)
        {
            await connection.ExecuteAsync(statement);
        }

        return statements.Where(s => s.StartsWith("GRANT", StringComparison.Ordinal)).ToList();
    }

    /// <summary>
    /// Kontrollerar med runtimekontots egen anslutning att kontot inte har rättigheter på
    /// databas- eller servernivå. Tabellrättigheter hjälper inte om kontot också har bredare
    /// rättigheter, och då skulle appen kunna köra DDL. Returnerar de avvikande raderna.
    /// </summary>
    public static async Task<IReadOnlyList<string>> FindBroadRuntimePrivilegesAsync(string runtimeConnectionString, CancellationToken ct)
    {
        await using var connection = new MySqlConnection(MySqlConnectionFactory.Normalize(runtimeConnectionString));
        await connection.OpenAsync(ct);
        var database = connection.Database;
        var grants = (await connection.QueryAsync<string>("SHOW GRANTS FOR CURRENT_USER()")).ToList();
        return grants.Where(g =>
            !g.StartsWith("GRANT USAGE ON *.*", StringComparison.Ordinal) &&
            (g.Contains(" ON *.*", StringComparison.Ordinal) ||
             g.Contains($" ON `{database}`.*", StringComparison.Ordinal) ||
             g.Contains($" ON `{database.Replace("_", "\\_", StringComparison.Ordinal)}`.*", StringComparison.Ordinal))).ToList();
    }

    /// <summary>Godtar endast formen 'user'@'host' med säkra tecken, eftersom kontot inte kan parametriseras i GRANT.</summary>
    internal static string ParseAccount(string value)
    {
        var match = AccountPattern().Match(value.Trim());
        if (!match.Success)
        {
            throw new MigrationException("Database:RuntimeAccount måste ha formen 'användare'@'värd' med tecknen a-z, 0-9, _, -, . och %.");
        }

        return $"'{match.Groups[1].Value}'@'{match.Groups[2].Value}'";
    }

    [GeneratedRegex("^'?([A-Za-z0-9_\\-.]{1,32})'?@'?([A-Za-z0-9_\\-.%:]{1,255})'?$")]
    private static partial Regex AccountPattern();

    [GeneratedRegex("^[a-z0-9_]{1,64}$")]
    private static partial Regex SafeIdentifier();
}
