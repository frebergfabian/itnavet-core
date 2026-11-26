# Privilegierade förfaranden

Förfarandena kräver skalåtkomst till servern som appens Linux-konto (eller root via sudo) och åtkomst till
driftkonfigurationen. Det finns ingen webbväg till dem. Varje körning skrivs till säkerhetsaudit med
operatörens konto och servernamn (`technical_identity`).

## Etablera första Sysadmin

Görs en gång per installation, efter `migrate`.

```bash
sudo -u itnavet /opt/itnavet/current/ITNavet.Host bootstrap-admin --username fornamn.efternamn --display-name "Förnamn Efternamn"
```

- Kontot är personligt. Använd inte ett gemensamt "admin"-konto.
- Lösenordet anges av personen själv vid terminalen (inget eko) eller överlämnas säkert och byts vid första inloggningen.
- Vid första inloggningen måste personen registrera Authenticator och spara återställningskoderna.
- En andra körning nekas och loggas som `bootstrap.rejected`.

Avbryts kommandot efter att kontot skapats men innan rolltilldelningen sparats finns ett konto utan rättigheter
och bootstrap är inte slutförd. Kör kommandot igen med ett annat användarnamn; det rättighetslösa kontot
inaktiveras via administrationen (leverans B).

## Återställa MFA (förlorad Authenticator)

Används när en administratör saknar både Authenticator och återställningskoder.

1. Verifiera personens identitet enligt organisationens rutin (öppet beslut: rutin och godkännare).
2. Registrera ett ärende och ange ärendenumret som orsak.
3. Kör:

```bash
sudo -u itnavet /opt/itnavet/current/ITNavet.Host reset-mfa --username fornamn.efternamn --reason "ÄRENDE-2611-00042 förlorad telefon, identitet kontrollerad av NN"
```

Effekt: MFA avstängd, TOTP-hemlighet och återställningskoder borttagna, säkerhetsstämpel bytt, spärr nollställd,
alla sessioner återkallade. Personen måste registrera ny Authenticator vid nästa inloggning. Händelsen
`auth.mfa.reset` innehåller orsaken.

## Återställningskonto

Specifikationen tillåter ett separat återställningskonto som driften upprättar med dokumenterad förvaring och
testad återställningsrutin. Det skapas på samma sätt som ett vanligt personligt konto när rolladministrationen
finns (leverans B). **Öppet beslut:** om kontot ska finnas, var dess lösenord och återställningskoder förvaras och hur
ofta rutinen testas. Ansvarig: systemägaren.
