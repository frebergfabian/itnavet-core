# Autentisering och auktorisering

Beslut och motiveringar: ADR [0004](../adr/0004-local-admin-authentication.md),
[0005](../adr/0005-sessions-and-authorisation-checks.md), [0007](../adr/0007-https-in-development.md).

## Autentisering

| Egenskap | Implementation | Kod |
|---|---|---|
| Lösenordshashning | ASP.NET Core Identity `PasswordHasher` (PBKDF2) | `UserStore`, Identity |
| Lösenordspolicy | ≥ 12 tecken, ≥ 4 unika, inga teckenklassregler | `InfrastructureServices.ConfigureIdentity` |
| MFA | TOTP (RFC 6238) via Identity, tvingande för lokala konton | `AuthEndpoints` |
| TOTP-hemlighet | Data Protection, nycklar utanför databas och Git; visas bara vid registrering | `UserStore.SetAuthenticatorKeyAsync` |
| Återanvändning av TOTP | unik nyckel per konto och kod i 5 minuter | `TotpReplayGuard` |
| Återställningskoder | 10 st, hashade, engångs, låst inlösen | `UserStore.RedeemCodeAsync` |
| Spärr | 5 fel → 15 min, gemensam räknare för lösenord och kod | Identity lockout |
| Uppräkningsskydd | identiska svar, dummy-hashning för okända konton | `AuthEndpoints.LoginAsync` |
| Hastighetsbegränsning | 20/min per klientadress för inloggningsendpoints | `HostSetup` |
| Bootstrap | serverlokal, engångs, inget standardlösenord | `BootstrapService`, `CommandLine` |
| MFA-återställning | serverlokal, kräver orsak, audit, återkallar sessioner | `BootstrapService.ResetMfaAsync` |

## Sessioner

| Egenskap | Värde |
|---|---|
| Cookie | `__Host-itnavet-session`, Secure, HttpOnly, SameSite=Strict, Path=/, ingen Domain, ingen beständig expiry |
| Innehåll | krypterat (Data Protection): användar-ID, sessions-ID, säkerhetsstämpel, `amr` |
| Serverkontroll | vid varje anrop: sessionen finns och är inte återkallad, inaktivitet < 30 min, ålder < 8 h, kontot aktivt, stämpeln oförändrad |
| Återkallelse | utloggning, användarens egen avslutning, lösenordsbyte, MFA-återställning, inaktivering, utgång |
| Klienttillstånd | ingen token i localStorage/sessionStorage; CSRF-token endast i minnet; `Clear-Site-Data` vid utloggning |

## CSRF

ASP.NET Antiforgery. Cookie `__Host-itnavet-csrf` + headern `X-CSRF-TOKEN` krävs för alla ändrande `/api`-anrop,
även inloggning. Token är bunden till identiteten. SameSite=Strict är ett andra skydd.

## Auktorisering

`IAccessEvaluator` (Core) är den enda beslutspunkten. Endpoints anger `RequirePermission("nyckel")`; hela
`/api/v1/admin` kräver dessutom `core.admin.access`. Beslutet läses från databasen vid varje anrop och nekade försök
skrivs till audit som `authz.denied` med orsak.

Klienten får aldrig styra vem den är eller vilka rättigheter den har: användar-ID kommer från den validerade
sessionen, aldrig från request body eller query.

## Inte i leverans A

IdP/OIDC, gruppmappning, organisationsavgränsning, delegering, integrationsnycklar och förnyad autentisering
för skyddade åtgärder (leverans B). Tills dess finns inga API:er för att ändra roller eller tilldelningar, så
privilegieeskalering via API är inte möjlig – tilldelningar görs endast genom bootstrap.
