# IT-NAVET Core – byggspecifikation för Codex och Claude

Version 1.0 • 26 november 2026 • Beställare Fabian Freberg

## 1. Uppdrag och läsanvisning

Bygg grunden för IT-NAVET, en självhostad kommunal plattform där verksamhetsfunktioner levereras som moduler och avgränsade anslutningar som plugins. Säkerhet, begriplighet och förvaltningsbarhet prioriteras. Gränssnittet ska vara avskalat, funktionellt och tillgängligt. Undvik AI-funktioner, generiska välkomsttexter, påhittade nyckeltal och dekorativa dashboardkort i Core.

Detta dokument är arbetsinstruktionen till både Codex och Claude. Implementera i små verifierbara leveranser. Befintlig kod och befintliga beslut i repository ska undersökas före ändring. Dokumentera avvikelser från den här specifikationen. Rapportera en verklig konflikt med ett fattat produktbeslut innan den delen ändras.

SKA betyder ett acceptanskrav. Föreslagna tekniska val nedan är startbeslut för genomförandet. De ska gå att ändra genom ett kort arkitekturbeslut när kod, kompatibilitet eller driftförutsättningar ger skäl till det.

### Bekräftat av beställaren

- En installation omfattar en kommun och underliggande kommunala bolag.
- React, .NET, MySQL och drift på Debian 13 är teknikriktningen.
- Core äger gemensamma personer, organisationer, platser, ärenden, bilagor, kommentarer och notifieringar.
- Behörigheter ska kunna administreras för roller, användare, funktioner och dataavgränsningar.
- En särskilt privilegierad roll, Sysadmin, ska tydligt markeras DANGER. Den tilldelas aldrig vanliga användare automatiskt.
- Sysadmin, Pluginadmin och Moduleadmin ska kunna ladda upp relevanta tillägg.
- Uppdateringar installeras med behörig godkännare och ska fungera utan internetåtkomst från målservern.
- Core ska innehålla modul- och pluginhantering samt uppdateringshantering.
- Medarbetare använder kommunens IdP med AD/Entra. Admininloggning har användarnamn, lösenord och Authenticator.
- Integrationer har egna identiteter med avgränsade rättigheter.
- Ärendenummer har formatet PREFIX-ÅÅMM-00000 med ett gemensamt löpnummer per månad över moduler och bolag.
- Plattformen ska fungera som en installerbar PWA.
- Dokumentation ska omfatta utveckling, kod, förvaltning, informationssäkerhet och dataskydd. Dokumentationsvyn finns i plattformen, källmaterialet i Git.
- Open source är ambitionen. Licensval ska dokumenteras separat.

### Föreslagna startbeslut i denna specifikation

1. En modulär monolit med en Core-host, ett separat uppdateringsprogram och en MySQL-databas.
2. Granskad, betrodd tilläggskod får köras i backendprocessen. Installation kräver omstart. Ingen hot reload av produktionskod.
3. RBAC kombineras med tydliga dataavgränsningar och explicita avslag. Ingen visuell regelmotor eller användarskriven policykod.
4. PWA har statisk cache och en enkel offlinevy. Verksamhetsdata hanteras online i första versionen.
5. Lokal paketkatalog är första versionens store. En extern marknadsplats är en senare produktutbyggnad.
6. En behörig person får både ladda upp och godkänna när personen har båda rättigheterna. Tvåpersonsprincip är ett framtida konfigurationsval, inte ett nytt grundkrav.

## 2. Leveransgräns

Core ska kunna installeras och användas utan verksamhetsmoduler och utan internet. Leverera en liten referensmodul och ett referensplugin för att bevisa kontrakten. Dessa används i utveckling och test och är avstängda som standard i produktion.

Verksamhetslogik för Gods, Systemförvaltning, Utbyten, Inventarie, Beställningar, Fakturering, AI, telefoni och statistik byggs i separata uppdrag. Core behöver kontrakt och fungerande grundfunktioner för dem. Implementera inga halvfärdiga verksamhetsmoduler eller integrationskontakter för att fylla gränssnittet.

Gemensamma ärenden byggs som ett enkelt register och en åtkomstkontrollerad detaljvy med titel, status, ansvarig, kommentarer, bilagor och historik. Modulernas processer, checklistor och beslut ska ägas av respektive modul.

## 3. Arkitektur och teknik

### Körmodell

- React med TypeScript och en enkel komponentuppsättning.
- ASP.NET Core på en stödd .NET LTS-version. Startval .NET 10 LTS. Kontrollera vald patch och paketstöd vid implementation och lås dem i repository.
- MySQL 8.4 LTS som startval, InnoDB och utf8mb4. Använd verklig MySQL i integrationstester.
- Välj en verifierat kompatibel databasdrivrutin. Använd ett etablerat lättviktslager med parameteriserad SQL och versionsstyrda SQL-migrationer. EF Core är ett alternativ först efter att rätt MySQL-provider och vald .NET-version har verifierats. Dokumentera valet, bygg ingen egen ORM.
- TLS avslutas i Nginx. Backend nås via loopback eller internt nät. Databasen exponeras endast för nödvändiga driftkomponenter.
- Appen körs som en egen Linux-användare med begränsad filåtkomst. Appprocessen har ingen generell sudo-rättighet.
- Bakgrundsjobb använder en MySQL-baserad kö med claim, lease, retry och idempotens. En separat köprodukt införs när ett mätt behov motiverar den.
- Ett schemalagt arbete ska överleva omstart och skyddas mot dubbel körning. Långa externa anrop görs utanför öppna databastransaktioner.

### Repository

```text
src/
  ITNavet.Contracts/         versionssatta publika kontrakt för tillägg
  ITNavet.Core/              gemensamma regler och tjänster
  ITNavet.Infrastructure/    MySQL, filer, köer och externa adaptrar
  ITNavet.Host/              ASP.NET Core, autentisering och API
  ITNavet.Updater/           kontrollerad installation och återställning
  web/                      React, PWA och dokumentationsvy
extensions/
  reference-module/
  reference-plugin/
tests/
  unit/
  integration/
  security/
  e2e/
docs/
ops/
```

Anpassa strukturen till ett befintligt repository om det redan finns. Undvik ett stort antal små projekt, generiska repositories, onödiga lager och en tjänst per tabell.

### Modulgränser

Core har inga kompileringsberoenden till verksamhetsmoduler. Tillägg beror på ITNavet.Contracts och uttryckligen deklarerade moduler eller plugins. Beroenden ska vara riktade och cykelfria.

Core-kontrakt används för gemensamma data. En modul får inga direkta skrivningar till en annan moduls tabeller. Händelser och dokumenterade tjänstekontrakt används för samverkan. Den gemensamma databasen ger en teknisk möjlighet till transaktioner över tabeller, men varje sådan koppling ska ägas och dokumenteras.

## 4. Organisationer, bolag och platser

Skilj följande begrepp i datamodell och gränssnitt.

- Installation – en driftsatt IT-NAVET-instans.
- Organisation – kommunen eller ett kommunalt bolag. Bolag är egna organisatoriska dataavgränsningar.
- Organisationsenhet – exempelvis sektor, avdelning eller skola inom en organisation.
- Plats – hierarki av adress, byggnad, våning och rum. Platser kan återanvändas av flera moduler.

Kommunen och bolagen får dela en installation och utpekade grundregister. Ett bolags medlemskap under kommunen ger aldrig automatiskt rätt att se bolagets ärenden, bilagor eller statistik.

Alla skyddade verksamhetsobjekt har en ansvarig OrganisationId. Organisatorisk hemvist och beviljad åtkomst är skilda uppgifter. En person kan ha åtkomst till flera organisationer utan att personposten dupliceras.

Organisationsbyte i gränssnittet är ett filter och ett arbetskontextbyte. Servern kontrollerar behörigheten för varje resurs oavsett vald organisation. Inaktivering av en organisation bevarar historik. Ändring av organisationshierarkin ska förhandsvisa vilka ärvda rättigheter som påverkas.

## 5. Identiteter och inloggning

### Konton och personer

En person är en verksamhetsreferens. Ett användarkonto är en autentiserbar identitet som kan knytas till personen. En person behöver inte ha ett konto. Maskinidentiteter representerar integrationer och har ingen interaktiv användarprofil.

Länka federerade konton med verifierad issuer och stabilt subject. Använd aldrig e-postadress eller visningsnamn som ensam identitetsnyckel. Automatisk kontolänkning över olika IdP:er är avstängd. Konto- och gruppimport ska dokumentera källa, senaste synk och konfliktregler.

### Lokal administration

- Använd ASP.NET Cores etablerade identitetsfunktioner för lösenord, TOTP, återställningskoder och spärrning. Ingen egen kryptografi.
- /admin kräver en uttrycklig administrationsrättighet. Inloggning i sig ger ingen rätt till administration.
- TOTP registreras genom verifiering av en engångskod. QR-kod och TOTP-hemlighet visas endast i registreringsflödet.
- TOTP-hemligheter lagras skyddat med nyckelmaterial som inte finns i databasen eller Git. Återställningskoder lagras envägshashade och kan användas en gång.
- MFA-återställning och återställning av privilegierade konton kräver ett dokumenterat driftförfarande och revisionslogg. Ingen bypass genom en godtycklig konfigurationsflagga.
- Första Sysadmin skapas genom ett serverlokalt engångsförfarande. Ingen öppen webbregistrering av administratörer och inget standardlösenord. Bootstrapfunktionen upphör efter slutförd etablering.
- Privilegierade konton ska vara personliga. Ett separat återställningskonto kan upprättas av driften med dokumenterad förvaring och testad återställningsrutin.
- Begränsa och logga misslyckade försök utan att möjliggöra trivial permanent utelåsning av andra användare. Inloggningsfel ska inte avslöja om ett konto finns.

### IdP som plugin

Core äger sessionshantering, identitetslänkning, behörigheter och administrationskrav. Pluginet ansluter en IdP till ett begränsat provider-kontrakt. Starta med stöd för OIDC mot en verifierad testprovider. AD-koppling sker genom kommunens valda federation eller dokumenterad separat katalogadapter.

Validera issuer, audience, signatur, state, nonce och PKCE där protokollet kräver det. Federerad gruppmappning använder stabila gruppidentifierare. Hantera saknade, föråldrade och ofullständiga gruppanspråk uttryckligen. Ett synkfel får inte utöka åtkomst.

Core ska kunna starta och lokal admininloggning fungera även om IdP-pluginet är otillgängligt. Sista fungerande administrationsvägen får inte kunna stängas av genom en vanlig konfigurationsändring.

### Sessioner

Använd same-origin-sessioner med Secure, HttpOnly och lämplig SameSite-cookie. Ändrande anrop kräver CSRF-skydd. Lagra inte sessions- eller admin-token i localStorage. Dokumentera inaktivitetstid och absolut sessionstid; föreslagen första standard är 30 minuters inaktivitet och åtta timmar totalt.

Utloggning, kontoinaktivering, lösenordsbyte, MFA-återställning och borttagna privilegier ska återkalla relevant åtkomst. Behörighetsändringar ska slå igenom på nästa skyddade serveranrop. Använd en behörighetsrevision för att invalidera eventuella cacher. Långvariga anslutningar och bakgrundsjobb behöver motsvarande omkontroll.

## 6. Behörighetsmodell

Implementera en central tjänst som besvarar om en principal får utföra en permission på en resurs. Samma kontroll används av API, sökning, listor, exporter, filer, bakgrundsjobb och widgets.

### Grundmodell

- Permission – stabil teknisk nyckel, exempelvis core.cases.read eller modules.goods.receive.
- Role – namngiven uppsättning rättigheter.
- Grant – Allow eller Deny för roll eller användare, med valfri dataavgränsning.
- Scope – organisation, organisationsenhet inklusive uttryckligt val av underenheter, modul eller specifik resurs. Geografisk plats läggs till när en modul behöver den.
- RoleAssignment – koppling mellan principal, roll och avgränsning.
- GroupMapping – verifierad extern grupp kopplad till en avgränsad rolltilldelning.

En rättighet utan explicit avgränsning får inte tolkas olika mellan endpoints. Globala rättigheter ska vara ett uttryckligt Global-scope. Nya permissions är otilldelade som standard. Lägg inte in ett generellt jokertecken som automatiskt ger befintliga roller alla framtida rättigheter.

### Beslutsordning

1. Kräv aktiv och verifierad identitet.
2. Kräv att modul och resurs är aktiva eller åtkomliga enligt operationens regel.
3. Samla matchande roll-, grupp- och direkta användarrättigheter.
4. Matchande Deny vinner över matchande Allow. Utan matchande Allow blir resultatet Deny.
5. Kontrollera resursens OrganisationId och eventuellt objektspecifikt scope.
6. Återanvänd exakt samma semantik i listfiltrering och detaljoperationer.

Undvik separata självbyggda policysystem för UI, SQL och API. En användares inkommande OrganisationId, OwnerId eller rollnamn är aldrig ett bevis på åtkomst.

### Skydd mot privilegieeskalering

En behörighetsadministratör får bara tilldela de permissions och scopes som personen uttryckligen får delegera. Att få redigera roller innebär inte rätt att göra sig själv till Sysadmin. Skyddade roller och globala privilegier kräver egna rättigheter och förnyad autentisering. En grupptilldelning får inte kringgå samma begränsning.

Systemrollerna har följande uppdelning.

| Roll | Avsikt |
|---|---|
| Sysadmin – DANGER | Full teknisk administration av Core, förtroendenycklar, tillägg och återställningsåtgärder. Rollen är skyddad och ges aldrig genom generell gruppmappning. |
| Moduleadmin | Ladda upp och hantera modulpaket inom beviljade gränser. Installation och godkännande är egna permissions. |
| Pluginadmin | Motsvarande hantering för pluginpaket. |
| Behörighetsadministratör | Hantera roller och tilldelningar inom sin delegerade behörighet. |
| Uppdateringsgodkännare | Godkänna och installera de pakettyper och komponenter personen fått rätt till. |

Sysadmin ska tydligt förstå att rollen kan ändra systemets säkerhet. UI markerar aktiverade farliga åtgärder med DANGER, orsak, påverkan och bekräftelse. Teknisk administration ger i första standardkonfigurationen inte automatisk läsrätt till alla verksamhetsdata. Kontrollerad global läsrätt är en separat, loggad tilldelning. En driftadministratör med server-/databasåtkomst och betrodd kod kan fortfarande tekniskt komma åt information; dokumentera denna förtroendegräns.

### Administrationsvyer

Visa en matris med funktioner som rader och roller som kolumner. Visa avgränsning, Allow/Deny och källa. Det ska gå att söka en användare och se effektiv åtkomst med förklaring, exempelvis roll, grupp och explicit avslag. Förhandsvisa skillnaden innan en ändring sparas. Sökning i användarregistret är också behörighetsstyrd.

## 7. Gemensamma Core-register

### Personer och organisationer

Håll personregistret minimalt med visningsnamn, nödvändiga kontaktuppgifter, externa referenser och organisatoriska kopplingar. Personnummer införs endast genom ett dokumenterat behov i en separat ändring. Registrera vilka fält som ägs lokalt respektive av en katalogkälla. En synk får inte skriva över lokala uppgifter oavsiktligt.

### Ärenden

Fält omfattar ID, OrganisationId, ModuleId, TypeKey, CaseNumber, titel, beskrivning, statusnyckel, ansvarig identitet eller grupp, relevanta person-/platsreferenser, skapad/ändrad tid och versionsnummer.

Core hanterar lagring, åtkomst, nummer, historik och generella operationer. Modulkontraktet definierar ärendetyp, tillåtna statusövergångar och krav för avslut. Prefix är registrerade i katalogen. Tillåt inte fri SQL eller exekverbar policykod i en statuskonfiguration.

Ärendehistorik och säkerhetsaudit är olika funktioner. En handläggare kan få läsa verksamhetshistorik utan att kunna läsa detaljer om andra användares autentisering.

### Ärendenummer

- Beräkna ÅÅMM i konfigurerad verksamhetstidszon, initialt Europe/Stockholm. Spara tidsstämplar som UTC.
- Samma räknare gäller alla prefix, bolag och moduler inom en installation för samma månad.
- Första tilldelning är 00001. Luckor får förekomma. Ett reserverat nummer återanvänds aldrig.
- Räknaren låses atomärt i MySQL. Idempotensnyckel gör att samma retry inte skapar ett nytt ärende.
- Bevara period och löpnummer separat. Unik constraint på period + löpnummer och på det kompletta ärendenumret.
- Vid 99999 i en period returneras ett tydligt kontrollerat fel. Ingen wrap, kollision eller tyst formatändring.
- Månadsskifte och samtidiga tilldelningar ska verifieras automatiskt.

### Kommentarer

Kommentarer knyts till en registrerad Core-resurs. Vanlig text eller strikt sanerad Markdown. Författare hämtas från serveridentiteten. Redigering bevarar redigeringshistorik. En intern kommentar kräver en särskild permission; denna synlighetsregel gäller även notifieringar och exporter.

### Bilagor

- Lagra filer utanför webbroten med slumpmässiga lagringsnycklar. Ursprungligt filnamn är metadata.
- Behörighet kontrolleras vid uppladdning och varje hämtning genom den kopplade resursen. Oanknutna fil-ID:n ger ingen åtkomst.
- Streama med filstorleksgräns och kontroll av innehållstyp/filformat. Kontrollera filnamn och Content-Disposition.
- Karantän och dokumenterad skanningsadapter. Föreslagen lokal standard är ClamAV med hantering av offlineuppdaterade signaturer. Om skanning krävs ska otillgänglig skanner ge väntande fil, inte automatisk publicering.
- Kör aldrig uppladdat innehåll. Visa inte aktiv HTML/SVG som betrodd inline-sida. Nedladdning använder säkra headers.
- Föreslagen första gräns för vanliga bilagor är 25 MiB, konfigurerbart per godkänd filtyp. Paketuppladdning har separat gräns.

### Notifieringar och sökning

Core lagrar notifieringar i appen med läststatus. E-post är ett separat transportplugin. Länkar och innehåll behörighetskontrolleras före utskick och vid öppning. Känsliga uppgifter får inte rutinmässigt kopieras till e-post, push eller operativsystemets notiser.

En enkel sökning över registrerade resurser ska filtrera i servern före count, sortering och paginering. Träffantal, titel, snippet, autocomplete och facetvärden får inte avslöja dolda objekt. En separat sökmotor behövs inte i första versionen.

## 8. Databas och datalivscykel

Använd core_ som tabellprefix för Core och ett unikt reserverat prefix för varje tillägg. Alla modulmigrationer registreras med tilläggs-ID och checksumma.

Minsta logiska entiteter är Installation, Organisation, OrganisationUnit, Place, Person, User, ExternalIdentity, ServiceIdentity, Role, Permission, RoleAssignment, PermissionGrant, GroupMapping, Delegation, Resource, Case, CaseSequence, Comment, Attachment, Notification, Job, OutboxMessage, Extension, ExtensionVersion, TrustedPublisher, Package, InstallationPlan, Approval, InstallationRun, AuditEvent och RetentionPolicy. Håll isär entiteter när de har olika säkerhetsansvar. Slå inte ihop allt i en generisk JSON-tabell.

Resursregistret håller organisation och objektreferens för generella kommentarer och bilagor. En modul måste registrera och kontrollera sin resurs innan sådana operationer tillåts. Client input får inte byta resurstyp för att kringgå behörighetsregler.

Krav på datalagringen:

- UTC-tider med tillräcklig precision; lokal visning i vald tidszon.
- Optimistisk samtidighetskontroll på redigerbara resurser, exempelvis versionsräknare och If-Match.
- Parameteriserad SQL, validerad sortering och tak för sidstorlek.
- Index för organisation, modultillhörighet, resurs-ID och vanliga listfilter.
- Transaktion för verksamhetsändring, outbox och obligatorisk audit där gemensam lagring används.
- Runtime-databaskontot saknar DDL-rättigheter. Migrationer körs med separat, kortvarigt använd identitet av installationsförfarandet.
- Sekretessbelagda fält, hemligheter och nyckelmaterial får inte läggas i generell JSON-metadata.
- Avinstallation tar inte automatiskt bort verksamhetsdata. En separat, behörighetsstyrd och dokumenterad gallringsåtgärd behövs.

## 9. Kontrakt för moduler och plugins

Varje tillägg har ett manifest och ett minimalt kontrakt. Manifestet beskriver tilläggstyp, ID, version, kompatibelt Core-intervall, kontraktsversion, beroenden, permissions, bakgrundsjobb, migrationer och filer. Paketbyggaren kontrollerar att deklarationerna stämmer med innehållet.

Exempel på form, med testvärden:

```json
{
  "id": "se.itnavet.reference",
  "kind": "module",
  "version": "1.0.0",
  "coreVersion": ">=1.0.0 <2.0.0",
  "contractsVersion": "1",
  "tablePrefix": "reference_",
  "entryAssembly": "ITNavet.Reference.dll",
  "entryType": "ITNavet.Reference.ReferenceModule",
  "dependencies": [],
  "permissions": ["modules.reference.read"],
  "documentation": "docs/index.md",
  "migrations": ["migrations/001_initial.sql"]
}
```

Exakta filhashar läggs i en separat signerat skyddad checksummekatalog. Manifestet är strikt validerat, okända säkerhetsrelevanta fält avvisas. Tillitsrötter kommer från driftsatt konfiguration eller en uttrycklig privilegierad ändring, aldrig från paketet självt.

Tillägg får registrera navigation, routes, permissions, resurs- och ärendetyper, begränsade dashboardwidgets, dokumentation och jobb. Core erbjuder identitet, auktorisering, audit, filåtkomst, notifieringar och datakontrakt som tjänster.

Ett tillägg med backendkod i Core-processen har tekniskt samma processrättigheter som Core. AssemblyLoadContext är ingen säkerhetssandbox. Ett deklarerat permission-set begränsar vanliga API-anrop men kan inte hindra fientlig .NET-kod från att använda processens åtkomst. Endast granskat och betrott innehåll godkänns för denna körmodell. Godtyckliga externa skript och användarskriven kod ska inte ges en påstådd isolering genom manifestet.

Behöver ett framtida plugin köra mindre betrodd kod tas en separat process/container med egen identitet, dataåtkomst och nätpolicy fram genom ett uttryckligt arkitekturbeslut. Bygg inte en generell sandboxplattform i första versionen.

Frontendtillägg levereras förbyggda och granskade. Ingen npm-installation eller kompilering vid aktivering. Samma-origin-JavaScript är också betrodd plattformskod. Följ gemensamma komponenter och CSP utan eval eller godtycklig fjärrkod.

## 10. Offlinepaket och säker uppladdning

Målservern ska kunna installera och uppdatera Core och tillägg utan internet. Släpppaketet innehåller körbara artefakter, frontendfiler, dokumentation, checksummor, signatur, SBOM, licensinformation och installationsmetadata för rätt OS/arkitektur. Bygg och hämtning av beroenden sker före leverans.

En lokal paketkatalog visar uppladdade, installerade och inaktiverade tillägg med version, utgivare, kompatibilitet och status. Inga påhittade butiksprodukter eller installationsknappar till opublicerade funktioner.

Uppladdning följer denna ordning:

1. Kontrollera rättighet för pakettypen, CSRF, kvot och storleksgräns.
2. Streama till karantän utanför körbara kataloger.
3. Beräkna hash. Läs manifest utan att ladda assemblies eller köra paketets kod.
4. Validera arkivets filantal, total uppackad storlek, kompressionsgrad och sökvägar. Avvisa zip-slip, absoluta vägar, länkar, dubbletter och otillåtna filtyper.
5. Verifiera signatur mot i förväg betrodd utgivarnyckel och alla filhashar. En checksumma utan betrodd signatur verifierar inte utgivaren.
6. Kontrollera version, beroenden, cykler, kontrakt och migreringar. Skanna innehållet med vald lokal skanner.
7. Skapa en begriplig installationsplan med nya permissions, berörda moduler, migrationer, omstart och återställningsförutsättningar.
8. Låt behörig godkännare godkänna den exakta planen.

Föreslagen första paketgräns är 2 GiB komprimerat, 8 GiB uppackat och 20 000 filer. Gränser är dokumenterade och kan ändras av Sysadmin. Diskkvot, ledigt utrymme och timeouts ska alltid kontrolleras.

## 11. Godkännande och installation

Skilj permissions för upload, validate, approve, install, disable och uninstall. Sysadmin kan uttryckligen tilldelas samtliga. Moduleadmin och Pluginadmin kan ladda upp rätt pakettyp; ytterligare åtgärder följer matrisen.

Ett godkännande binds till pakethash, utgivare, målkomponent, installationsversion, konfigurationsrevision och hela planen inklusive beroenden. Om planen eller paketet ändras krävs ett nytt godkännande. Kontrollera godkännarens aktuella rättigheter igen när körningen startar. Beroenden får aldrig installeras tyst.

Tillstånd ska kunna redovisas som uploaded, validated, rejected, awaiting_approval, approved, installing, installed, failed och recovery_required. Körhistorik visar senaste verifierade steg och fel utan hemligheter.

### Uppdateringsprogram

Webbappen får begära en specifik godkänd installationskörning. Ett separat uppdateringsprogram utför ett begränsat protokoll med definierade operationer och kataloger. Inga fria shellkommandon, godtyckliga systemd-enheter eller sökvägar från klienten.

Uppdateraren verifierar själv signatur, plan, godkännande, filer och målversion före mutation. Appens Linux-konto får skriva karantän men inte ändra releasefiler, uppdaterarens binär eller nycklar. Alla paketfiler är oföränderliga efter godkännande. Samtidiga installationer skyddas av ett globalt installationslås.

Installation ska:

- stoppa nya skrivningar och hantera pågående jobb i underhållsläge;
- ta eller verifiera en återställningspunkt för DB, bilagor, konfiguration och nödvändigt nyckelmaterial;
- kontrollera plats och rättigheter;
- förbereda ny release i en egen katalog;
- köra versionsstyrda migrationer med checksumma och journal;
- starta ny release och verifiera startup, readiness och grundläggande databasåtkomst;
- avsluta underhållsläget först efter lyckad kontroll;
- skriva ett avslutande resultat som går att läsa efter en krasch.

MySQL DDL är inte generellt transaktionell rollback. Migrationer ska därför designas för expand/contract där möjligt och köras med en återställningsplan. Reversibelt binärbyte är bara tillåtet om databasschemat fortfarande är kompatibelt. Annars används kontrollerad restore i underhållsläge. Inga löften om förlustfri automatisk rollback efter destruktiva migrationer eller nya verksamhetsskrivningar.

När avstängning, uppdatering eller borttagning påverkar beroende tillägg visar Core hela påverkan. Dataexport och bevarande ska vara möjliga före avinstallation. Nyinstallation av samma paket får inte skapa dubbla migrationer eller jobb.

## 12. API och integrationsidentiteter

Använd /api/v1 som startpunkt. Dokumentera endpoints, permissions, scope, fel, paginering, idempotens och samtidighetskontroll med OpenAPI. Swagger UI kräver en specifik behörighet; dokumentationens skydd ersätter aldrig endpointsäkerhet.

Föreslagna resursområden:

```text
/api/v1/me
/api/v1/organisations
/api/v1/organisation-units
/api/v1/places
/api/v1/people
/api/v1/cases
/api/v1/resources/{id}/comments
/api/v1/resources/{id}/attachments
/api/v1/notifications
/api/v1/dashboard
/api/v1/search
/api/v1/admin/users
/api/v1/admin/roles
/api/v1/admin/permissions/evaluate
/api/v1/admin/group-mappings
/api/v1/admin/service-identities
/api/v1/admin/extensions
/api/v1/admin/packages
/api/v1/admin/installation-plans
/api/v1/admin/installation-runs
/api/v1/admin/audit
```

Skapa inte generella CRUD-endpoints som tillåter klienten att ändra fält den saknar rätt till. DTO:er skiljer skapande, redigering, tilldelning och administration. Använd standardiserade ProblemDetails, rätt HTTP-status och korrelations-ID. Interna SQL-fel, stacktraces och hemligheter lämnar aldrig servern till vanliga klienter.

En integrationsidentitet har ägare, ändamål, utgångstid, scopes och permissions. Första implementation kan använda starkt slumpade opaka API-nycklar som visas en gång och lagras hashade. Stöd rotation med överlapp och omedelbar återkallelse. Skicka nyckeln i header över TLS. Ingen integrationsnyckel i frontend, URL eller vanlig logg. Föredra organisationens befintliga maskinautentisering när ett definierat behov och stöd finns; bygg ingen egen OAuth-server.

API-nycklar får inte ge interaktiv /admin-åtkomst. Rate limits och kvoter gäller både människor och integrationer. Exporter och batchoperationer kontrollerar varje berörd resurs. Ett nytt jobb verifierar åtkomst och scope även vid exekvering.

## 13. UI, navigation och PWA

Navigationen har en smal beständig appikonlist och, när en app är öppen, appens sidomeny direkt intill. Standardplaceringen följer den godkända prototypen. Layouten ska gå att anpassa till mindre skärmar utan dubbel navigation. Appar utan åtkomst visas inte. Direktlänkning kontrolleras ändå av servern.

Minsta sidor:

- Inloggning, MFA-registrering och återställningsflöden.
- Min dashboard, profil och aktiva sessioner.
- Appar.
- Gemensamma ärenden och ärendedetalj när behörighet finns.
- Notifieringar och sökresultat.
- Dokumentation.
- Administration för organisationer, personer, platser och identiteter.
- Behörighetsmatris, roller, användartilldelningar och gruppmappning.
- Moduler, plugins, paketuppladdning, installationsplan och historik.
- Audit och driftstatus.

Visa bara komponenter med verkliga data och fungerande åtgärder. Tom dashboard har en kort instruktion och Lägg till widget. En första widgettyp kan visa Mina ärenden; övriga tillkommer med moduler. Widgetplacering och inställningar sparas per användare med schema- och versionsvalidering.

Svenska är standardspråk. Strängar förbereds för lokalisering. Tydliga formulär, sparstatus, fältfel, tomlägen och konfliktmeddelanden prioriteras. Undvik sloganer, onödiga hälsningar och dekorativa siffror.

### PWA

- Web App Manifest, lokala ikoner, start_url, scope och standalone-visning.
- HTTPS med betrott certifikat även på internt nät. Installationsbarhet testas i valda klienter.
- Alla typsnitt och statiska beroenden levereras lokalt. Inga CDN-anrop eller extern telemetri.
- Service worker använder en uttrycklig allowlist för versionsmärkta statiska resurser och en neutral offlinevy.
- API, sessionssvar, ärendedata, bilagor, användaruppgifter och administrationssidor cachas inte av service workern. Sätt lämpligt Cache-Control även på servern.
- PWA:n visar att anslutning saknas och erbjuder återförsök. Skapa ingen offlinekö för ändringar i första versionen.
- Utloggning och användarbyte tömmer användarspecifikt klienttillstånd. Service-worker-uppdatering får inte oväntat kasta bort ett osparat formulär.
- Pushnotiser, bakgrundssynk och lokal ärendedatabas införs först efter ett separat behovsbeslut.

### Tillgänglighet

Bygg mot WCAG 2.2 AA som utvecklingsmål och dokumentera täckning mot tillämpliga delar av EN 301 549. UI ska ha semantik, synlig fokusmarkering, tangentbordsstöd, korrekt fokusåterställning, etiketter, kontrast och begripliga fel. Färg är aldrig ensam statusbärare. Appikonlistan behöver tillgängliga namn även när textetiketter är dolda.

Verifiera navigering, inloggning, matris, tabeller, dialoger och uppladdning manuellt med tangentbord och skärmläsare. Automatiska tester kompletterar den granskningen.

## 14. Audit, loggar och driftövervakning

Audit ska åtminstone omfatta inloggningshändelser, MFA-ändringar, kontospärrar, behörighetsändringar, gruppmappningar, export, integrationsnycklars livscykel, tilläggshantering, godkännanden, installationer och andra särskilt skyddade åtgärder.

Händelsen innehåller UTC-tid, aktörens stabila ID, eventuell teknisk identitet, organisation, operation, resursreferens, resultat, korrelations-ID och säker förändringsbeskrivning. Logga inte lösenord, TOTP-hemligheter, tokens eller hela request bodies. Personuppgifter i loggar minimeras och får en egen bevaranderegel.

Vanliga användare och tilläggens publika API kan inte ändra eller radera audit. För obligatoriska förändringshändelser ska mutation och audit lyckas tillsammans, annars avvisas operationen. Säkerhetsfel som sker utanför DB-transaktion loggas via kontrollerad fallback. Skydd mot en databas- eller serveradministratör kräver separat loggmottagare och driftkontroller; påstå inte att en tabell är manipulationssäker.

Strukturerade driftloggar, liveness, readiness, jobbfel, diskutrymme och senaste lyckade backup ska kunna läsas av övervakningen. Publik liveness visar minimalt. Diagnostik och detaljer är skyddade. Första implementationen behöver inte en avancerad observabilityplattform i Core.

## 15. Dataskydd, informationssäkerhet och förvaltning

Programvaran ska stödja en dokumenterad bedömning; kod eller en kryssruta får aldrig beskrivas som en generell GDPR-certifiering.

Dokumentera dataflöden, informationsklasser, ändamål, nödvändiga uppgifter, lagring, åtkomst, mottagare och bevarande. Kommunen och bolagen kan ha olika ansvar för personuppgiftsbehandling även i samma installation. Dessa roller fastställs organisatoriskt och får inte antas utifrån hierarkin i databasen.

Core ska ha verktyg för att hitta och exportera uppgifter om en person genom behöriga handläggare och registrerade modulkontrakt. Gallring kan stoppas när ett dokumenterat bevarande- eller arkivkrav gäller. Radering ska omfatta relationer, bilagor och index och dokumentera hur data i backup löper ut. Soft delete är inte en fullständig gallring.

Inga universella gallringstider hårdkodas. Ej beslutade tider ska visas som ej konfigurerade, och automatiserad gallring aktiveras först när en policy finns. Utvecklings- och testdata ska vara syntetiska som standard.

Inför produktion dokumenteras systemägare, förvaltningsansvar, informationsägare, åtkomstgodkännande, incidentväg, backupansvar och releaseansvar. Bedöm behovet av konsekvensbedömning med ansvarig dataskyddsfunktion. Dokumentera tillämpliga krav i stället för att påstå att alla kommuner har samma säkerhetsregler.

## 16. Dokumentation som del av varje leverans

Dokumentation skrivs samtidigt med implementationen och versionssätts med den kod den beskriver. Dokumentationsvyn serverar lokala Markdown-/HTML-artefakter med sanering och behörighetskontroll. Publik utvecklardokumentation, användarhjälp och intern säkerhets-/driftdokumentation får olika publik och åtkomst. Hemligheter och produktionskonfiguration publiceras inte i open source-repositoryt.

Minsta dokumentstruktur:

```text
docs/overview.md
docs/architecture.md
docs/adr/
docs/development/getting-started.md
docs/development/repository-and-conventions.md
docs/development/module-plugin-sdk.md
docs/development/package-format.md
docs/development/api-and-events.md
docs/development/database-and-migrations.md
docs/admin/organisations-and-identities.md
docs/admin/permissions.md
docs/admin/extensions-and-offline-updates.md
docs/operations/debian-install.md
docs/operations/configuration-and-secrets.md
docs/operations/backup-and-restore.md
docs/operations/monitoring-and-incidents.md
docs/operations/recovery-and-upgrade-failure.md
docs/security/threat-model.md
docs/security/control-matrix.md
docs/security/trust-boundaries-and-plugins.md
docs/security/authentication-and-authorisation.md
docs/privacy/data-inventory.md
docs/privacy/retention-and-data-subject-requests.md
docs/privacy/assessment-and-open-decisions.md
docs/accessibility/verification.md
docs/releases/
SECURITY.md
CONTRIBUTING.md
LICENSE eller ett tydligt dokumenterat licensbeslut före publicering
```

Följ mallar med faktiska instruktioner. Lämna inte tomma dokument för att få checklistan grön. Osäkra eller ännu obeslutade punkter markeras öppet med ansvarig och vad som behöver avgöras.

Kodkommentarer förklarar säkerhetsantaganden och svåra regler. Publika SDK-kontrakt har beskrivningar och exempel. Undvik kommentarer som bara återberättar kodraden.

## 17. Säker utveckling och testfall

Utgå från relevanta kontroller i OWASP ASVS 5.0 nivå 2. Dokumentera krav, implementation och verifiering i kontrollmatrisen. Välj fördjupade kontroller där hotmodellen kräver det. Hantera beroenden, SBOM, hemlighetskontroll och kända sårbarheter i byggflödet; versionslås beroenden och dokumentera hur ett offlinepaket byggts och kontrollerats.

Skriv fokuserade tester för verkliga risker. Följande säkerhets- och återställningsfall är obligatoriska acceptansbevis för Core:

| ID | Fall och förväntat resultat |
|---|---|
| SEC-01 | Användare i organisation A kan inte läsa, ändra, exportera, söka fram eller hämta bilagor till ett objekt i B genom att byta ID. |
| SEC-02 | Roll-Allow och direkt användar-Deny på samma scope ger Deny i lista och detalj. |
| SEC-03 | Borttagen rättighet upphör på nästa skyddade anrop även med aktiv session. |
| SEC-04 | En delegerad behörighetsadministratör kan inte ge sig själv eller en grupp större rättigheter än delegeringen. |
| SEC-05 | Förfalskad issuer, manipulerat callback och ofullständiga gruppanspråk ger ingen utökad åtkomst. |
| SEC-06 | CSRF, mass assignment, SQL-injektion, XSS och åtkomst genom fil-ID får negativa tester på relevanta verkliga endpoints. |
| SEC-07 | Manipulerat, osignerat, okänd-utgivare-, zip-slip- och överstort paket avvisas före kodladdning. |
| SEC-08 | Ändrat paket eller ändrad installationsplan ogiltigförklarar godkännandet. |
| SEC-09 | Tillägg kan inte deklarera över en skyddad Core-permission eller skapa ett cykliskt beroende. |
| SEC-10 | Uppladdning utan installrätt kör inga migrationer eller assemblies. |
| SEC-11 | Integrationsnyckel kan roteras och återkallas och ger aldrig interaktiv adminåtkomst. |
| SEC-12 | Två samtidiga ärendeskapanden och retries ger unika nummer och korrekt idempotens vid månadsskifte. |
| SEC-13 | Avbruten uppdatering återupptas kontrollerat eller stannar i recovery_required med användbar journal. |
| SEC-14 | Återställ en verifierad backup av DB, filer och nyckelmaterial i en tom testmiljö. Visa vad som händer med data som skrivits efter backupen. |
| SEC-15 | PWA efter utloggning och offline visar inga tidigare användar- eller ärendedata. |
| SEC-16 | Drift utan internet fungerar för startup, UI, dokumentation, autentisering lokalt och paketinstallation från godkänt offlinepaket. |
| SEC-17 | Ett felande pluginjobb får kontrollerad retry och blockerar inte alla andra jobb. |
| SEC-18 | Utökad eller flyttad organisationshierarki kan inte oavsiktligt ge åtkomst till ett bolags skyddade data. |

Integrationstester använder MySQL och verkliga autentiserings-/policykomponenter där det går. UI-tester går genom vanliga användarflöden. Testa nekad åtkomst, inte bara lyckad inloggning.

## 18. Genomförandeordning

### Leverans A – startbar säker grund

Skapa struktur, lokal utvecklingsstart, konfiguration, MySQL-migrationer, hälsokontroller och grundläggande dokumentation. Leverera lokal admininloggning, MFA och bootstrap. Dokumentera hotmodellen och beroendeversionerna.

Klart när en ny installation kan etableras från README med syntetiska data och ett personligt admin-konto utan standardhemligheter.

### Leverans B – organisation och behörigheter

Organisationer/bolag, personer/konton, permissions, roller, scopes, delegation, matris och effektiv åtkomst. Lägg till OIDC-providerkontrakt och testadapter. Verifiera isolering mellan två bolag och privilegieeskalering.

### Leverans C – gemensamma arbetsfunktioner

Ärenden med gemensam numrering, kommentarer, bilagor, notifieringar, audit, enkla jobb och outbox. Verifiera filåtkomst, samtidighet och historik.

### Leverans D – utbyggbarhet

SDK, referensmodul, referensplugin, manifest, beroendekontroll, lokal katalog och signerad paketbyggare. Visa att Core fungerar med tilläggen avstängda.

### Leverans E – offlineuppdatering

Karantän, verifiering, plan, godkännande, separat uppdaterare, migrationer och återställning. Demonstrera en lyckad installation och ett kontrollerat installationsfel i testmiljö utan internet.

### Leverans F – användargränssnitt och PWA färdigställs

Sammanhållen navigation, personlig dashboard, dokumentationsvy, PWA och tillgänglighetsgranskning. UI utvecklas löpande i A–E; denna leverans slutför och verifierar helheten.

### Leverans G – förvaltningsbar release

Städa exempeldata, slutför dokumentation, backup/restore, kontrollmatris, releaseanteckningar och Debian-installation. Leverera ett versionsmärkt releasepaket, dess signatur och SBOM.

## 19. Instruktion till Codex och Claude

1. Läs repositoryts AGENTS.md, befintliga README, denna specifikation och relevanta beslut före implementation. Kontrollera faktisk kod innan du antar att en funktion saknas.
2. Skriv en kort status över vad som finns, vad som saknas och vilken leverans du tar härnäst. Gör därefter arbetet inom den leveransen.
3. Prioritera fungerande vertikala flöden med backendkontroller. En synlig knapp utan korrekt serverkontroll räknas inte som leverans.
4. Återanvänd etablerad identitet, kryptografi, paketverifiering och databasdrivrutin. Verifiera aktuella API:er mot officiell dokumentation och lås kompatibla versioner.
5. Introducera ingen AI-funktion, mikrotjänstplattform, extern marknadsplats, generell workflowmotor eller godtycklig regelspråksmotor i Core utan en ny beställning.
6. Håll kod, test och dokumentation i samma ändring. Säkerhetskritiska ändringar får aldrig lämnas med TODO som gör dem tillåtande i produktion.
7. Ändra inte produktionsmiljö, kunddata eller tillitsnycklar under utveckling. Använd en lokal utvecklingsnyckel som tydligt nekas i produktionsprofilen.
8. Kör relevanta kontroller för ändringen och redovisa verkliga resultat. Påstå inte att penetrationstest, tillgänglighetsgranskning eller GDPR-bedömning genomförts om det bara finns automatiska tester.
9. Avsluta varje leverans med ändrat beteende, verifiering, öppna begränsningar och nästa nödvändiga steg. Dokumentera beslut som behöver mänsklig verksamhets- eller förvaltningsbedömning utan att hitta på svaret.
10. Lämna en fungerande lokal startväg och ett reproducerbart bygg-/paketeringsförfarande. Hemligheter ska tillföras genom dokumenterad konfiguration.

## 20. Slutlig definition av klar Core

Core är klar när en ny Debian-installation kan etableras, en kommun och ett bolag kan administreras med verifierad dataseparering, lokal MFA fungerar och IdP-kontraktet är verifierat, gemensamma ärenden och filer följer samma behörighetsmodell, ett betrott referenstillägg kan installeras offline efter godkännande, ett misslyckat uppdateringsförsök kan återställas dokumenterat och PWA:n fungerar utan att lagra verksamhetsdata offline.

Samtliga relevanta acceptansfall ska ha resultat. Kända avvikelser ska ha ansvarig och dokumenterad bedömning. Säkerhetsgranskning och tillämplig dataskydds-/tillgänglighetsbedömning inför produktion dokumenteras separat från utvecklarens tester.

### Beslut som ska fyllas i före produktion

- Namngivna ägare och förvaltningsroller samt kommunens faktiska informationsklassning.
- Organisationsspecifika gallringsregler, arkivering och dataskyddsbedömningar.
- Godkända utgivarnycklar, signeringsansvar och återkallelseförfarande.
- Vald IdP, gruppsynk, sessionskrav och hantering av privilegierade identiteter.
- Driftens RPO/RTO, backupmål, övervakningsmottagare och incidentväg.
- Open source-licens, tredjepartslicenser och exakt publiceringsomfattning.

## 21. Primära referenser

Tekniska och rättsliga referenser ska kontrolleras när respektive funktion implementeras. Projektets egna säkerhetskrav ska kunna spåras till denna specifikation eller ett dokumenterat lokalt beslut.

- .NET support och LTS https://learn.microsoft.com/en-us/dotnet/core/releases-and-support
- MySQL LTS https://dev.mysql.com/doc/refman/8.4/en/mysql-releases.html
- OWASP ASVS https://owasp.org/projects/asvs/
- .NET AssemblyLoadContext och säkerhetsgränsen https://learn.microsoft.com/en-us/dotnet/api/system.runtime.loader.assemblyloadcontext
- IMY om inbyggt dataskydd https://www.imy.se/verksamhet/dataskydd/det-har-galler-enligt-gdpr/inbyggt-dataskydd-och-dataskydd-som-standard/
- Digg om EN 301 549 och WCAG https://www.digg.se/webbriktlinjer/lagar-och-krav/det-har-ar-en-301-549-och-wcag
- MDN om PWA-cache https://developer.mozilla.org/en-US/docs/Web/Progressive_web_apps/Guides/Caching

