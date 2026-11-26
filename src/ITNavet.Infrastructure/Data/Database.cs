using System.Data;
using Dapper;
using Microsoft.Extensions.Options;
using MySqlConnector;

namespace ITNavet.Infrastructure.Data;

public sealed class DatabaseOptions
{
    public const string Section = "Database";

    /// <summary>Runtimekontot: endast DML-rättigheter, inga DDL-rättigheter.</summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>
    /// Migreringskontot används endast av kommandot <c>migrate</c> under installation.
    /// Ska inte finnas i appens körkonfiguration i drift.
    /// </summary>
    public string? MigrationConnectionString { get; set; }

    /// <summary>MySQL-kontot som appen kör som, t.ex. <c>'itnavet_app'@'localhost'</c>. Används för att sätta tabellrättigheter.</summary>
    public string? RuntimeAccount { get; set; }
}

public interface IDbConnectionFactory
{
    Task<MySqlConnection> OpenAsync(CancellationToken ct);
}

public sealed class MySqlConnectionFactory(IOptions<DatabaseOptions> options) : IDbConnectionFactory
{
    private readonly string _connectionString = Normalize(options.Value.ConnectionString);

    public async Task<MySqlConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new MySqlConnection(_connectionString);
        await connection.OpenAsync(ct);
        return connection;
    }

    /// <summary>
    /// Låser inställningar som koden förutsätter oavsett vad driftens anslutningssträng säger:
    /// UTC-tolkning av DATETIME, GUID som CHAR(36) och inga användarvariabler i SQL.
    /// </summary>
    public static string Normalize(string connectionString)
    {
        var builder = new MySqlConnectionStringBuilder(connectionString)
        {
            DateTimeKind = MySqlDateTimeKind.Utc,
            GuidFormat = MySqlGuidFormat.Char36,
            AllowUserVariables = false,
            CharacterSet = "utf8mb4",
        };
        return builder.ConnectionString;
    }
}

internal static class DapperConfiguration
{
    private static int _configured;

    public static void EnsureConfigured()
    {
        if (Interlocked.Exchange(ref _configured, 1) == 1)
        {
            return;
        }

        DefaultTypeMap.MatchNamesWithUnderscores = true;
        SqlMapper.AddTypeHandler(new UtcDateTimeHandler());
    }

    /// <summary>Alla tider i databasen är UTC; markera dem som sådana vid läsning.</summary>
    private sealed class UtcDateTimeHandler : SqlMapper.TypeHandler<DateTime>
    {
        public override void SetValue(IDbDataParameter parameter, DateTime value) =>
            parameter.Value = value.Kind == DateTimeKind.Local ? value.ToUniversalTime() : value;

        public override DateTime Parse(object value) => DateTime.SpecifyKind((DateTime)value, DateTimeKind.Utc);
    }
}
