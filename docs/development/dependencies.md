# Beroenden

Alla versioner är låsta. Backend: `Directory.Packages.props` med `packages.lock.json` per projekt.
Frontend: exakta versioner i `src/web/package.json` (`save-exact`) och `package-lock.json`.
Kontrollerad 2026-11-26. Versioner valdes så att de var minst två veckor gamla, utom där en säkerhetsrättelse motiverar annat.

## Plattform

| Komponent | Version | Kommentar |
|---|---|---|
| .NET SDK / runtime | 10.0.404 / 10.0.15 | .NET 10 är LTS. `global.json` tillåter senare patch. |
| MySQL | 8.4 (LTS) | Testat mot `mysql:8.4`-avbildningen. |
| Node.js | 22 | Endast byggtid; körs inte på målservern. |

## Backend (NuGet)

| Paket | Version | Licens | Syfte |
|---|---|---|---|
| Dapper | 2.1.89 | Apache-2.0 | SQL-mappning (ADR 0002) |
| MySqlConnector | 2.6.2 | MIT | MySQL-drivrutin (ADR 0002) |
| QRCoder | 1.8.1 | MIT | QR-kod (SVG) för TOTP-registrering, genereras på servern |
| Microsoft.AspNetCore.App (ramverk) | 10.0 | MIT | Identity, Data Protection, Antiforgery, RateLimiting, HealthChecks |

Test: xunit.v3 4.0.3, Microsoft.AspNetCore.Mvc.Testing 10.0.15.

## Frontend (npm)

| Paket | Version | Licens | Syfte |
|---|---|---|---|
| react, react-dom | 19.3.1 | MIT | UI |
| react-router | 7.18.5 | MIT | Routning |
| vite | 8.3.7 | MIT | Bygg (endast byggtid) |
| @vitejs/plugin-react | 6.3.0 | MIT | Bygg |
| typescript | 6.0.3 | Apache-2.0 | Typkontroll (endast byggtid) |
| @types/react, @types/react-dom | 19.3.0 | MIT | Typer |

`npm audit` 2026-11-26: 0 kända sårbarheter.

## Sårbarhetskontroll

CI kör `dotnet list package --vulnerable --include-transitive` och `npm audit --audit-level=high`. SBOM och
signerat offlinepaket tas fram i leverans G; byggförfarandet för offlinepaket dokumenteras då.
