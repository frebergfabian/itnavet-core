# ADR 0001: Modulär monolit

Status: Accepterat (startbeslut 1 i specifikationen) • Datum: 2026-11-26

## Sammanhang

Plattformen drivs av en kommun på Debian 13 utan krav på horisontell skalning i första versionen. Säkerhet,
begriplighet och förvaltningsbarhet prioriteras. Tillägg ska kunna läggas till utan att Core kompileras om.

## Beslut

En ASP.NET Core-process (ITNavet.Host) med få, tydliga projekt: Core (regler), Infrastructure (MySQL och
adaptrar), Host (HTTP och CLI). Ett separat uppdateringsprogram (leverans E). En MySQL-databas med prefix per
komponent. Granskad, betrodd tilläggskod körs i samma process och kräver omstart (startbeslut 2).

## Konsekvenser

- En driftenhet, en databas, enkel transaktionshantering för verksamhetsändring + audit + outbox.
- Tillägg i samma process har samma rättigheter som Core. AssemblyLoadContext är ingen sandlåda; endast betrott
  innehåll får installeras (se security/trust-boundaries-and-plugins.md).
- `ITNavet.Contracts` och `ITNavet.Updater` skapas först när de får innehåll (leverans D/E) för att undvika tomma projekt.
