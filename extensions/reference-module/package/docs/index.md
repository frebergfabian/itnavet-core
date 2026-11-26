# Referensmodul

Referensmodulen bevisar modulkontraktet i IT-NAVET Core. Den används i utveckling och test och installeras inte i produktion.

- Permissions: `modules.reference.read`, `modules.reference.write`
- Egen tabell: `reference_note`
- API: `GET/POST /api/v1/ext/reference/notes?organisationId=`
- Ärendetyp: `reference.request` med prefix `REF`
- Jobb: `reference.cleanup` (varje timme)
