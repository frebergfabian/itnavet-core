# Tillgänglighet – verifiering

Mål: WCAG 2.2 AA som utvecklingsmål och dokumenterad täckning mot tillämpliga delar av EN 301 549.
Den fullständiga granskningen görs i leverans F. Detta dokument redovisar vad som byggts in och vad som faktiskt
kontrollerats i leverans A.

## Inbyggt

| Område | Implementation |
|---|---|
| Språk | `lang="sv"` |
| Hoppa till innehållet | Första fokuserbara element i skalet |
| Rubriker och fokus | Varje sida har en `h1` som tar fokus vid sidbyte |
| Formulär | Synliga etiketter; hjälptext och fel kopplade med `aria-describedby`; `aria-invalid`; felsammanfattning med `role="alert"` |
| Navigation | Appikonlisten har `aria-label="Appar"`; varje app har ett tillgängligt namn som innehåller den synliga etiketten; aktiv länk markeras med `aria-current` (React Router) och visuellt |
| Fokusmarkering | 3 px synlig fokusring på alla interaktiva element |
| Status | Text bär betydelsen ("Fungerar", "Nekad"); färg och symbol kompletterar |
| Tabeller | `th scope="col"`; dold kolumnrubrik för åtgärdsknappar; knappar har beskrivande namn ("Avsluta sessionen från Chrome på Linux") |
| Rörelse | Inga animationer; `prefers-reduced-motion` respekteras |
| Mörkt läge | Färger för ljust och mörkt läge |
| Små skärmar | Ikonlisten flyttas till nederkant, sidomenyn ovanför innehållet; ingen dubbel navigation; tabeller rullar inom sin ram |

## Kontrollerat i leverans A

| Kontroll | Metod | Resultat |
|---|---|---|
| Hela inloggnings-, registrerings-, profil- och adminflödet går att genomföra | Automatiserad körning i Chromium (Playwright) med rollbaserade selektorer (`getByRole`, `getByLabel`) | Godkänt – alla fält och knappar hittades via tillgängliga namn |
| Första Tab-stopp är "Hoppa till innehållet" | Samma körning | Godkänt |
| Layout vid 390 px bredd | Skärmbild | Ingen horisontell sidrullning |

## Inte gjort

- Manuell granskning med skärmläsare (NVDA, VoiceOver) – **inte gjord**.
- Fullständig tangentbordsgenomgång av alla vyer – **inte gjord**.
- Kontrastmätning med verktyg – **inte gjord**; färgerna är valda för hög kontrast men inte uppmätta.
- Automatisk testning med axe eller motsvarande – planerad i leverans F.

Specifikationen kräver manuell verifiering av navigering, inloggning, matris, tabeller, dialoger och uppladdning
med tangentbord och skärmläsare. Den görs i leverans F och redovisas här.
