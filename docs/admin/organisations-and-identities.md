# Organisationer och identiteter

## Begrepp

| Begrepp | Beskrivning |
|---|---|
| Installation | En driftsatt IT-NAVET. Omfattar en kommun och dess bolag. |
| Organisation | Kommunen eller ett kommunalt bolag. Varje bolag är en egen dataavgränsning. |
| Organisationsenhet | Sektor, avdelning, skola m.m. inom en organisation. Kan flyttas inom organisationen, aldrig till en annan. |
| Plats | Adress → byggnad → våning → rum. Gemensam (utan organisation) eller ägd av en organisation. |
| Person | Verksamhetsreferens: namn, kontaktuppgifter, hemvist. Inga personnummer. Behöver inget konto. |
| Konto | Autentiserbar identitet: lokalt (lösenord + Authenticator) eller federerat (IdP). Kan kopplas till en person. |
| Integrationsidentitet | Maskinidentitet för integrationer, med ägare, ändamål, utgångstid och API-nycklar. |

Organisatorisk hemvist ger ingen åtkomst. Åtkomst ges bara genom rättigheter (se [behörigheter](permissions.md)).
Att byta organisation i gränssnittet är ett filter; servern kontrollerar varje objekt.

## Ändra hierarkin

Flytt av enhet görs med förhandsvisning: `POST /api/v1/organisation-units/{id}/move` med `preview: true` visar vilka
tilldelningar, rättigheter, gruppmappningar och delegeringar med "inklusive underenheter" som börjar eller slutar gälla.
Spara med `preview: false` och `If-Match`. Inaktivering bevarar historik.

## Inloggning

- **Administratörer:** lokalt konto, lösenord + Authenticator, se tidigare avsnitt i [säkerhetsdokumentationen](../security/authentication-and-authorisation.md).
- **Medarbetare:** kommunens IdP via OpenID Connect (`IdentityProviders:<nyckel>` i konfigurationen). Kontot länkas på
  IdP:ns issuer och användarens stabila ID – aldrig på e-post. Grupper mappas till roller med avgränsning.
- Federerade sessioner kan aldrig nå administrationen.

## Personimport från katalog

`POST /api/v1/people/import` (permission `core.people.import`, normalt en integrationsidentitet):

- matchar på (källa, externt ID);
- katalogen äger **namn, e-post, hemvist och aktivstatus**; **telefon** ägs lokalt och skrivs aldrig över;
- katalogägda fält kan inte ändras lokalt;
- en lokal person med samma e-post länkas inte automatiskt utan rapporteras som konflikt;
- senaste synk sparas per person (`lastSyncedAt`).

## Integrationsidentiteter

Skapas under `/api/v1/admin/service-identities` (Sysadmin). Rättigheter ges med `/api/v1/admin/grants`
(`serviceIdentityId`). Nyckeln visas **en gång**. Rotation: skapa ny nyckel, byt i integrationen, återkalla den gamla.
Anrop: `Authorization: ApiKey itn_...`.
