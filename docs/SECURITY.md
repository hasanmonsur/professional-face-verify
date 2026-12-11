# Security

This document describes the security model, controls, operational procedures, and residual
risks of FaceVerify. It is written for the team that deploys and operates the service.

> Biometric data is sensitive personal data in many jurisdictions (e.g. GDPR Art. 9, BIPA,
> Illinois, Texas CUBI, and similar laws). A deployment must have a lawful basis, explicit
> consent capture, retention limits, and a deletion process. The API enforces
> `consent=true` plus a `consentVersion` at enrollment, but it cannot establish the legal
> sufficiency of your consent text.

---

## 1. Threat model

### Assets

- Raw face images in transit and briefly in process memory.
- Face embeddings and protected templates in PostgreSQL.
- Tenant DEKs and transform keys, wrapped by KEKs.
- API keys and the operator admin key.
- Audit records and their integrity.
- Model files and the native library.

### Trust boundaries

| Boundary | Trusted side | Untrusted side |
|---|---|---|
| Ingress → API | API pods | Internet / partner callers |
| API → PostgreSQL | Private network | DB is not publicly reachable |
| API → model files | Operator-managed volume | Weights are not user-supplied |
| Operator → admin API | Admin key holder | Tenant API callers |
| Logs/metrics → collectors | Collector | Log readers may have broad access |

### Primary threats and mitigations

| Threat | Mitigation |
|---|---|
| Database dump / stolen backup | Templates are AES-256-GCM ciphertext; DEKs are wrapped by a KEK not stored in the DB. Volume encryption is still recommended. |
| Template replay across tenants/subjects | AAD binds tenant id, external id, engine fingerprint, and transform version. |
| Template inversion / cross-tenant linkage | Keyed signed permutation (cancellable biometrics), per-tenant key, versioned; rotation revokes all templates. |
| API key theft | 256-bit random secret, HMAC-SHA256 with a server pepper, constant-time compare, scopes, expiry, revocation, optional TTL cache. |
| Key enumeration / scanning | Strict key format, O(1) prefix lookup, negative cache, uniform `401`, rate limits. |
| Replay / request forgery | Tenant-scoped lookups; caller-supplied ids are validated; no ambient browser auth (no cookies/CSRF surface). |
| Malicious image uploads | 4 MiB/image cap, 16 MP/8192×8192 cap, magic-byte allowlist, header parsing before the engine, request timeout, body limit. A custom streaming parser avoids framework disk-backed form spooling. |
| Decompression/pixel bombs | Pixel and dimension checks before decode/engine; engine receives a file path only after validation. |
| PII leakage via logs | Images, embeddings, names, keys, and raw identifiers are never logged; audit stores keyed hashes. |
| Audit tampering | Per-row HMAC-SHA256 using a key outside the DB; append-only monthly partitions; DB permissions should deny UPDATE/DELETE. |
| Spoof / presentation attack | Passive MiniFASNet veto via self-verify; fail-closed when required but unavailable. |
| DoS / resource exhaustion | Per-tenant token buckets, bounded engine queue + 250 ms budget, Kestrel/form limits, request timeout, bounded audit queue. |
| Supply-chain compromise | Pinned NuGet versions, minimal runtime image, non-root/read-only container, CI build + image scan. |
| Model license violation | Startup guard: non-commercial packs require explicit acknowledgement; `SupportsLiveness` restricted to `buffalo_l`. |
| Insider DB access | KEK separated from DB, least-privilege DB roles, audit HMAC, optional KMS/HSM. |

### Out of scope

- Compromised API host with memory access (an attacker who can read process memory can read
  keys and plaintext embeddings).
- Malicious model weights or a backdoored native library.
- 1:N identification attacks (the service does not expose identification).
- Denial of service at network volume beyond the ingress.
- Legal compliance certification.

---

## 2. Identity and authorization

### API keys (tenants)

Format:

```
fv_<16 lowercase hex prefix>_<43-character standard-base64 secret, no padding>
```

- 8 random bytes → prefix; 32 random bytes → secret.
- The prefix is a **lookup identifier**, not a secret.
- The secret is hashed with `HMAC-SHA256(server pepper, secret)` and compared in constant time.
  The plaintext secret is returned exactly once, at creation.
- Standard base64 (not base64url) is used deliberately; base64url can contain `_`, which
  would collide with the field separator.
- Scopes: `subjects:write`, `subjects:read`, `verify`.
- Keys can expire and be revoked; revocation is effective immediately when the key cache is
  disabled, or within `Security:ApiKeyCacheSeconds` (default 60 s) otherwise.
- `last_used_at` is updated at most once per hour per key, best-effort.

Authentication accepts `Authorization: Bearer <key>` or `X-Api-Key: <key>`. Missing/invalid
keys return `401` with `WWW-Authenticate: Bearer`.

### Admin key (operator)

- Header `X-Admin-Key`.
- In Production only `Security:AdminKeySha256` is allowed; a plaintext `Security:AdminKey`
  is rejected at startup.
- The hash may be hex or base64 SHA-256 of the admin key.
- Admin routes are rate limited per client IP.
- The admin key can create tenants, issue/revoke tenant keys, rotate transform keys, rewrap
  KEKs, and read `/metrics`. Treat it as a root credential.

### Authorization defaults

Authentication is driven by endpoint metadata. Any `/v1` route without a `ScopeRequirement`
or `AdminRequirement` is rejected with `401` rather than becoming anonymous. Health and `/`
are explicitly `AllowAnonymous`.

---

## 3. Key hierarchy

```
KEK (32 bytes, versioned, from env/secret manager; ideally KMS/HSM)
 ├─ wraps tenant DEK            (AES-256-GCM, per tenant)
 └─ wraps tenant transform key  (AES-256-GCM, per tenant)

tenant DEK            → encrypts transformed templates (AES-256-GCM)
tenant transform key  → derives the signed permutation (HMAC-SHA256 → SHA-256 stream)
API-key pepper        → HMAC-SHA256 of API key secrets
Audit HMAC key        → per-row audit integrity + identifier hashing
Admin key             → operator authentication (only its SHA-256 is configured)
```

Properties:

- The database stores only **wrapped** tenant keys. A DB-only compromise does not yield
  plaintext templates without the KEK.
- KEKs are versioned. `Security:CurrentKekVersion` wraps new tenant keys. Previous versions
  must remain available until `POST /v1/admin/kek/rewrap` completes.
- The service does **not** integrate with a cloud KMS directly. Inject KEKs from your secret
  manager (Kubernetes Secret, Vault, AWS Secrets Manager, Azure Key Vault, etc.). For higher
  assurance, terminate envelope unwrap in a KMS/HSM-backed `IKeyProtector` implementation.
- Key material is decoded at startup, validated for length and presence, and zeroed where
  practical.

### Template encryption

- AES-256-GCM, random 96-bit nonce per encryption, 128-bit tag.
- AAD is UTF-8:
  `"{tenantId:N}|{externalId.Length}:{externalId}|{engineId}|{transformVersion}"`.
- The external id is used because it is stable across re-enrollment; the surrogate subject id
  changes on some operations.
- Any tamper, row swap, or cross-tenant copy fails authentication and is reported as
  `template_unreadable`.

### Cancellable biometrics

The template is a keyed **signed permutation** of the unit embedding: coordinate permutation
plus sign flips. It is an orthogonal transform, so cosine similarity is preserved exactly.
The same face under a different tenant key, or after rotation, produces an incomparable
template. Rotation increments the tenant `transform_version`; every existing template then
fails the version check and requires re-enrollment.

This is a revocation and unlinkability control, not a formal irreversibility proof. An attacker
who obtains the transform key **and** the protected template may be able to recover the
original embedding up to the permutation/sign ambiguity. Protect transform keys accordingly.

---

## 4. Transport and HTTP hardening

- TLS 1.2+ is terminated at ingress; the API emits HSTS when the request is HTTPS.
- Security headers on every response: `X-Content-Type-Options: nosniff`, `X-Frame-Options:
  DENY`, `Referrer-Policy: no-referrer`, a restrictive CSP, restrictive `Permissions-Policy`,
  `Cache-Control: no-store`, `Pragma: no-cache`.
- Kestrel server banner disabled; synchronous IO disabled.
- Limits: 21 MiB Kestrel request-body cap (enrollment multipart allows 5 × 4 MiB images +
  1 MiB overhead; verify/liveness allows 1 × 4 MiB image + 1 MiB overhead), 32 KiB headers,
  100 headers, 15 s header timeout, 75 s keep-alive, 30 s request timeout.
- Multipart: custom streaming parser; 16 KiB part-header limit, 32 part headers, 64 KiB
  text-field limit, bounded per-image buffers, and no framework disk-backed form spooling.
- Unknown/unhandled exceptions return a generic `500` envelope; no stack traces or internal
  messages are returned.
- 401 responses include `WWW-Authenticate: Bearer realm="faceverify"`.

Recommended ingress controls:

- Enforce TLS 1.2/1.3, modern ciphers, and HSTS at the edge.
- Cap request body at 21 MiB and set proxy read/send timeouts ≥ API timeouts.
- Apply network policy: only the ingress can reach the API; only the API can reach Postgres.
- If `Http:TrustForwardedHeaders=true`, the API trusts `X-Forwarded-For`/`X-Forwarded-Proto`
  from exactly one hop (`ForwardLimit=1`) so audit and per-IP admin limits see the real client.
  Enable this only when the API is reachable exclusively through the ingress; otherwise a
  direct caller can spoof its source IP or scheme. For multi-hop proxies, adjust the trust
  configuration instead of blindly increasing the limit.
- Optionally require mTLS for partner traffic.

---

## 5. Input validation and image handling

Order of checks (fail before expensive work):

1. Content type is `multipart/form-data`; the body is read by the streaming parser into bounded
   buffers (no disk-backed form spooling).
2. File count is within 1–5 (enrollment) or exactly 1 (verify/liveness).
3. Per-file byte size ≤ 4 MiB; empty files rejected.
4. Magic bytes identify JPEG, PNG, or WebP; declared dimensions parsed from headers.
5. Width/height ≤ 8192; pixels ≤ 16,000,000.
6. External id: 1–128 chars from `A–Z a–z 0–9 . _ : @ / -`.
7. Consent (`consent=true`) and `consentVersion` (≤64 chars) on enrollment.
8. Threshold override (if supplied) within `0.05..0.90`.

Buffers are zeroed on dispose and in error paths. The native engine writes a staging file with
owner-only permissions (`0600` on Unix), processes it, then overwrites it with zeros and
deletes it. This reduces, but cannot guarantee, forensic recoverability on SSDs, journaling
filesystems, copy-on-write filesystems, or snapshots. Use an encrypted tmpfs/emptyDir for
`Engine:Native:TempDirectory` in production.

There is no image decode in managed code: dimensions come from headers and the native engine
does the decode after these checks. Keep the native library patched: image codecs have a
history of memory-safety bugs.

---

## 6. Audit and logging

### Audit

| Event | Persisted |
|---|---|
| Tenant created, key created/revoked, transform rotated, KEK rewrapped | Always |
| Subject enrolled/reenrolled/deleted | Always |
| Verification, liveness check | Sampled by `Audit:VerificationSampleRate` |
| Authentication failures / rate limits | Logged, not audited as business events |

Each row contains: tenant id, event type, outcome, subject id (when known), keyed hashes of
external id / client IP / user agent, request id, sanitized metadata, timestamp, and
`HMAC-SHA256` integrity over canonical fields.

Operational requirements:

- Grant the API role `INSERT` (and `SELECT` if needed) on `audit_events`; deny `UPDATE` and
  `DELETE` to make the append-only property real.
- Store the audit HMAC key outside the database.
- Export rows to immutable/WORM storage or a SIEM on a schedule and verify HMACs.
- Monitor `faceverify_audit_dropped_total`; non-zero means the queue overflowed or writes fail.
- The default partition prevents insert failures at month boundaries. Monitor its row count and
  create/split partitions as part of monthly maintenance.

### Logging

Never logged: images, embeddings, templates, keys, names, raw external ids, raw IPs, or user
agents. Request logs contain a correlation id, route class, status, and latency. Audit hashes
use a keyed HMAC so they are not reversible by dictionary attack without the key.

---

## 7. Rate limiting and DoS

Per-process token buckets:

| Class | Default rate | Burst | Key |
|---|---|---|---|
| Verify | 200 req/s | 400 | tenant id |
| Enroll | 20 req/s | 40 | tenant id |
| Admin | 10 req/s | 20 | client IP |

Client IP is the direct peer unless `Http:TrustForwardedHeaders=true` (trusted ingress only).

429 responses include `Retry-After`. The limiter is **per process**, not distributed; with N
replicas the effective limit is roughly N × configured rate. For a global limit, enforce it at
the ingress or replace the limiter with a Redis-backed implementation. Tune the defaults to
your capacity.

Engine protection: bounded queue (workers × 64) and a 250 ms wait budget. Saturation returns
`503 engine_unavailable`, which is retryable with backoff and jitter.

Audit protection: bounded queue, non-blocking enqueue; dropping audit does not fail requests.

---

## 8. Production startup guards

The host refuses to start when any guard fails:

- Environment is not Development/Testing **and** storage is not `Postgres`.
- Environment is not Development/Testing **and** engine is `Mock`.
- Environment is not Development/Testing **and** plaintext `Security:AdminKey` is set.
- Environment is not Development/Testing **and** `Security:AdminKeySha256` is empty.
- No KEK is configured, or `CurrentKekVersion` is missing, or any KEK is not 32 bytes.
- API-key pepper is missing or shorter than 32 bytes.
- Postgres mode with an audit HMAC key shorter than 32 bytes.
- Invalid tuning values: thresholds outside their ranges, inconsistent enrollment image limits,
  image caps over 64 MiB, non-positive worker/queue/audit sizes, or a sample rate outside 0–1.
- Native engine with `SupportsLiveness=true` for a non-`buffalo_l` pack.
- Native engine with a non-commercial pack and no `CommercialUseAcknowledged=true`.
- Native engine without `Engine:Native:TempDirectory`, or with a library/model path that is
  missing or unreadable (constructor).

These guards are intentionally strict: a misconfigured production deployment fails at startup
instead of silently running with weakened security.

---

## 9. Key and credential rotation

### API key rotation

1. Issue a new scoped key with `POST /v1/admin/tenants/{id}/keys`.
2. Deploy the new key to the caller.
3. Revoke the old key with `POST /v1/admin/keys/{id}/revoke`.
4. With `ApiKeyCacheSeconds > 0`, the old key may continue to work for up to that TTL. Set it
   to 0 and restart (or wait) for immediate effect.

### Transform key rotation (revokes biometrics)

1. `POST /v1/admin/tenants/{id}/transform/rotate`.
2. All existing templates for that tenant now return `409 template_rotation_required`.
3. Re-enroll affected subjects. Old ciphertexts are unusable and should be deleted as part of
   the re-enrollment workflow if policy requires.

### KEK rotation

1. Add the new KEK under a new version in `Security:Keys`; keep the old version.
2. Set `Security:CurrentKekVersion` to the new version and restart/rolling-update.
3. New tenant keys are wrapped with the new KEK; existing tenants remain readable via the old.
4. Run `POST /v1/admin/kek/rewrap` and confirm `failures=0`.
5. After verifying all tenants, remove the old KEK and restart.

If the rewrap response reports failures, **do not remove the old KEK**; investigate and retry.

### Admin key

Rotate by computing a new SHA-256, updating the secret, and rolling the deployment. The admin
key is not stored in the database, so no data migration is required.

### Database credentials

Rotate through your secret manager and PgBouncer/Postgres role management. Use a least-privilege
role: `SELECT/INSERT/UPDATE/DELETE` on application tables, `INSERT` on audit, and no DDL. Run
schema changes separately with a DDL role. The supplied Kubernetes migration Job runs the API
image with `--migrate-only` against the migration secret, while runtime pods use
`Storage:AutoMigrate=false` and the application role.

---

## 10. Data protection and retention

- **No raw images at rest.** Request bodies are memory-only; the streaming multipart parser does
  not use framework disk-backed form files; native staging files are shredded.
- **Templates only.** Stored ciphertext is a transformed embedding, not an image.
- **Deletion:** `DELETE /v1/subjects/{externalId}` hard-deletes the row. Backups and WAL may
  retain it until their retention window expires; document this in your privacy notice.
- **Consent:** `consent_at` and `consent_version` are stored with the subject for auditability.
- **Retention:** implement a retention job that deletes inactive subjects and exports/expires
  audit partitions according to policy. The schema does not auto-delete.
- **Backups:** encrypt backups, restrict access, and test restore. A backup is a copy of the
  ciphertext but still contains personal data (tenant/external ids, hashes, metadata).
- **Data residency:** deploy Postgres and object storage in the required region; the service
  itself is stateless.

---

## 11. Residual risks

| Risk | Notes / mitigation |
|---|---|
| Memory compromise on an API pod | Keys and plaintext embeddings are in process memory. Use hardened hosts, minimal images, no debuggers, restricted `ptrace`. |
| Model/native library supply chain | Verify checksums/signatures of `libfacedetect` and GGUF files; pin versions; scan images. |
| Signed permutation is not provably irreversible | It is a revocation/unlinkability control. For stronger irreversibility, use a non-invertible protection scheme and calibrate thresholds. |
| Liveness is a veto bit, not a calibrated score | Thresholds must be validated on representative spoof datasets. |
| Audit sampling | Set `VerificationSampleRate=1.0` when complete verification audit is required; watch write amplification. |
| Per-process rate limiting | Use ingress/global limiting for hard guarantees. |
| Revocation lag | `ApiKeyCacheSeconds` delays revocation/suspension visibility; set 0 if unacceptable. |
| Secure deletion on modern storage | Overwrite+delete is best effort on SSD/COW/journaled filesystems; rely on volume encryption and ephemeral storage. |
| No built-in KMS integration | KEKs come from configuration; use a secret manager and, ideally, a KMS-backed `IKeyProtector`. |
| Model license | Technical guards are not a license. Confirm commercial rights before deploying non-commercial packs. |
| Clock skew | Token expiry and audit timestamps rely on host time; use NTP/chrony. |
| No formal external security audit | Perform threat modeling, penetration testing, and code review before high-risk deployment. |

---

## 12. Deployment security checklist

- [ ] TLS terminated at ingress; HTTP redirects or is closed; HSTS enabled.
- [ ] Postgres not publicly reachable; TLS to the DB if crossing a network boundary.
- [ ] Separate DB roles for runtime and migrations; runtime has no DDL.
- [ ] `Storage:AutoMigrate=false` in production if migrations are run by a job.
- [ ] KEKs, pepper, audit HMAC, admin hash, and DB password from a secret manager.
- [ ] KEK versions documented; rewrap run after rotation; old KEK retained until verified.
- [ ] `Security:AdminKey` (plaintext) empty; `AdminKeySha256` set.
- [ ] `Engine:Mode=Native`; library and model paths are read-only mounts with verified hashes.
- [ ] `CommercialUseAcknowledged` set only with actual rights; otherwise use `yunet-sface`.
- [ ] `SupportsLiveness` matches the pack; liveness thresholds validated.
- [ ] `Engine:Native:TempDirectory` is an encrypted tmpfs/emptyDir with a size limit.
- [ ] Container runs non-root, read-only root filesystem, no added capabilities.
- [ ] Audit role cannot UPDATE/DELETE; audit export and HMAC verification scheduled.
- [ ] Alerts on `faceverify_audit_dropped_total`, 5xx rate, p99 latency, readiness, disk.
- [ ] Rate limits tuned to engine/database capacity; global limit at ingress if needed.
- [ ] Retention/deletion job and privacy notice cover backups and audit.
- [ ] Dependencies and container images scanned; native library patched.
- [ ] Incident response: ability to revoke admin/API keys, rotate KEKs, and rotate transform
  keys (which forces re-enrollment).
