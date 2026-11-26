# Datainventering

Version: leverans A. Listan omfattar uppgifter som Core faktiskt lagrar i denna version. Den uppdateras i varje
leverans som lägger till fält. Informationsklassning görs av kommunen (öppet beslut).

| Tabell | Personuppgifter | Ändamål | Källa | Åtkomst i plattformen | Bevarande |
|---|---|---|---|---|---|
| `core_user` | användarnamn, visningsnamn; lösenordshash, skyddad TOTP-hemlighet, spärrstatus | Inloggning och ansvarsspårning för administratörer | Bootstrap/administration | Kontot själv (profil); Sysadmin via audit-referens | Så länge kontot finns; konton inaktiveras, raderas inte (öppet beslut om gallring) |
| `core_user_recovery_code` | hashade koder | Återställning av MFA | Genereras | Ingen läsåtkomst via API | Tills nya koder genereras eller MFA återställs |
| `core_user_totp_use` | hash av använd kod, tidpunkt | Hindra återanvändning | Inloggning | Ingen | Rensas efter 5 minuter |
| `core_user_session` | IP-adress, webbläsarens user agent, tider, inloggningsmetod | Sessionshantering; låta användaren se och avsluta sina sessioner | Inloggning | Kontot själv | **Ej konfigurerat** – rader ligger kvar efter utgång. Gallringsjobb kräver beslut och jobbmotor (C). |
| `core_audit_event` | aktörens konto-ID, IP-adress, operation, säker detaljbeskrivning (t.ex. användarnamn vid bootstrap, orsak vid MFA-återställning) | Säkerhetsaudit, incidentutredning | Plattformen | `core.audit.read` | **Ej konfigurerat** – egen bevaranderegel krävs (specifikationen avsnitt 14) |
| `core_role_assignment`, `core_permission_grant` | konto-ID | Behörighetsstyrning | Administration | Admin | Så länge tilldelningen gäller; historik i audit |

| `core_organisation`, `core_organisation_unit`, `core_place` | inga (organisationsuppgifter) | Organisationsstruktur och avgränsning | Administration | `core.organisations.read`, `core.places.read` | Så länge organisationen finns; inaktivering bevarar historik |
| `core_person` | namn, e-post, telefon, hemvist, katalog-ID | Verksamhetsreferens för ärenden och moduler | Lokal registrering eller katalogimport | `core.people.read` på hemvisten | **Ej konfigurerat** |
| `core_external_identity`, `core_user_external_group` | IdP-issuer, subject, grupp-ID, senaste inloggning | Kontolänkning och gruppbaserad åtkomst | IdP vid inloggning | Ingen läsåtkomst via API (används i behörighetsbeslut) | Grupper ersätts vid varje inloggning |
| `core_service_identity`, `core_service_key` | ägarens konto-ID | Integrationer | Administration | `core.service_identities.manage` | Så länge identiteten finns |

| `core_case`, `core_case_history` | titel/beskrivning i fritext (kan innehålla personuppgifter), ansvarig, personreferens | Gemensamma ärenden | Handläggare, integrationer | Ärendetypens läsrätt | **Ej konfigurerat** |
| `core_comment`, `core_comment_revision` | fritext, författare | Kommunikation i ärenden | Handläggare | Läsrätt; interna kräver särskild rätt | **Ej konfigurerat** |
| `core_attachment` + filer | filinnehåll, filnamn, uppladdare | Underlag i ärenden | Handläggare | Läsrätt på resursen | **Ej konfigurerat**; borttagning är mjuk (fil finns kvar tills gallring beslutas) |
| `core_notification` | mottagare, ärendenummer | Information till handläggare | Systemet | Mottagaren | **Ej konfigurerat** |
| `core_job`, `core_outbox` | ID:n, ev. principal-ID | Driftmekanik | Systemet | `core.jobs.read` | Rensning ej konfigurerad |

Registerutdrag: `GET /api/v1/admin/people/{id}/export` sammanställer personpost, konto, ärenden som utdragsgöraren får
läsa (övriga redovisas som antal) och moduldata via `IPersonDataContributor`. Utdraget auditloggas.

Driftloggar (journald) innehåller korrelations-ID och ibland IP-adress; bevarande styrs av serverns loggpolicy.

Utvecklings- och testdata är syntetiska. Testerna skapar konton med påhittade namn.
