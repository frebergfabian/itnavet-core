using System.Text;
using ITNavet.Core.Extensions;
using ITNavet.Infrastructure.Packages;

namespace ITNavet.UnitTests;

public class ExtensionRulesTests
{
    private static readonly SemVersion Core = SemVersion.Parse("0.1.0");

    private static ExtensionManifest Manifest(string id = "se.kommun.gods", string kind = "module", string prefix = "gods_",
        IReadOnlyList<ManifestPermission>? permissions = null, string coreVersion = ">=0.1.0 <1.0.0") =>
        new(id, kind, "Gods", "Kommunen", "1.0.0", coreVersion, "1", prefix, "Gods.dll", "Gods.Module", [],
            permissions ?? [new("modules.gods.read", "Läsa")], "docs/index.md", ["migrations/001_initial.sql"], null, null, null);

    [Theory]
    [InlineData("1.2.3", "1.2.4", -1)]
    [InlineData("1.10.0", "1.9.9", 1)]
    [InlineData("1.0.0-rc.1", "1.0.0", -1)]
    [InlineData("2.0.0", "2.0.0", 0)]
    public void Semantic_versions_compare(string a, string b, int expected) =>
        Assert.Equal(expected, Math.Sign(SemVersion.Parse(a).CompareTo(SemVersion.Parse(b))));

    [Fact]
    public void Version_range_checks_all_conditions()
    {
        var range = VersionRange.Parse(">=1.0.0 <2.0.0");
        Assert.True(range.Satisfies(SemVersion.Parse("1.5.0")));
        Assert.False(range.Satisfies(SemVersion.Parse("2.0.0")));
        Assert.False(range.Satisfies(SemVersion.Parse("0.9.9")));
        Assert.Throws<FormatException>(() => VersionRange.Parse(">=1.x"));
    }

    [Fact]
    public void Valid_manifest_has_no_errors() => Assert.Empty(ManifestRules.Validate(Manifest(), Core));

    [Theory]
    [InlineData("core.admin.access")]
    [InlineData("core.audit.read")]
    [InlineData("modules.other.read")]
    [InlineData("plugins.gods.read")]
    public void Extension_cannot_declare_core_or_foreign_permissions(string key) =>
        Assert.NotEmpty(ManifestRules.Validate(Manifest(permissions: [new(key, "försök")]), Core));

    [Theory]
    [InlineData("core_")]
    [InlineData("coreish_")]
    [InlineData("Gods_")]
    [InlineData("gods")]
    public void Table_prefix_must_be_own_and_not_core(string prefix) => Assert.NotEmpty(ManifestRules.Validate(Manifest(prefix: prefix), Core));

    [Fact]
    public void Incompatible_core_version_is_rejected() =>
        Assert.Contains(ManifestRules.Validate(Manifest(coreVersion: ">=2.0.0"), Core), e => e.Contains("kräver Core", StringComparison.Ordinal));

    [Fact]
    public void Unknown_manifest_fields_are_rejected()
    {
        var json = """{"id":"se.k.x","kind":"module","name":"x","publisher":"p","version":"1.0.0","coreVersion":">=0.1.0","contractsVersion":"1","tablePrefix":"x_","entryAssembly":"x.dll","entryType":"X.Y","dependencies":[],"permissions":[],"documentation":null,"migrations":[],"caseTypes":null,"schedules":null,"webAssets":null,"runAsRoot":true}""";
        Assert.Throws<FormatException>(() => ManifestRules.Parse(Encoding.UTF8.GetBytes(json)));
    }

    [Fact]
    public void Cyclic_dependencies_are_detected()
    {
        var a = new ExtensionNode("se.k.a", SemVersion.Parse("1.0.0"), [new("se.k.b", ">=1.0.0")]);
        var b = new ExtensionNode("se.k.b", SemVersion.Parse("1.0.0"), [new("se.k.a", ">=1.0.0")]);
        Assert.Contains(DependencyRules.Check([a, b]), e => e.Contains("Cykliskt", StringComparison.Ordinal));
    }

    [Fact]
    public void Missing_or_wrong_dependency_version_is_reported()
    {
        var a = new ExtensionNode("se.k.a", SemVersion.Parse("1.0.0"), [new("se.k.b", ">=2.0.0"), new("se.k.c", ">=1.0.0")]);
        var b = new ExtensionNode("se.k.b", SemVersion.Parse("1.5.0"), []);
        var errors = DependencyRules.Check([a, b]);
        Assert.Equal(2, errors.Count);
        Assert.Equal(["se.k.a"], DependencyRules.Dependents([a, b], "se.k.b"));
    }

    [Theory]
    [InlineData("../evil.dll", false)]
    [InlineData("/etc/passwd", false)]
    [InlineData("lib\\evil.dll", false)]
    [InlineData("lib/./x.dll", false)]
    [InlineData("C:x.dll", false)]
    [InlineData("lib/ok.dll", true)]
    public void Archive_paths_are_checked(string path, bool ok) => Assert.Equal(ok, ArchiveValidator.IsSafePath(path));

    [Theory]
    [InlineData("CREATE TABLE gods_item (id INT);", true)]
    [InlineData("ALTER TABLE gods_item ADD COLUMN x INT; CREATE INDEX ix ON gods_item (x);", true)]
    [InlineData("CREATE TABLE gods_a (id INT, b INT, FOREIGN KEY (b) REFERENCES gods_b (id) ON UPDATE CASCADE);", true)]
    [InlineData("DROP TABLE core_user;", false)]
    [InlineData("UPDATE core_permission SET is_protected = 0;", false)]
    [InlineData("GRANT ALL ON *.* TO 'x'@'%';", false)]
    [InlineData("SELECT * FROM core_user INTO OUTFILE '/tmp/x';", false)]
    [InlineData("CREATE TRIGGER t BEFORE INSERT ON gods_item FOR EACH ROW SET @x = 1;", false)]
    public void Extension_migrations_may_only_touch_own_tables(string sql, bool ok) =>
        Assert.Equal(ok, SqlMigrationGuard.Check(sql, "gods_").Count == 0);
}
