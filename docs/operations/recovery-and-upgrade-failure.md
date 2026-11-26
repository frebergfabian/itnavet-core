# Återställning vid migrations- och uppgraderingsfel

Gäller migrationer som körs med `migrate` och installationer som körs av `ITNavet.Updater`.

## Installationskörningar

Uppdateraren journalför varje steg i `core_installation_step` och i `Updater:JournalPath/<körning>.log`.

| Läge | Betydelse | Åtgärd |
|---|---|---|
| `failed` | Fel före migrationer (verifiering, underhållsläge, återställningspunkt, uppackning). Inga data ändrade, underhållsläget avslaget. | Rätta orsaken (journalen), validera och godkänn på nytt. |
| `recovery_required` | Fel under eller efter migrationer, eller avbrott som inte kan återupptas säkert. **Underhållsläget ligger kvar.** | Följ förfarandet nedan. Inga nya körningar kan begäras. |
| Avbruten (`running` efter krasch) | `ITNavet.Updater recover` (körs också före varje `run-pending`) återupptar om inget muterande steg är ofullbordat och migreringsjournalen är hel; annars `recovery_required`. | – |

Efter `recovery_required`: läs journalen, avgör om installationen kan slutföras (alla migrationer klara, felet låg i omstart
eller readiness) eller om återställningspunkten ska återställas (`ops/backup/restore.sh`). Slå av underhållsläget först när
`/health/ready` är `Healthy`:

```sql
UPDATE core_installation SET maintenance_mode = 0, maintenance_reason = NULL WHERE id = 1;
UPDATE core_installation_run SET status = 'failed', error_message = CONCAT(error_message, ' / hanterad: <ärende>') WHERE id = '<körning>';
```

## Symptom

- `migrate` avslutas med `Migration core/NNNN_... misslyckades` eller `påbörjades men avslutades inte. Status: recovery_required`.
- `/health/ready` svarar `Unhealthy`; **Driftstatus** visar kontrollen `schema` som fel.

## Varför ingen automatisk rollback

MySQL utför implicit commit för DDL. En migration som stoppar halvvägs kan ha skapat eller ändrat en del av
tabellerna. Plattformen lovar därför inte förlustfri automatisk rollback.

## Förfarande

1. Stoppa appen så att inga nya skrivningar sker.
2. Läs journalen med migreringskontot:

   ```sql
   SELECT component, version, started_at, completed_at, succeeded, error_message
   FROM core_schema_migration ORDER BY id;
   ```

3. Välj ett av alternativen:
   - **Återställ databasen** från säkerhetskopian som togs före uppgraderingen (rekommenderas). Starta den tidigare
     releasen.
   - **Slutför manuellt** endast om felet är förstått och migrationen kan göras klar med samma effekt som skriptet.
     Kräver granskning av två personer. Markera därefter raden som klar:

     ```sql
     UPDATE core_schema_migration SET succeeded = 1, completed_at = UTC_TIMESTAMP(6),
       error_message = CONCAT('Slutförd manuellt: ', '<ärende>') WHERE component = 'core' AND version = '<version>';
     ```

4. Kör `migrate` igen och kontrollera att `/health/ready` blir `Healthy`.
5. Dokumentera händelsen i incidentloggen.

Data som skrivits efter säkerhetskopian försvinner vid restore. Därför stoppas appen före uppgradering (steg 1),
och i leverans E sköter uppdateraren underhållsläget.

## Ändrad checksumma

`Checksumman för redan körd migration ... stämmer inte` betyder att releasen innehåller en ändrad version av en
redan körd migration. Använd inte releasen. Rätta releasen så att den gamla migrationen är oförändrad och
ändringen ligger i en ny migration.
