# Instruktioner för kodagenter (Codex, Claude) och utvecklare

Läs i denna ordning innan du ändrar något:

1. [docs/spec/core-byggspecifikation-v1.0.md](docs/spec/core-byggspecifikation-v1.0.md) – arbetsinstruktionen. SKA är acceptanskrav.
2. [README.md](README.md) – status per leverans.
3. [docs/adr/](docs/adr/) – fattade beslut. Ändra inte ett beslut utan ett nytt ADR.
4. Senaste releaseanteckningen i [docs/releases/](docs/releases/) – öppna begränsningar och nästa steg.

## Arbetssätt

- Kontrollera faktisk kod innan du antar att något saknas. Skriv en kort status (finns/saknas/nästa leverans) innan du börjar.
- Små verifierbara leveranser. Kod, test och dokumentation i samma ändring.
- En knapp utan serverkontroll räknas inte som leverans. Varje skyddad endpoint ska ha `RequirePermission(...)` eller motsvarande och ett negativt test.
- Säkerhetskritisk kod får aldrig lämnas med en TODO som gör den tillåtande i produktion. Oimplementerade scopes och fall ska neka.
- Ingen AI-funktion, mikrotjänst, extern marknadsplats, workflowmotor eller regelspråk i Core utan ny beställning.
- Ingen egen kryptografi. Använd ASP.NET Core Identity, Data Protection och etablerade bibliotek.
- Rapportera verkliga testresultat. Påstå inte att manuell tillgänglighets- eller säkerhetsgranskning gjorts om den inte gjorts.

## Konventioner

- Kod och identifierare på engelska; dokumentation, UI-texter och kommentarer som förklarar regler på svenska.
- Databastabeller: `core_` för Core, unikt prefix per tillägg. UTC i `DATETIME(6)`. GUID som `CHAR(36) CHARACTER SET ascii`.
- Migrationer: nya filer i `src/ITNavet.Infrastructure/Migrations/Sql/core/NNNN_namn.sql`. Ändra aldrig en körd migration.
  Inga `DELIMITER` eller lagrade program. Designa för expand/contract.
- Runtimekontot har bara tabellrättigheter. Behöver en ny tabell andra rättigheter än SELECT/INSERT/UPDATE/DELETE,
  lägg till den i `RuntimeGrants.Special`.
- All SQL parametriseras (Dapper). Dynamisk SQL endast med vitlistade identifierare.
- Audit skrivs för säkerhetshändelser via `IAuditWriter`. Logga aldrig lösenord, TOTP-hemligheter, tokens eller hela request bodies.
- API under `/api/v1`, fel som ProblemDetails med `correlationId`. Ändrande anrop kräver CSRF-header `X-CSRF-TOKEN`.
- UI-strängar i `src/web/src/i18n/sv.ts`.

## Kontroller före commit

```bash
dotnet build ITNavet.slnx
```

```bash
ITNAVET_TEST_MYSQL="Server=127.0.0.1;Port=3306;User ID=root;Password=dev-only-root-password" dotnet test ITNavet.slnx
```

```bash
cd src/web && npm run build
```

Varningar behandlas som fel (`TreatWarningsAsErrors`). Stäng inte av en analysregel för att få grönt utan att motivera det.
