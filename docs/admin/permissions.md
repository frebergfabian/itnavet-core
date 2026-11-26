# Behörigheter

## Modell

| Begrepp | Betydelse |
|---|---|
| Permission | Stabil nyckel, t.ex. `core.people.read`. Nya permissions är otilldelade. Skyddade permissions är märkta. |
| Roll | Namngiven uppsättning Allow/Deny med avgränsning. Systemroller ändras bara av releaser. |
| Tilldelning | Konto + roll + avgränsning, valfri utgångstid. Rollens rättighet gäller i snittet av båda avgränsningarna. |
| Direkt rättighet | Allow eller Deny direkt på konto eller integrationsidentitet. |
| Gruppmappning | Extern grupp (stabilt ID från IdP) → roll + avgränsning. Aldrig skyddade roller. |
| Delegering | Vad en behörighetsadministratör får dela ut: permission + avgränsning. |

Avgränsningar: **Global**, **Organisation** (endast den organisationen – aldrig bolag under kommunen),
**Enhet** (med eller utan underenheter), **Modul**, **Resurs**.

Beslut: aktiv identitet krävs → matchande Deny vinner → utan Allow nekas. Samma regel i listor (filtreras före
antal och sidor), detaljer, export, filer och jobb.

## Systemroller

| Roll | Avsikt |
|---|---|
| **Sysadmin – DANGER** (`core.sysadmin`) | Teknisk administration: organisationer, konton, roller, delegering, globala rättigheter, integrationer, audit, driftstatus. Ingen läsrätt till verksamhetsdata. Skyddad, aldrig via grupp. |
| Behörighetsadministratör (`core.permission_admin`) | Kontosökning, roller (läsa), tilldelning inom delegering, effektiv åtkomst. Tilldelas med avgränsning, t.ex. ett bolag. |
| Moduleadmin, Pluginadmin, Uppdateringsgodkännare | Se [tillägg och offlineuppdateringar](extensions-and-offline-updates.md). |

## Skydd mot privilegieeskalering

- Ingen kan ändra sina egna rättigheter.
- En behörighetsadministratör kan bara ge permissions och avgränsningar som finns i hens delegering, även via gruppmappning.
- Global avgränsning, skyddade roller och skyddade permissions kräver `core.access.global` (DANGER) **och** förnyad
  inloggning med lösenord och engångskod inom 10 minuter.
- Delegeringar skapas bara av den som har `core.access.global`; skyddade permissions kan inte delegeras.
- Alla ändringar och alla nekade försök skrivs till audit.

## Arbetsflöde

1. **Matris** (`GET /api/v1/admin/matrix`): permissions som rader, roller som kolumner, Allow/Deny och avgränsning i cellerna.
2. **Ändra roll:** skicka med `preview: true` för att se tillagda/borttagna rättigheter och antal berörda konton, spara sedan med `If-Match`.
3. **Tilldela:** `preview: true` visar vad tilldelningen ger och om den får göras (`refusal`).
4. **Effektiv åtkomst** (`/admin/users/{id}/effective-access`) och **utvärdering** (`/admin/permissions/evaluate`) förklarar
   varför ett konto får eller inte får något (roll, grupp, direkt, explicit avslag).
