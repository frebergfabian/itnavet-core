# ADR 0009: IdP via OpenID Connect och integrationsidentiteter

Status: Accepterat • Datum: 2026-11-26

## IdP

- ASP.NET Cores OpenID Connect-hanterare per konfigurerad provider (`IdentityProviders:<nyckel>`): authorization
  code + PKCE, `response_mode=query`, validering av issuer, audience, signatur, state och nonce sköts av hanteraren.
- Core länkar på verifierad issuer + `sub`. E-post och namn används aldrig för länkning; olika IdP:er länkas
  aldrig automatiskt. Nya konton skapas bara om `AllowAccountCreation` är satt.
- Gruppanspråk (stabila ID) ersätts helt vid varje inloggning. Saknat, ofullständigt (overage) eller äldre än
  `Identity:GroupClaimMaxAgeHours` (12 h) ger **ingen** gruppbaserad åtkomst. Ett synkfel kan bara minska åtkomst.
- Federerade sessioner (`amr=ext`) når aldrig `/api/v1/admin`; administration kräver lokal inloggning med MFA.
- AD kopplas via kommunens federation (Entra ID/ADFS) som OIDC. En separat katalogadapter (LDAP) är inte byggd.
- Verifierat mot en OIDC-testprovider i testsviten. **Öppet beslut:** vald IdP och verifiering mot den.

## Integrationsidentiteter

- Ägare, ändamål, utgångstid (högst ett år), direkta rättigheter med avgränsning. Skyddade permissions kan inte ges.
- Opaka nycklar `itn_<prefix>_<256 bitar>` visas en gång, lagras som SHA-256, uppslag på prefix, tidskonstant
  jämförelse. Flera samtidiga nycklar för rotation; återkallelse gäller direkt.
- Endast i headern `Authorization: ApiKey ...`. Inte i URL, cookie eller logg. Ingen åtkomst till `/admin` eller `/me`.
- API-nyckelanrop undantas från CSRF (inga omgivande inloggningsuppgifter). Hastighetsbegränsning gäller per identitet.
- Ingen egen OAuth-server byggs.
