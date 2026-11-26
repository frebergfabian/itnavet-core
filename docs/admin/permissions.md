# Behörigheter

> Leverans A innehåller grundmodellen och de första rättigheterna. Behörighetsmatris, rolladministration,
> organisationsavgränsning, delegering och gruppmappning byggs i leverans B.

## Modell

- **Permission** – stabil nyckel, t.ex. `core.audit.read`. Nya permissions är otilldelade.
- **Roll** – namngiven uppsättning rättigheter.
- **Grant** – Allow eller Deny för en roll eller en användare, med avgränsning (scope).
- **Rolltilldelning** – kopplar användare, roll och avgränsning, valfritt med utgångstid.
- **Global** är ett uttryckligt scope. En rättighet utan avgränsning tolkas aldrig som global.

Beslutsordning: aktiv session och aktivt konto krävs; matchande Deny vinner över Allow; utan matchande Allow nekas
åtkomst. Avgränsningar som ännu inte är implementerade (organisationsenhet, modul) nekar alltid.

## Rättigheter i leverans A

| Permission | Ger | Skyddad |
|---|---|---|
| `core.admin.access` | Öppna administrationen. Krävs **utöver** den specifika rättigheten för varje adminfunktion. | ja |
| `core.audit.read` | Läsa säkerhetsaudit. | ja |
| `core.system.status.read` | Läsa detaljerad driftstatus. | ja |

## Systemroller

| Roll | Avsikt | Rättigheter i A |
|---|---|---|
| **Sysadmin – DANGER** (`core.sysadmin`) | Full teknisk administration. Kan ändra systemets säkerhet. Ges aldrig genom gruppmappning och aldrig automatiskt. Ger inte läsrätt till verksamhetsdata. | alla tre ovan, Global |

Moduleadmin, Pluginadmin, Behörighetsadministratör och Uppdateringsgodkännare skapas när deras permissions finns
(leverans B, D och E).
