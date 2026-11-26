# ADR 0011: Tillägg, signerade paket och separat uppdaterare

Status: Accepterat (startbeslut 2 och 5) • Datum: 2026-11-26

## Beslut

- **Kontrakt:** `ITNavet.Contracts` v1 med `IItNavetExtension`/`IExtensionBuilder` och Core-tjänster (`ICoreAccess`,
  `ICoreAudit`, `ICoreNotifications`, `ICoreJobs`, `IExtensionDatabase`).
- **Laddning:** vid start, endast aktiverade tillägg, efter hashkontroll av filerna mot installerad checksummekatalog. En
  `AssemblyLoadContext` per tillägg för versionsisolering. Ingen hot reload; installation och aktivering kräver omstart.
- **Paket:** zip med manifest, SHA-256-katalog och ECDSA P-256-signatur över katalogen. Egen liten verifierare i stället för
  t.ex. NuGet-signering (kräver X.509-kedjor och internet för tidsstämpling/återkallelse, passar inte offline).
- **Deklarativa registreringar:** permissions, ärendetyper, resurstyper och scheman skrivs av installeraren från manifestet.
- **Godkännande:** bundet till planhash + pakethash + konfigurationsrevision.
- **Uppdaterare:** eget program och Linux-konto med migreringskontot, fasta kommandon för återställningspunkt och omstart
  (från konfiguration, aldrig från klienten), globalt lås (`GET_LOCK`), journal i databas och lokal fil, återupptagning
  efter krasch om inget muterande steg är ofullbordat, annars `recovery_required`.
- **Frontend:** inga JavaScript-bundles från tillägg i v1; deklarativa vyer via tilläggets API.
- **Lokal katalog** är första versionens "store"; extern marknadsplats är en senare utbyggnad.

## Konsekvenser

- En komprometterad utgivarnyckel ger kodkörning i processen. Nyckelhantering och återkallelse är kritiska (öppet beslut).
- Avinstallation tar inte bort data. Gallring kräver separat åtgärd.
