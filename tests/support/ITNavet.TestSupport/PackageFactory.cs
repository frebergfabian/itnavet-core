using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;
using ITNavet.Core.Extensions;
using ITNavet.Infrastructure.Packages;

namespace ITNavet.TestSupport;

/// <summary>
/// Bygger signerade testpaket av referenstilläggen med en utvecklingsnyckel. Paketen byggs från
/// källkatalogerna i extensions/ och de kompilerade DLL:erna.
/// </summary>
public sealed class PackageFactory
{
    public const string KeyId = "test-dev-1";
    private static readonly Lazy<(string Private, string Public)> Key = new(PackageBuilder.GenerateKey);
    private static readonly Lazy<(string Private, string Public)> OtherKey = new(PackageBuilder.GenerateKey);

    public PackageFactory(string workDirectory)
    {
        WorkDirectory = workDirectory;
        Directory.CreateDirectory(workDirectory);
        TrustStorePath = Path.Combine(workDirectory, "trust.json");
        File.WriteAllText(TrustStorePath, JsonSerializer.Serialize(new TrustStoreFile([new TrustedPublisher(KeyId, "Testutgivare", Key.Value.Public, true)]), PackageFormat.Json));
    }

    public string WorkDirectory { get; }

    public string TrustStorePath { get; }

    public static string RepositoryRoot
    {
        get
        {
            var dir = new DirectoryInfo(AppContext.BaseDirectory);
            while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "ITNavet.slnx")))
            {
                dir = dir.Parent;
            }

            return dir?.FullName ?? throw new InvalidOperationException("Hittar inte repositoryt.");
        }
    }

    private static string BuiltDll(string project, string assembly)
    {
        var bin = Path.Combine(RepositoryRoot, "extensions", project, "src", "bin");
        return Directory.EnumerateFiles(bin, assembly, SearchOption.AllDirectories)
            .OrderByDescending(File.GetLastWriteTimeUtc).First();
    }

    /// <summary>Bygger referensmodulen. <paramref name="mutateManifest"/> kan ändra manifestet före signering.</summary>
    public string ReferenceModule(string version = "1.0.0", Action<JsonObject>? mutateManifest = null, string? keyPrivatePem = null, string keyId = KeyId,
        Action<string>? mutateSource = null) =>
        Build("reference-module", "ITNavet.Reference.dll", version, mutateManifest, keyPrivatePem, keyId, mutateSource);

    public string ReferencePlugin(string version = "1.0.0", Action<JsonObject>? mutateManifest = null) =>
        Build("reference-plugin", "ITNavet.ReferencePlugin.dll", version, mutateManifest, null, KeyId, null);

    public string SignedWithUnknownKey() => ReferenceModule(keyPrivatePem: OtherKey.Value.Private, keyId: "okand-nyckel");

    private string Build(string project, string dll, string version, Action<JsonObject>? mutate, string? keyPem, string keyId, Action<string>? mutateSource)
    {
        var source = Path.Combine(WorkDirectory, $"src-{Guid.NewGuid():N}");
        CopyDirectory(Path.Combine(RepositoryRoot, "extensions", project, "package"), source);
        Directory.CreateDirectory(Path.Combine(source, "lib"));
        File.Copy(BuiltDll(project, dll), Path.Combine(source, "lib", dll));
        var manifestPath = Path.Combine(source, "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(manifestPath))!.AsObject();
        manifest["version"] = version;
        mutate?.Invoke(manifest);
        mutateSource?.Invoke(source);
        File.WriteAllText(manifestPath, manifest.ToJsonString());
        var output = Path.Combine(WorkDirectory, $"{project}-{version}-{Guid.NewGuid():N}.itnpkg");
        PackageBuilder.Build(source, keyPem ?? Key.Value.Private, keyId, output, SemVersion.Parse("0.1.0"));
        return output;
    }

    /// <summary>Kopia av ett paket där en fil ersätts eller läggs till efter signering.</summary>
    public string Tamper(string package, string entryName, byte[] content, bool removeSignature = false)
    {
        var output = Path.Combine(WorkDirectory, $"tampered-{Guid.NewGuid():N}.itnpkg");
        File.Copy(package, output);
        using var zip = ZipFile.Open(output, ZipArchiveMode.Update);
        zip.GetEntry(entryName)?.Delete();
        if (removeSignature)
        {
            zip.GetEntry(PackageFormat.Signature)?.Delete();
        }
        else
        {
            using var s = zip.CreateEntry(entryName).Open();
            s.Write(content);
        }

        return output;
    }

    /// <summary>
    /// Byter manifest och signerar om med den betrodda testnyckeln utan byggarens kontroller –
    /// simulerar en betrodd men felaktig eller illasinnad utgivare så att serverns egna kontroller prövas.
    /// </summary>
    public string ResignWithManifest(string package, Action<JsonObject> mutate)
    {
        var output = Path.Combine(WorkDirectory, $"resigned-{Guid.NewGuid():N}.itnpkg");
        File.Copy(package, output);
        using var zip = ZipFile.Open(output, ZipArchiveMode.Update);
        JsonObject manifest;
        using (var r = new StreamReader(zip.GetEntry(PackageFormat.Manifest)!.Open()))
        {
            manifest = JsonNode.Parse(r.ReadToEnd())!.AsObject();
        }

        mutate(manifest);
        var manifestBytes = System.Text.Encoding.UTF8.GetBytes(manifest.ToJsonString());
        Replace(zip, PackageFormat.Manifest, manifestBytes);
        var checksums = JsonSerializer.Deserialize<ChecksumCatalog>(Read(zip, PackageFormat.Checksums), PackageFormat.Json)!;
        checksums.Files[PackageFormat.Manifest] = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(manifestBytes));
        var checksumBytes = JsonSerializer.SerializeToUtf8Bytes(checksums, PackageFormat.Json);
        Replace(zip, PackageFormat.Checksums, checksumBytes);
        using var key = System.Security.Cryptography.ECDsa.Create();
        key.ImportFromPem(Key.Value.Private);
        var sig = new SignatureEnvelope(KeyId, PackageFormat.Algorithm, Convert.ToBase64String(
            key.SignData(checksumBytes, System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.DSASignatureFormat.Rfc3279DerSequence)));
        Replace(zip, PackageFormat.Signature, JsonSerializer.SerializeToUtf8Bytes(sig, PackageFormat.Json));
        return output;
    }

    private static byte[] Read(ZipArchive zip, string name)
    {
        using var s = zip.GetEntry(name)!.Open();
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    private static void Replace(ZipArchive zip, string name, byte[] content)
    {
        zip.GetEntry(name)?.Delete();
        using var s = zip.CreateEntry(name).Open();
        s.Write(content);
    }

    private static void CopyDirectory(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(to, Path.GetRelativePath(from, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }
}
