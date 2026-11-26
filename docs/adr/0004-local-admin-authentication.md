# ADR 0004: Lokal administratörsinloggning

Status: Accepterat • Datum: 2026-11-26

## Sammanhang

Admininloggning ska ha användarnamn, lösenord och Authenticator, fungera utan IdP och använda etablerade
identitetsfunktioner. Första Sysadmin ska skapas serverlokalt en gång, utan standardlösenord.

## Beslut

- **ASP.NET Core Identity** (`AddIdentityCore`) för lösenordshashning (PBKDF2 enligt Identitys v3-format), TOTP
  (`AuthenticatorTokenProvider`, RFC 6238), återställningskoder och spärrning. Endast authenticator-tokenprovidern
  registreras; e-post- och SMS-providers används inte.
- **TOTP-hemligheten** skyddas med ASP.NET Data Protection (syfte `ITNavet.Identity.AuthenticatorKey.v1`) innan
  den lagras. Nyckelringen ligger i `DataProtection:KeysPath`, utanför databasen och Git.
- **Återställningskoder** (10 st) hashas med Identitys lösenordshashning och markeras använda i en låst transaktion.
- **Återanvändning av TOTP-kod** inom giltighetsfönstret förhindras med en unik nyckel i `core_user_totp_use`
  (Identitys verifiering accepterar flera tidssteg och har inget eget skydd).
- **Flöde:** lösenord → kortlivad delstegscookie (10 min) → TOTP eller återställningskod → session. Konto utan MFA
  tvingas registrera Authenticator innan någon session skapas. Lösenord ensamt ger aldrig åtkomst.
- **Spärr:** 5 misslyckade försök (lösenord eller kod) ger 15 minuters spärr. Alla felvägar ger samma svar;
  okända konton får en dummy-hashning för jämn svarstid.
- **Lösenordspolicy:** minst 12 tecken, minst 4 olika tecken, inga teckenklassregler. Kontroll mot läckta lösenord
  saknas eftersom servern ska fungera utan internet (öppen punkt i kontrollmatrisen).
- **Bootstrap:** `ITNavet.Host bootstrap-admin` kör på servern, läser lösenordet från terminalen utan eko och
  fungerar en gång (`core_installation.bootstrap_completed_at`, `GET_LOCK`). Kontot får rollen Sysadmin och måste
  registrera MFA vid första inloggningen.
- **MFA-återställning:** `ITNavet.Host reset-mfa --username U --reason "ärende"` på servern, auditloggat, återkallar
  alla sessioner. Ingen konfigurationsflagga kan kringgå MFA.

## Konsekvenser

- IdP-inloggning (leverans B) kopplas in via ett provider-kontrakt; den lokala vägen finns kvar oberoende av IdP.
- Säkerhetskopiering måste omfatta nyckelkatalogen, annars kan TOTP-hemligheter inte läsas efter restore och alla
  administratörer behöver MFA-återställning.
