# Bedömning och öppna beslut

Programvaran ska stödja en dokumenterad bedömning. Kod och tester utgör ingen GDPR-bedömning eller certifiering,
och någon sådan bedömning har inte gjorts. Kommunen och bolagen kan ha olika ansvar för behandlingen även i samma
installation; rollerna fastställs organisatoriskt, inte utifrån databasens hierarki.

## Öppna beslut

| Beslut | Behövs inför | Ansvarig | Vad som ska avgöras |
|---|---|---|---|
| Licens för open source | publicering av repositoryt | Beställaren | Licens, tredjepartslicenser, publiceringsomfattning |
| Säkerhetskontakt | publicering | Beställaren | Kontaktväg och svarstider i SECURITY.md |
| Systemägare, förvaltningsansvar, informationsägare | produktion | Kommunen | Namngivna roller |
| Informationsklassning | produktion | Informationsägare | Klass för audit, sessioner, verksamhetsdata |
| Bevarandetider (sessioner, audit, konton) | aktivering av gallring | Informationsägare + dataskyddsfunktion | Se [bevarande](retention-and-data-subject-requests.md) |
| Konsekvensbedömning (DPIA) | produktion | Dataskyddsombud | Om och när den krävs |
| Identitetskontroll vid MFA-återställning | produktion | Systemägare | Rutin och godkännare |
| Återställningskonto | produktion | Systemägare/drift | Om det ska finnas, förvaring, testintervall |
| Kryptering av Data Protection-nyckelringen | produktion | Drift | Certifikat eller enbart filrättigheter + diskkryptering |
| Lokal lista över läckta lösenord | produktion | Informationssäkerhet | Om lösenord ska kontrolleras mot en offline-lista |
| Loggmottagare och incidentväg | produktion | Drift | Separat mottagare, bevarande, larm |
| RPO/RTO och backupmål | produktion | Drift | Se specifikationen avsnitt 20 |
| Vald IdP och gruppsynk | leverans B | Kommunens IT | Federation, gruppidentifierare, konfliktregler |
| Godkända utgivarnycklar | leverans D | Systemägare | Signeringsansvar och återkallelse |
