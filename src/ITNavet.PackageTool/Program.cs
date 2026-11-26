using ITNavet.Core.Extensions;
using ITNavet.Infrastructure.Packages;

// Paketverktyg för utgivare: skapa nycklar, bygga signerade paket och verifiera paket.
// Körs på byggmaskinen, aldrig på målservern. Den privata nyckeln lämnar aldrig utgivaren.
try
{
    return args.FirstOrDefault() switch
    {
        "keygen" => KeyGen(Arg("--out"), Arg("--key-id"), args.Contains("--development")),
        "build" => Build(Arg("--source"), Arg("--key"), Arg("--key-id"), Arg("--out"), Opt("--core-version") ?? "0.1.0"),
        "verify" => Verify(Arg("--package"), Arg("--trust"), Opt("--core-version") ?? "0.1.0"),
        _ => Help(),
    };
}
catch (Exception ex) when (ex is PackageRejectedException or ArgumentException or IOException or FormatException)
{
    Console.Error.WriteLine($"Fel: {ex.Message}");
    return 1;
}

string Arg(string name) => Opt(name) ?? throw new ArgumentException($"{name} saknas.");

string? Opt(string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

static int Help()
{
    Console.WriteLine(
        """
        ITNavet.PackageTool
          keygen --out <katalog> --key-id <id> [--development]
              Skapar ECDSA P-256-nyckelpar. private.pem förvaras säkert hos utgivaren.
              trust-entry.json läggs in i målserverns tillitslista av driften.
          build --source <katalog> --key <private.pem> --key-id <id> --out <paket.itnpkg> [--core-version x.y.z]
              Kontrollerar manifestet mot innehållet, beräknar checksummor och signerar.
          verify --package <paket.itnpkg> --trust <tillitslista.json> [--core-version x.y.z]
              Verifierar arkiv, signatur, checksummor och manifest utan att ladda kod.
        """);
    return 0;
}

static int KeyGen(string outDir, string keyId, bool development)
{
    Directory.CreateDirectory(outDir);
    var (priv, pub) = PackageBuilder.GenerateKey();
    var privatePath = Path.Combine(outDir, "private.pem");
    File.WriteAllText(privatePath, priv);
    if (!OperatingSystem.IsWindows())
    {
        File.SetUnixFileMode(privatePath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
    }

    File.WriteAllText(Path.Combine(outDir, "public.pem"), pub);
    File.WriteAllText(Path.Combine(outDir, "trust-entry.json"), System.Text.Json.JsonSerializer.Serialize(
        new TrustedPublisher(keyId, "ANGE UTGIVARE", pub, development), PackageFormat.Json));
    Console.WriteLine($"Nyckelpar skapat i {outDir}. {(development ? "Utvecklingsnyckel – nekas i produktion." : "")}");
    return 0;
}

static int Build(string source, string keyPath, string keyId, string output, string coreVersion)
{
    PackageBuilder.Build(source, File.ReadAllText(keyPath), keyId, output, SemVersion.Parse(coreVersion));
    Console.WriteLine($"Paket skapat: {output} (SHA-256 {PackageReader.HashFile(output)})");
    return 0;
}

static int Verify(string package, string trust, string coreVersion)
{
    var verified = PackageReader.Verify(package, TrustStore.Load(trust, allowDevelopmentKeys: true), new PackageLimits(), SemVersion.Parse(coreVersion));
    Console.WriteLine($"Giltigt paket: {verified.Kind} {verified.ComponentId} {verified.Version}, utgivare {verified.Publisher.Publisher} ({verified.Publisher.KeyId}), {verified.Checksums.Files.Count} filer.");
    return 0;
}
