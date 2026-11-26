# Återställning vid migrations- och uppgraderingsfel

Detta dokument beskriver det som finns i leverans A: fel i databasmigrationer. Den separata uppdateraren,
underhållsläge och automatisk återställningspunkt tillkommer i leverans E och beskrivs då här.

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
