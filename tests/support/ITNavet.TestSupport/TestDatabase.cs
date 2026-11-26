using Dapper;
using ITNavet.Infrastructure.Migrations;
using Microsoft.Extensions.Logging.Abstractions;
using MySqlConnector;

namespace ITNavet.TestSupport;

/// <summary>
/// En tom, isolerad MySQL-databas per testklass med samma kontouppdelning som i drift:
/// ett migreringskonto och ett runtimekonto utan DDL. Kräver en riktig MySQL 8.4 och
/// miljövariabeln ITNAVET_TEST_MYSQL med ett administratörskonto, t.ex.
/// <c>Server=127.0.0.1;Port=3306;User ID=root;Password=...</c>.
/// </summary>
public sealed class TestDatabase : IAsyncDisposable
{
    public const string EnvironmentVariable = "ITNAVET_TEST_MYSQL";

    private TestDatabase(string adminConnectionString, string name, string runtimeUser, string migratorUser, string password)
    {
        AdminConnectionString = adminConnectionString;
        Name = name;
        RuntimeUser = runtimeUser;
        MigratorUser = migratorUser;
        Password = password;
    }

    public string AdminConnectionString { get; }

    public string Name { get; }

    public string RuntimeUser { get; }

    public string MigratorUser { get; }

    private string Password { get; }

    public string RuntimeConnectionString => Build(RuntimeUser);

    public string MigrationConnectionString => Build(MigratorUser);

    public string RuntimeAccount => $"'{RuntimeUser}'@'%'";

    public static async Task<TestDatabase> CreateAsync(bool migrate = true)
    {
        var admin = Environment.GetEnvironmentVariable(EnvironmentVariable);
        if (string.IsNullOrWhiteSpace(admin))
        {
            throw new InvalidOperationException(
                $"Integrationstester kräver riktig MySQL. Sätt {EnvironmentVariable}, se docs/development/getting-started.md.");
        }

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var db = new TestDatabase(admin, $"itnavet_t_{suffix}", $"t{suffix}_app", $"t{suffix}_mig", Guid.NewGuid().ToString("N"));
        await using (var c = await db.OpenAdminAsync(null))
        {
            await c.ExecuteAsync($"CREATE DATABASE `{db.Name}` CHARACTER SET utf8mb4 COLLATE utf8mb4_0900_ai_ci");
            await c.ExecuteAsync($"CREATE USER '{db.MigratorUser}'@'%' IDENTIFIED BY '{db.Password}'");
            await c.ExecuteAsync($"GRANT ALL PRIVILEGES ON `{db.Name}`.* TO '{db.MigratorUser}'@'%' WITH GRANT OPTION");
            await c.ExecuteAsync($"CREATE USER '{db.RuntimeUser}'@'%' IDENTIFIED BY '{db.Password}'");
        }

        if (migrate)
        {
            await db.MigrateAsync();
        }

        return db;
    }

    public async Task MigrateAsync()
    {
        await new MigrationRunner(NullLogger<MigrationRunner>.Instance)
            .ApplyAsync(MigrationConnectionString, MigrationRunner.LoadCoreScripts(), CancellationToken.None);
        await RuntimeGrants.ApplyAsync(MigrationConnectionString, RuntimeAccount, CancellationToken.None);
    }

    /// <summary>Anslutning med administratörskontot, för testförberedelser som att flytta tider bakåt.</summary>
    public async Task<MySqlConnection> OpenAdminAsync(string? database = "")
    {
        var builder = new MySqlConnectionStringBuilder(AdminConnectionString)
        {
            Database = database == "" ? Name : database ?? "",
            DateTimeKind = MySqlDateTimeKind.Utc,
            GuidFormat = MySqlGuidFormat.Char36,
        };
        var c = new MySqlConnection(builder.ConnectionString);
        await c.OpenAsync();
        return c;
    }

    public async Task<T?> ScalarAsync<T>(string sql, object? args = null)
    {
        await using var c = await OpenAdminAsync();
        return await c.ExecuteScalarAsync<T>(sql, args);
    }

    public async Task ExecuteAsync(string sql, object? args = null)
    {
        await using var c = await OpenAdminAsync();
        await c.ExecuteAsync(sql, args);
    }

    private string Build(string user) => new MySqlConnectionStringBuilder(AdminConnectionString)
    {
        Database = Name,
        UserID = user,
        Password = Password,
    }.ConnectionString;

    public async ValueTask DisposeAsync()
    {
        await using var c = await OpenAdminAsync(null);
        await c.ExecuteAsync($"DROP DATABASE IF EXISTS `{Name}`");
        await c.ExecuteAsync($"DROP USER IF EXISTS '{RuntimeUser}'@'%', '{MigratorUser}'@'%'");
    }
}
