# Tillägg och offlineuppdateringar

Målservern behöver ingen internetåtkomst. Paket byggs och signeras på en annan maskin och förs över till servern.

## Roller

| Roll | Får |
|---|---|
| Moduleadmin | Ladda upp och validera **modulpaket**, slå av/på moduler |
| Pluginadmin | Samma för **pluginpaket** |
| Uppdateringsgodkännare | Godkänna och begära installation av modul- och pluginpaket |
| Sysadmin – DANGER | Allt ovan samt Core-uppdateringar och underhållsläge |

Varje steg har egen permission (`core.packages.<typ>.upload|validate|approve|install|disable|uninstall`). Godkännande och
installation kräver förnyad inloggning. En person med båda rättigheterna får både ladda upp och godkänna (tvåpersonsprincip
är ett framtida konfigurationsval).

## Flöde

1. **Ladda upp** (`POST /api/v1/admin/packages/{module|plugin|core}/upload`, multipart). Paketet streamas till karantän
   (`Packages:QuarantinePath`) med storleks- och diskkontroll och görs skrivskyddat. Status `uploaded`.
2. **Validera** (`POST /packages/{id}/validate`). Arkivregler, signatur mot tillitslistan, alla filhashar, strikt manifest,
   skanning, beroenden, prefix och migrationer – utan att packa upp till disk eller ladda kod. Resultat: `rejected` med
   rapport, eller en **installationsplan** och status `awaiting_approval`.
3. **Granska planen**: nya permissions, ärendetyper, scheman, migrationer (med hash), beroenden, påverkade tillägg,
   omstart, underhållsläge och återställningsförutsättningar.
4. **Godkänn** (`POST /installation-plans/{id}/approve` med planens hash). Godkännandet binds till planens hash, paketets
   hash och konfigurationsrevisionen. Ändras plan, paket eller konfiguration krävs ett nytt godkännande.
5. **Begär installation** (`POST /installation-plans/{id}/runs`). Webbappen installerar aldrig själv.
6. **Uppdateraren** (`ITNavet.Updater run-pending`, eget Linux-konto via systemd-timer) verifierar allt igen – inklusive
   att godkännaren fortfarande har rätten – och kör: underhållsläge → återställningspunkt → uppackning med hashkontroll →
   migrationer → registrering → omstart → readiness → underhållsläge av. Varje steg journalförs
   (`GET /installation-runs/{id}/steps`).
7. Tillägget laddas vid omstarten. Navigation och API finns därefter för den som har rättigheterna.

Status: `uploaded`, `validated`, `rejected`, `awaiting_approval`, `approved`, `installing`, `installed`, `failed`,
`recovery_required`.

## Avstängning och avinstallation

`POST /api/v1/admin/extensions/{id}/disable|enable` gäller efter omstart. Avstängning nekas om ett aktivt tillägg beror på
det; påslagning nekas om beroenden är avstängda. Avstängning raderar inga data. Gallring av ett tilläggs data är en separat,
behörighetsstyrd åtgärd som inte är byggd (öppet beslut). Ominstallation av samma paket skapar inga dubbla migrationer,
permissions eller jobb.

## Referenstilläggen

`se.itnavet.reference` (modul) och `se.itnavet.filetransport` (plugin) används i utveckling och test och installeras inte i
produktion. Bygg dem med `ops/dev/build-reference-extensions.sh`.
