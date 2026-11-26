# ADR 0005: Serverlagrade sessioner och behörighetskontroll vid varje anrop

Status: Accepterat • Datum: 2026-11-26

## Sammanhang

Utloggning, kontoinaktivering, lösenordsbyte, MFA-återställning och borttagna privilegier ska återkalla åtkomst,
och behörighetsändringar ska slå igenom på nästa skyddade serveranrop.

## Beslut

- Sessionen är en rad i `core_user_session`. Cookien (`__Host-itnavet-session`, Secure, HttpOnly, SameSite=Strict,
  ingen beständig expiry) bär ett krypterat sessions-ID, användar-ID och säkerhetsstämpel.
- `SessionValidator` slår upp sessionen vid varje autentiserat anrop och avvisar den om den är återkallad,
  inaktiv i 30 minuter, äldre än 8 timmar, om kontot är inaktiverat eller om säkerhetsstämpeln ändrats.
  Senaste aktivitet skrivs högst en gång per minut.
- Behörigheter läses från databasen vid varje kontroll. Det finns ingen behörighetscache i leverans A, och därmed
  inget att invalidera. Införs en cache ska den nycklas på en behörighetsrevision (specifikationen avsnitt 5).
- `/api/v1/me` returnerar globalt tillåtna rättigheter för att gränssnittet ska kunna dölja appar; servern
  kontrollerar ändå varje anrop.

## Konsekvenser

- Två extra databasfrågor per skyddat anrop (session + rättighet). Godtagbart för målvolymen; mät innan cache införs.
- Bakgrundsjobb och långvariga anslutningar (leverans C) måste göra motsvarande kontroll vid exekvering.
