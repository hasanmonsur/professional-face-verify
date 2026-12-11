# API reference (v1)

Base URL: `https://<host>` (TLS terminated at ingress).

- Tenant routes: `Authorization: Bearer <api-key>` (`X-Api-Key` is also accepted).
- Admin routes: `X-Admin-Key: <operator key>`.
- Request/response bodies are JSON unless noted.
- Image routes use `multipart/form-data`. Uploads are parsed as a stream directly into bounded
  memory buffers; the API does not spool images to framework disk-backed form files, even when
  a request is malformed or oversized.
- Every response carries `X-Request-Id`. Send your own `X-Request-Id` (8–64 chars from
  `A–Z a–z 0–9 . _ : -`) to correlate logs; otherwise one is generated.

OpenAPI is exposed at `/openapi/v1.json` in Development only.

---

## 1. Authentication and scopes

| Scope | Grants |
|---|---|
| `subjects:write` | Register, re-enroll, delete subjects |
| `subjects:read` | Read subject metadata |
| `verify` | 1:1 verification and liveness checks |

A key may hold any subset. Calls without the required scope return `403 forbidden`.
The bootstrap key created with a tenant holds all scopes.

Key format (returned once, at creation):

```
fv_<16 lowercase hex>_<43-character base64 secret>
```

---

## 2. Errors

```json
{
  "error": {
    "code": "invalid_request",
    "message": "externalId is not valid.",
    "requestId": "8f1c2a9b4d7e4a0c9f3b2d1e6a5c8b7d"
  }
}
```

Do not parse `message`; branch on `code` and the HTTP status.

| Code | Status | Meaning |
|---|---|---|
| `invalid_request` | 400/415 | Malformed body, missing fields, wrong content type, bad id |
| `unauthorized` | 401 | Missing/invalid API or admin key |
| `forbidden` | 403 | Key lacks scope, or tenant is not active |
| `not_found` | 404 | Subject/key/tenant does not exist (tenant-scoped) |
| `subject_exists` | 409 | Re-enroll attempted without `replace=true` |
| `invalid_threshold` | 400 | Threshold outside configured min/max |
| `consent_required` | 400 | `consent=true` not supplied at enrollment |
| `invalid_image` | 415 | Not JPEG/PNG/WebP, bad header, type mismatch, bad dimensions |
| `image_too_large` | 413 | Image or request exceeds byte limits |
| `no_face` | 422 (enroll) / 200 `verified=false` (verify) | No face detected |
| `multiple_faces` | 422 / 200 `false` | More than one face |
| `low_quality` | 422 / 200 `false` | Low score/area, or enrollment images differ |
| `liveness_failed` | 422 (enroll) / 200 `false` (verify) | Anti-spoof veto |
| `liveness_unavailable` | 503 | Liveness required but unsupported/unevaluable |
| `template_rotation_required` | 409 | Tenant transform key rotated; re-enroll |
| `template_engine_mismatch` | 409 | Template built by another engine/model |
| `template_unreadable` | 500 | Ciphertext failed authentication (tamper/corruption) |
| `engine_unavailable` | 503 | Engine queue saturated or inference failed |
| `rate_limited` | 429 | Token bucket exhausted; see `Retry-After` |
| `request_timeout` | 504 | Exceeded `Limits:RequestTimeoutSeconds` |
| `internal_error` | 500 | Unexpected failure; details are not exposed |

A verification **non-match is not an error**: it returns `200` with `verified=false` and a
machine-readable `reason` (`threshold_exceeded`, `no_face`, `multiple_faces`, `low_quality`,
`liveness_failed`, `liveness_unavailable`).

---

## 3. Limits

| Item | Limit |
|---|---|
| Images per enrollment | 1–5 |
| Image size | 4 MiB (1 KiB minimum) |
| Image dimensions | ≤ 8192 × 8192 and ≤ 16,000,000 pixels |
| Formats | JPEG, PNG, WebP (magic-byte checked) |
| Server body cap | 21 MiB (Kestrel; keep ingress ≥ this) |
| Multipart body, enrollment | 21 MiB (5 × 4 MiB images + 1 MiB overhead) |
| Multipart body, verify/liveness | 5 MiB (1 × 4 MiB image + 1 MiB overhead) |
| `externalId` | 1–128 chars, starts alphanumeric, then `A–Z a–z 0–9 . _ : @ / -` |
| `displayName` | ≤ 256 chars (longer values are truncated) |
| `consentVersion` | 1–64 chars |
| Threshold | 0.05–0.90 (default `Face:MatchThreshold`, 0.35) |
| Request timeout | 30 s (default) |

Rate limits (per process, per tenant unless noted): verify 200 req/s burst 400; enroll
20 req/s burst 40; admin 10 req/s burst 20 per client IP (the direct peer unless the deployment
trusts a single ingress via `Http:TrustForwardedHeaders`). 429 includes `Retry-After`.

---

## 4. Enroll / re-enroll

`POST /v1/subjects` — scope `subjects:write`.

`multipart/form-data` fields:

| Field | Type | Required | Notes |
|---|---|---|---|
| `image` | file(s) | yes | 1–5 files, repeated field name |
| `externalId` | text | yes | Caller's stable subject id |
| `displayName` | text | no | Metadata only, ≤256 chars (truncated if longer) |
| `consent` | bool | yes | Must be `true` |
| `consentVersion` | text | yes | Version of your consent notice |
| `replace` | bool | no | `true` to allow re-enrollment |

All images must contain exactly one face, pass quality/area checks, satisfy liveness when
enabled, and be similar to each other (pairwise similarity ≥ 0.50). The centroid is
transformed and encrypted.

Response `201 Created` (or `200 OK` when `replace=true` and a subject existed):

```json
{
  "subjectId": "0192f3a4-5b6c-7d8e-9f00-112233445566",
  "externalId": "user-1",
  "displayName": "Alice",
  "imagesAccepted": 3,
  "quality": 0.9821,
  "templateVersion": 2,
  "engine": "yunet-sface@128#sha256:ab12cd34ef56ab78",
  "createdAt": "2026-01-01T10:00:00+00:00",
  "updatedAt": "2026-01-02T11:30:00+00:00",
  "replaced": true
}
```

The `Location` header points to the subject. A duplicate without `replace=true` returns
`409 subject_exists`.

```bash
curl -X POST https://api.example.com/v1/subjects \
  -H "Authorization: Bearer $FACEVERIFY_KEY" \
  -F "externalId=user-1" \
  -F "displayName=Alice" \
  -F "consent=true" \
  -F "consentVersion=v1" \
  -F "image=@front.jpg;type=image/jpeg" \
  -F "image=@side.jpg;type=image/jpeg"
```

---

## 5. Get subject metadata

`GET /v1/subjects/{externalId}` — scope `subjects:read`.

Returns non-biometric metadata only. `externalId` is a catch-all path segment and may contain
`/`; URL-encode reserved characters from your HTTP client.

```json
{
  "subjectId": "0192f3a4-5b6c-7d8e-9f00-112233445566",
  "externalId": "user-1",
  "displayName": "Alice",
  "engine": "yunet-sface@128#sha256:ab12cd34ef56ab78",
  "templateVersion": 2,
  "imagesCount": 3,
  "quality": 0.9821,
  "consentAt": "2026-01-01T10:00:00+00:00",
  "consentVersion": "v1",
  "createdAt": "2026-01-01T10:00:00+00:00",
  "updatedAt": "2026-01-02T11:30:00+00:00"
}
```

`404 not_found` if the subject does not exist **in the caller's tenant**.

---

## 6. Delete subject

`DELETE /v1/subjects/{externalId}` — scope `subjects:write`.

Hard-deletes the row and its biometric template. Returns `204 No Content`; `404` if absent.
Audit records are retained according to your retention policy.

```bash
curl -X DELETE https://api.example.com/v1/subjects/user-1 \
  -H "Authorization: Bearer $FACEVERIFY_KEY"
```

---

## 7. Verify (1:1)

`POST /v1/verify` — scope `verify`.

`multipart/form-data` fields:

| Field | Type | Required | Notes |
|---|---|---|---|
| `image` | file | yes | Exactly one image |
| `externalId` | text | yes | Subject to compare against |
| `threshold` | float | no | Overrides the configured threshold (0.05–0.90) |
| `requireLiveness` | bool | no | Overrides `Face:RequireLivenessOnVerify` |

Response `200 OK`:

```json
{
  "requestId": "8f1c2a9b4d7e4a0c9f3b2d1e6a5c8b7d",
  "verified": true,
  "reason": "match",
  "similarity": 0.7821,
  "distance": 0.2179,
  "threshold": 0.35,
  "confidence": 96.4,
  "liveness": {
    "evaluated": true,
    "passed": true,
    "score": null,
    "reason": null,
    "latencyMs": 0
  },
  "subjectId": "0192f3a4-5b6c-7d8e-9f00-112233445566",
  "templateVersion": 2,
  "engine": "buffalo_l@512#sha256:ab12cd34ef56ab78",
  "latencyMs": 21.4
}
```

- `distance = 1 − cosine(template, probe)`; `verified = distance ≤ threshold`.
- `confidence` is a monotonic logistic indicator around the threshold, **not** a calibrated
  probability of identity.
- Liveness `score` is `null` on the native self-verify path (only a veto bit is exposed).
- `liveness.latencyMs` is reserved; engine time is reported in the top-level `latencyMs`.
- `409 template_engine_mismatch` / `409 template_rotation_required` mean re-enrollment is
  required.
- `503 liveness_unavailable` when liveness is required but the engine cannot evaluate it.

```bash
curl -X POST https://api.example.com/v1/verify \
  -H "Authorization: Bearer $FACEVERIFY_KEY" \
  -F "externalId=user-1" \
  -F "image=@probe.jpg;type=image/jpeg"
```

### 7.1 Diagnose a decision

`POST /v1/verify/diagnose` — scope `verify`. Same multipart fields as `/v1/verify`.
It runs the full decision path (subject lookup, template decryption, probe analysis, cosine
distance) and returns the breakdown without changing state. Unlike `/v1/verify`, an unknown
subject is **not** a `404`; the response reports `subjectFound: false` so you can diagnose
enrollment problems.

Response `200 OK`:

```json
{
  "requestId": "8f1c2a9b4d7e4a0c9f3b2d1e6a5c8b7d",
  "externalId": "user-1",
  "subjectFound": true,
  "subjectEngineId": "mock@512",
  "subjectEmbeddingDim": 512,
  "subjectTransformVersion": 1,
  "currentTransformVersion": 1,
  "engineCompatible": true,
  "templateReadable": true,
  "probeAnalysis": {
    "faceCount": 1,
    "detectionScore": 0.99,
    "faceAreaRatio": 0.2,
    "embeddingPresent": true,
    "embeddingDim": 512,
    "livenessEvaluated": false,
    "livenessPassed": null,
    "livenessScore": null,
    "livenessReason": "not_requested",
    "latencyMs": 0.4
  },
  "distance": {
    "similarity": 0.7821,
    "distance": 0.2179,
    "threshold": 0.35,
    "withinThreshold": true,
    "confidence": 96.4,
    "templateDecrypted": true
  },
  "decision": {
    "verified": true,
    "reason": "match",
    "blockers": [],
    "requireLiveness": false,
    "livenessSatisfied": true
  },
  "suggestions": ["Verification should pass; check that liveness (if required) is also satisfied."]
}
```

- `decision.blockers` lists every reason the probe would fail, in order (no face, multiple
  faces, low detection score/face area, engine mismatch, stale transform version, liveness,
  or a distance gap).
- `suggestions` gives operator-facing remediation hints.
- `decision.reason` uses the same codes as `/v1/verify` (`match`, `threshold_exceeded`,
  `no_face`, `multiple_faces`, `low_quality`, `liveness_failed`, `liveness_unavailable`), plus
  `subject_not_found` when no enrollment exists, and falls back to a detailed blocker string for
  non-distance failures.
- Subject metadata (`externalId`, engine, versions) is only returned for a subject the caller's
  tenant owns; an unknown id yields `subjectFound: false`.

```bash
curl -X POST https://api.example.com/v1/verify/diagnose \
  -H "Authorization: Bearer $FACEVERIFY_KEY" \
  -F "externalId=user-1" \
  -F "image=@probe.jpg;type=image/jpeg" \
  -F "threshold=0.45"
```

---

## 8. Liveness / anti-spoof

`POST /v1/liveness` — scope `verify`.

`multipart/form-data`: one `image` file. No subject is required.

```json
{
  "requestId": "8f1c2a9b4d7e4a0c9f3b2d1e6a5c8b7d",
  "passed": true,
  "score": null,
  "reason": null,
  "latencyMs": 18.7
}
```

The native implementation runs a self-verify with anti-spoof enabled; `passed=false` means the
MiniFASNet ensemble vetoed the image. `503 liveness_unavailable` if the configured pack does
not support liveness (`Engine:SupportsLiveness=false`).

Note: retries are safe; liveness is stateless.

---

## 9. Health

| Method | Path | Auth | Behavior |
|---|---|---|---|
| `GET` | `/health/live` | none | Process liveness; does not touch dependencies |
| `GET` | `/health/ready` | none | Opens a Postgres connection (`SELECT 1`); 503 when not ready |
| `GET` | `/health` | none | Alias of `/health/ready` |

```json
{
  "status": "ready",
  "service": "faceverify",
  "detail": "postgres:ok",
  "engine": "yunet-sface@128#sha256:ab12cd34ef56ab78",
  "checkedAt": "2026-01-01T10:00:00+00:00"
}
```

---

## 10. Metrics

`GET /metrics` — requires `X-Admin-Key`; returns Prometheus text (`text/plain; version=0.0.4`).

- `faceverify_requests_total{route,status}`
- `faceverify_outcomes_total{outcome}`
- `faceverify_request_duration_ms` histogram (`_bucket`, `_count`, `_sum`)
- `faceverify_engine_info{model,kind,dimension}`
- `faceverify_audit_written_total`, `faceverify_audit_dropped_total` (Postgres mode)

Routes are coarse classes (`verify`, `liveness`, `subjects`, `admin`, `health`, `metrics`).

---

## 11. Admin API

All admin routes require `X-Admin-Key` and are rate limited per client IP. The admin key is a
root credential; see `docs/SECURITY.md`.

### 11.1 Create tenant

`POST /v1/admin/tenants`

```json
{ "name": "acme" }
```

`201 Created`:

```json
{
  "tenantId": "0192f3a4-5b6c-7d8e-9f00-112233445566",
  "apiKey": "fv_0123456789abcdef_ABC...43chars",
  "keyPrefix": "0123456789abcdef",
  "scopes": ["subjects:read", "subjects:write", "verify"],
  "createdAt": "2026-01-01T10:00:00+00:00"
}
```

The API key is shown **once**. Store it immediately. `Location` points to the tenant.

### 11.2 Issue API key

`POST /v1/admin/tenants/{tenantId}/keys`

```json
{
  "name": "mobile-prod",
  "scopes": ["verify"],
  "expiresAt": "2027-01-01T00:00:00Z"
}
```

`scopes` must be non-empty and contain only valid scopes. `expiresAt` is optional and must be
in the future. Response `201 Created`:

```json
{
  "keyId": "0192f3a4-5b6c-7d8e-9f00-112233445577",
  "tenantId": "0192f3a4-5b6c-7d8e-9f00-112233445566",
  "apiKey": "fv_0123456789abcdef_ABC...43chars",
  "keyPrefix": "0123456789abcdef",
  "scopes": ["verify"],
  "expiresAt": "2027-01-01T00:00:00+00:00"
}
```

### 11.3 List API keys

`GET /v1/admin/tenants/{tenantId}/keys` → `200` array (empty if the tenant has no keys).
Secrets are never returned. `404 not_found` if the tenant does not exist.

```json
[
  {
    "id": "0192f3a4-5b6c-7d8e-9f00-112233445577",
    "name": "mobile-prod",
    "keyPrefix": "0123456789abcdef",
    "scopes": ["verify"],
    "createdAt": "2026-01-01T10:00:00+00:00",
    "expiresAt": "2027-01-01T00:00:00+00:00",
    "revokedAt": null,
    "lastUsedAt": "2026-02-01T09:12:00+00:00"
  }
]
```

### 11.4 Revoke API key

`POST /v1/admin/keys/{keyId}/revoke` → `204 No Content`; `404` if unknown.

With `Security:ApiKeyCacheSeconds > 0`, a previously cached key may remain accepted for up to
that TTL. Set it to `0` if revocation must be immediate.

### 11.5 Rotate tenant transform key

`POST /v1/admin/tenants/{tenantId}/transform/rotate` → `200`

```json
{ "tenantId": "0192...", "transformVersion": 2, "reenrollmentRequired": true }
```

All existing templates for the tenant become unusable (`409 template_rotation_required`) and
subjects must be re-enrolled. This is the biometric revocation mechanism.

### 11.6 Rewrap tenant keys (KEK rotation)

`POST /v1/admin/kek/rewrap` → `200`

```json
{ "tenantsRewrapped": 42, "failures": 0 }
```

Run after adding a new KEK and setting `CurrentKekVersion`. Keep the previous KEK configured
until `failures=0` and all tenants are verified.

---

## 12. Development-only test headers

Only honored when `ASPNETCORE_ENVIRONMENT` is `Development` or `Testing` with the mock engine:

| Header | Effect |
|---|---|
| `X-Dev-Face-Key: <persona>` | Deterministic embedding; the same persona matches |
| *(no `X-Dev-Face-Key`)* | Embedding derived from the image bytes; different images do not match |
| `X-Dev-Liveness: false` | Simulate a spoof veto |
| `X-Dev-Faces: 0|2..8` | Simulate no face or multiple faces |

They are ignored in Production. Never send real biometric data to a mock deployment.

---

## 13. Example: full lifecycle

```bash
BASE=https://api.example.com
ADMIN="X-Admin-Key: $ADMIN_KEY"

# 1. Create tenant
TENANT=$(curl -s -X POST "$BASE/v1/admin/tenants" -H "$ADMIN" \
  -H "Content-Type: application/json" -d '{"name":"acme"}')
KEY=$(echo "$TENANT" | jq -r .apiKey)
TENANT_ID=$(echo "$TENANT" | jq -r .tenantId)

# 2. Enroll
curl -s -X POST "$BASE/v1/subjects" -H "Authorization: Bearer $KEY" \
  -F "externalId=user-1" -F "consent=true" -F "consentVersion=v1" \
  -F "image=@front.jpg;type=image/jpeg"

# 3. Verify
curl -s -X POST "$BASE/v1/verify" -H "Authorization: Bearer $KEY" \
  -F "externalId=user-1" -F "image=@probe.jpg;type=image/jpeg"

# 4. Issue a verify-only key, then revoke the bootstrap key
curl -s -X POST "$BASE/v1/admin/tenants/$TENANT_ID/keys" -H "$ADMIN" \
  -H "Content-Type: application/json" -d '{"name":"edge","scopes":["verify"]}'

# 5. Erase a subject
curl -s -X DELETE "$BASE/v1/subjects/user-1" -H "Authorization: Bearer $KEY"
```
