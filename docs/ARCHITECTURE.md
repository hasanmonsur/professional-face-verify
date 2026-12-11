# FaceVerify — Full Architecture

> Status: implementation-accurate as of the current workspace. The native GGUF and live
> PostgreSQL paths are implemented but were not executable in this environment (no model
> artifacts/toolchain/DB), so those sections describe the code path and the required deployment
> shape rather than a measured result.

---

## 1. Executive summary

FaceVerify is a **1:1 face verification service**: a tenant enrolls a person once under an
`externalId`, then asks “is this probe image the same person?” and gets a decision plus scores.
It is built for a hostile-data environment:

- **No reusable biometrics at rest.** The stored template is a cancellable, encrypted vector —
  never an image, face crop, or raw embedding.
- **Fail closed.** Ambiguous input (no face, many faces, low quality, spoof, engine mismatch,
  rotation) never becomes a match.
- **Stateless, horizontal API.** Replicas share PostgreSQL; inference capacity is a bounded
  worker pool per replica.
- **Explicit overload behavior.** A saturated engine returns `503` fast instead of growing tail
  latency into timeouts.
- **Operable by default.** Liveness/readiness probes, Prometheus metrics, tamper-evident audit,
  startup configuration guards, and a one-shot migration path.

Target: **1,000 verification TPS at the application tier**, with a separately sized native
inference tier. Non-goals: 1:N search, watchlists, image storage, and face analytics.

Technology: **.NET 10 (net10.0)**, ASP.NET Core minimal APIs, Dapper + Npgsql, PostgreSQL 16+,
P/Invoke to `libfacedetect` from `mudler/face-detect.cpp`, GGUF model packs from
`mudler/face-detect-gguf`, and a server-rendered Razor Pages client.

---

## 2. System context

```mermaid
flowchart LR
    Backend["Tenant backend / identity service"] -->|"HTTPS + Bearer API key"| Ingress["Ingress / L7 LB (TLS)"]
    Browser["Operator browser"] -->|"HTTPS"| WebClient["FaceVerify.Client (Razor Pages)"]
    WebClient -->|"HTTPS + server-side API key"| Ingress
    Admin["Operator / platform automation"] -->|"X-Admin-Key"| Ingress
    Ingress --> API["FaceVerify.Api replicas"]
    Prometheus["Prometheus"] -->|"/metrics (admin key)"| API
    API --> PG[("PostgreSQL 16+")]
    API --> Engine["Native face engine (GGUF + libfacedetect)"]
```

Actors and trust boundaries:

| Actor | Trust boundary | Credential |
|---|---|---|
| Tenant application | External/partner | Tenant API key (`Authorization: Bearer`) |
| Web client (operator UI) | Internal/public web | Tenant key held **server-side only** |
| Platform admin | Highly trusted | `X-Admin-Key` (hash configured in production) |
| Prometheus | Internal network | `X-Admin-Key` on `/metrics` |
| Face engine | Same process | No credential; native library + model files |

The client never exposes the tenant key to the browser: the browser talks only to the Razor
Pages server, which relays API calls with the key.

---

## 3. Container and code architecture

### 3.1 Projects

| Project | SDK | Responsibility |
|---|---|---|
| `src/FaceVerify.Core` | classlib | Domain models, services, decision policy, math, key/input rules, abstractions |
| `src/FaceVerify.Infrastructure` | classlib | PostgreSQL (Dapper/Npgsql), schema, crypto implementations, engine pool, audit pipeline |
| `src/FaceVerify.Api` | web | HTTP surface, middleware, auth, rate limiting, metrics, composition root |
| `src/FaceVerify.Client` | web | Razor Pages operator UI + typed API client |
| `tests/FaceVerify.Tests` | xunit | Unit/service tests: math, crypto, validation, config, policy |
| `tests/FaceVerify.Api.Tests` | xunit | API contract tests hosted in-memory |
| `tests/FaceVerify.Client.Tests` | xunit | Typed-client and Razor Page flow tests against an in-memory API |
| `tools/FaceVerify.LoadTest` | console | Closed-loop HTTP load generator |
| `tests/Shared` | shared source | Test images and secrets |

Dependency rule: `Api → Infrastructure → Core`, `Client → (HTTP only)`, tests → all.
`Core` has no infrastructure dependency, so decision logic can be tested without a database,
engine, or HTTP host.

### 3.2 Core abstractions

```csharp
public interface IFaceEngine
{
    EngineDescriptor Descriptor { get; }
    ValueTask<FaceObservation> AnalyzeAsync(
        ImagePayload image, ImageInfo imageInfo, bool runLiveness, CancellationToken ct);
}
```

Supporting ports: `ISubjectRepository`, `ITenantRepository`, `IApiKeyRepository`,
`ITenantKeyProvider`, `ITemplateCipher`, `ITemplateTransformer`, `IImageValidator`,
`IAuditSink`, `IReadinessProbe`, `IAdminKeyValidator`, `IApiKeyAuthenticator`.

Domain services are singletons and stateless: `EnrollmentService`, `VerificationService`,
`LivenessService`, `SubjectService`, `AdminService`.

### 3.3 Container view

```mermaid
flowchart TB
    subgraph API["FaceVerify.Api"]
        MW["Middleware: context → timeout → errors → auth → rate limit"]
        EP["Endpoints: subjects / verify / diagnose / liveness / admin / health / metrics"]
        SVC["Domain services"]
        AUTH["API-key auth + cache"]
        RL["Token-bucket limiter"]
        MET["Metrics"]
    end
    subgraph INF["FaceVerify.Infrastructure"]
        REPO["Dapper repositories"]
        CRYPTO["AES-GCM + signed permutation + KEK protector"]
        AUDIT["Audit channel + binary COPY"]
        POOL["NativeFaceEngine worker pool"]
        MOCK["MockFaceEngine (dev/test)"]
    end
    PG[("PostgreSQL")]
    NATIVE["libfacedetect + GGUF"]

    MW --> AUTH --> RL --> EP --> SVC
    SVC --> REPO --> PG
    SVC --> CRYPTO
    SVC --> POOL --> NATIVE
    SVC --> MOCK
    SVC --> AUDIT --> PG
    EP --> MET
```

---

## 4. Runtime topology

| Environment | Storage | Engine | Notes |
|---|---|---|---|
| Development | InMemory (default) or PostgreSQL | Mock | No model required; dev headers enabled |
| Testing | InMemory | Mock | Deterministic API/client tests |
| Docker Compose | PostgreSQL | Mock | Real schema/repositories/audit; not production |
| Production | PostgreSQL | Native | Mock, plaintext admin key, and in-memory storage are rejected at startup |

Production topology:

```text
Ingress (TLS, 21 MiB body limit)
   │  keep-alive
   ├── FaceVerify.Api pod 0 ── native workers (GGUF contexts) ── model/native PVCs (RO)
   ├── FaceVerify.Api pod 1 ── native workers
   └── FaceVerify.Api pod N ── native workers
          │
          └── PgBouncer (transaction pooling) ── PostgreSQL primary (+ read replicas if used)
```

Pods are stateless. The only local state is the per-process inference queue and a bounded
request-key cache; losing a pod loses no durable data. Audit is persisted asynchronously.

---

## 5. HTTP request pipeline

Middleware order from `Program.cs`:

1. **Kestrel limits** — no `Server` header, no synchronous IO, 21 MiB body cap, 32 KiB headers,
   100 headers, 15 s header timeout, 75 s keep-alive.
2. **Request context** — validated/generated request id (`X-Request-Id`), security headers,
   latency measurement.
3. **Request timeout** — 30 s default; JSON `504 request_timeout`.
4. **Exception mapping** — domain exceptions → stable error envelope; unexpected → `500`;
   disconnect → `499`; never leaks stack traces.
5. **Routing** — endpoint metadata drives authorization.
6. **Authentication** — `/v1/*` requires either a tenant scope requirement or admin metadata;
   `/health*`, `/`, and OpenAPI (Development) are anonymous.
7. **Rate limiting** — per-tenant buckets for verify/enroll; per-IP buckets for admin.
8. **Endpoint** — streaming multipart parse into bounded buffers, validation, service call.
9. **Metrics** — counters/histograms emitted in `finally`, so failures are counted.

Cross-cutting properties:

- Body parsing uses a custom streaming multipart reader; biometric uploads are not spooled to
  framework temp files.
- `X-Dev-Face-Key`, `X-Dev-Liveness`, `X-Dev-Faces` are honored only in Development/Testing.
- `Http:TrustForwardedHeaders=false` by default; enabling it requires an ingress-only trust
  boundary.

---

## 6. API surface

| Method | Route | Auth | Purpose |
|---|---|---|---|
| `POST` | `/v1/subjects` | `subjects:write` | Enroll/replace one subject (1–5 images) |
| `GET` | `/v1/subjects/{externalId}` | `subjects:read` | Subject metadata |
| `DELETE` | `/v1/subjects/{externalId}` | `subjects:write` | Irreversible delete |
| `POST` | `/v1/verify` | `verify` | 1:1 decision + scores |
| `POST` | `/v1/verify/diagnose` | `verify` | Full decision breakdown, no state change |
| `POST` | `/v1/liveness` | `verify` | Anti-spoof check |
| `POST` | `/v1/admin/tenants` | admin | Create tenant, returns first key |
| `POST` | `/v1/admin/tenants/{id}/keys` | admin | Issue scoped key |
| `GET` | `/v1/admin/tenants/{id}/keys` | admin | List key metadata |
| `POST` | `/v1/admin/keys/{id}/revoke` | admin | Revoke key |
| `POST` | `/v1/admin/tenants/{id}/transform/rotate` | admin | Rotate cancellable transform key |
| `POST` | `/v1/admin/kek/rewrap` | admin | Re-wrap tenant keys under current KEK |
| `GET` | `/health/live`, `/health/ready`, `/health` | anonymous | Probes |
| `GET` | `/metrics` | admin | Prometheus exposition |

The full request/response contract is in [`API.md`](API.md).

---

## 7. Core flows

### 7.1 Enrollment

```mermaid
sequenceDiagram
    participant C as Caller
    participant API as Api
    participant S as EnrollmentService
    participant E as IFaceEngine
    participant K as KeyProvider
    participant DB as PostgreSQL
    participant A as Audit

    C->>API: POST /v1/subjects (multipart, 1..5 images, consent)
    API->>API: auth scope + rate limit + streaming parse
    API->>S: EnrollAsync(tenant, request)
    S->>K: load DEK + transform key (unwrap)
    loop each image
        S->>E: AnalyzeAsync(image, runLiveness)
        E-->>S: embedding, face count/score/area, liveness
        S->>S: reject no-face / many / low quality / spoof
    end
    S->>S: enforce min pairwise similarity ≥ 0.50
    S->>S: centroid → signed permutation (tenant key/version)
    S->>S: AES-256-GCM encrypt with AAD
    S->>DB: UPSERT subject (unique tenant+externalId)
    DB-->>S: stored / conflict
    S->>A: subject_enrolled / subject_reenrolled
    S-->>API: EnrollmentResult
    API-->>C: 201 Created
```

Key details:

- Consent (`consent=true` + `consentVersion`) is mandatory.
- Multiple images must be the **same person**; the pairwise-similarity gate rejects mixed sets.
- Re-enrollment without `replace=true` returns `409 subject_exists`.
- Only the encrypted template and metadata are stored.
- Key and vector buffers are zeroed in `finally`.
- Audit is enqueued off the request path.

### 7.2 Verification

```mermaid
sequenceDiagram
    participant C as Caller
    participant API as Api
    participant V as VerificationService
    participant DB as PostgreSQL
    participant E as IFaceEngine

    C->>API: POST /v1/verify (externalId + image)
    API->>V: VerifyAsync(tenant, request)
    V->>V: resolve threshold + liveness policy
    V->>DB: subject by (tenant, externalId)
    alt missing
        V-->>C: 404 not_found
    else engine/transform mismatch
        V-->>C: 409 template_engine_mismatch / template_rotation_required
    end
    V->>DB: tenant wrapped keys
    V->>V: decrypt template (GCM + AAD)
    V->>E: AnalyzeAsync(probe, runLiveness)
    V->>V: transform probe, cosine distance, policy decision
    V->>DB: enqueue audit (sampled)
    V-->>C: 200 verified/reason/scores
```

Decision gates, in order:

1. Liveness required but unsupported → `503 liveness_unavailable`.
2. No/multiple faces → `verified=false`, reason `no_face` / `multiple_faces`.
3. Quality below minimum → `low_quality*`.
4. Required liveness failed → `liveness_failed`.
5. Distance (1 − cosine) above threshold → `threshold_exceeded`.
6. Otherwise `match`.

A non-match is **HTTP 200** with `verified=false`; client mistakes are 4xx; engine/database
overload is 503.

### 7.3 Diagnostic verification

`POST /v1/verify/diagnose` runs the same lookup, decryption, inference, transform, and distance
path but returns the breakdown without mutating state:

- subject-found flag, engine id/dimension, transform versions;
- engine compatibility and template readability;
- probe analysis (face count, score, area, embedding dimension, liveness);
- distance/similarity/threshold/confidence;
- ordered blockers and operator suggestions.

An unknown subject returns `200` with `subjectFound=false` and `reason=subject_not_found`
(instead of `404`), so enrollment problems are diagnosable. The Razor client links every failed
verification to `/Diagnose?externalId=…`.

### 7.4 Liveness / anti-spoof

The native C ABI exposes anti-spoof only as a veto inside `verify_paths`. FaceVerify performs a
**self-verify**:

```text
verify(context, probe, probe, threshold = 0, anti_spoof = 1)
```

The distance of an image to itself is 0, so `verified=false` can only be the anti-spoof veto.
The limitation is isolated behind `IFaceEngine`; a future sidecar exposing a real score does not
change services or endpoints. Requirements: `SupportsLiveness=true` is accepted only for a
`buffalo_l` pack; requiring liveness with a pack that does not support it returns `503`.

### 7.5 Subject lookup and deletion

- `GET /v1/subjects/{externalId}` returns metadata only (no ciphertext, no embedding).
- `DELETE` removes the row; no soft-delete or image archive exists, so deletion is immediate and
  irreversible.
- Both operations are tenant-scoped by the authenticated key.

---

## 8. Face engine layer

### 8.1 Interface and fingerprint

`AnalyzeAsync` returns a `FaceObservation`: normalized embedding, face count, best detection
score, best face area ratio, liveness result, and engine latency.

`EngineDescriptor.Id` is a **fingerprint** written into every subject, e.g.
`buffalo_l@512#sha256:ab12cd34ef56ab78` (model id + dimension + first 16 hex of the GGUF SHA-256).
Templates are usable only by the exact engine that produced them.

### 8.2 NativeFaceEngine

- Binds `libfacedetect` exports and validates ABI version.
- Loads **one GGUF context per worker**; the C context is not documented as thread-safe.
- Workers are long-running tasks reading from a single bounded channel.
- Queue capacity = `Workers × QueueCapacityPerWorker` (default 4 × 64 = 256).
- If an item cannot be queued within `QueueTimeoutMs` (default 250 ms), the request fails with
  `503 engine_unavailable` — deliberate backpressure.
- Images are staged to a permission-restricted temp directory, processed by path, then the file
  is zero-overwritten and deleted in `finally`.
- Embedding dimension mismatch is a hard error.
- Shutdown drains for 20 s, then cancels; contexts are freed only after workers stop. A stuck
  shutdown intentionally leaks native state rather than risking use-after-free.
- Production requires a non-empty `Engine:Native:TempDirectory`.

### 8.3 MockFaceEngine

Deterministic stand-in for development, tests, and the load generator:

- If `X-Dev-Face-Key` is present, the persona string determines the embedding.
- If absent/blank, the **image bytes** determine the embedding, so different images do not match.
- `X-Dev-Liveness` simulates spoof; `X-Dev-Faces` simulates face count.
- Rejected in Production at startup.

The persona lesson matters: a dev client that injects one default persona for every upload makes
every person match. The client now leaves the field blank by default and documents the behavior.

### 8.4 Sizing

Engine-bound sustainable verifications/s ≈ `W × R / (1 + L)`, where `W` = workers per pod,
`R` = pods, and `L` = 1 when liveness is required. See [`PERFORMANCE.md`](PERFORMANCE.md) for
planning tables and tuning.

---

## 9. Security architecture

The full threat model and residual risks live in [`SECURITY.md`](SECURITY.md). The architecture
enforces these invariants:

### 9.1 Identity and authorization

- Tenant API keys: `fv_<16 lowercase hex>_<43-char base64 secret>`.
- Only the **prefix** and an HMAC-SHA256 (with a server pepper) are stored; lookup is O(1) by
  unique prefix.
- Scopes: `subjects:write`, `subjects:read`, `verify`. Admin routes require `X-Admin-Key`.
- Keys support expiry and revocation; an optional positive/negative cache (`ApiKeyCacheSeconds`)
  removes the lookup from the hot path.
- Tenant status is checked so a disabled tenant cannot operate.

### 9.2 Key hierarchy

```text
KEK (versioned, configured outside the DB)
  ├─ wraps tenant DEK            (AES-256-GCM)
  └─ wraps tenant transform key  (AES-256-GCM)

tenant DEK ──────────► encrypts templates
tenant transform key ─► derives signed permutation
```

- KEKs are versioned; new tenant keys use `CurrentKekVersion`.
- `POST /v1/admin/kek/rewrap` re-wraps all tenants under the current KEK.
- `POST /v1/admin/tenants/{id}/transform/rotate` bumps the tenant transform version; old
  templates return `409 template_rotation_required` until re-enrollment.

### 9.3 Template protection (cancellable biometrics)

```text
embedding (unit vector, float[128|512])
  │  signed permutation P (tenant key, version) — orthogonal, cosine-preserving
  ▼
transformed template
  │  AES-256-GCM (tenant DEK, random 96-bit nonce)
  ▼
ciphertext ‖ tag
  AAD = tenant | len:externalId | engineId | transformVersion
```

- Permutation preserves cosine exactly, so thresholds remain valid.
- AAD binds the ciphertext to tenant/subject/engine/version; moving a row fails authentication.
- There is no raw embedding or image at rest; the template is revocable by rotating the transform
  key (re-enrollment required) and re-encryptable by rotating the DEK/KEK.
- All key/vector buffers are zeroed after use.

### 9.4 Transport and HTTP hardening

- TLS terminates at the ingress; the app also enables HSTS/HTTPS redirection in non-development
  environments.
- No server header, no synchronous IO, bounded headers/body/timeouts.
- Security headers on API responses; the client adds CSP, `X-Frame-Options: DENY`, `nosniff`,
  and `Referrer-Policy: no-referrer`.
- Request ids are validated; errors never include stack traces.
- Forwarded headers are opt-in only.

### 9.5 Input handling

- Header-only image validation: magic bytes, declared-type match, dimensions, and pixel budget;
  no decode in the API tier (decompression-bomb safe).
- Byte limits: 1 KiB–4 MiB per image; 5 images; 21 MiB enrollment body; 5 MiB verify/liveness.
- `externalId` and display names are validated/normalized; display names are truncated.
- Consent is mandatory at enrollment.

### 9.6 Audit

- Bounded channel → batched PostgreSQL **binary COPY**; request threads never wait on disk.
- If the queue is full, events are dropped and counted; a request never fails because audit is
  behind.
- Lifecycle/admin events are always persisted; verification/liveness can be sampled.
- `integrity = HMAC-SHA256(auditKey, canonical fields)` for offline tamper detection.
- Identifiers are stored as keyed hashes; no image, embedding, name, or secret is logged.
- Monthly range partitions with a default partition; partitions are pre-created under an
  advisory lock.

### 9.7 Production startup guards

- Postgres required; in-memory storage rejected.
- Mock engine rejected.
- Plaintext admin key rejected; `AdminKeySha256` required.
- Native temp directory required.
- KEKs must be 32 bytes; pepper and audit HMAC at least 32 bytes.
- Non-commercial model packs require `CommercialUseAcknowledged=true`.
- `SupportsLiveness=true` is only accepted for `buffalo_l`.

### 9.8 Residual risks (summary)

- A signed permutation is cancellable but not a cryptographic one-way function; an attacker with
  the transform key can invert it.
- A compromised API pod sees plaintext templates and probe embeddings in memory.
- Audit sampling (if < 1.0) leaves gaps.
- The mock engine must never receive real biometric data.
- Model licensing is an operator responsibility.

---

## 10. Data architecture

```mermaid
erDiagram
    TENANTS ||--o{ API_KEYS : issues
    TENANTS ||--o{ SUBJECTS : owns
    TENANTS ||--o{ AUDIT_EVENTS : records

    TENANTS {
        uuid id PK
        text name
        text status
        bytea wrapped_dek
        bytea dek_nonce
        bytea dek_tag
        bytea wrapped_transform_key
        bytea transform_nonce
        bytea transform_tag
        int transform_version
        int kek_version
        timestamptz created_at
        timestamptz updated_at
    }
    API_KEYS {
        uuid id PK
        uuid tenant_id FK
        text key_prefix UK
        bytea key_hash
        text_array scopes
        timestamptz expires_at
        timestamptz revoked_at
        timestamptz last_used_at
    }
    SUBJECTS {
        uuid id PK
        uuid tenant_id FK
        text external_id
        text display_name
        int embedding_dim
        text engine_id
        int transform_version
        int template_version
        bytea ciphertext
        bytea nonce
        bytea tag
        real quality
        int images_count
        timestamptz consent_at
        text consent_version
    }
    AUDIT_EVENTS {
        bigint id PK
        timestamptz occurred_at PK
        uuid tenant_id
        text event_type
        text outcome
        uuid subject_id
        bytea external_id_hash
        text request_id
        bytea client_ip_hash
        bytea user_agent_hash
        jsonb metadata
        bytea integrity
    }
```

Hot indexes:

- `subjects_tenant_external_uidx (tenant_id, external_id)` — the verification lookup.
- `api_keys_prefix_uidx (key_prefix)` — O(1) key resolution.
- `tenants` primary key — wrapped keys per request.
- `subjects_tenant_updated_idx` — tenant maintenance/listings.
- `audit_events_tenant_time_idx`, `audit_events_type_time_idx`.

Migrations: the schema is embedded in the Infrastructure assembly and applied idempotently under
`pg_advisory_lock(hashtext('faceverify_schema_v1'))`. Production uses `Storage:AutoMigrate=false`
and a one-off Job (or `dotnet FaceVerify.Api.dll --migrate-only`) with a DDL role.

---

## 11. Consistency, failures, and backpressure

| Situation | Behavior |
|---|---|
| Engine queue saturated | `503 engine_unavailable` after 250 ms |
| Liveness required, engine lacks it | `503 liveness_unavailable` before inference |
| Template tampered/corrupt | GCM auth fails → `500 template_unreadable` + audit |
| Transform key rotated | `409 template_rotation_required` until re-enroll |
| Model/engine changed | `409 template_engine_mismatch` until re-enroll |
| Audit queue full | Event dropped + metric; request succeeds |
| PostgreSQL unavailable | Readiness `503`; data-path requests fail 5xx |
| Client disconnect/timeout | Cancellation propagates; queued work skipped |
| Duplicate enrollment | `409 subject_exists` unless `replace=true` |
| Mixed-person enrollment | `422 low_quality` (“do not appear to be the same person”) |

The governing rule is **fast, explicit failure over unbounded queueing**. A 503 is retryable; a
false accept is not.

---

## 12. Performance and capacity

Measured on one development machine (loopback, in-memory storage, mock engine):

```text
15.014 s | 190,345 requests | 12,677.9 req/s | 0 failures
p50 14.83 ms | p95 27.64 ms | p99 38.80 ms
```

This is an **application-tier ceiling check**, not a promise about native inference or
PostgreSQL. It proves the managed hot path (HTTP, multipart, auth, AES-GCM, 512-float cosine,
JSON) has no hidden bottleneck.

The 1,000 TPS target assumes:

- 2–3 API replicas for headroom (rolling updates + one pod failure).
- Two indexed PostgreSQL reads per verify; one upsert per enroll.
- Audit sampling (0.1 production default) with binary COPY.
- Engine capacity sized separately: `W × R / (1 + L)`.

Tuning and sizing math: [`PERFORMANCE.md`](PERFORMANCE.md).

---

## 13. Observability

| Signal | Detail |
|---|---|
| `faceverify_requests_total{route,status}` | Request counters, including errors |
| `faceverify_request_duration_ms` | Latency histogram (p50/p95/p99) |
| `faceverify_outcomes_total{outcome}` | verify match/no-match, liveness, enroll |
| `faceverify_engine_info` | Model fingerprint |
| `faceverify_audit_dropped_total` | Audit loss |
| `/health/live` | Process liveness (no DB dependency) |
| `/health/ready` | PostgreSQL readiness |
| `/metrics` | Prometheus exposition (admin key) |

Logs are limited to startup, lifecycle, and failure paths; request-hot-path logging is avoided
by design. Audit is the durable record, not application logs.

---

## 14. Deployment architecture

### 14.1 Local integration

`deploy/docker-compose.yml`: PostgreSQL + API in Development with the mock engine. Useful for
validating schema, repositories, and the audit pipeline without a model.

### 14.2 Kubernetes

Manifests under `deploy/k8s/`:

- Deployment (non-root, read-only root filesystem, `/tmp` emptyDir, probes, resources).
- Service, Ingress (TLS, 21 MiB body limit), HPA (CPU), PDB (≥ 3 replicas by default).
- ConfigMap, Secret examples, ServiceAccount.
- Model/native PVCs mounted read-only.
- A separate migration Job using a DDL role; the runtime uses `AutoMigrate=false`.

Rollout order: namespace → secrets → volumes → migration Job → runtime manifests → verify
`/health/live`, `/health/ready`, and `/metrics`.

### 14.3 Production checklist (abridged)

- TLS at ingress; NetworkPolicy: ingress → API only, API → PostgreSQL only.
- Real KEKs/pepper/audit HMAC/admin-key hash from a secret manager.
- Encrypted node disks for the engine temp directory.
- PgBouncer transaction pooling; pool math within PostgreSQL `max_connections`.
- One pod per GPU (or a separate inference deployment) when GPU-bound.
- Prometheus scrape with the admin key.

Full procedures: [`RUNBOOK.md`](RUNBOOK.md).

---

## 15. Client architecture

`src/FaceVerify.Client` is a real ASP.NET Core Razor Pages consumer of the public API:

- **Pages:** `/` (health/status), `/Enroll`, `/Verify`, `/Diagnose`, `/Liveness`, `/Subject`.
- **Typed client:** `FaceVerifyApiClient` returns `ApiResult<T>` for API/transport failures
  instead of throwing; browser cancellation propagates.
- **Key handling:** the tenant key comes from configuration/user-secrets/environment and is sent
  only from the server process. It never appears in HTML or JavaScript; the UI shows a masked
  prefix.
- **Uploads:** streams are read into memory with a 25 MiB threshold equal to the body cap, so no
  biometric upload is written to a temp file. Size/type are validated client-side and re-validated
  by the API.
- **Security:** antiforgery on every POST, strict CSP, `X-Frame-Options: DENY`, `nosniff`,
  `no-referrer`; dev-only mock controls are hidden unless `EnableDevHeaders=true`.
- **Diagnostics:** a failed verification links to `/Diagnose?externalId=…`, prefilling the
  subject so operators can see blockers and suggestions.

Tests host the real API in memory and swap the typed client’s handler for
`TestServer.CreateHandler()`, covering the full request path inside one test process.

---

## 16. Testing strategy

| Layer | Project | What it proves |
|---|---|---|
| Unit | `FaceVerify.Tests` | Math, policy, crypto, validation, configuration guards |
| API contract | `FaceVerify.Api.Tests` | Auth/scopes, admin, limits, errors, enroll/verify/diagnose, rotation, audit |
| Client | `FaceVerify.Client.Tests` | Typed client, page flows, antiforgery, upload validation, diagnostics |
| Load | `FaceVerify.LoadTest` | Throughput/latency under closed-loop concurrency |

Current suite: **171 tests** (92 unit + 51 API + 28 client), all passing. Builds are warning-free
in Debug and Release.

Not covered locally: live PostgreSQL, native GGUF inference, container builds, Kubernetes
rollout. Those require the model artifacts, `libfacedetect`, Docker, and a database.

---

## 17. Key decisions and trade-offs

| Decision | Why | Cost |
|---|---|---|
| Dapper, not EF Core | Predictable SQL/allocations on the hot path | Manual mapping |
| Native pool inside the API | Simple deployment, no extra hop | Engine and API scale together unless split |
| Self-verify for liveness | Only signal exposed by the C ABI | Extra inference; no continuous score |
| Cancellable signed permutation | Cosine-preserving, cheap, revocable | Not one-way against a key-holder |
| Per-tenant DEK + versioned KEK | Blast-radius containment and rotation | Rewrap operation |
| Fail-closed policy | False accepts are expensive | More 409/422 during rotation/migration |
| Bounded queue + 503 | Protects tail latency | Clients must retry with backoff |
| Sampled audit | Bounds write amplification | Incomplete audit unless 1.0 |
| Custom streaming multipart | Avoids disk spooling of biometrics | More code to maintain |
| Server-side client key | No key in browser | Client is a confidential server, not a SPA |

---

## 18. Limitations and roadmap

- **Native path not validated here.** Needs the GGUF pack, matching `libfacedetect` build, and a
  CPU/GPU host.
- **PostgreSQL path not validated here.** Compose/K8s assets are provided; run the migration and
  integration tests on a real database.
- **Engine and API co-scale.** A remote `IFaceEngine` or dedicated inference deployment is the
  next step when GPU capacity must scale independently.
- **Liveness is a veto, not a score.** Replace with a sidecar/scorer if continuous anti-spoof
  scores are required.
- **No 1:N search.** The schema and API are intentionally 1:1; 1:N needs an ANN index and a
  different consent/retention model.
- **Model licensing.** Verify rights before enabling commercial use; the default deployable pack
  is Apache-2.0 `yunet-sface` (128-d, liveness off).

---

## 19. Appendix

### 19.1 Configuration reference (selected)

| Section | Key | Default | Notes |
|---|---|---|---|
| `Storage` | `Mode` | `Postgres` | `InMemory` only dev/test |
| `Storage` | `AutoMigrate` | `true` | `false` in production; use Job |
| `Storage` | `CommandTimeoutSeconds` | `5` | Below request timeout |
| `Face` | `MatchThreshold` | `0.35` (class); `0.80` in `appsettings.json` | Cosine distance; validate within min/max |
| `Face` | `RequireLivenessOnVerify` | `false` | Fail closed if enabled |
| `Face:Enrollment` | `MinPairwiseSimilarity` | `0.50` | Rejects mixed-person sets |
| `Face:Enrollment` | `RequireLiveness` | `true` | Engine must support it |
| `Engine` | `Mode` | `Native` | `Mock` dev/test only |
| `Engine` | `ModelId` | `buffalo_l` | `yunet-sface` for Apache-2.0 |
| `Engine` | `EmbeddingDimension` | `512` | Must match the pack |
| `Engine` | `SupportsLiveness` | `true` | Only `buffalo_l` |
| `Engine:Native` | `Workers` | `4` | One GGUF context each |
| `Engine:Native` | `QueueCapacityPerWorker` | `64` | 256 total by default |
| `Engine:Native` | `QueueTimeoutMs` | `250` | Then 503 |
| `Images` | `MaxBytes` | `4 MiB` | Per image |
| `Limits` | verify rps/burst | `200/400` | Per process/tenant |
| `Limits` | enroll rps/burst | `20/40` | Per process/tenant |
| `Limits` | admin rps/burst | `10/20` | Per IP |
| `Audit` | `VerificationSampleRate` | `1.0` | Production default 0.1 |
| `Audit` | `QueueCapacity` | `100000` | Bounded |
| `Security` | `ApiKeyCacheSeconds` | `0` | 60 recommended in production |
| `Security` | `Keys:{version}` | — | 32-byte base64 KEK |
| `Security` | `CurrentKekVersion` | `1` | Must exist in `Keys` |

### 19.2 Glossary

| Term | Meaning |
|---|---|
| Template | Encrypted, transformed embedding stored for a subject |
| Probe | Image submitted for verification |
| Similarity | Cosine similarity in [−1, 1] |
| Distance | `1 − similarity`; compared with the threshold |
| AAD | Additional authenticated data binding ciphertext to its row |
| KEK / DEK | Key-encryption key / data-encryption key |
| Cancellable biometrics | Revocable template via tenant-keyed transform |
| Persona (dev) | Mock-engine identity selector (`X-Dev-Face-Key`) |
| Fail closed | Ambiguity results in “not verified”, never a match |
