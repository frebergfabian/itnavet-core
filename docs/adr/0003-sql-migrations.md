# ADR 0003: SQL-migrationer, journal och kontouppdelning

Status: Accepterat • Datum: 2026-11-26

## Sammanhang

Migrationer ska vara versionsstyrda med checksumma och journal, köras av en separat kortvarigt använd identitet
och tilläggens migrationer ska registreras med tilläggs-ID. MySQL-DDL är inte transaktionell.

## Beslut

En liten migreringskörare (`MigrationRunner`, ca 150 rader) i stället för DbUp/Flyway:

- Skript är inbäddade resurser per komponent (`core`, senare tilläggs-ID). Ordning efter filnamn.
- Journal `core_schema_migration(component, version, checksum, started_at, completed_at, applied_by, succeeded, error_message)`.
- Varje migration journalförs som påbörjad (`succeeded=0`) innan den körs. En påbörjad men inte avslutad migration
  stoppar alla vidare körningar (`recovery_required`) och gör readiness `Unhealthy`.
- Ändrad checksumma för en körd migration stoppar körningen.
- `GET_LOCK` förhindrar samtidiga körningar.
- Kommandot `migrate` använder `Database:MigrationConnectionString`. Efter migrering sätts tabellrättigheter för
  runtimekontot (`RuntimeGrants`): DML på vanliga tabeller, endast SELECT/INSERT på audit, endast SELECT på journal
  och behörighetskatalog. Kommandot och readiness vägrar om runtimekontot har rättigheter på databas- eller servernivå.

Alternativ: DbUp saknar checksummekontroll och journalförs först efter körning; Flyway kräver Java på målservern.

## Konsekvenser

- Migrationer skrivs för expand/contract. En misslyckad migration återställs genom kontrollerad restore enligt
  operations/recovery-and-upgrade-failure.md, inte genom automatisk rollback.
- Migreringskontot behöver `GRANT OPTION` på databasen.
- Webbappen kör aldrig migrationer.
