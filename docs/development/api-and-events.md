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

## Hälsa

| Sökväg | Innehåll |
|---|---|
| `/health/live` | `Healthy` om processen svarar |
| `/health/ready` | `Healthy`/`Unhealthy` för databas, schema och runtimekontots rättigheter – utan detaljer |

## Händelser

Händelser och outbox införs i leverans C.
