# Övervakning och incidenter

## Vad övervakningen kan läsa

| Signal | Var | Innehåll |
|---|---|---|
| Liveness | `GET /health/live` | `Healthy` om processen svarar. Publik, minimal. |
| Readiness | `GET /health/ready` | `Healthy`/`Unhealthy` (HTTP 200/503) för databas, schema och runtimekontots rättigheter. Publik, utan detaljer. |
| Detaljerad status | `GET /api/v1/admin/system/status` | Per kontroll med beskrivning, version, miljö. Kräver `core.system.status.read`. |
| Driftloggar | stdout (journald under systemd) | Strukturerade loggar från ASP.NET Core. |
| Audit-fallback | driftloggen, meddelande `AUDIT_FALLBACK` | Säkerhetshändelser som inte kunde skrivas till databasen. Ska larma. |

Diskutrymme, jobbfel och senaste lyckade backup läggs till när jobb (leverans C) och backupförfarandet (E/G) finns.

## Larm att sätta upp

- Readiness `Unhealthy` längre än 2 minuter.
- Förekomst av `AUDIT_FALLBACK` i loggen.
- Ovanligt många `auth.account.locked_out` eller `authz.denied` i audit (möjligt gissnings- eller åtkomstförsök).

## Loggskydd

Säkerhetsaudit i databasen kan inte ändras via appen (runtimekontot saknar UPDATE/DELETE), men en databas- eller
serveradministratör kan ändra den. Skydd mot det kräver att loggar skickas till en separat loggmottagare som
appens drift inte kan ändra. **Öppet beslut:** loggmottagare och bevarandetid. Ansvarig: driften.

## Incidentväg

**Öppet beslut:** kontaktväg, ansvarig och eskaleringsordning fastställs före produktion (specifikationen avsnitt 15).
