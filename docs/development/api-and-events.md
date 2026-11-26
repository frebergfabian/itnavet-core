# API

Alla endpoints ligger under `/api/v1`. Svar är JSON. Fel är ProblemDetails (`application/problem+json`) med
`correlationId` som också finns i headern `X-Correlation-ID`. Interna fel, SQL och stackspår returneras aldrig.

Ändrande anrop (POST, PUT, PATCH, DELETE) kräver headern `X-CSRF-TOKEN` med token från `GET /api/v1/auth/csrf`.
Token är bunden till inloggningsstatus och ska hämtas på nytt efter inloggning. Utan giltig token: `400`.

OpenAPI-beskrivning och Swagger UI bakom egen behörighet läggs till i leverans B när API:t växer.

## Autentisering (`/api/v1/auth`)

| Metod | Sökväg | Kräver | Svar |
|---|---|---|---|
| GET | `/csrf` | – | `{ token }` |
| POST | `/login` | CSRF | `200 { next: "mfa" \| "enroll" }` eller `401` (samma svar för alla fel) |
| POST | `/mfa` | delsteg `mfa` | `204` + sessionscookie, eller `401` |
| POST | `/recovery` | delsteg `mfa` | `200 { remainingRecoveryCodes }` + session, eller `401` |
| POST | `/enrollment` | delsteg `enroll` | `200 { sharedKey, qrCodeDataUri }` – enda stället hemligheten visas |
| POST | `/enrollment/confirm` | delsteg `enroll` | `200 { recoveryCodes[10] }` + session |
| POST | `/logout` | session | `204`, `Clear-Site-Data` |

Hastighetsbegränsning: `RateLimits:AuthRequestsPerMinute` per klientadress (standard 20).

## Min profil (`/api/v1/me`) – kräver session

| Metod | Sökväg | Svar |
|---|---|---|
| GET | `/` | konto, MFA-status, kvarvarande återställningskoder, globalt tillåtna rättigheter, sessionsgränser |
| GET | `/sessions` | aktiva sessioner för kontot |
| DELETE | `/sessions/{id}` | `204`; `404` om sessionen inte tillhör kontot |
| POST | `/password` | `204` och alla sessioner återkallas; `400` med fältfel |

## Administration (`/api/v1/admin`) – kräver session och `core.admin.access`

| Metod | Sökväg | Permission | Svar |
|---|---|---|---|
| GET | `/audit?before=&operation=&actorUserId=&limit=` | `core.audit.read` | senaste först, högst 200 per sida |
| GET | `/system/status` | `core.system.status.read` | version, miljö, hälsokontroller med beskrivning |

## Register (leverans B)

Alla objekt bär en ansvarig organisation. Listor filtreras i servern före antal och sidor; ett objekt utan läsrätt
svarar `404`. Ändringar kräver `If-Match: "<version>"` (saknas: `428`, fel version: `412`). Svar på enskilda objekt har `ETag`.

| Metod | Sökväg | Permission |
|---|---|---|
| GET/POST, GET/PUT `{id}` | `/api/v1/organisations` | `core.organisations.read` / `.manage` (Global för skapa/ändra) |
| GET `?organisationId=`, POST, PUT `{id}`, POST `{id}/move` (`preview`) | `/api/v1/organisation-units` | `core.organisations.read` / `.manage` i organisationen |
| GET `?parentId=`, POST, PUT `{id}` | `/api/v1/places` | `core.places.read` / `.manage` |
| GET `?q=&page=&pageSize=`, GET/PUT `{id}`, POST | `/api/v1/people` | `core.people.read` / `.manage` på personens hemvist |
| POST | `/api/v1/people/import` | `core.people.import` |

PUT av person godtar bara `displayName`, `email`, `phone`, `isActive`; andra fält ger `400`.

## Behörighetsadministration (leverans B) – `/api/v1/admin`

| Sökväg | Permission |
|---|---|
| `GET /users`, `GET /users/{id}`, `POST /users`, `POST /users/{id}/deactivate\|activate` | `core.users.read` / `.manage` |
| `GET /users/{id}/effective-access`, `GET /permissions/evaluate` | `core.access.evaluate` |
| `GET /permissions`, `GET /roles`, `GET /roles/{id}`, `GET /matrix` | `core.roles.read` |
| `POST /roles`, `PUT /roles/{id}/permissions` (`preview`, `If-Match`) | `core.roles.manage` |
| `GET/POST/DELETE /role-assignments`, `/grants` | `core.access.assign` + delegering |
| `GET/POST/DELETE /delegations` | `core.access.delegate` + `core.access.global` |
| `GET/POST/DELETE /group-mappings` | `core.group_mappings.manage` + delegering |
| `/service-identities`, `/{id}/keys`, `/{id}/deactivate` | `core.service_identities.manage` |

Skyddade ändringar svarar `403` med `type` `.../reauthentication_required` tills `POST /api/v1/auth/reauthenticate`
(`{ password, code }`) gjorts inom 10 minuter.

## Extern inloggning

`GET /api/v1/auth/providers` listar IdP:er. `GET /api/v1/auth/oidc/{nyckel}/login` startar inloggningen;
callback tas emot på `/signin-oidc-{nyckel}`.

## Integrationer

Header `Authorization: ApiKey itn_...`. Inga CSRF-token krävs. Hastighetsbegränsning per identitet
(`RateLimits:RequestsPerMinute`, standard 600).

## Hälsa

| Sökväg | Innehåll |
|---|---|
| `/health/live` | `Healthy` om processen svarar |
| `/health/ready` | `Healthy`/`Unhealthy` för databas, schema och runtimekontots rättigheter – utan detaljer |

## Ärenden (leverans C)

| Metod | Sökväg | Krav |
|---|---|---|
| GET | `/api/v1/cases/types` | inloggad |
| GET | `/api/v1/cases?q=&status=&open=&assignedToMe=&organisationId=&sort=updated\|created\|number\|title&page=&pageSize=` | typens läsrätt i någon avgränsning; filtreras per ärende |
| POST | `/api/v1/cases` (+ `Idempotency-Key`) | typens skapa-rätt i målorganisationen; `201`, eller `200` vid upprepning |
| GET/PUT | `/api/v1/cases/{id}` (`If-Match`) | läs/ändra-rätt på ärendet; `404` om dolt |
| POST | `/api/v1/cases/{id}/status` `{status, resolution}` (`If-Match`) | ändra-rätt; övergång enligt typen |
| GET | `/api/v1/cases/{id}/history` | läsrätt |
| GET | `/api/v1/cases/export` (CSV) | `core.cases.export` + läsrätt per ärende; formelceller neutraliseras |

## Kommentarer och bilagor

| Metod | Sökväg | Krav |
|---|---|---|
| GET/POST | `/api/v1/resources/{id}/comments` | resurstypens läs-/skrivrätt; interna kräver `core.comments.internal` |
| PUT | `/api/v1/resources/{id}/comments/{commentId}` (`If-Match`) | författaren |
| GET/POST | `/api/v1/resources/{id}/attachments` (multipart, fält `file`) | läs-/skrivrätt |
| GET | `/api/v1/resources/{id}/attachments/{attachmentId}/content` | läsrätt; endast `available` |
| DELETE | `/api/v1/resources/{id}/attachments/{attachmentId}` | skrivrätt |

## Notifieringar, sökning, registerutdrag, jobb

| Metod | Sökväg | Krav |
|---|---|---|
| GET | `/api/v1/notifications?unreadOnly=` | egna; dolda resurser filtreras bort |
| POST | `/api/v1/notifications/{id}/read`, `/read-all` | egna |
| GET | `/api/v1/search?q=` | träffar och antal efter behörighetsfilter |
| GET | `/api/v1/admin/people/{id}/export` | `core.privacy.export` (admin) |
| GET | `/api/v1/admin/jobs?status=` | `core.jobs.read` |

## Händelser (outbox)

`case.created`, `case.assigned`, `case.status_changed`, `comment.added`. Nyttolasten innehåller ID och ärendenummer,
inte titel eller beskrivning. Prenumeranter implementerar `IOutboxSubscriber`; jobbhanterare `IJobHandler`.
