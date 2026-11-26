using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ITNavet.Core.Extensions;

namespace ITNavet.Infrastructure.Packages;

/// <summary>
/// Paketformat (.itnpkg, zip):
/// <code>
/// manifest.json      tilläggets eller releasens manifest
/// checksums.json     SHA-256 för varje fil utom signature.json
/// signature.json     ECDSA P-256/SHA-256 över exakta byte i checksums.json, med utgivarens nyckel-ID
/// lib/, web/, docs/, migrations/, sbom.json, licenses/ ...
/// </code>
/// Signaturen skyddar checksummekatalogen; checksummorna skyddar varje fil.
/// </summary>
public static class PackageFormat
{
    public const string Manifest = "manifest.json";
    public const string Checksums = "checksums.json";
    public const string Signature = "signature.json";
    public const string Algorithm = "ECDSA-P256-SHA256";

    public static readonly JsonSerializerOptions Json = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
    };

    public static readonly IReadOnlySet<string> AllowedExtensions = new HashSet<string>(StringComparer.Ordinal)
    {
        ".dll", ".json", ".md", ".sql", ".js", ".css", ".html", ".svg", ".png", ".woff2", ".txt", ".ico", ".webmanifest", ".so", ".pdb", ".deps", ".runtimeconfig",
    };
}

public sealed record ChecksumCatalog(
    [property: JsonPropertyName("algorithm")] string Algorithm,
    [property: JsonPropertyName("files")] SortedDictionary<string, string> Files);

public sealed record SignatureEnvelope(
    [property: JsonPropertyName("keyId")] string KeyId,
    [property: JsonPropertyName("algorithm")] string Algorithm,
    [property: JsonPropertyName("signature")] string Signature);

public sealed class PackageLimits
{
    public const string Section = "Packages";

    public long MaxCompressedBytes { get; set; } = 2L * 1024 * 1024 * 1024;

    public long MaxUncompressedBytes { get; set; } = 8L * 1024 * 1024 * 1024;

    public int MaxFiles { get; set; } = 20000;

    /// <summary>Högsta komprimeringsgrad per fil (skydd mot zip-bomber).</summary>
    public int MaxCompressionRatio { get; set; } = 200;

    /// <summary>Katalog för karantän av uppladdade paket. Appen får skriva här, inte i releasekataloger.</summary>
    public string QuarantinePath { get; set; } = "";

    /// <summary>Tillitslista (JSON) med i förväg betrodda utgivarnycklar. Driftsatt konfiguration, aldrig från paket.</summary>
    public string TrustStorePath { get; set; } = "";

    /// <summary>Katalog där installerade tillägg ligger (skrivs av uppdateraren).</summary>
    public string ExtensionsRoot { get; set; } = "";
}

public sealed class PackageRejectedException(string reason) : Exception(reason);

/// <summary>
/// Kontroll av zip-arkivet innan något packas upp eller läses som kod: antal filer, total
/// uppackad storlek, komprimeringsgrad, sökvägar (zip-slip, absoluta vägar, bakåtsnedstreck),
/// länkar, dubbletter och tillåtna filtyper.
/// </summary>
public static class ArchiveValidator
{
    public static void Validate(ZipArchive archive, long compressedSize, PackageLimits limits)
    {
        if (compressedSize > limits.MaxCompressedBytes)
        {
            throw new PackageRejectedException($"Paketet är större än {limits.MaxCompressedBytes} byte.");
        }

        if (archive.Entries.Count > limits.MaxFiles)
        {
            throw new PackageRejectedException($"Paketet har fler än {limits.MaxFiles} filer.");
        }

        long total = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in archive.Entries)
        {
            var name = e.FullName;
            if (name.EndsWith('/') && e.Length == 0)
            {
                continue;
            }

            if (!IsSafePath(name))
            {
                throw new PackageRejectedException($"Otillåten sökväg i paketet: {Printable(name)}");
            }

            // Unix-läget ligger i de övre 16 bitarna; 0xA000 = symbolisk länk.
            var unixMode = (e.ExternalAttributes >> 16) & 0xF000;
            if (unixMode == 0xA000)
            {
                throw new PackageRejectedException($"Länkar är inte tillåtna: {name}");
            }

            if (!seen.Add(name))
            {
                throw new PackageRejectedException($"Dubblett i paketet: {name}");
            }

            var ext = Path.GetExtension(name).ToLowerInvariant();
            if (!PackageFormat.AllowedExtensions.Contains(ext))
            {
                throw new PackageRejectedException($"Otillåten filtyp i paketet: {name}");
            }

            if (e.Length < 0 || e.CompressedLength < 0)
            {
                throw new PackageRejectedException("Ogiltig storlek i arkivet.");
            }

            if (e.CompressedLength > 0 && e.Length / Math.Max(1, e.CompressedLength) > limits.MaxCompressionRatio)
            {
                throw new PackageRejectedException($"Misstänkt hög komprimeringsgrad: {name}");
            }

            total += e.Length;
            if (total > limits.MaxUncompressedBytes)
            {
                throw new PackageRejectedException($"Paketets uppackade storlek överskrider {limits.MaxUncompressedBytes} byte.");
            }
        }
    }

    public static bool IsSafePath(string name) =>
        name.Length is > 0 and <= 260 &&
        !name.StartsWith('/') && !name.Contains('\\', StringComparison.Ordinal) && !name.Contains(':', StringComparison.Ordinal) &&
        !name.Split('/').Any(seg => seg is "" or "." or "..") &&
        name.All(ch => ch > 0x1F && ch != 0x7F);

    private static string Printable(string s) => new(s.Select(ch => char.IsControl(ch) ? '?' : ch).Take(200).ToArray());
}

public sealed record TrustedPublisher(
    [property: JsonPropertyName("keyId")] string KeyId,
    [property: JsonPropertyName("publisher")] string Publisher,
    [property: JsonPropertyName("publicKeyPem")] string PublicKeyPem,
    [property: JsonPropertyName("development")] bool Development);

public sealed record TrustStoreFile([property: JsonPropertyName("publishers")] IReadOnlyList<TrustedPublisher> Publishers);

/// <summary>
/// I förväg betrodda utgivarnycklar från driftsatt konfiguration. Utvecklingsnycklar nekas i
/// produktionsprofilen. Tillitsrötter kan aldrig komma från ett paket.
/// </summary>
public sealed class TrustStore
{
    private readonly Dictionary<string, TrustedPublisher> _keys;

    public TrustStore(IEnumerable<TrustedPublisher> publishers, bool allowDevelopmentKeys)
    {
        _keys = publishers.Where(p => allowDevelopmentKeys || !p.Development).ToDictionary(p => p.KeyId, StringComparer.Ordinal);
    }

    public static TrustStore Load(string path, bool allowDevelopmentKeys)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return new TrustStore([], allowDevelopmentKeys);
        }

        var file = JsonSerializer.Deserialize<TrustStoreFile>(File.ReadAllBytes(path), PackageFormat.Json)
            ?? throw new InvalidOperationException("Tom tillitslista.");
        return new TrustStore(file.Publishers, allowDevelopmentKeys);
    }

    public IReadOnlyCollection<TrustedPublisher> Publishers => _keys.Values;

    public TrustedPublisher? Find(string keyId) => _keys.GetValueOrDefault(keyId);
}

/// <summary>Ett paket vars signatur, checksummor och manifest är kontrollerade. Ingen kod har laddats.</summary>
public sealed record VerifiedPackage(
    string Kind,
    ExtensionManifest? Manifest,
    CoreReleaseManifest? CoreRelease,
    ChecksumCatalog Checksums,
    TrustedPublisher Publisher,
    string PackageSha256,
    byte[] ManifestBytes)
{
    public string ComponentId => Manifest?.Id ?? "core";

    public string Version => Manifest?.Version ?? CoreRelease!.Version;
}

/// <summary>Manifest för ett Core-releasepaket.</summary>
public sealed record CoreReleaseManifest(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("version")] string Version,
    [property: JsonPropertyName("contractsVersion")] string ContractsVersion,
    [property: JsonPropertyName("runtime")] string Runtime,
    [property: JsonPropertyName("minimumUpgradeFrom")] string MinimumUpgradeFrom,
    [property: JsonPropertyName("migrations")] IReadOnlyList<string> Migrations);

public static class PackageReader
{
    /// <summary>
    /// Verifierar ett paket i karantän utan att packa upp det till disk eller ladda någon kod:
    /// arkivregler → signatur mot betrodd nyckel → alla filhashar → strikt manifest.
    /// </summary>
    public static VerifiedPackage Verify(string path, TrustStore trust, PackageLimits limits, SemVersion coreVersion)
    {
        var sha = HashFile(path);
        using var archive = ZipFile.OpenRead(path);
        ArchiveValidator.Validate(archive, new FileInfo(path).Length, limits);

        var checksumBytes = ReadSmall(archive, PackageFormat.Checksums);
        var signature = Deserialize<SignatureEnvelope>(ReadSmall(archive, PackageFormat.Signature), "signature.json");
        if (signature.Algorithm != PackageFormat.Algorithm)
        {
            throw new PackageRejectedException("Okänd signaturalgoritm.");
        }

        var publisher = trust.Find(signature.KeyId) ?? throw new PackageRejectedException($"Utgivarnyckeln '{signature.KeyId}' är inte betrodd.");
        using (var key = ECDsa.Create())
        {
            key.ImportFromPem(publisher.PublicKeyPem);
            byte[] sig;
            try
            {
                sig = Convert.FromBase64String(signature.Signature);
            }
            catch (FormatException)
            {
                throw new PackageRejectedException("Signaturen är inte giltig base64.");
            }

            if (!key.VerifyData(checksumBytes, sig, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
            {
                throw new PackageRejectedException("Signaturen stämmer inte. Paketet är ändrat eller signerat med fel nyckel.");
            }
        }

        var checksums = Deserialize<ChecksumCatalog>(checksumBytes, "checksums.json");
        if (checksums.Algorithm != "SHA-256")
        {
            throw new PackageRejectedException("Checksummekatalogen måste använda SHA-256.");
        }

        var present = archive.Entries.Where(e => !(e.FullName.EndsWith('/') && e.Length == 0))
            .Select(e => e.FullName).Where(n => n is not (PackageFormat.Signature or PackageFormat.Checksums)).ToHashSet(StringComparer.Ordinal);
        if (!present.SetEquals(checksums.Files.Keys))
        {
            throw new PackageRejectedException("Paketets filer stämmer inte med checksummekatalogen (filer saknas eller har lagts till).");
        }

        foreach (var (name, expected) in checksums.Files)
        {
            using var stream = archive.GetEntry(name)!.Open();
            var actual = Convert.ToHexStringLower(SHA256.HashData(stream));
            if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(actual), Encoding.ASCII.GetBytes(expected.ToLowerInvariant())))
            {
                throw new PackageRejectedException($"Checksumman stämmer inte för {name}.");
            }
        }

        var manifestBytes = ReadSmall(archive, PackageFormat.Manifest);
        using var doc = JsonDocument.Parse(manifestBytes);
        var kind = doc.RootElement.TryGetProperty("kind", out var k) ? k.GetString() : null;
        if (kind == "core")
        {
            var core = Deserialize<CoreReleaseManifest>(manifestBytes, "manifest.json");
            if (!SemVersion.TryParse(core.Version, out _) || core.ContractsVersion != ManifestRules.CurrentContractsVersion.ToString(System.Globalization.CultureInfo.InvariantCulture))
            {
                throw new PackageRejectedException("Ogiltigt Core-manifest.");
            }

            return new VerifiedPackage("core", null, core, checksums, publisher, sha, manifestBytes);
        }

        ExtensionManifest manifest;
        try
        {
            manifest = ManifestRules.Parse(manifestBytes);
        }
        catch (FormatException ex)
        {
            throw new PackageRejectedException(ex.Message);
        }

        var errors = ManifestRules.Validate(manifest, coreVersion).ToList();
        if (!checksums.Files.ContainsKey($"lib/{manifest.EntryAssembly}"))
        {
            errors.Add($"Ingångsassemblyn lib/{manifest.EntryAssembly} finns inte i paketet.");
        }

        errors.AddRange((manifest.Migrations ?? []).Where(m => !checksums.Files.ContainsKey(m)).Select(m => $"Migrationen {m} finns inte i paketet."));
        if (manifest.Documentation is not null && !checksums.Files.ContainsKey(manifest.Documentation))
        {
            errors.Add($"Dokumentationen {manifest.Documentation} finns inte i paketet.");
        }

        if (errors.Count > 0)
        {
            throw new PackageRejectedException(string.Join(" ", errors));
        }

        return new VerifiedPackage(manifest.Kind, manifest, null, checksums, publisher, sha, manifestBytes);
    }

    public static string HashFile(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(stream));
    }

    public static byte[] ReadEntry(string packagePath, string name)
    {
        using var archive = ZipFile.OpenRead(packagePath);
        return ReadSmall(archive, name, 16 * 1024 * 1024);
    }

    private static byte[] ReadSmall(ZipArchive archive, string name, long max = 4 * 1024 * 1024)
    {
        var entry = archive.GetEntry(name) ?? throw new PackageRejectedException($"{name} saknas i paketet.");
        if (entry.Length > max)
        {
            throw new PackageRejectedException($"{name} är för stor.");
        }

        using var s = entry.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static T Deserialize<T>(byte[] bytes, string name)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(bytes, PackageFormat.Json) ?? throw new PackageRejectedException($"{name} är tom.");
        }
        catch (JsonException ex)
        {
            throw new PackageRejectedException($"{name} kan inte läsas: {ex.Message}");
        }
    }
}

/// <summary>
/// Bygger och signerar paket (används av ITNavet.PackageTool och tester). Kontrollerar att
/// manifestets deklarationer stämmer med innehållet innan något signeras.
/// </summary>
public static class PackageBuilder
{
    public static void Build(string sourceDirectory, string privateKeyPem, string keyId, string outputPath, SemVersion coreVersion)
    {
        var root = Path.GetFullPath(sourceDirectory);
        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(root, f).Replace('\\', '/'))
            .Where(f => f is not (PackageFormat.Signature or PackageFormat.Checksums))
            .Order(StringComparer.Ordinal)
            .ToList();

        var manifestBytes = File.ReadAllBytes(Path.Combine(root, PackageFormat.Manifest));
        using (var doc = JsonDocument.Parse(manifestBytes))
        {
            if (doc.RootElement.GetProperty("kind").GetString() != "core")
            {
                var manifest = ManifestRules.Parse(manifestBytes);
                var errors = ManifestRules.Validate(manifest, coreVersion).ToList();
                if (!files.Contains($"lib/{manifest.EntryAssembly}"))
                {
                    errors.Add($"lib/{manifest.EntryAssembly} saknas.");
                }

                errors.AddRange((manifest.Migrations ?? []).Where(m => !files.Contains(m)).Select(m => $"{m} saknas."));
                var undeclaredSql = files.Where(f => f.StartsWith("migrations/", StringComparison.Ordinal) && !(manifest.Migrations ?? []).Contains(f));
                errors.AddRange(undeclaredSql.Select(f => $"{f} finns men är inte deklarerad i manifestet."));
                if (errors.Count > 0)
                {
                    throw new PackageRejectedException(string.Join(" ", errors));
                }
            }
        }

        foreach (var f in files)
        {
            if (!ArchiveValidator.IsSafePath(f) || !PackageFormat.AllowedExtensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            {
                throw new PackageRejectedException($"Filen {f} får inte ingå i ett paket.");
            }
        }

        var catalog = new ChecksumCatalog("SHA-256", new SortedDictionary<string, string>(
            files.ToDictionary(f => f, f => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(Path.Combine(root, f))))), StringComparer.Ordinal));
        var checksumBytes = JsonSerializer.SerializeToUtf8Bytes(catalog, PackageFormat.Json);
        using var key = ECDsa.Create();
        key.ImportFromPem(privateKeyPem);
        var signature = new SignatureEnvelope(keyId, PackageFormat.Algorithm,
            Convert.ToBase64String(key.SignData(checksumBytes, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence)));

        if (File.Exists(outputPath))
        {
            File.Delete(outputPath);
        }

        var stamp = new DateTimeOffset(2000, 1, 1, 0, 0, 0, TimeSpan.Zero);
        using var zip = ZipFile.Open(outputPath, ZipArchiveMode.Create);
        foreach (var f in files)
        {
            Write(zip, f, File.ReadAllBytes(Path.Combine(root, f)), stamp);
        }

        Write(zip, PackageFormat.Checksums, checksumBytes, stamp);
        Write(zip, PackageFormat.Signature, JsonSerializer.SerializeToUtf8Bytes(signature, PackageFormat.Json), stamp);
    }

    /// <summary>Ny ECDSA P-256-nyckel. Den privata nyckeln förvaras av utgivaren, aldrig på målservern.</summary>
    public static (string PrivatePem, string PublicPem) GenerateKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key.ExportPkcs8PrivateKeyPem(), key.ExportSubjectPublicKeyInfoPem());
    }

    private static void Write(ZipArchive zip, string name, byte[] content, DateTimeOffset stamp)
    {
        // Fast tidsstämpel ger reproducerbara paket.
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        entry.LastWriteTime = stamp;
        using var s = entry.Open();
        s.Write(content);
    }
}
