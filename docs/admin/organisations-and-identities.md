# Identiteter och inloggning

> Leverans A omfattar lokala administratörskonton. Organisationer, bolag, personer, IdP-inloggning och
> integrationsidentiteter tillkommer i leverans B och beskrivs då här.

## Konton

Ett konto är en autentiserbar identitet. Det har ett användarnamn (unikt, skiftlägesokänsligt), ett visningsnamn,
ett lösenord och tvåfaktorsinloggning. Konton raderas inte; de inaktiveras så att audit behåller sina referenser.

## Inloggning för administratörer

1. Användarnamn och lösenord.
2. Engångskod från Authenticator-app – eller en av tio återställningskoder.
3. Saknar kontot Authenticator registreras den direkt i steg 2. Ingen åtkomst ges innan dess.

Fem felaktiga försök (lösenord eller kod) spärrar kontot i 15 minuter. Felmeddelandet är detsamma oavsett om
kontot finns, är spärrat eller om lösenordet är fel.

## Sessioner

- Avslutas efter 30 minuters inaktivitet och senast åtta timmar efter inloggning.
- Under **Profil** ser du dina aktiva sessioner och kan avsluta dem, t.ex. en glömd inloggning på en annan dator.
- Byte av lösenord avslutar alla sessioner, även den aktuella.
- En administratör som förlorat sin Authenticator får MFA återställd av driften enligt
  [privilegierade förfaranden](../operations/privileged-access-procedures.md).

## Lösenord

Minst 12 tecken och minst 4 olika tecken. En lång fras (t.ex. fyra slumpvalda ord) rekommenderas framför korta
komplexa ord. Lösenordet kontrolleras inte mot listor över läckta lösenord, eftersom servern ska fungera utan internet.
