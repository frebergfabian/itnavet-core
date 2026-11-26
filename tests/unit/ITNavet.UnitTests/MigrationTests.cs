using ITNavet.Infrastructure.Migrations;

namespace ITNavet.UnitTests;

public class MigrationTests
{
    [Fact]
    public void Core_migrations_are_embedded_in_order()
    {
        var scripts = MigrationRunner.LoadCoreScripts();
        Assert.NotEmpty(scripts);
        Assert.Equal("0001_initial", scripts[0].Version);
        Assert.Equal(scripts.Select(s => s.Version).Order(StringComparer.Ordinal), scripts.Select(s => s.Version));
        Assert.All(scripts, s => Assert.Equal(64, s.Checksum.Length));
    }

    [Fact]
    public void Checksum_does_not_depend_on_line_endings()
    {
        var unix = MigrationScript.Create("core", "x", "SELECT 1;\nSELECT 2;\n");
        var windows = MigrationScript.Create("core", "x", "SELECT 1;\r\nSELECT 2;\r\n");
        Assert.Equal(unix.Checksum, windows.Checksum);
    }

    [Fact]
    public void Changed_applied_migration_is_detected()
    {
        var script = MigrationScript.Create("core", "0001", "SELECT 1;");
        var applied = new AppliedMigration("core", "0001", new string('0', 64), true);
        Assert.Throws<MigrationException>(() => MigrationRunner.VerifyChecksums([applied], [script]));
    }

    [Fact]
    public void Core_migrations_do_not_use_delimiter_or_stored_programs()
    {
        // Migrationerna körs som ett skript per fil; DELIMITER och lagrade program stöds inte.
        foreach (var script in MigrationRunner.LoadCoreScripts())
        {
            Assert.DoesNotContain("DELIMITER", script.Sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("CREATE PROCEDURE", script.Sql, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Theory]
    [InlineData("'itnavet_app'@'localhost'", "'itnavet_app'@'localhost'")]
    [InlineData("itnavet_app@%", "'itnavet_app'@'%'")]
    [InlineData("'app'@'10.0.0.%'", "'app'@'10.0.0.%'")]
    public void Runtime_account_is_parsed(string input, string expected)
    {
        Assert.Equal(expected, RuntimeGrants.ParseAccount(input));
    }

    [Theory]
    [InlineData("'app'@'localhost'; DROP DATABASE x; --")]
    [InlineData("app' OR '1'='1")]
    [InlineData("")]
    [InlineData("'app'")]
    public void Runtime_account_rejects_anything_but_user_at_host(string input)
    {
        Assert.Throws<MigrationException>(() => RuntimeGrants.ParseAccount(input));
    }
}
