# Hotmodell

Version: leverans A (0.1.0), 2026-11-26. Uppdateras i varje leverans som ändrar en förtroendegräns.
Metod: tillgångar → aktörer → hot per gräns (STRIDE som stöd) → åtgärd → verifiering. Status anger vad som
faktiskt finns i koden; planerade åtgärder anges med leverans.

## Tillgångar

| Tillgång | Skyddsbehov |
|---|---|
| Administratörskonton och deras sessioner | Konfidentialitet, riktighet – ger kontroll över plattformen |
| Behörighetsdata (roller, tilldelningar) | Riktighet – fel ger åtkomst till annan organisations data |
| TOTP-hemligheter, återställningskoder, lösenordshashar | Konfidentialitet |
| Data Protection-nyckelring | Konfidentialitet – ger förmåga att förfalska cookies och läsa TOTP-hemligheter |
| Säkerhetsaudit | Riktighet, tillgänglighet |
| Verksamhetsdata (från leverans C) | Konfidentialitet, riktighet, separering mellan kommun och bolag |
| Tilläggspaket och signeringsnycklar (från leverans D) | Riktighet – betrodd kod körs i processen |

## Aktörer

| Aktör | Förmåga |
|---|---|
| Anonym på nätet | Når inloggningssidan och publika hälsokontroller |
| Inloggad användare utan adminrätt | Har en giltig session |
| Delegerad administratör (leverans B) | Har vissa adminrättigheter |
| Integration med API-nyckel (leverans B) | Anropar API utan interaktiv session |
| Skadlig webbplats | Kan få användarens webbläsare att göra anrop (CSRF), rama in sidor |
| Driftadministratör / angripare med serveråtkomst | Skal, databas, filsystem – utanför plattformens skydd |
| Leverantör av tillägg (leverans D) | Levererar kod som körs i processen |

## Hot och åtgärder

| ID | Hot | Åtgärd | Status | Verifiering |
|---|---|---|---|---|
| T01 | Lösenordsgissning / credential stuffing | MFA tvingande; spärr 5/15 min; hastighetsbegränsning per IP | Finns | `Five_failures_lock...`, `Brute_forcing_totp_locks...` |
| T02 | Uppräkning av konton | Identiska svar och dummy-hashning | Finns | `Unknown_account_and_wrong_password_give_identical_responses` |
| T03 | Permanent utelåsning av annan användare | Tidsbegränsad spärr; MFA-återställning serverlokalt | Finns | `Five_failures_lock...` (15 min) |
| T04 | Stöld/återanvändning av TOTP-kod | Engångsskydd per kod; kort delsteg | Finns | `Second_login_requires_totp_and_rejects_reused_code` |
| T05 | Stulen sessionscookie | HttpOnly, Secure, SameSite=Strict; serversession med inaktivitet/absolut gräns; användaren kan avsluta sessioner | Finns | `SessionTests` |
| T06 | Åtkomst kvar efter utloggning/lösenordsbyte/inaktivering | Serverkontroll per anrop, säkerhetsstämpel | Finns | `Logout_revokes...`, `Password_change_revokes...`, `Deactivated_account...`, `Server_local_mfa_reset...` |
| T07 | CSRF | Antiforgery-token för alla ändrande anrop + SameSite=Strict | Finns | `AuthenticationSecurityTests` (tre CSRF-fall) |
| T08 | Clickjacking | `frame-ancestors 'none'`, `X-Frame-Options: DENY` | Finns | `Security_headers_are_set` |
| T09 | XSS | React-escaping, CSP utan inline/eval, ingen HTML från servern | Finns (grund) | `Security_headers_are_set`; fler fall när användartext visas (C) |
| T10 | Inloggning utan MFA via delsteg | Delstegscookie ger bara MFA-endpoints; annat schema än session | Finns | `Password_step_gives_no_access...`, `Partial_cookie_cannot_be_used_as_session_cookie` |
| T11 | Ny MFA-hemlighet utan kontroll | Registrering endast för konto utan MFA, i delsteg efter lösenord | Finns | `Password_step_gives_no_access...` |
| T12 | Obehörig adminåtkomst | `core.admin.access` + specifik permission, Deny vinner, utvärdering per anrop | Finns | `AuthorizationSecurityTests` |
| T13 | Privilegieeskalering via roll-/grupphantering | Delegering, självändring nekas, skyddat kräver global rätt + förnyad inloggning, skyddade roller aldrig via grupp | Finns | SEC-04 |
| T14 | Bootstrap används igen för att skapa admin | Engångsflagga under lås, endast serverlokalt | Finns | `Bootstrap_works_only_once` |
| T15 | SQL-injektion | Parametriserad SQL; vitlistade identifierare i GRANT | Finns | `Runtime_account_rejects_anything_but_user_at_host`; endpointtester i B/C |
| T16 | App kör DDL eller ändrar audit vid sårbarhet | Runtimekonto med tabellrättigheter, readiness larmar vid breda rättigheter | Finns | `PlatformSecurityTests`, `RuntimePrivilegeDriftTests` |
| T17 | Ändrad eller halvkörd migration | Checksumma, journal, recovery_required | Finns | `MigrationJournalTests` |
| T18 | Läckage av interna fel | ProblemDetails utan stackspår; korrelations-ID | Finns | `Api_errors_are_problem_details...` |
| T19 | Logginjektion via korrelations-ID | Strikt format, annars nytt ID | Finns | `Unsafe_correlation_id_is_replaced` |
| T20 | Hemligheter i audit/loggar | Endast säkra detaljer; inga lösenord, koder eller hemligheter | Finns | `Admin_reads_audit_with_login_events_and_without_secrets` |
| T21 | Läsning av TOTP-hemlighet/återställningskoder ur databasdump | Data Protection respektive hashning | Finns | `Totp_secret_and_recovery_codes_are_not_stored_in_plain_text` |
| T22 | Förlust av nyckelring | Backup av nyckelkatalog; MFA-återställning som reserv | Dokumenterat | SEC-14 (E/G) |
| T23 | Förfalskad `X-Forwarded-For` | Godtas endast från `Network:KnownProxies` | Finns | Manuell konfigurationsgranskning |
| T24 | Åtkomst mellan organisationer (kommun/bolag) | Organisations-ID på alla objekt, server-side filtrering, 404 för dolda | Finns (register), C för ärenden | SEC-01, SEC-18 |
| T27 | Förfalskad eller manipulerad IdP-inloggning | OIDC-hanterarens validering, länkning på issuer+sub | Finns | SEC-05 |
| T28 | Gruppsynkfel ger för bred åtkomst | Ofullständiga/saknade/föråldrade anspråk ger ingen gruppåtkomst | Finns | SEC-05 |
| T29 | Stulen integrationsnyckel | Hashad lagring, utgångstid, rotation, omedelbar återkallelse, aldrig admin | Finns | SEC-11 |
| T25 | Skadligt tilläggspaket | Signatur mot förbetrodd nyckel, karantän, ingen kodladdning före godkännande | Planerad | SEC-07–SEC-10 (D/E) |
| T26 | Angripare med serveråtkomst | Utanför plattformens skydd; separat loggmottagare, driftkontroller | Dokumenterat | [förtroendegränser](trust-boundaries-and-plugins.md) |

## Kvarstående risker i leverans A

- Lösenord kontrolleras inte mot läckta lösenord (ingen internetåtkomst). MFA är huvudskyddet.
- Nyckelringen lagras okrypterad på disk; skyddet är filrättigheter och diskkryptering.
- Hastighetsbegränsning är per IP-adress och processlokal (en instans).
- Ingen separat loggmottagare – audit kan ändras av en databasadministratör.
- Ingen penetrationstest eller extern granskning har gjorts.
