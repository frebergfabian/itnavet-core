# IT-NAVET Core

IT-NAVET är en självhostad kommunal plattform där verksamhetsfunktioner levereras som moduler och
avgränsade anslutningar som plugins. Det här repositoryt innehåller Core: identitet, behörigheter,
gemensamma register, audit och (i senare leveranser) tilläggs- och uppdateringshantering.

Arbetsinstruktionen är [byggspecifikationen](docs/spec/core-byggspecifikation-v1.0.md).
Avvikelser och beslut dokumenteras i [docs/adr](docs/adr/).

## Status

| Leverans | Innehåll | Status |
|---|---|---|
| A | Startbar säker grund: struktur, MySQL-migrationer, hälsokontroller, lokal admininloggning med MFA, bootstrap, hotmodell | **Levererad (0.1.0)** – se [releaseanteckning](docs/releases/0.1.0-leverans-a.md) |
| B | Organisationer/bolag, personer, roller, scopes, delegation, matris, OIDC-kontrakt | Ej påbörjad |
| C | Ärenden, kommentarer, bilagor, notifieringar, jobb, outbox | Ej påbörjad |
| D | SDK, referensmodul/-plugin, manifest, lokal katalog, signerad paketbyggare | Ej påbörjad |
| E | Offlineuppdatering, separat uppdaterare, återställning | Ej påbörjad |
| F | Navigation, dashboard, dokumentationsvy, PWA, tillgänglighetsgranskning | Ej påbörjad (UI byggs löpande) |
| G | Förvaltningsbar release, Debian-installation, SBOM | Ej påbörjad |

## Snabbstart för utveckling

Kräver .NET SDK 10.0.404 (se `global.json`), Node.js 22, Docker och ett betrott ASP.NET-utvecklingscertifikat.
Hela förfarandet med förklaringar finns i [docs/development/getting-started.md](docs/development/getting-started.md).

```bash
docker compose -f ops/dev/docker-compose.yml up -d
```

```bash
dotnet dev-certs https --trust
```

```bash
cd src/web && npm ci && npm run build && cd ../..
```

```bash
cd src/ITNavet.Host && dotnet run -- migrate
```

```bash
dotnet run -- bootstrap-admin --username fornamn.efternamn --display-name "Förnamn Efternamn"
```

```bash
dotnet run
```

Öppna <https://localhost:5443>, logga in och registrera Authenticator. Det finns inga standardkonton
eller standardlösenord; första Sysadmin skapas bara med kommandot ovan, en gång per installation.

## Tester

```bash
export ITNAVET_TEST_MYSQL="Server=127.0.0.1;Port=3306;User ID=root;Password=dev-only-root-password"
```

```bash
dotnet test ITNavet.slnx
```

Integrations- och säkerhetstesterna kör mot riktig MySQL 8.4 och skapar en tom databas per testklass.

## Struktur

```text
src/ITNavet.Core/            regler utan infrastruktur: behörighetsbeslut, sessionsregler, audit-kontrakt
src/ITNavet.Infrastructure/  MySQL, migrationer, Identity-lagring, sessioner, audit, bootstrap
src/ITNavet.Host/            ASP.NET Core: API, autentisering, säkerhetsheaders, serverlokala kommandon
src/web/                     React + TypeScript (Vite)
tests/unit|integration|security/
docs/                        arkitektur, ADR, utveckling, drift, säkerhet, dataskydd, tillgänglighet
ops/dev/                     lokal utvecklingsdatabas
```

`ITNavet.Contracts` och `ITNavet.Updater` skapas i leverans D respektive E, när det finns innehåll för dem.

## Licens

Open source är ambitionen men licensen är **inte beslutad**. Repositoryt ska inte publiceras förrän
licensbeslutet är dokumenterat (se [docs/privacy/assessment-and-open-decisions.md](docs/privacy/assessment-and-open-decisions.md)).

Säkerhetsproblem rapporteras enligt [SECURITY.md](SECURITY.md).
