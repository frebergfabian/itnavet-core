# ADR 0002: Dataåtkomst med Dapper och MySqlConnector

Status: Accepterat • Datum: 2026-11-26

## Sammanhang

Specifikationen kräver ett etablerat lättviktslager med parameteriserad SQL och versionsstyrda SQL-migrationer,
och att EF Core bara väljs efter att en MySQL-provider verifierats för vald .NET-version.

## Beslut

- Drivrutin: **MySqlConnector 2.6.2** (MIT). Aktivt underhållen, asynkron, stöder MySQL 8.4. Version 3.0.0 fanns
  men var två veckor gammal och en ny huvudversion; vi väntar med uppgradering tills den verifierats.
- Mappning: **Dapper 2.1.89** (Apache-2.0). Ingen ORM, inga generiska repositories.
- Anslutningssträngen normaliseras i kod (`MySqlConnectionFactory.Normalize`): `DateTimeKind=Utc`,
  `GuidFormat=Char36`, `AllowUserVariables=false`, `utf8mb4`.

## Konsekvenser

- All SQL skrivs för hand och parametriseras. Dynamiska delar (t.ex. tabellnamn i GRANT) vitlistas med regex.
- ASP.NET Core Identity används med en egen Dapper-baserad `UserStore` (ingen EF-lagring).
- Byte till EF Core kräver ett nytt ADR.
