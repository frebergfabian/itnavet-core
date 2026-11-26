# Bidra till IT-NAVET Core

1. Läs [AGENTS.md](AGENTS.md); samma regler gäller människor och kodagenter.
2. Följ [kom igång](docs/development/getting-started.md) och kör alla tester mot riktig MySQL.
3. En ändring innehåller kod, tester och dokumentation tillsammans. Säkerhetsrelevanta ändringar har negativa tester.
4. Nya beroenden motiveras och versionslåses i `Directory.Packages.props` respektive `src/web/package.json`
   och förs in i [beroendeförteckningen](docs/development/dependencies.md).
5. Ett nytt eller ändrat arkitekturbeslut dokumenteras som ADR i `docs/adr/`.
6. Använd endast syntetiska testdata. Checka aldrig in hemligheter, nycklar eller produktionskonfiguration.

Commit-meddelanden beskriver vad som ändras och varför. Ange leverans (A–G) när det är relevant.
