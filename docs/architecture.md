# Arkitektur

## Körmodell

En modulär monolit (ADR 0001): en ASP.NET Core-process (`ITNavet.Host`) bakom Nginx, en MySQL 8.4-databas
och – från leverans E – ett separat uppdateringsprogram. TLS avslutas i Nginx; backend lyssnar på loopback
eller internt nät.

```text
 Webbläsare (PWA)
      │ HTTPS, same-origin, cookies (Secure, HttpOnly, SameSite=Strict)
      ▼
 Nginx  ── TLS, X-Forwarded-For/Proto
      │ loopback
      ▼
 ITNavet.Host  (Linux-konto itnavet, ingen sudo)
   ├─ statiska filer (src/web/dist)
   ├─ /api/v1/*   minimal API, ProblemDetails, CSRF, hastighetsbegränsning
   ├─ /health/*   publik liveness/readiness (endast statusord)
   └─ serverlokala kommandon: migrate, bootstrap-admin, reset-mfa
      │ runtimekonto: endast tabellrättigheter (DML)
      ▼
 MySQL 8.4 (InnoDB, utf8mb4)
      ▲ migreringskonto: DDL + GRANT, används bara av `migrate`

 Nyckelkatalog (Data Protection) – utanför webbroten, databasen och Git
```

## Projekt och beroenden

| Projekt | Ansvar | Beror på |
|---|---|---|
| ITNavet.Core | Regler utan infrastruktur: behörighetsbeslut (`AccessRules`), sessionsregler (`SessionRules`), audit-kontrakt | – |
| ITNavet.Infrastructure | MySQL-åtkomst (Dapper/MySqlConnector), migrationer, Identity-lagring, sessioner, audit, bootstrap, hälsokontroller | Core |
| ITNavet.Host | HTTP-pipeline, autentisering, auktoriseringspolicyer, endpoints, CLI | Core, Infrastructure |
| src/web | React-gränssnitt | API:t över HTTP |

Beroenden är riktade och cykelfria. Core har inga beroenden till verksamhetsmoduler. `ITNavet.Contracts`
(publika tilläggskontrakt) och `ITNavet.Updater` tillkommer i leverans D och E.

## Begäran genom pipelinen

1. `UseForwardedHeaders` – endast från konfigurerade proxyadresser (`Network:KnownProxies`).
2. Korrelations-ID – godtar `X-Correlation-ID` i säkert format, annars nytt.
3. Säkerhetsheaders och `Cache-Control: no-store` för `/api` och `/health`.
4. Felhantering till ProblemDetails utan interna detaljer.
5. Statiska filer.
6. Autentisering – sessionscookien valideras mot `core_user_session` vid **varje** anrop (`SessionValidator`).
7. Hastighetsbegränsning för autentiseringsendpoints.
8. CSRF-kontroll för alla ändrande `/api`-anrop.
9. Auktorisering – `perm:<nyckel>`-policyer utvärderas av `IAccessEvaluator` mot databasen vid varje anrop.

## Data

Se [development/database-and-migrations.md](development/database-and-migrations.md). Tabeller i leverans A:
`core_installation`, `core_user`, `core_user_recovery_code`, `core_user_totp_use`, `core_user_session`,
`core_permission`, `core_role`, `core_permission_grant`, `core_role_assignment`, `core_audit_event`,
`core_schema_migration`.

## Förtroendegränser

Se [security/trust-boundaries-and-plugins.md](security/trust-boundaries-and-plugins.md). Kortfattat: den som har
skalåtkomst till servern, databasens administratörskonto eller nyckelkatalogen kan tekniskt komma åt all
information. Plattformens skydd riktar sig mot användare, integrationer och appens egna kodvägar.
