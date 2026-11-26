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

Driftloggar (journald) innehåller korrelations-ID och ibland IP-adress; bevarande styrs av serverns loggpolicy.

Utvecklings- och testdata är syntetiska. Testerna skapar konton med påhittade namn.
