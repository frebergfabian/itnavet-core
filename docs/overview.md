# Översikt

IT-NAVET Core är grunden i en självhostad plattform för en kommun och dess kommunala bolag. En
installation omfattar en kommun och underliggande bolag. Verksamhetsfunktioner levereras som moduler,
avgränsade anslutningar som plugins. Core ska gå att installera och använda utan moduler och utan internet.

## Vad Core äger

- Identiteter: konton, personer, integrationsidentiteter, lokal administratörsinloggning med MFA, IdP-kontrakt.
- Behörigheter: roller, rättigheter, avgränsningar (scope), explicita avslag, delegering.
- Gemensamma register: organisationer, organisationsenheter, platser, personer, ärenden, kommentarer, bilagor, notifieringar.
- Säkerhetsaudit, driftstatus, tilläggs- och uppdateringshantering.

Verksamhetslogik (gods, systemförvaltning, beställningar m.m.) byggs i separata moduler.

## Dokumentkarta

| Område | Dokument | Finns från |
|---|---|---|
| Arkitektur | [architecture.md](architecture.md), [adr/](adr/) | A |
| Utveckling | [getting-started](development/getting-started.md), [konventioner](development/repository-and-conventions.md), [databas och migrationer](development/database-and-migrations.md), [beroenden](development/dependencies.md), [API](development/api-and-events.md) | A |
| Administration | [organisationer och identiteter](admin/organisations-and-identities.md), [behörigheter](admin/permissions.md), [tillägg och offlineuppdateringar](admin/extensions-and-offline-updates.md) | B–E |
| SDK | [modul- och plugin-SDK](development/module-plugin-sdk.md), [paketformat](development/package-format.md) | D |
| Drift | [konfiguration och hemligheter](operations/configuration-and-secrets.md), [privilegierade förfaranden](operations/privileged-access-procedures.md), [återställning vid migrationsfel](operations/recovery-and-upgrade-failure.md), [övervakning](operations/monitoring-and-incidents.md) | A (grund) |
| Säkerhet | [hotmodell](security/threat-model.md), [kontrollmatris](security/control-matrix.md), [autentisering och auktorisering](security/authentication-and-authorisation.md), [förtroendegränser](security/trust-boundaries-and-plugins.md) | A |
| Dataskydd | [datainventering](privacy/data-inventory.md), [bevarande och registrerades rättigheter](privacy/retention-and-data-subject-requests.md), [bedömning och öppna beslut](privacy/assessment-and-open-decisions.md) | A |
| Tillgänglighet | [verifiering](accessibility/verification.md) | A |
| Releaser | [releases/](releases/) | A |

Dokument som specifikationen kräver men som beskriver funktioner som ännu inte finns skapas i den leverans
där funktionen byggs, så att inga tomma mallar ligger i repositoryt:

| Dokument | Leverans |
|---|---|
| operations/debian-install.md, operations/backup-and-restore.md | E–G (backup/restore verifieras i SEC-14) |
