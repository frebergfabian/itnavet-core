# Övervakning och incidenter

## Vad övervakningen kan läsa

| Signal | Var | Innehåll |
|---|---|---|
| Liveness | `GET /health/live` | `Healthy` om processen svarar. Publik, minimal. |
| Readiness | `GET /health/ready` | `Healthy`/`Unhealthy` (HTTP 200/503) för databas, schema och runtimekontots rättigheter. Publik, utan detaljer. |
| Detaljerad status | `GET /api/v1/admin/system/status` | Per kontroll med beskrivning, version, miljö. Kräver `core.system.status.read`. |
| Driftloggar | stdout (journald under systemd) | Strukturerade loggar från ASP.NET Core. |
| Audit-fallback | driftloggen, meddelande `AUDIT_FALLBACK` | Säkerhetshändelser som inte kunde skrivas till databasen. Ska larma. |

| Jobb | `GET /api/v1/admin/jobs?status=dead` | Jobb som gett upp efter alla försök. Ska larma. |
| Väntande bilagor | `core_attachment.status = 'pending_scan'` äldre än 1 h | Tyder på att skannern är nere. |

### ClamAV utan internet

clamd kör lokalt (`apt install clamav-daemon` från lokal spegel). Signaturer (`main.cvd`, `daily.cvd`, `bytecode.cvd`)
hämtas på en internetansluten maskin med `freshclam` och förs över till `/var/lib/clamav/` med samma rutin som
offlinepaket. **Öppet beslut:** uppdateringsintervall och ansvarig.

## Larm att sätta upp

- Readiness `Unhealthy` längre än 2 minuter.
- Förekomst av `AUDIT_FALLBACK` i loggen.
- Jobb med status `dead`.
- Ovanligt många `auth.account.locked_out` eller `authz.denied` i audit (möjligt gissnings- eller åtkomstförsök).

## Loggskydd

Säkerhetsaudit i databasen kan inte ändras via appen (runtimekontot saknar UPDATE/DELETE), men en databas- eller
serveradministratör kan ändra den. Skydd mot det kräver att loggar skickas till en separat loggmottagare som
appens drift inte kan ändra. **Öppet beslut:** loggmottagare och bevarandetid. Ansvarig: driften.

## Incidentväg

**Öppet beslut:** kontaktväg, ansvarig och eskaleringsordning fastställs före produktion (specifikationen avsnitt 15).
