# FaceVerify — Development Plan

**Goal:** A production-grade, privacy-first face verification service in .NET 10 with
PostgreSQL, built around the `mudler/face-detect-gguf` model packs.

**Scope of this plan:** 1:1 face verification (registration + verify), passive
anti-spoof / liveness, biometric template protection, encryption at rest, tamper-evident
audit, and a load-tested path to **1,000 TPS** at the application tier.

> **Implementation status.** Phases 0–4 are implemented in this repository and covered by
> unit/integration tests plus a load run. Phase 5 (native model build, real-model threshold
> calibration) is deploy-time work and cannot be exercised on a machine without a C++
> toolchain and the GGUF weights. See `README.md` for the quick start and `docs/RUNBOOK.md`
> for production operations.

---

## 1. Reference model and findings

Source: <https://huggingface.co/mudler/face-detect-gguf> (engine: `mudler/face-detect.cpp`)

| Pack | Detector + Recognizer | Embedding | Liveness | License |
|---|---|---|---|---|
| `buffalo_l` | SCRFD det_10g + ArcFace R50 | 512-d | MiniFASNet ensemble | **Non-commercial** |
| `buffalo_m` / `buffalo_s` / `buffalo_sc` | SCRFD + ArcFace/MobileFaceNet | 512-d | partial / none | **Non-commercial** |
| `antelopev2` | SCRFD det_10g + ArcFace R100 | 512-d | none | **Non-commercial** |
| `yunet-sface` | YuNet + SFace | 128-d | none | **Apache-2.0 (commercial OK)** |

Key facts that shaped the design:

- The packs are GGUF, consumed by the `face-detect` engine (local C++/ggml, no Python/ONNX).
- The engine exposes a flat C ABI (`facedetect_capi_*`): `embed_path`, `embed_rgb`,
  `detect_path_json`, `verify_paths(..., anti_spoof)`, `analyze_path_json`.
- **There is no standalone "liveness score" symbol in the C ABI.** The MiniFASNet
  anti-spoof ensemble is only exposed as a *veto inside `verify_paths`*. The service
  therefore uses a **self-verify** call (`verify(probe, probe, threshold, anti_spoof=1)`):
  cosine distance is 0, so any `verified=false` is exclusively the anti-spoof veto.
  This is documented and isolated behind `IFaceEngine`, so it can be replaced by a
  sidecar with a richer liveness head without touching business logic.
- `buffalo_*` and `antelopev2` are **non-commercial**. Commercial deployments must use
  `yunet-sface` (thresholds and dims are engine-configurable). A startup guard enforces an
  explicit commercial-use acknowledgement.

### Why an engine abstraction

`IFaceEngine` is the only place that knows about the model. Two implementations ship:

1. **`NativeFaceEngine`** — P/Invoke to `libfacedetect`/`facedetect.dll`, a pool of
   dedicated worker threads each owning a loaded GGUF context (the C context is not
   assumed thread-safe), bounded queue, hard backpressure.
2. **`MockFaceEngine`** — deterministic, header-driven, **Development/Testing only**
   (blocked at startup in Production). Enables full API/DB/load testing without a GPU.

This lets the 1,000 TPS application-tier benchmark run on any machine while the
production inference tier is scaled independently.

---

## 2. Architecture

```
                 TLS / mTLS (ingress)
                        │
             ┌──────────▼───────────┐
             │  FaceVerify.Api      │  stateless, N replicas
             │  minimal API         │
             │  auth · limits ·     │
             │  metrics · audit     │
             └───┬───────────┬──────┘
                 │           │
      ┌──────────▼──┐   ┌────▼──────────────┐
      │ PostgreSQL  │   │ Face engine pool  │
      │ + PgBouncer │   │ native GGUF / GPU │
      └─────────────┘   └───────────────────┘
```

- **Stateless API pods** (2–3 × 4 vCPU for 1k TPS app-side).
- **PostgreSQL 16+** with PgBouncer (transaction pooling). Hot path is two indexed
  point reads per verify (subject + tenant key material) + async batched audit writes.
- **Engine pool** is horizontally scaled; each replica loads the GGUF once per worker.
- No biometric images are stored. Images are processed in memory and (for the native
  engine) in a locked-down temp file that is shredded after the call.

---

## 3. Data model (PostgreSQL)

| Table | Purpose |
|---|---|
| `tenants` | Tenant id, wrapped DEK + wrapped transform key (envelope encryption), transform version, KEK version |
| `api_keys` | `key_prefix` for O(1) lookup + HMAC-SHA256 of secret, scopes, expiry/revocation |
| `subjects` | One row per `(tenant, external_id)`; encrypted + transformed template, engine fingerprint, versions, consent |
| `audit_events` | Monthly range partitions + default partition; HMAC-integrity per event; admin/lifecycle always, verifications sampled/configurable |
| `schema_migrations` | Applied schema version |

Indexes: `UNIQUE (tenant_id, external_id)` (hot lookup), `UNIQUE (key_prefix)`,
`(tenant_id, occurred_at DESC)` and `(event_type, occurred_at DESC)` on audit.

The schema is idempotent, embedded in the Infrastructure assembly, and applied under a
PostgreSQL advisory lock when `Storage:AutoMigrate=true` (development) or by the one-off
`--migrate-only` Job (production, with a DDL role and `AutoMigrate=false` for the runtime).
Partitions cover the previous month through 24 months ahead. Audit rows are written with binary
`COPY` (not row-by-row inserts). There is intentionally no idempotency table in v1.

---

## 4. API (v1)

All image endpoints accept `multipart/form-data` (parsed as a stream into bounded buffers,
without framework disk-backed form files) and authenticate with
`Authorization: Bearer <api-key>` (`X-Api-Key` is also accepted). Limits are enforced before
any work is done: 1–5 images per enrollment, 4 MiB per image, 16 MP / 8192×8192 per image,
magic-byte + dimension validation, 21 MiB total request body, 30 s default request timeout.

| Method | Path | Scope | Purpose |
|---|---|---|---|
| `POST` | `/v1/subjects` | `subjects:write` | Register / re-enroll (1–5 images) |
| `GET` | `/v1/subjects/{externalId}` | `subjects:read` | Non-biometric metadata |
| `DELETE` | `/v1/subjects/{externalId}` | `subjects:write` | Right-to-erasure hard delete |
| `POST` | `/v1/verify` | `verify` | 1:1 verify + optional liveness |
| `POST` | `/v1/liveness` | `verify` | Anti-spoof only |
| `GET` | `/health/live`, `/health/ready`, `/health` | — | Probes |
| `GET` | `/metrics` | `X-Admin-Key` | Prometheus text metrics |
| `POST` | `/v1/admin/tenants` | `X-Admin-Key` | Create tenant + bootstrap key (returned once) |
| `POST` | `/v1/admin/tenants/{id}/keys` | `X-Admin-Key` | Issue scoped key |
| `GET` | `/v1/admin/tenants/{id}/keys` | `X-Admin-Key` | List key metadata (never secrets) |
| `POST` | `/v1/admin/keys/{id}/revoke` | `X-Admin-Key` | Revoke key (204) |
| `POST` | `/v1/admin/tenants/{id}/transform/rotate` | `X-Admin-Key` | Revoke templates (re-enroll required) |
| `POST` | `/v1/admin/kek/rewrap` | `X-Admin-Key` | Re-wrap tenant keys after KEK rotation |

`externalId` is a path parameter and may contain `/`; it must start with an alphanumeric
character and contain 1–128 characters from `A–Z a–z 0–9 . _ : @ / -`. Errors use a stable envelope:
`{ "error": { "code", "message", "requestId" } }`.

### Verification response (shape)

```json
{
  "requestId": "…",
  "verified": true,
  "reason": "match",
  "similarity": 0.78,
  "distance": 0.22,
  "threshold": 0.35,
  "confidence": 93.4,
  "liveness": { "evaluated": true, "passed": true },
  "subjectId": "…",
  "templateVersion": 3,
  "engine": "buffalo_l",
  "latencyMs": 12.4
}
```

Fail-closed rules: no face, multiple faces, low quality, spoof detected, engine/template
mismatch, or transform rotation → HTTP 4xx/200 with `verified=false` and a machine
readable `reason` (no exception leakage).

---

## 5. Security design

| Threat | Control |
|---|---|
| Template theft / DB dump | AES-256-GCM per-tenant DEK, KEK envelope (env/KMS), AAD binds tenant + externalId + engine + transform version |
| Template inversion / linkability | **Cancellable biometrics**: per-tenant keyed signed permutation (orthogonal, cosine-preserving), versioned; rotation revokes all templates |
| API key leakage | 256-bit random keys, prefix lookup, HMAC-SHA256 with server pepper, constant-time compare, scopes, revocation, expiry |
| Replay / enumeration | Tenant-scoped lookups, generic errors, request ids, rate limits |
| Malicious uploads | Byte caps, decompression-bomb pixel cap, magic-byte allowlist, dimension parsing before engine |
| Image/PII leakage via logs | Never log images, embeddings, names, or keys; hash external ids / IP / UA in audit |
| Audit tampering | HMAC-SHA256 integrity column + append-only partitions; optional daily anchor |
| Key rotation | Versioned KEKs (`Security:Keys`), rewrap endpoint; transform rotation |
| DoS | Per-key token buckets, engine bounded queue + timeout, Kestrel limits |
| Model license | Startup guard: commercial use requires `yunet-sface` or explicit acknowledgement |
| Supply chain | Pinned packages, non-root container, read-only FS, SBOM/CI scanning (see RUNBOOK) |

Transport: TLS 1.2+ at ingress, HSTS, security headers, no server banner. At rest:
encrypted biometric fields + Postgres TDE/volume encryption recommended.

---

## 6. 1,000 TPS strategy

**Target split:** API tier sustains 1,000 rps at p99 < 100 ms with the mock engine;
end-to-end face capacity is a function of engine workers.

1. **Stateless scale-out** — no session state; shared-nothing pods behind L4/L7 LB.
2. **Hot path** — one `SELECT` by unique index, no tracking, no N+1, no ORM.
3. **Crypto** — AES-NI GCM, key cache, 512-float math only (no ML in API pods unless native).
4. **Audit** — bounded in-memory channel, binary `COPY` batches; lifecycle/admin events
   always, verification events sampled at a configurable rate
   (`Audit:VerificationSampleRate`, production default 0.1; set 1.0 to persist all).
5. **Pooling** — Npgsql pool per pod, PgBouncer transaction mode; size pools for
   `replicas × pool ≤ Postgres max_connections`, and run PgBouncer in transaction mode.
6. **Kestrel** — HTTP/1.1 keep-alive, 21 MiB request cap (5 × 4 MiB + 1 MiB), server GC,
   `DOTNET_TieredPGO`.
7. **API-key cache** — bounded positive/negative prefix cache
   (`Security:ApiKeyCacheSeconds`, default 60 s) removes the key lookup from the hot path;
   revocation/suspension visibility can lag by that TTL. Set 0 for immediate effect.
8. **Backpressure** — engine queue bounded (workers × 64) with 250 ms wait budget; 429/503
   instead of unbounded latency.
9. **Capacity math** (documented in `docs/PERFORMANCE.md`):
   app tier ≈ 1,000 rps on 2–3 × 4 vCPU; engine ≈ 10–20 pipeline inferences/s/core
   (CPU) or ~100–150/s/GPU with CUDA; liveness doubles per-request engine work
   (self-verify), so plan GPU capacity accordingly.

**Verification:** `tools/FaceVerify.LoadTest` (seeds subjects, closed-loop concurrency,
reports achieved TPS + p50/p95/p99). CI gate: 1,000 TPS with mock engine on reference
hardware; a soak test and a native-engine benchmark are part of the release checklist.

---

## 7. Delivery phases

### Phase 0 — Foundations (complete)
- Solution structure, central package versions, config validation, Docker, docs.
- **Exit:** `dotnet build` / `dotnet test` green.

### Phase 1 — Security primitives (complete)
- AES-GCM envelope encryption, KEK provider + key versions, signed-permutation
  cancellable transform, API key hashing/parsing, audit HMAC, image validation.
- **Exit:** unit tests for tamper, AAD binding, cosine preservation, key rotation,
  oversize/bomb inputs.

### Phase 2 — Registration & verification (complete)
- Postgres schema/initializer, repositories, services, decision policy, consent,
  metadata, erasure, re-enrollment.
- **Exit:** service tests (in-memory) + API integration tests via `WebApplicationFactory`.

### Phase 3 — Liveness / anti-spoof (complete; native path deploy-time)
- Native engine self-verify veto, fail-closed policy, `/v1/liveness`, enrollment gating.
- **Exit:** spoof veto tests, engine-unavailable behavior, no silent bypass.

### Phase 4 — Operations & performance (complete)
- Rate limiting, metrics, audit pipeline, readiness, load test, k8s manifests,
  PgBouncer/tuning runbook, security runbook.
- **Exit:** 1,000 TPS load report + p99; soak/leak checklist.

### Phase 5 — Model integration (deploy-time)
- Build `libfacedetect` (CPU or CUDA), mount GGUF, set `Engine:Mode=Native`,
  verify fingerprint + license acknowledgement.
- **Exit:** enrollment + verify against real `buffalo_l` / `yunet-sface`; threshold
  calibration on a held-out set (FAR/FRR), liveness ROC.

### Phase 6 — Client integration (complete)
- Server-rendered Razor Pages client with a typed `HttpClient`, server-side tenant key,
  enrollment/verify/liveness/lookup/delete pages, antiforgery, CSP, and bounded in-memory
  uploads; `scripts/run-client.ps1` for local runs.
- **Exit:** typed-client and page tests host the real API in memory; a live Kestrel smoke run
  proves the client proxies health and masks the key.

---

## 8. Non-goals / explicit boundaries

- No 1:N identification in v1 (schema leaves room; pgvector can be added).
- No raw image storage, no face crops stored, no distributed client SDK or mobile app in v1;
  the Razor Pages client is a reference integration consumer only.
- The mock engine is **not** a face recognizer; it exists for deterministic tests/load only.
- This plan does not grant rights to the non-commercial model weights.
