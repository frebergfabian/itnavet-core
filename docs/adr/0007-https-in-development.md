# ADR 0007: HTTPS även i lokal utveckling

Status: Accepterat • Datum: 2026-11-26

## Sammanhang

Sessions- och CSRF-cookies har `Secure` och `__Host-`-prefix. ASP.NET Antiforgery vägrar dessutom att utfärda
token över okrypterad HTTP när cookien kräver Secure. Att lätta på detta i utvecklingsläge skulle ge en
konfigurationsflagga som kan hamna i drift.

## Beslut

Backend körs lokalt på `https://localhost:5443` med ASP.NET Core-utvecklingscertifikatet (`dotnet dev-certs https --trust`).
Vite-servern proxar `/api` och `/health` dit. I drift avslutas TLS i Nginx och appen ser `https` via
`X-Forwarded-Proto` från en betrodd proxyadress.

## Konsekvenser

Ingen kodväg skiljer cookie- eller CSRF-säkerhet mellan miljöer.
