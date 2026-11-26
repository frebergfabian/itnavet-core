# Paketformat och paketbyggare

## Arkiv (.itnpkg)

Zip-arkiv:

```text
manifest.json      manifest (tillägg eller Core-release)
checksums.json     {"algorithm":"SHA-256","files":{"<sökväg>":"<hex>", …}} – alla filer utom signature.json
signature.json     {"keyId":"…","algorithm":"ECDSA-P256-SHA256","signature":"<base64 DER>"} över exakta byte i checksums.json
lib/*.dll          tilläggets assemblies (inte Contracts eller ramverket)
migrations/NNN_namn.sql
docs/*.md
```

Tillåtna filtyper: `.dll .json .md .sql .js .css .html .svg .png .woff2 .txt .ico .webmanifest .so .pdb`.
Sökvägar får inte vara absoluta, innehålla `..`, `\`, `:` eller styrtecken. Länkar och dubbletter avvisas.

## Manifest

```json
{
  "id": "se.kommun.gods", "kind": "module", "name": "Gods", "publisher": "Kommunen",
  "version": "1.2.0", "coreVersion": ">=0.1.0 <2.0.0", "contractsVersion": "1",
  "tablePrefix": "gods_", "entryAssembly": "Kommun.Gods.dll", "entryType": "Kommun.Gods.GodsModule",
  "dependencies": [{ "id": "se.kommun.lager", "version": ">=1.0.0 <2.0.0" }],
  "permissions": [{ "key": "modules.gods.read", "description": "Läsa leveranser" }],
  "documentation": "docs/index.md",
  "migrations": ["migrations/001_initial.sql"],
  "caseTypes": [ … se extensions/reference-module/package/manifest.json … ],
  "schedules": [{ "key": "gods.sync", "jobKind": "gods.sync", "intervalSeconds": 3600 }],
  "webAssets": null
}
```

Okända fält avvisas. Kontroller: ID-format, version, Core-intervall, kontraktsversion, prefix (inte `core`),
permissions i egen namnrymd (inte `core.*` eller andra tillägg), ärendetypers permissions och statusar, migrationer
och dokumentation finns i paketet, beroenden finns i rätt version och är cykelfria.

Migrationer får bara röra tabeller med prefixet och inte innehålla `GRANT`, kontohantering, `SET GLOBAL`,
filoperationer, `DELIMITER`, procedurer, triggers eller events (`SqlMigrationGuard`). Kontrollen är försvar på djupet;
paketet är redan signerat och granskat.

## Bygga och signera

```bash
dotnet run --project src/ITNavet.PackageTool -- keygen --out ./utgivarnyckel --key-id kommun-2026
```

```bash
dotnet run --project src/ITNavet.PackageTool -- build --source ./paketkatalog --key ./utgivarnyckel/private.pem --key-id kommun-2026 --out gods-1.2.0.itnpkg
```

```bash
dotnet run --project src/ITNavet.PackageTool -- verify --package gods-1.2.0.itnpkg --trust /etc/itnavet/trust.json
```

`build` kontrollerar manifestet mot innehållet innan något signeras. Paket blir reproducerbara (fast tidsstämpel,
sorterade filer). `ops/dev/build-reference-extensions.sh` bygger referenstilläggen med en lokal utvecklingsnyckel.

## Tillitslista

`Packages:TrustStorePath` pekar på en JSON-fil som driften förvaltar:

```json
{ "publishers": [ { "keyId": "kommun-2026", "publisher": "Kommunen", "publicKeyPem": "-----BEGIN PUBLIC KEY-----…", "development": false } ] }
```

Nycklar med `development: true` ignoreras i produktionsprofilen. Tillitsrötter kommer aldrig från ett paket.
**Öppet beslut:** vilka utgivare som godkänns, vem som förvarar privata nycklar och hur en nyckel återkallas
(ta bort ur listan; redan installerade tillägg påverkas inte förrän de uppdateras).
