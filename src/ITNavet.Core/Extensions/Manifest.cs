using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace ITNavet.Core.Extensions;

public sealed record ManifestDependency(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("version")] string Version);

public sealed record ManifestCaseStatus(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("closed")] bool Closed);

public sealed record ManifestCaseTransition(
    [property: JsonPropertyName("from")] string From,
    [property: JsonPropertyName("to")] string To,
    [property: JsonPropertyName("requiresResolution")] bool RequiresResolution);

/// <summary>Ärendetyp som data. Installeraren skriver den till Core:s katalog; ingen kod eller SQL.</summary>
public sealed record ManifestCaseType(
    [property: JsonPropertyName("typeKey")] string TypeKey,
    [property: JsonPropertyName("prefix")] string Prefix,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("readPermission")] string ReadPermission,
    [property: JsonPropertyName("createPermission")] string CreatePermission,
    [property: JsonPropertyName("updatePermission")] string UpdatePermission,
    [property: JsonPropertyName("initialStatus")] string InitialStatus,
    [property: JsonPropertyName("statuses")] IReadOnlyList<ManifestCaseStatus> Statuses,
    [property: JsonPropertyName("transitions")] IReadOnlyList<ManifestCaseTransition> Transitions);

public sealed record ManifestPermission(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("description")] string Description);

public sealed record ManifestSchedule(
    [property: JsonPropertyName("key")] string Key,
    [property: JsonPropertyName("jobKind")] string JobKind,
    [property: JsonPropertyName("intervalSeconds")] int IntervalSeconds);

/// <summary>
/// Tilläggsmanifest (manifest.json). Läses strikt: okända fält avvisas. Manifestet beskriver
/// typ, ID, version, kompatibelt Core-intervall, kontraktsversion, beroenden, permissions, jobb,
/// migrationer och filer. Exakta filhashar ligger i den signerade checksummekatalogen, inte här.
/// </summary>
public sealed record ExtensionManifest(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("publisher")] string Publisher,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("coreVersion")] string CoreVersion,
    [property: JsonPropertyName("contractsVersion")] string ContractsVersion,
    [property: JsonPropertyName("tablePrefix")] string TablePrefix,
    [property: JsonPropertyName("entryAssembly")] string EntryAssembly,
    [property: JsonPropertyName("entryType")] string EntryType,
    [property: JsonPropertyName("dependencies")] IReadOnlyList<ManifestDependency> Dependencies,
    [property: JsonPropertyName("permissions")] IReadOnlyList<ManifestPermission> Permissions,
    [property: JsonPropertyName("documentation")] string? Documentation,
    [property: JsonPropertyName("migrations")] IReadOnlyList<string> Migrations,
    [property: JsonPropertyName("caseTypes")] IReadOnlyList<ManifestCaseType>? CaseTypes,
    [property: JsonPropertyName("schedules")] IReadOnlyList<ManifestSchedule>? Schedules,
    [property: JsonPropertyName("webAssets")] string? WebAssets)
{
    /// <summary>Kortnamn = sista ledet i ID:t, används i permissions, URL:er och jobbtyper.</summary>
    [JsonIgnore]
    public string ShortName => Id[(Id.LastIndexOf('.') + 1)..];

    [JsonIgnore]
    public string PermissionPrefix => $"{(Kind == "module" ? "modules" : "plugins")}.{ShortName}.";
}

/// <summary>
/// Strikt validering av manifest. Säkerhetsrelevanta regler: tillägg får inte deklarera
/// Core-permissions eller andra tilläggs namnrymd (SEC-09), inte använda core_-prefixet och inte
/// peka på filer utanför sina kataloger.
/// </summary>
public static partial class ManifestRules
{
    public const int CurrentContractsVersion = 1;

    public static readonly JsonSerializerOptions JsonOptions = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow,
        PropertyNameCaseInsensitive = false,
        MaxDepth = 16,
    };

    public static ExtensionManifest Parse(ReadOnlySpan<byte> json)
    {
        try
        {
            return JsonSerializer.Deserialize<ExtensionManifest>(json, JsonOptions) ?? throw new FormatException("Tomt manifest.");
        }
        catch (JsonException ex)
        {
            throw new FormatException($"Manifestet kan inte läsas: {ex.Message}", ex);
        }
    }

    /// <summary>Returnerar alla fel (tom lista = giltigt).</summary>
    public static IReadOnlyList<string> Validate(ExtensionManifest m, SemVersion coreVersion)
    {
        var errors = new List<string>();
        void Check(bool ok, string error)
        {
            if (!ok)
            {
                errors.Add(error);
            }
        }

        Check(m.Id is not null && IdPattern().IsMatch(m.Id), "id måste vara ett omvänt domännamn, t.ex. se.kommun.modul.");
        Check(m.Kind is "module" or "plugin", "kind måste vara module eller plugin.");
        Check(!string.IsNullOrWhiteSpace(m.Name) && m.Name.Length <= 100, "name krävs (högst 100 tecken).");
        Check(!string.IsNullOrWhiteSpace(m.Publisher) && m.Publisher.Length <= 100, "publisher krävs.");
        Check(SemVersion.TryParse(m.Version, out _), "version måste vara semantisk version.");
        Check(m.ContractsVersion == CurrentContractsVersion.ToString(System.Globalization.CultureInfo.InvariantCulture),
            $"contractsVersion {m.ContractsVersion} stöds inte (Core har {CurrentContractsVersion}).");
        try
        {
            Check(VersionRange.Parse(m.CoreVersion).Satisfies(coreVersion), $"Tillägget kräver Core {m.CoreVersion}, installerad Core är {coreVersion}.");
        }
        catch (FormatException ex)
        {
            errors.Add($"coreVersion: {ex.Message}");
        }

        Check(m.TablePrefix is not null && PrefixPattern().IsMatch(m.TablePrefix) && !m.TablePrefix.StartsWith("core", StringComparison.Ordinal),
            "tablePrefix måste vara små bokstäver/siffror som slutar med _ och får inte börja med core.");
        Check(m.EntryAssembly is not null && FilePattern().IsMatch(m.EntryAssembly) && m.EntryAssembly.EndsWith(".dll", StringComparison.Ordinal),
            "entryAssembly måste vara ett filnamn som slutar med .dll.");
        Check(m.EntryType is not null && TypePattern().IsMatch(m.EntryType), "entryType måste vara ett fullständigt typnamn.");

        if (m.Id is not null && m.Kind is "module" or "plugin")
        {
            foreach (var p in m.Permissions ?? [])
            {
                Check(p.Key is not null && p.Key.StartsWith(m.PermissionPrefix, StringComparison.Ordinal) && PermissionPattern().IsMatch(p.Key),
                    $"Permission '{p.Key}' måste ligga i tilläggets namnrymd {m.PermissionPrefix} (Core- och andra tilläggs permissions kan inte deklareras).");
                Check(!string.IsNullOrWhiteSpace(p.Description), $"Permission '{p.Key}' saknar beskrivning.");
            }

            var declared = (m.Permissions ?? []).Select(p => p.Key).ToHashSet(StringComparer.Ordinal);
            foreach (var t in m.CaseTypes ?? [])
            {
                Check(t.TypeKey.StartsWith($"{m.ShortName}.", StringComparison.Ordinal), $"Ärendetypen {t.TypeKey} måste börja med {m.ShortName}.");
                Check(CasePrefixPattern().IsMatch(t.Prefix), $"Ärendeprefixet {t.Prefix} måste vara 2–6 versaler.");
                foreach (var perm in new[] { t.ReadPermission, t.CreatePermission, t.UpdatePermission })
                {
                    Check(declared.Contains(perm), $"Ärendetypen {t.TypeKey} använder odeklarerad permission {perm}.");
                }

                var statuses = t.Statuses.Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
                Check(statuses.Contains(t.InitialStatus), $"Startstatus {t.InitialStatus} finns inte i {t.TypeKey}.");
                Check(t.Transitions.All(x => statuses.Contains(x.From) && statuses.Contains(x.To)), $"Övergångar i {t.TypeKey} refererar okända statusar.");
            }

            foreach (var s in m.Schedules ?? [])
            {
                Check(s.JobKind.StartsWith($"{m.ShortName}.", StringComparison.Ordinal) && s.Key.StartsWith($"{m.ShortName}.", StringComparison.Ordinal),
                    $"Schemat {s.Key} och jobbtypen {s.JobKind} måste börja med {m.ShortName}.");
                Check(s.IntervalSeconds >= 60, $"Schemat {s.Key} får inte köras oftare än varje minut.");
            }
        }

        foreach (var migration in m.Migrations ?? [])
        {
            Check(MigrationPattern().IsMatch(migration), $"Migrationen '{migration}' måste ligga under migrations/ och sluta med .sql.");
        }

        Check(m.Documentation is null || DocPattern().IsMatch(m.Documentation), "documentation måste peka på en fil under docs/.");
        Check(m.WebAssets is null || m.WebAssets == "web/", "webAssets får bara vara web/.");
        foreach (var d in m.Dependencies ?? [])
        {
            Check(IdPattern().IsMatch(d.Id), $"Beroendet '{d.Id}' har ogiltigt ID.");
            try
            {
                VersionRange.Parse(d.Version);
            }
            catch (FormatException ex)
            {
                errors.Add($"Beroendet {d.Id}: {ex.Message}");
            }
        }

        return errors;
    }

    [GeneratedRegex("^[a-z][a-z0-9]{1,30}(\\.[a-z][a-z0-9-]{0,30}){1,5}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[a-z][a-z0-9]{1,15}_$")]
    private static partial Regex PrefixPattern();

    [GeneratedRegex("^[A-Za-z0-9._-]{1,100}$")]
    private static partial Regex FilePattern();

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*(\\.[A-Za-z_][A-Za-z0-9_]*)+$")]
    private static partial Regex TypePattern();

    [GeneratedRegex("^[a-z]+\\.[a-z0-9-]+\\.[a-z0-9_.]+$")]
    private static partial Regex PermissionPattern();

    [GeneratedRegex("^[A-Z]{2,6}$")]
    private static partial Regex CasePrefixPattern();

    [GeneratedRegex("^migrations/[0-9]{3}_[a-z0-9_]{1,60}\\.sql$")]
    private static partial Regex MigrationPattern();

    [GeneratedRegex("^docs/[a-z0-9_/-]{1,100}\\.md$")]
    private static partial Regex DocPattern();
}

/// <summary>Installerat eller planerat tillägg i beroendegrafen.</summary>
public sealed record ExtensionNode(string Id, SemVersion Version, IReadOnlyList<ManifestDependency> Dependencies);

public static class DependencyRules
{
    /// <summary>
    /// Kontrollerar att alla beroenden finns i rätt version och att grafen saknar cykler.
    /// Beroenden installeras aldrig tyst; saknade redovisas som fel.
    /// </summary>
    public static IReadOnlyList<string> Check(IReadOnlyCollection<ExtensionNode> nodes)
    {
        var errors = new List<string>();
        var byId = nodes.ToDictionary(n => n.Id, StringComparer.Ordinal);
        foreach (var n in nodes)
        {
            foreach (var d in n.Dependencies)
            {
                if (!byId.TryGetValue(d.Id, out var target))
                {
                    errors.Add($"{n.Id} kräver {d.Id} {d.Version}, som inte är installerat.");
                }
                else if (!VersionRange.Parse(d.Version).Satisfies(target.Version))
                {
                    errors.Add($"{n.Id} kräver {d.Id} {d.Version}, installerad version är {target.Version}.");
                }
            }
        }

        var state = new Dictionary<string, int>(StringComparer.Ordinal);
        bool Visit(string id, Stack<string> path)
        {
            if (state.GetValueOrDefault(id) == 1)
            {
                errors.Add($"Cykliskt beroende: {string.Join(" → ", path.Reverse().Append(id))}");
                return false;
            }

            if (state.GetValueOrDefault(id) == 2 || !byId.TryGetValue(id, out var node))
            {
                return true;
            }

            state[id] = 1;
            path.Push(id);
            foreach (var d in node.Dependencies)
            {
                if (!Visit(d.Id, path))
                {
                    return false;
                }
            }

            path.Pop();
            state[id] = 2;
            return true;
        }

        foreach (var n in nodes)
        {
            if (!Visit(n.Id, new Stack<string>()))
            {
                break;
            }
        }

        return errors;
    }

    /// <summary>Tillägg som påverkas om <paramref name="id"/> stängs av eller tas bort (transitivt).</summary>
    public static IReadOnlyList<string> Dependents(IReadOnlyCollection<ExtensionNode> nodes, string id)
    {
        var result = new List<string>();
        var queue = new Queue<string>([id]);
        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            foreach (var n in nodes.Where(n => n.Dependencies.Any(d => d.Id == current) && !result.Contains(n.Id)))
            {
                result.Add(n.Id);
                queue.Enqueue(n.Id);
            }
        }

        return result;
    }
}
