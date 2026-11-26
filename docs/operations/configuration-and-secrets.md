# Konfiguration och hemligheter

## Källor och prioritet

Senare källa vinner:

1. `appsettings.json` i releasen – endast icke-hemliga standardvärden.
2. `appsettings.{Miljö}.json` – `Development` finns i repositoryt för lokal utveckling; ingen produktionsfil checkas in.
3. Driftfil: `ITNAVET_CONFIG_FILE`, standard `/etc/itnavet/appsettings.json`. Ägs av root, läsbar för appens grupp (0640).
4. Miljövariabler, t.ex. `Database__ConnectionString` (systemd `EnvironmentFile=` med 0600).

Miljön väljs med `ASPNETCORE_ENVIRONMENT` (eller `DOTNET_ENVIRONMENT`). Saknas den gäller `Production`.

## Inställningar

| Nyckel | Krävs | Standard | Beskrivning |
|---|---|---|---|
| `Database:ConnectionString` | ja | – | Runtimekontot. Hemlighet. |
| `Database:MigrationConnectionString` | endast för `migrate` | – | Migreringskontot. Hemlighet. Ska inte ligga kvar i appens körkonfiguration. |
| `Database:RuntimeAccount` | för `migrate` | – | T.ex. `'itnavet_app'@'localhost'`. |
| `DataProtection:KeysPath` | ja | – | Katalog för nyckelringen. I produktion vägrar appen starta om katalogen är läsbar för andra eller skrivbar för gruppen. |
| `Sessions:IdleTimeoutMinutes` | nej | 30 | 1–720 |
| `Sessions:AbsoluteTimeoutHours` | nej | 8 | 1–24 |
| `Sessions:ActivityWriteIntervalSeconds` | nej | 60 | Hur ofta senaste aktivitet skrivs. |
| `Network:KnownProxies` | nej | `127.0.0.1`, `::1` | Adresser vars `X-Forwarded-*` godtas. |
| `RateLimits:AuthRequestsPerMinute` | nej | 20 | Per klientadress för inloggningsendpoints. |
| `Web:RootPath` | nej | `wwwroot` | Katalog med byggt webbgränssnitt. |

Produktionsprofilen vägrar starta om `Database:ConnectionString` innehåller ett utvecklingslösenord (`dev-only`).

## Hemligheter

| Hemlighet | Var | Säkerhetskopieras |
|---|---|---|
| Databaslösenord | driftfil/miljöfil | via driftens hemlighetshantering |
| Data Protection-nyckelring | `DataProtection:KeysPath` (0700, appkontot) | **ja** – krävs för att läsa TOTP-hemligheter och befintliga cookies efter restore |
| Lösenordshashar, TOTP (skyddad), återställningskoder (hashade) | databasen | med databasen |

Nyckelringen lagras okrypterad på disk (ASP.NET loggar en varning om detta). Skyddet är filrättigheter och
diskkryptering på servern. Kryptering av nyckelringen med certifikat (`ProtectKeysWithCertificate`) är ett
alternativ som kräver att certifikatet hanteras och säkerhetskopieras separat – **öppet beslut** för driften.

Hemligheter checkas aldrig in. `.local/` (lokala nycklar) är ignorerad i Git.
