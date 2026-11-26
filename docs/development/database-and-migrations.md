# Databas och migrationer

## Konton

| Konto | Rättigheter | Används av |
|---|---|---|
| Migreringskonto (`itnavet_migrator`) | `ALL` + `GRANT OPTION` på IT-NAVET-databasen | Endast `ITNavet.Host migrate` under installation/uppdatering |
| Runtimekonto (`itnavet_app`) | Tabellrättigheter som `migrate` sätter | Webbappen och serverlokala kommandon utom `migrate` |

Runtimekontot får **inga** rättigheter på databas- eller servernivå. `migrate` och readiness-kontrollen
`runtime-privileges` vägrar respektive larmar om sådana finns, eftersom tabellrättigheter inte kan begränsa ett
konto som också har `db.*`-rättigheter.

Tabellrättigheter (`RuntimeGrants`):

| Tabell | Runtime |
|---|---|
| `core_audit_event` | SELECT, INSERT |
| `core_schema_migration` | SELECT |
| `core_permission` | SELECT |
| `core_installation` | SELECT, UPDATE |
| övriga | SELECT, INSERT, UPDATE, DELETE |

## Skriva en migration

1. Skapa `src/ITNavet.Infrastructure/Migrations/Sql/core/NNNN_beskrivning.sql` med nästa nummer.
2. InnoDB, `utf8mb4_0900_ai_ci`, `core_`-prefix, `DATETIME(6)` i UTC, GUID som `CHAR(36) CHARACTER SET ascii`.
3. Index för organisation, resurs-ID och vanliga listfilter.
4. Inga `DELIMITER`, procedurer eller triggers. Ingen `DROP` av data i samma release som koden slutar använda den
   (expand/contract).
5. Behöver tabellen andra runtimerättigheter än DML – lägg till den i `RuntimeGrants.Special` och ett test.
6. Kör `dotnet run -- migrate` lokalt och hela testsviten.

En körd migration ändras aldrig. Checksumman (SHA-256 med normaliserade radslut) jämförs vid varje körning och
av readiness.

## Journal och fel

`core_schema_migration` har en rad per migration. Raden skrivs med `succeeded = 0` före körning och uppdateras
efter. Misslyckas en migration finns raden kvar med `error_message`, alla vidare körningar stoppas och readiness
blir `Unhealthy`. Återställning: [operations/recovery-and-upgrade-failure.md](../operations/recovery-and-upgrade-failure.md).

## Tid och tecken

Alla tider sparas som UTC (`UTC_TIMESTAMP(6)` i SQL, `TimeProvider` i C#). Visning sker i Europe/Stockholm i
gränssnittet. Anslutningen tvingar `DateTimeKind=Utc`.
