# Building a Privacy-First Face Verification Service in .NET 10

### Architecture, cancellable biometrics, 1,000 TPS backpressure — and the dev-mode default that made five different people “match”

*Tags: .NET, Security, Architecture, Biometrics, PostgreSQL*

> **Publishing notes (remove before posting):** suggested hero image is a blurred face-grid or a
> server rack with a lock icon; set the canonical link to the repository; the Mermaid diagrams
> below are kept as ASCII so they render on Medium without an image export.

---

Most face-recognition tutorials stop at “call a model and compare two vectors.” Production is
different. You need to answer questions that never appear in a notebook:

- Where does the biometric template live, and what happens if the database leaks?
- What does a non-match return — an error or a result?
- What happens when inference is saturated at 3× capacity?
- How do you rotate a key without silently breaking every enrolled user?
- How do you explain *why* a legitimate user was rejected?

I built **FaceVerify**, a 1:1 face verification service in **.NET 10 + PostgreSQL**, around the
`mudler/face-detect-gguf` model packs and the `face-detect.cpp` native engine. This article walks
through the architecture and the hard parts — including a bug that made every person match every
other person, and how a diagnostic endpoint turned that class of failure into a five-second
debugging session.

---

## 1. Scope: 1:1, not 1:N

FaceVerify verifies a claim: “this image belongs to the person enrolled under `user-123`.” It is
not a watchlist or a search engine.

That single decision simplifies everything:

- One indexed lookup per verification: `(tenant_id, external_id)`.
- No approximate-nearest-neighbor index, no gallery scoring, no top-k thresholds.
- A much smaller privacy surface: no gallery of faces, no cross-user comparisons.
- Clear consent semantics: a subject is enrolled for a specific tenant and purpose.

Non-goals are explicit: no image storage, no face crops, no 1:N search, no analytics.

---

## 2. Architecture at a glance

```
                 TLS / ingress (21 MiB body limit)
                            │
              ┌─────────────▼─────────────┐
              │        FaceVerify.Api     │   stateless, N replicas
              │  auth · limits · metrics  │   ASP.NET Core minimal API
              │  enroll · verify · diag   │
              └──────┬─────────────┬──────┘
                     │             │
          ┌──────────▼───┐   ┌─────▼──────────────────┐
          │ PostgreSQL   │   │  Native engine pool    │
          │ + PgBouncer  │   │  worker 0..N, bounded  │
          │              │   │  queue, GGUF contexts  │
          └──────────────┘   └─────┬──────────────────┘
                                   │ P/Invoke
                            ┌──────▼──────────────┐
                            │ libfacedetect + GGUF│
                            └─────────────────────┘
```

The solution is split so the domain has no infrastructure dependencies:

- **Core** — records, services, decision policy, cosine math, key/input rules, interfaces.
- **Infrastructure** — Dapper/Npgsql repositories, schema, AES-GCM + transform crypto, native and
  mock engines, audit pipeline.
- **Api** — middleware, authentication, rate limiting, metrics, composition root.
- **Client** — a server-rendered Razor Pages UI and a typed HTTP client.
- **Tests** — unit, API contract, client flows, plus a closed-loop load generator.

A server-rendered client is deliberate: the tenant API key stays on the server and never reaches
the browser. The browser only talks to the Razor Pages process, which relays requests with the key.

---

## 3. The decision path is the product

The model gives you an embedding. The decision policy is where trust lives. Ours fails closed:
ambiguity is never a match.

```csharp
var verified = distance?.WithinThreshold == true
    && observation.FaceCount == 1
    && hasEmbedding
    && observation.DetectionScore >= options.Enrollment.MinDetectionScore
    && observation.FaceAreaRatio   >= options.Enrollment.MinFaceAreaRatio
    && livenessSatisfied;
```

Notice what is *not* here: no “best effort” match when two faces are present, no fallback when
liveness cannot be evaluated, no “close enough” shortcut during key rotation.

A non-match is a **successful operation**: HTTP 200 with `verified: false`. Client mistakes are
4xx. Engine or database saturation is 503. This keeps retries and dashboards honest — you never
mistake a business decision for an infrastructure failure.

Enrollment adds one more gate: multiple images must be the same person.

```csharp
var minimumSimilarity = FaceMath.MinimumPairwiseSimilarity(embeddings);
if (minimumSimilarity < enrollment.MinPairwiseSimilarity)
    throw FaceVerifyException.Unprocessable(
        ErrorCodes.LowQuality,
        "The enrollment images do not appear to contain the same person.");
```

That gate is why you cannot dump five different people into one enrollment request. More on that
later.

---

## 4. Storing biometrics you cannot reuse

A raw face embedding is a stable identifier. If it leaks, you cannot reissue someone’s face. So
we never store one.

The pipeline is **transform, then encrypt**:

```
embedding (unit vector)
   │  signed permutation P (tenant key, version)
   ▼
transformed template (cosine-preserving)
   │  AES-256-GCM (tenant DEK, random nonce)
   ▼
ciphertext ‖ tag
   AAD = tenant | len:externalId | engineId | transformVersion
```

Why a signed permutation? It is an orthogonal transform: it permutes coordinates and flips signs,
so cosine similarity is preserved **exactly**. Thresholds remain valid, and the template becomes
tenant-specific and revocable. Rotate the tenant transform key, and every old template becomes
unusable until re-enrollment — a real “break glass” for biometric data.

AES-256-GCM then protects the vector at rest, with AAD binding the ciphertext to its tenant,
external id, engine fingerprint, and transform version. Copy a ciphertext into another row and
authentication fails.

Keys are wrapped in a hierarchy:

```
KEK (versioned, outside the DB)
 ├─ wraps tenant DEK
 └─ wraps tenant transform key
```

Rotating a KEK re-wraps tenant keys; rotating a transform key invalidates templates by version.
Both are admin operations with explicit, auditable effects.

And every key/vector buffer is zeroed in a `finally` block. It is not perfect — a compromised API
process still sees plaintext in memory — but it removes the long-lived, high-value target.

---

## 5. Liveness without a liveness API

The native C ABI exposed by `face-detect.cpp` does not have a standalone “check liveness” symbol.
MiniFASNet is available only as a veto inside the verification call.

So we use a self-verify:

```
verify(context, probe, probe, threshold = 0, anti_spoof = 1)
```

The distance of an image to itself is zero, so `verified = false` can only mean the anti-spoof
veto fired. It is a small trick, but it lets us ship passive anti-spoof without reimplementing
the model ensemble or forking the C API.

The limitation is isolated behind `IFaceEngine`. When a sidecar exposes a real liveness score,
the services and endpoints do not change.

---

## 6. Engineering for 1,000 TPS

The target is 1,000 verification requests per second at the application tier, with a separately
sized inference tier.

Three decisions matter more than micro-optimizations:

### 6.1 Stateless replicas, two indexed reads

A verification does:

1. read the subject by `(tenant_id, external_id)`;
2. read the tenant’s wrapped keys by primary key;
3. AES-GCM decrypt, transform, cosine over 128–512 floats.

That is two indexed reads, one symmetric decrypt, and a few hundred float operations. The API
tier scales horizontally; PostgreSQL sees reads, not scans.

### 6.2 Bounded queues and explicit 503s

The native engine keeps one GGUF context per worker because the C context is not documented as
thread-safe. Requests enter a bounded channel:

```
Workers × QueueCapacityPerWorker  (default 4 × 64 = 256)
```

If an item cannot be queued within 250 ms, the request fails fast:

```
503 engine_unavailable — "The face engine is saturated; retry shortly."
```

This is the most important capacity decision in the system. An unbounded queue does not create
capacity; it converts overload into latency, then timeouts, then retries that make it worse.
A 503 is retryable. A false accept is not.

### 6.3 Audit off the request path

Audit is a bounded channel drained by a background writer that batches rows and uses PostgreSQL
**binary COPY**. If the queue fills, events are dropped and counted; the request still succeeds.
Lifecycle/admin events are always persisted; verification events can be sampled under load.

Each row carries an HMAC over its canonical fields, so tampering is detectable offline. Identifiers
are stored as keyed hashes. No image, embedding, name, or secret is logged.

### 6.4 The measured ceiling (and what it does not mean)

On one development machine, with in-memory storage and the mock engine:

```
15.014 s | 190,345 requests | 12,677.9 req/s | 0 failures
p50 14.83 ms | p95 27.64 ms | p99 38.80 ms
```

That proves the managed hot path — HTTP, multipart parsing, auth, AES-GCM, cosine, JSON — has no
hidden bottleneck. It does **not** prove native inference throughput, PostgreSQL behavior under
concurrent COPY/upserts, or anything about your hardware. Native capacity is engine-bound:

```
sustainable verify/s ≈ workers × pods / (1 + liveness)
```

Size the queue for bursts, keep the timeout short, and load-test the real pack on the real host.

---

## 7. The bug that made everyone match

After the first end-to-end demo, a user uploaded five photos of five different people and reported
that every verification matched.

The engine was not the problem. The dev client was.

To make local demos deterministic, the client had a default:

```json
"FaceVerifyApi": {
  "EnableDevHeaders": true,
  "DefaultDevPersona": "persona-alpha"
}
```

The mock engine maps `X-Dev-Face-Key` to a deterministic embedding. With a default persona, the
client sent **the same persona for every upload**. Five different people produced the same vector.
Every comparison was a perfect match.

The fix was small:

- remove the implicit default persona;
- derive the mock identity from the image bytes when no persona is supplied;
- treat a blank persona as absent, not as an empty identity;
- document the behavior in the UI: “blank = derive from image.”

But the more interesting fix was **diagnosability**.

### 7.1 A diagnostic endpoint, not a support ticket

`POST /v1/verify/diagnose` runs the same lookup, decryption, inference, transform, and distance
path as `/v1/verify`, but returns the breakdown without changing state:

```json
{
  "subjectFound": true,
  "engineCompatible": true,
  "templateReadable": true,
  "probeAnalysis": {
    "faceCount": 1,
    "detectionScore": 0.99,
    "embeddingPresent": true,
    "livenessEvaluated": false
  },
  "distance": {
    "similarity": -0.062,
    "distance": 1.062,
    "threshold": 0.8,
    "withinThreshold": false
  },
  "decision": {
    "verified": false,
    "reason": "threshold_exceeded",
    "blockers": ["Similarity -0.062 is below required 0.200 (gap 0.262)."]
  },
  "suggestions": [
    "The probe appears to be a different person or a very different pose; ..."
  ]
}
```

An unknown subject returns `200` with `subjectFound: false` and `reason: subject_not_found`,
instead of a bare 404. That distinction matters: “I don’t know this person” and “this is a
different person” are different operational problems.

The web client links every failed verification to `/Diagnose?externalId=…`, prefills the subject,
and shows the same breakdown. The five-minute mystery became a one-screen answer.

**Lesson:** a decision service without a decision explainer is incomplete. Build the diagnostic
endpoint before the incident, not after.

---

## 8. Testing the unglamorous parts

The suite is intentionally layered:

- **Unit** — cosine math, policy, crypto round-trips, input rules, configuration guards.
- **API contract** — auth/scopes, admin, rate limits, enroll/verify/diagnose, rotation, audit.
- **Client** — typed client + Razor Page flows against an in-memory API host, including
  antiforgery and upload validation.
- **Load** — closed-loop HTTP generator with verify/liveness/mixed modes.

The current suite is **171 tests** (92 unit + 51 API + 28 client), with warning-free Debug and
Release builds. The client tests host the real API in memory and swap the typed client’s handler
for `TestServer.CreateHandler()`, so page binding, multipart upload, the typed client, and result
rendering are exercised in one process.

What is *not* tested locally: native GGUF inference, live PostgreSQL, container builds, and
Kubernetes rollout. Those require artifacts and infrastructure the workspace does not have. The
honest architecture doc says so, and the runbook describes the validation steps.

---

## 9. Operational guardrails

A few things that save you at 3 a.m.:

- **Liveness vs readiness**: `/health/live` has no DB dependency; a database outage must not
  restart every pod. `/health/ready` checks PostgreSQL.
- **Production startup guards**: the app refuses to start with in-memory storage, the mock engine,
  a plaintext admin key, or a native temp directory that is unset.
- **Key rotation is versioned**: a rotated transform key produces `409 template_rotation_required`
  instead of a silent non-match.
- **Model fingerprinting**: every subject stores the engine id + dimension + model hash. Change the
  pack and you get `409 template_engine_mismatch`, not garbage comparisons.
- **Bounded everything**: request body, header count, timeouts, rate-limit buckets, engine queue,
  audit queue.

---

## 10. What I would do next

- **Validate the native path on real hardware** with the production GGUF pack and a matching
  `libfacedetect` build; publish real p99 and capacity numbers.
- **Split inference from the API** when GPU capacity must scale independently. The
  `IFaceEngine` boundary already supports a remote implementation.
- **Replace the liveness veto with a real score** via a sidecar, keeping the endpoint contract.
- **Exercise PostgreSQL under load** (PgBouncer transaction pooling, audit COPY, partition
  maintenance) and add a soak test.
- **Threat-model the client** as a confidential server: secrets management, CSRF, CSP, and
  network policy.
- **Keep the diagnostic endpoint first-class.** It is the difference between “face verification is
  broken” and “this image has two faces.”

---

## Takeaways

1. **1:1 is a feature.** Saying no to 1:N removes an entire class of privacy and scaling problems.
2. **Store transforms, not biometrics.** Cosine-preserving permutation + AES-GCM + AAD gives you
   revocable, tenant-bound templates.
3. **Fail closed, and make failure legible.** A non-match is a 200 with a reason, not an exception.
4. **Backpressure is capacity planning.** A bounded queue and a fast 503 protect the system.
5. **Diagnostics are part of the API.** If you cannot explain a rejection, you cannot operate the
   service.
6. **Dev defaults are production incidents waiting to happen.** A single default persona made
   every face match. Defaults deserve tests and documentation.

---

*FaceVerify is a reference implementation: .NET 10, PostgreSQL, Dapper, native GGUF inference via
P/Invoke, and a Razor Pages client. The native and database paths are implemented and documented;
validate them on hardware that has the model artifacts, `libfacedetect`, and a real database.*

*Model licensing is the operator’s responsibility. The `buffalo_*` and `antelopev2` packs are
non-commercial; the Apache-2.0 `yunet-sface` pack is the commercial-friendly default. This
repository does not grant rights to any weights.*
