# Förtroendegränser

## Gränser i leverans A

| Gräns | Vad som skyddar | Vad som inte skyddas |
|---|---|---|
| Webbläsare → Nginx/app | TLS, cookies med Secure/HttpOnly/SameSite=Strict, CSRF, CSP, inloggning med MFA, behörighetskontroll per anrop | En komprometterad klientdator med aktiv session |
| App → databas | Runtimekonto utan DDL och utan ändringsrätt i audit, journal och behörighetskatalog | Appen kan läsa och ändra verksamhetstabeller; en sårbarhet i appen ger samma åtkomst |
| Migreringskonto | Används bara av `migrate` | Den som har lösenordet har full makt över databasen |
| Server (skal, root, filsystem) | Linux-konton, filrättigheter (nyckelkatalog 0700) | Den som har root, databasens administratörskonto eller nyckelkatalogen kan läsa all information, förfalska sessioner och ändra audit |
| Serverlokala kommandon | Kräver skalåtkomst och konfiguration; audit med operatör | De förutsätter förtroende för den som har serveråtkomst |

Sysadmin i plattformen får inte automatiskt läsrätt till verksamhetsdata. En driftadministratör med server- eller
databasåtkomst kan ändå tekniskt komma åt informationen. Den gränsen kan bara hanteras organisatoriskt (behörighet
till servern, loggning till separat mottagare, granskning).

## Tillägg (från leverans D)

Ett tillägg med backendkod i Core-processen har samma processrättigheter som Core. AssemblyLoadContext är ingen
säkerhetssandlåda, och ett deklarerat permission-set kan inte hindra fientlig .NET-kod. Därför:

- endast granskat och signerat innehåll från i förväg betrodda utgivare installeras;
- tillitsrötter kommer från driftsatt konfiguration, aldrig från paketet;
- mindre betrodd kod kräver ett separat arkitekturbeslut om process/container med egen identitet och nätpolicy.

Kedjan: utgivarens privata nyckel → signatur över checksummekatalogen → filhashar → manifestregler → plan →
godkännande (plan- och pakethash) → uppdateraren verifierar allt igen med sin egen tillitslista → installerade filer
hashkontrolleras vid varje start. Webbappens konto kan skriva i karantänen men inte i installationskatalogerna;
uppdateraren kör som eget konto med migreringskontot och fasta kommandon.
