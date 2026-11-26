# Arkitekturbeslut (ADR)

Ett ADR beskriver ett beslut, dess sammanhang och konsekvenser. Ett beslut ändras genom ett nytt ADR som
ersätter det gamla; gamla ADR:er raderas inte.

| Nr | Beslut | Status |
|---|---|---|
| [0001](0001-modular-monolith.md) | Modulär monolit med Core-host, separat uppdaterare och en MySQL-databas | Accepterat |
| [0002](0002-data-access.md) | Dapper och MySqlConnector, ingen ORM | Accepterat |
| [0003](0003-sql-migrations.md) | Egen liten migreringskörare med checksumma, journal och separat migreringskonto | Accepterat |
| [0004](0004-local-admin-authentication.md) | Lokal admininloggning med ASP.NET Core Identity, tvingande TOTP och serverlokal bootstrap | Accepterat |
| [0005](0005-sessions-and-authorisation-checks.md) | Serverlagrade sessioner och behörighetskontroll mot databasen vid varje anrop | Accepterat |
| [0006](0006-frontend-stack.md) | React, TypeScript, Vite och React Router utan komponentbibliotek | Accepterat |
| [0007](0007-https-in-development.md) | HTTPS även i lokal utveckling | Accepterat |
| [0008](0008-scopes-delegation.md) | Avgränsningar, delegering och listfiltrering | Accepterat |
| [0009](0009-oidc-and-integrations.md) | IdP via OIDC och integrationsidentiteter | Accepterat |
| [0010](0010-cases-jobs-files.md) | Ärenden, numrering, jobbkö, outbox och bilagor | Accepterat |
| [0011](0011-extensions-and-updater.md) | Tillägg, signerade paket och separat uppdaterare | Accepterat |
