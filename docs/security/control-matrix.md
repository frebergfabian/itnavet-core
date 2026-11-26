# Kontrollmatris

Utgångspunkt: OWASP ASVS 5.0, nivå 2. Matrisen är ordnad efter ASVS 5.0-kapitel. Exakta kravnummer ska föras in
och stämmas av mot den publicerade ASVS 5.0-texten i en separat genomgång; den genomgången är **inte gjord**.
Matrisen beskriver därför kontrollområden, vad som är implementerat och hur det verifierats.

Status: **Finns** = implementerat och verifierat med automatiskt test; **Delvis** = del finns; **Planerad** = leverans anges;
**Ej tillämplig** = funktionen finns inte.

| ASVS-kapitel | Kontroll | Status | Implementation | Verifiering |
|---|---|---|---|---|
| V1 Encoding and Sanitization | Parametriserad SQL överallt | Finns | Dapper-parametrar; vitlistade identifierare i `RuntimeGrants` | Unit: `Runtime_account_rejects...` |
| V1 | Kontextuell utdatakodning i UI | Finns (grund) | React-escaping, ingen `dangerouslySetInnerHTML` | Kodgranskning |
| V2 Validation and Business Logic | Längdgränser på inloggningsfält | Finns | `AuthEndpoints.LoginAsync` | `Overlong_input_is_rejected...` |
| V2 | Felaktig JSON ger 400, inte 500 | Finns | ASP.NET minimal API | `Malformed_json_does_not_cause_server_error` |
| V3 Web Frontend Security | CSP utan unsafe-inline/eval, frame-ancestors | Finns | `HttpSecurity.UseSecurityHeaders` | `Security_headers_are_set` |
| V3 | Cookies Secure, HttpOnly, SameSite, `__Host-` | Finns | `AuthSetup`, Antiforgery | `Session_cookie_has_secure_attributes` |
| V3 | CSRF-skydd | Finns | Antiforgery för alla ändrande `/api`-anrop | tre CSRF-tester |
| V3 | Inga hemligheter i webbläsarlagring | Finns | Token endast i minnet | E2E-kontroll (manuell körning, se releaseanteckning) |
| V4 API and Web Service | Enhetliga fel utan interna detaljer | Finns | ProblemDetails, korrelations-ID | `Api_errors_are_problem_details...` |
| V4 | OpenAPI med behörighetsskyddad Swagger | Planerad | B | – |
| V5 File Handling | Streamad uppladdning, gräns, vitlista med signatur, karantän, skanning, nedladdning som attachment i sandlåda, fil-ID kräver resurs | Finns | `AttachmentService`, `WorkEndpoints` | `Attachments_are_quarantined...`, `Unavailable_scanner...`, `Oversized_upload...`, `CaseIsolationTests` |
| V5 | Paketuppladdning: karantän, storlek, disk, arkivregler (zip-slip, länkar, dubbletter, typer, komprimeringsgrad) | Finns | `PackageService`, `ArchiveValidator` | `PackageSecurityTests` (SEC-07) |
| V15 | Signerade paket från förbetrodda nycklar; ingen kodladdning före installation | Finns | `PackageReader`, `TrustStore`, `ExtensionLoader` | SEC-07, SEC-10 |
| V15 | Godkännande bundet till plan och paket; uppdateraren omverifierar | Finns | `PackageService`, `UpdateEngine` | SEC-08 |
| V15 | Tillägg kan inte deklarera Core-permissions eller skapa beroendecykler | Finns | `ManifestRules`, `DependencyRules`, preflight | `ExtensionRulesTests`, SEC-09 |
| V16 | Installationsjournal läsbar efter krasch, återupptagning eller recovery_required | Finns | `UpdateEngine` | SEC-13 |
| V1 | Sanerad Markdown (ingen HTML, inga bilder, säkra länkar) | Finns | `SafeMarkdown` | `Comments_are_sanitized...` |
| V2 | Idempotens och unika ärendenummer | Finns | `CaseStore` | `Concurrent_creation_across_month_boundary...`, `Retries_with_same_idempotency_key...` (SEC-12) |
| V14 | CSV-export utan formelinjektion | Finns | `WorkEndpoints.Csv` | `Search_and_export_only_cover_visible_cases` |
| V6 Authentication | Lösenordslängd ≥ 12, inga teckenklasskrav | Finns | `ConfigureIdentity` | `Short_passwords_are_rejected` |
| V6 | Kontroll mot läckta lösenord | **Saknas** | Offline-krav; kräver lokal lista – öppet beslut | – |
| V6 | Skydd mot gissning, inget uppräkningsläckage | Finns | Spärr, hastighetsbegränsning, identiska svar | `Five_failures...`, `Unknown_account...` |
| V6 | MFA för administratörer | Finns | Tvingande TOTP | `First_login_requires_mfa_enrollment...` |
| V6 | TOTP engångsanvändning | Finns | `TotpReplayGuard` | `Second_login..._rejects_reused_code` |
| V6 | Återställningskoder hashade, engångs | Finns | `UserStore` | `Recovery_code_works_exactly_once`, `Totp_secret_and_recovery_codes_are_not_stored...` |
| V6 | Inga standardkonton | Finns | Serverlokal bootstrap | `Bootstrap_works_only_once` |
| V6 | Säker MFA-återställning | Finns | Serverlokal, orsak krävs, audit | `Server_local_mfa_reset...`, `Mfa_reset_requires_reason` |
| V7 Session Management | Inaktivitet 30 min, absolut 8 h | Finns | `SessionRules` | `Idle_session_expires...`, `Absolute_lifetime_is_enforced` |
| V7 | Återkallelse vid utloggning, lösenordsbyte, inaktivering | Finns | `SessionValidator` | `SessionTests` |
| V7 | Användaren ser och avslutar sina sessioner | Finns | `/api/v1/me/sessions` | `User_can_list_and_revoke...`, `Cannot_revoke_another_users_session` |
| V8 Authorization | Central beslutspunkt, neka som standard, Deny vinner | Finns | `AccessRules`, `IAccessEvaluator` | `AccessRulesTests`, `Direct_user_deny_wins...` |
| V8 | Ändrad behörighet slår igenom direkt | Finns | Ingen cache, kontroll per anrop | `Removed_role_assignment_takes_effect...` |
| V8 | Objekt- och organisationsnivå | Finns (register) | `AccessRules`, `AccessSqlFilter`, 404 för dolda objekt | `OrganisationIsolationTests`, `Sql_list_filter_matches_detail_decisions` |
| V8 | Skydd mot privilegieeskalering, delegering | Finns | `AssignmentPolicy`, förnyad inloggning | `DelegationTests`, `DelegationSecurityTests` |
| V8 | Mass assignment | Finns | Explicita DTO:er, vitlista för person-PUT | `Person_update_rejects_unknown_fields...` |
| V2 | Optimistisk samtidighet | Finns | Version + If-Match/ETag | `Person_update_rejects_unknown_fields_and_requires_current_version`, rolländring |
| V9 Self-contained Tokens | – | Ej tillämplig | Inga JWT; serversessioner | – |
| V10 OAuth and OIDC | Issuer, audience, signatur, state, nonce, PKCE | Finns | ASP.NET OIDC-hanterare, länkning på issuer+sub | `ExternalIdentityTests` (SEC-05) |
| V6 | Integrationsnycklar: rotation, återkallelse, hashade, aldrig admin | Finns | `ServiceIdentityStore`, `ApiKeyHandler` | `ServiceIdentityTests` (SEC-11) |
| V11 Cryptography | Endast plattformens kryptografi | Finns | Identity, Data Protection | Kodgranskning |
| V12 Secure Communication | TLS i Nginx, HTTPS även lokalt | Delvis | ADR 0007; Nginx-konfiguration i G | – |
| V13 Configuration | Hemligheter utanför Git; produktionsprofil nekar utvecklingsvärden; nyckelkatalogens rättigheter | Finns | `HostSetup` | Manuell kontroll; test planeras |
| V13 | Minsta rättighet för databaskonto | Finns | `RuntimeGrants` | `Runtime_account_cannot_run_ddl`, `RuntimePrivilegeDriftTests` |
| V13 | Beroenden låsta och sårbarhetskontrollerade | Finns | Central versionering, låsfiler, CI | CI |
| V14 Data Protection | `Cache-Control: no-store` för API | Finns | `UseSecurityHeaders` | `Security_headers_are_set` |
| V14 | Klienttillstånd tömt vid utloggning | Finns | `Clear-Site-Data`, minnesbaserad session | `Logout_revokes_the_session_on_the_server` |
| V15 Secure Coding and Architecture | Dokumenterad hotmodell och förtroendegränser | Finns | docs/security | – |
| V16 Security Logging and Error Handling | Audit för inloggning, MFA, spärr, sessioner, nekad åtkomst, bootstrap | Finns | `IAuditWriter` | flera integrationstester |
| V16 | Inga hemligheter i loggar | Finns | Endast säkra detaljer | `Admin_reads_audit..._without_secrets` |
| V16 | Audit kan inte ändras av appen | Finns | Runtimekonto endast SELECT/INSERT | `Runtime_account_cannot_rewrite_audit...` |
| V16 | Separat loggmottagare | Planerad | Driftbeslut | – |

## Obligatoriska acceptansfall (specifikationen avsnitt 17)

| ID | Status efter leverans A |
|---|---|
| SEC-01 | Verifierat (`OrganisationIsolationTests`, `CaseIsolationTests`): läsa, ändra, söka, räkna, exportera, kommentera, ladda upp och hämta bilagor. |
| SEC-02 | Verifierat i lista och detalj (`Role_allow_and_direct_user_deny...`, `Deny_on_subunit...`). |
| SEC-03 | Verifierat (`Removed_role_assignment_takes_effect...`, `Removed_assignment_stops_access_on_next_request`). |
| SEC-04 | Verifierat (`DelegationSecurityTests`, `DelegationTests`). |
| SEC-05 | Verifierat (`ExternalIdentityTests`): förfalskad issuer, okänd nyckel, fel audience, manipulerat state, callback utan start, saknade/ofullständiga/föråldrade grupper. |
| SEC-11 | Verifierat (`ServiceIdentityTests`). |
| SEC-18 | Verifierat (`Company_membership_under_municipality...`, `Unit_cannot_be_moved_to_another_organisation`, `Moving_unit_previews_inherited_rights...`). |
| SEC-06 | Verifierat: CSRF (inloggning, ärenden, uppladdning), mass assignment (person, ärende), SQL-injektion (sökning, sortering, identifierare), XSS (Markdown), fil-ID (`CaseIsolationTests`). |
| SEC-12 | Verifierat (`Concurrent_creation_across_month_boundary...`, `Retries_with_same_idempotency_key...`, `Exhausted_period...`). |
| SEC-17 | Verifierat (`JobTests`). |
| SEC-07 | Verifierat (`Tampered_unsigned_unknown_publisher_and_zip_slip...`, `Oversized_upload...`). |
| SEC-08 | Verifierat (`Changed_plan_or_package_invalidates_approval`, `Approval_is_rechecked...`). |
| SEC-09 | Verifierat (`Package_declaring_core_permission...`, `Package_with_dependency_cycle...`, `ExtensionRulesTests`). |
| SEC-10 | Verifierat (`Approval_and_install_require_their_own_rights...`). |
| SEC-13 | Verifierat (`RecoveryRequiredTests`, `InterruptedRunTests`). |
| SEC-16 | Delvis: installation från offlinepaket utan nätverk verifierad i testmiljö; helhetskontroll i leverans G. |
| SEC-14 | Leverans E/G. |
| SEC-15 | Leverans F (grund: inga data i webbläsarlagring efter utloggning är kontrollerat i E2E-körning). |
