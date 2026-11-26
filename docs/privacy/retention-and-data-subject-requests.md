# Bevarande och registrerades rättigheter

## Bevarande

Inga gallringstider är hårdkodade. Tider som inte är beslutade visas som **ej konfigurerade**. Automatisk gallring
aktiveras först när en beslutad policy finns och jobbmotorn (leverans C) kan köra den.

| Uppgift | Föreslagen utgångspunkt för beslut | Beslutad |
|---|---|---|
| Utgångna sessioner (`core_user_session`) | kort tid, t.ex. 30–90 dagar, eftersom IP och user agent lagras | Nej |
| Säkerhetsaudit | styrs av kommunens informationssäkerhetskrav och eventuella arkivkrav | Nej |
| Inaktiverade administratörskonton | bevaras så länge audit refererar till dem | Nej |

## Registrerades rättigheter

Verktyg för att hitta och exportera uppgifter om en person via behöriga handläggare och registrerade modulkontrakt
byggs i leverans C. I leverans A finns uppgifterna om ett administratörskonto i tabellerna ovan och kan tas fram av
driften med SQL vid en begäran. Radering av ett konto som förekommer i audit kräver ett beslut om hur audit
hanteras (pseudonymisering eller bevarande med stöd av rättslig förpliktelse) – **öppet beslut**.

Soft delete (inaktivering) är inte gallring. Data i säkerhetskopior löper ut enligt backupens bevarandetid, som
dokumenteras med backupförfarandet (leverans E/G).
