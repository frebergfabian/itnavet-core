# Repository och konventioner

## Kataloger

| Katalog | Innehåll |
|---|---|
| `src/ITNavet.Core` | Regler och kontrakt utan infrastruktur. Inga beroenden till ASP.NET eller MySQL. |
| `src/ITNavet.Infrastructure` | Dapper/MySqlConnector, migrationer (`Migrations/Sql/<komponent>/`), Identity-lagring, sessioner, audit, bootstrap, hälsokontroller. |
| `src/ITNavet.Host` | `Program.cs`, `HostSetup.cs` (pipeline), `Security/` (cookies, sessioner, CSRF, headers, policyer), `Endpoints/`, `Cli/`. |
| `src/web` | React-app. `src/api` (klient), `src/auth` (session), `src/components`, `src/pages`, `src/i18n`. |
| `tests/unit` | Rena regler utan databas. |
| `tests/integration` | Hela appen (WebApplicationFactory) mot riktig MySQL. |
| `tests/security` | Negativa tester: CSRF, uppräkning, behörighet, databasrättigheter, headers. |
| `tests/support` | Testfixturer: isolerad databas per testklass, webbläsarlik klient, TOTP-generator. |
| `docs` | Se [översikten](../overview.md). |
| `ops/dev` | Lokal utvecklingsdatabas. |

## Bygg och kvalitet

- `TreatWarningsAsErrors` och `AnalysisLevel=latest-recommended`. Undantagen i `Directory.Build.props` är motiverade
  (loggmeddelandemallar, ConfigureAwait i ASP.NET Core m.fl.). Lägg inte till undantag för säkerhetsregler.
- Central paketversionering (`Directory.Packages.props`) och låsfiler (`packages.lock.json`, `package-lock.json`).
- Testplattform: Microsoft.Testing.Platform med xUnit v3 (`global.json`).

## Namngivning

- Permissions: `<komponent>.<område>.<åtgärd>`, t.ex. `core.audit.read`. Nycklar är stabila och byter aldrig betydelse.
- Roller: `core.sysadmin` m.fl. Systemroller seedas i migrationer.
- Auditoperationer: `<område>.<händelse>`, t.ex. `auth.login.mfa`. Se `AuditOperations`.
- Tabeller: `core_<entitet>`; tillägg får eget reserverat prefix.

## Kodkommentarer

Kommentarer förklarar säkerhetsantaganden och svåra regler, inte vad en rad gör. Publika kontrakt (från leverans D)
får beskrivningar och exempel.
