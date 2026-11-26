# Säkerhet

## Rapportera en sårbarhet

Rapportera misstänkta sårbarheter privat till projektets säkerhetskontakt, inte i ett publikt ärende.

> **Öppet beslut:** säkerhetskontakt, krypterad rapporteringskanal och svarstider är inte fastställda.
> Ansvarig: beställaren (Fabian Freberg). Måste avgöras innan repositoryt publiceras.

Ta med berörd version, steg för att återskapa och bedömd påverkan. Skicka inte riktiga personuppgifter
eller produktionsdata i rapporten.

## Versioner som får säkerhetsrättelser

Ingen version är släppt för produktion. 0.x är utvecklingsversioner.

## Säkerhetsdokumentation

- [Hotmodell](docs/security/threat-model.md)
- [Kontrollmatris (OWASP ASVS 5.0 nivå 2)](docs/security/control-matrix.md)
- [Autentisering och auktorisering](docs/security/authentication-and-authorisation.md)

Automatiska tester ersätter inte penetrationstest eller manuell säkerhetsgranskning. Ingen sådan
granskning har genomförts ännu.
