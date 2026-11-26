# Kom igång (lokal utveckling)

Målet är att en ny utvecklare ska kunna etablera en lokal installation med syntetiska data och ett personligt
administratörskonto, utan standardhemligheter.

## Förutsättningar

| Verktyg | Version | Kontroll |
|---|---|---|
| .NET SDK | 10.0.404 (låst i `global.json`, senaste patch tillåts) | `dotnet --list-sdks` |
| Node.js | 22 | `node --version` |
| Docker med Compose | aktuell | `docker compose version` |

## 1. Starta databasen

```bash
docker compose -f ops/dev/docker-compose.yml up -d
```

Containern kör MySQL 8.4 på `127.0.0.1:3306` och skapar via `ops/dev/mysql-init/01-accounts.sql`:

- databasen `itnavet` (utf8mb4),
- `itnavet_migrator` – DDL och GRANT OPTION på databasen, används bara av `migrate`,
- `itnavet_app` – runtimekontot, får inga rättigheter förrän `migrate` sätter tabellrättigheter.

Lösenorden börjar med `dev-only-` och nekas av appen i produktionsprofilen.

## 2. Lita på utvecklingscertifikatet

```bash
dotnet dev-certs https --trust
```

Backend kör HTTPS även lokalt (ADR 0007). På Linux kan `--trust` kräva manuella steg för webbläsaren; se
Microsofts dokumentation för `dotnet dev-certs`.

## 3. Bygg webbgränssnittet

```bash
cd src/web
npm ci
npm run build
```

Backend serverar `src/web/dist` i utvecklingsläge (`Web:RootPath` i `appsettings.Development.json`).

## 4. Kör migrationer

```bash
cd src/ITNavet.Host
dotnet run -- migrate
```

Förväntat: `Körda migrationer: core/0001_initial` och `Tabellrättigheter satta för runtimekontot (11 tabeller).`
En andra körning ger `Schemat är redan aktuellt.`

## 5. Skapa första Sysadmin

```bash
dotnet run -- bootstrap-admin --username fornamn.efternamn --display-name "Förnamn Efternamn"
```

Lösenordet (minst 12 tecken) skrivs två gånger utan eko. Kommandot fungerar en gång per installation; en andra
körning nekas och loggas i audit.

## 6. Starta och logga in

```bash
dotnet run
```

Öppna <https://localhost:5443>. Logga in, skanna QR-koden med en Authenticator-app (t.ex. Microsoft Authenticator)
och spara de tio återställningskoderna. Kontrollera under **Admin → Driftstatus** att alla kontroller fungerar.

### Frontendutveckling med omladdning

```bash
cd src/web && npm run dev
```

Öppna <http://localhost:5173>. Vite proxar `/api` och `/health` till `https://localhost:5443`, så backend måste köra.

## 7. Kör tester

```bash
export ITNAVET_TEST_MYSQL="Server=127.0.0.1;Port=3306;User ID=root;Password=dev-only-root-password"
dotnet test ITNavet.slnx
```

Variabeln pekar på ett administratörskonto; testerna skapar och tar bort en egen databas och egna MySQL-konton per
testklass. Utan variabeln misslyckas integrations- och säkerhetstesterna med ett tydligt meddelande – de hoppas
inte över i tysthet.

## Återställ den lokala miljön

```bash
docker compose -f ops/dev/docker-compose.yml down -v
rm -rf .local
```

`.local/keys` innehåller den lokala Data Protection-nyckelringen. Tas den bort kan befintliga TOTP-hemligheter inte
längre läsas; nollställ då även databasen.
