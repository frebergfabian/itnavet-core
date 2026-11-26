# ADR 0010: Ärenden, numrering, jobbkö, outbox och bilagor

Status: Accepterat • Datum: 2026-11-26

## Ärenden och numrering

- Core äger lagring, åtkomst, nummer, historik och generella operationer. Ärendetypen (statusar, övergångar,
  krav på avslutstext, permissions, prefix) är **data** som moduler registrerar; ingen SQL eller kod i konfigurationen.
- `PREFIX-ÅÅMM-00000`. ÅÅMM räknas i `Business:TimeZone` (Europe/Stockholm); tider lagras i UTC.
- En gemensam räknare per period (`core_case_sequence`) för alla prefix, bolag och moduler. Tilldelning med
  `INSERT … ON DUPLICATE KEY UPDATE last_number = LAST_INSERT_ID(last_number + 1)` i samma transaktion som ärendet.
  Unika index på `(period, sequence_number)` och `case_number`. `CHECK (last_number <= 99999)` ger kontrollerat fel
  vid slut – ingen wrap. Rullas en transaktion tillbaka återgår räknaren, så inget nummer reserveras utan ärende;
  luckor kan uppstå i andra fall och accepteras. Låskonflikter (deadlock) försöks om upp till tre gånger.
- Idempotens: headern `Idempotency-Key` unik per skapare. Samma nyckel och samma innehåll ger det befintliga ärendet
  (200), annat innehåll ger 409.
- Ärendehistorik (`core_case_history`) är verksamhetshistorik, skild från säkerhetsaudit, och kan bara läggas till.

## Jobb, schema och outbox

- `core_job`: claim med `FOR UPDATE SKIP LOCKED` och lease, retry med exponentiell backoff (5 s → 1 h), `dead`
  efter `max_attempts`, idempotensnyckel. Bara jobbtyper med registrerad hanterare hämtas. Ett fel i ett jobb fångas
  och påverkar inte andra.
- `core_schedule`: nästa körning flyttas med compare-and-set och jobbet läggs i samma transaktion med periodens tid
  i idempotensnyckeln – överlever omstart, aldrig dubbel körning.
- `core_outbox`: händelser skrivs i samma transaktion som ändringen och levereras av bakgrundsarbetaren till
  prenumeranter i processen (notifieringar). Externa anrop görs i jobb, utanför databastransaktioner.
- En separat köprodukt införs först vid mätt behov.

## Bilagor

- Streamad uppladdning (multipart) till karantän med storleksgräns (25 MiB) och SHA-256. Vitlista: ändelse **och**
  filsignatur. HTML, SVG, skript och körbara filer tas inte emot.
- Skanning via adapter; standard ClamAV (`clamd` INSTREAM). `ScanMode=Required`: otillgänglig skanner → filen väntar
  och ett jobb försöker igen. Smittad fil raderas, metadata behålls.
- Lagring utanför webbroten med slumpad 256-bitarsnyckel; originalnamnet är saniterad metadata.
- Hämtning prövas mot den kopplade resursen varje gång; svaret är alltid `Content-Disposition: attachment` med
  `Content-Security-Policy: sandbox`. Ett fil-ID utan rätt resurs ger 404.
