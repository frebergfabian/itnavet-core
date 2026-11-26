# ADR 0006: Frontend

Status: Accepterat • Datum: 2026-11-26

## Beslut

React 19 + TypeScript 6 + Vite 8 + React Router 7. Ingen komponentbiblioteksberoende och inga externa typsnitt,
ikoner eller CDN – allt levereras lokalt. Egen liten uppsättning komponenter (fält med etikett och felkoppling,
felsammanfattning, sidrubrik som tar fokus). Strängar i `src/i18n/sv.ts`.

Versioner valdes så att de var minst två veckor gamla vid valet. TypeScript 7 (ny kompilator) och React Router 8
väljs inte förrän de verifierats.

## Konsekvenser

- CSP kan hållas till `'self'` utan `unsafe-inline`/`unsafe-eval`.
- PWA (manifest, service worker) läggs till i leverans F enligt specifikationens allowlist-krav.
