# FaceVerify web client

`src/FaceVerify.Client` is a server-rendered ASP.NET Core (Razor Pages) integration client for
the FaceVerify API. It is a real API consumer: every enrollment, verification, liveness check,
lookup, and delete is an HTTP request built with the same multipart/JSON contract described in
[`API.md`](API.md).

The client exists to demonstrate and test integration. It is not a multi-tenant identity portal;
put it behind your own authentication and authorization before exposing it.

---

## Shape

```
Browser ──HTML form──► FaceVerify.Client ──Bearer API key──► FaceVerify.Api
                         (Razor Pages,
                          typed HttpClient)
```

- **The tenant API key stays on the server.** It is read from configuration, attached as
  `Authorization: Bearer` by the typed client, and never rendered in HTML or JavaScript.
- **No client-side API calls.** Forms post to the Razor Pages app, which forwards the request.
  The browser never talks to the API directly, so CORS is not involved.
- **Antiforgery.** Razor Pages antiforgery tokens protect every POST; the strict CSP allows only
  same-origin forms, styles, and scripts.
- **No image persistence.** The form reader's memory threshold equals the 25 MiB body cap, so
  biometric uploads are not written to ASP.NET Core's temp-file buffers. The typed client keeps
  them in a bounded byte array for the duration of one request.
- **Bounded uploads.** 1 KiB–4 MiB per image, 1–5 images per enrollment, PNG/JPEG/WebP only,
  matching the API defaults (`Images:MinBytes`, `Images:MaxBytes`,
  `Face:Enrollment:MaxImages`).
- **Structured errors.** The API's `{"error":{"code","message","requestId"}}` envelope and
  `X-Request-Id` header are surfaced verbatim, including transport, timeout, and not-configured
  errors produced locally.

---

## Configuration

Section `FaceVerifyApi`:

| Key | Default | Meaning |
|---|---|---|
| `BaseUrl` | `http://127.0.0.1:5080` | Absolute HTTP(S) API base URL |
| `ApiKey` | empty | Tenant key with the scopes for the pages you use |
| `TimeoutSeconds` | `30` | End-to-end HTTP timeout (1–300) |
| `EnableDevHeaders` | `false` | Send `X-Dev-*` headers to the mock engine |
| `DefaultDevPersona` | empty | Optional persona used when the form leaves the field blank; empty means derive a per-image identity |

Scopes: `subjects:write` for enrollment and delete, `subjects:read` for lookup, `verify` for
verification and liveness. The key returned when a tenant is created has all three.

Never commit the key. Use user-secrets for local runs and the platform secret store elsewhere:

```powershell
dotnet user-secrets set "FaceVerifyApi:ApiKey" "fv_..._..." --project src/FaceVerify.Client
# or
$env:FaceVerifyApi__ApiKey = "fv_..._..."
```

The app starts without a key so the overview page can explain what is missing; every API-backed
page then shows a `client_not_configured` error until a key is supplied.

---

## Run it

Start the API (Development uses in-memory storage and the mock engine):

```powershell
$env:ASPNETCORE_ENVIRONMENT = "Development"
dotnet run --project src/FaceVerify.Api --urls http://127.0.0.1:5080
```

Then, in another terminal, start the client. The helper creates a demo tenant with the development
admin key and passes its key to the client through environment variables:

```powershell
powershell -ExecutionPolicy Bypass -File scripts/run-client.ps1
# http://127.0.0.1:5090
```

Or configure the key manually and run the project:

```powershell
$env:FaceVerifyApi__ApiKey = "<tenant key>"
dotnet run --project src/FaceVerify.Client --urls http://127.0.0.1:5090
```

`run-client.ps1` options: `-ApiBaseUrl`, `-ClientUrl`, `-ApiKey`, `-AdminKey`, `-TenantName`,
`-Configuration`, `-Environment`, and `-NoDevHeaders`. For a non-development environment, pass
`-Environment Production -NoDevHeaders`.

### Pages

| Page | API calls | Notes |
|---|---|---|
| `/` | `GET /health/live` | Masked key, engine, connectivity |
| `/Enroll` | `POST /v1/subjects` | 1–5 images, consent required; duplicate without replace → `409` |
| `/Verify` | `POST /v1/verify` | 1:1; a non-match is `200 verified:false`, not an HTTP error |
| `/Diagnose` | `POST /v1/verify/diagnose` | Decision breakdown: blockers, distance vs threshold, suggestions |
| `/Liveness` | `POST /v1/liveness` | Anti-spoof for one image |
| `/Subject` | `GET`/`DELETE /v1/subjects/{externalId}` | Metadata lookup and irreversible delete |

Use `/Diagnose` when a real verification returns `verified:false`: it shows each blocking
factor (no face, multiple faces, low quality, engine mismatch, stale transform version,
liveness, or `subject_not_found`) plus the similarity/distance gap and suggested fixes.
A failed `/Verify` result links straight to `/Diagnose?externalId=…`; it never changes state.

Development builds show extra persona / simulated-liveness controls. They only work when the
client option `EnableDevHeaders=true` **and** the API is running in Development/Testing.

---

## Development notes

- **Typed client:** `Services/FaceVerifyApiClient.cs` returns `ApiResult<T>` rather than throwing
  for API or transport failures. Cancellation by the browser propagates; the configured timeout
  is reported as `timeout`, and a refused connection as `api_unreachable`.
- **External IDs** may contain `/` because the API routes them with a catch-all segment
  (`/{**externalId}`); the client form applies the same character rules.
- **Request size:** Kestrel and `FormOptions` both cap requests at 25 MiB
  (`Images:MaxBytes × MaxImages + 1 MiB`), and `MemoryBufferThreshold` matches that cap.
- **No retries.** Enrollment and delete are not retried automatically; a retry after an unknown
  outcome could create or delete twice. Surface the request ID and let the operator decide.

---

## Tests

`tests/FaceVerify.Client.Tests` hosts both the real client and the real API in memory and covers:

- typed client: enroll → verify match/mismatch, liveness, lookup/delete, duplicate conflict,
  missing key, unreachable API;
- pages: overview health, enrollment, verification, spoof display, consent validation,
  lookup/delete round trip, antiforgery and multipart form binding;
- uploads: content-type normalization, size limits, in-memory copy.

Run them with the rest of the solution:

```powershell
dotnet test FaceVerify.slnx -v minimal
```

---

## Security boundary

- Put the client behind your identity provider, VPN, or an authenticating reverse proxy. Anyone
  who can reach the client can use its tenant key for the operations the pages expose.
- Keep `EnableDevHeaders=false` outside Development. The `X-Dev-*` headers bypass the mock
  engine's normal input behavior and must never be honored by production configuration.
- Terminate TLS at the ingress or on the client host; the Production pipeline enables HSTS and
  HTTPS redirection.
- The client does not store biometric images, templates, or API responses. Logs contain request
  paths and status codes, not image bodies or the key.
