# ADR 0008: Avgränsningar, delegering och listfiltrering

Status: Accepterat • Datum: 2026-11-26

## Beslut

- **Scope:** Global, Organisation, Organisationsenhet (med eller utan underenheter), Modul, Resurs. Global är
  alltid uttryckligt. Organisation omfattar aldrig andra organisationer – ett bolag under kommunen nås inte via
  kommunens scope. Enheter bär en materialiserad sökväg (`/rot/.../enhet/`) och kan inte flyttas mellan organisationer.
- **Roll × tilldelning:** en rolls rättighet gäller i snittet av rättighetens och tilldelningens avgränsning.
- **Beslut:** `AccessRules.Decide` – Deny vinner, ingen Allow ger Deny. Operation utan resurs kräver Global.
  Vyer och listor öppnas med "rättighet i någon avgränsning"; varje objekt prövas sedan för sig.
- **Listfiltrering:** `AccessSqlFilter` bygger ett SQL-villkor från samma scoperegler och läggs före COUNT och
  LIMIT. Ett randomiserat integrationstest jämför filtret med `AccessRules` på riktig MySQL.
- **Delegering:** en behörighetsadministratör får bara ge permissions inom avgränsningar hen har delegering för
  (`AssignmentPolicy`). Självändring nekas alltid. Global scope, skyddade roller och skyddade permissions kräver
  `core.access.global` och förnyad inloggning (lösenord + engångskod, 10 minuter). Skyddade roller kan aldrig
  gruppmappas. Att skapa delegeringar kräver `core.access.global`; skyddade permissions kan inte delegeras.
- **Systemroller** ändras bara av migrationer, inte via API.
- **Ingen behörighetscache.** Beslut läses från databasen per anrop (ADR 0005).

## Konsekvenser

Hierarkiändringar påverkar ärvda rättigheter. Flytt av enhet förhandsvisas (`preview`) och auditloggas.
