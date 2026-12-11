# Operations runbook

This is the operator guide for building, deploying, monitoring, and recovering FaceVerify.

---

## 1. Prerequisites

| Component | Requirement |
|---|---|
| .NET | SDK 10.0 (build), ASP.NET Core 10 runtime (run) |
| PostgreSQL | 16+ (17 recommended), extension-free |
| PgBouncer | 1.21+ if using transaction pooling with prepared statements |
| Native engine | C++17 compiler, CMake ≥ 3.18, `libfacedetect` built with `FACEDETECT_SHARED=ON` |
| Model | GGUF pack from `mudler/face-detect-gguf`, verified checksum |
| Ingress | TLS 1.2+, 21 MiB body limit, timeouts ≥ 30 s |

`libfacedetect` supports CPU and GPU (CUDA/Metal/Vulkan/HIP) builds; see the
[face-detect.cpp README](https://github.com/mudler/face-detect.cpp). GPU builds need the
matching runtime and drivers on the host/container.

---

## 2. Build the native engine

```bash
git clone --recursive https://github.com/mudler/face-detect.cpp
cd face-detect.cpp

# CPU shared library
cmake -B build-shared -DFACEDETECT_SHARED=ON -DFACEDETECT_BUILD_CLI=ON
cmake --build build-shared -j
# -> build-shared/libfacedetect.so

# NVIDIA with cuDNN (optional)
cmake -B build-cuda -DFACEDETECT_SHARED=ON -DFACEDETECT_GGML_CUDA=ON \
  -DFACEDETECT_GGML_CUDNN=ON -DGGML_CUDA_NO_VMM=ON
cmake --build build-cuda -j
```

Verification before deployment:

```bash
# ABI + model sanity; use the CLI from the same build
build-shared/examples/cli/facedetect-cli info /models/buffalo_l-f16.gguf

# Record the hash; it is part of the engine fingerprint stored with templates
sha256sum /models/buffalo_l-f16.gguf
sha256sum build-shared/libfacedetect.so
```

The service loads the library with `NativeLibrary.Load` and resolves:
`facedetect_capi_abi_version`, `_load`, `_free`, `_last_error`, `_free_string`, `_free_vec`,
`_embed_path`, `_detect_path_json`, `_verify_paths`. A missing symbol fails startup.

### Model selection and licensing

| Pack | Dim | Liveness | License | Use |
|---|---|---|---|---|
| `buffalo_l` | 512 | Yes (MiniFASNet veto) | Non-commercial | Research/approved commercial rights only |
| `buffalo_m`, `buffalo_s`, `buffalo_sc`, `antelopev2` | 512 | Partial/none | Non-commercial | Research only |
| `yunet-sface` | 128 | **No** | Apache-2.0 | Commercial-friendly |

- Verify the license before downloading and before deploying.
- For `buffalo_l`, set `Engine:ModelId=buffalo_l`, `EmbeddingDimension=512`,
  `SupportsLiveness=true`.
- For `yunet-sface`, set `ModelId=yunet-sface`, `EmbeddingDimension=128`,
  `SupportsLiveness=false`; liveness-required verification will return 503. Add a dedicated
  liveness engine if you need it.
- Non-commercial packs require `Engine:CommercialUseAcknowledged=true`; only set it if you have
  rights. The flag is an attestation, not a license.

Download example:

```bash
hf download mudler/face-detect-gguf yunet-sface.gguf --local-dir /models
sha256sum /models/yunet-sface.gguf > /models/yunet-sface.sha256
```

Store models and the library on a read-only volume with restricted permissions. Compute and
record hashes at release time; a model change alters the engine fingerprint and invalidates
existing templates (`409 template_engine_mismatch`) by design.

### Container considerations

The provided `Dockerfile` builds the API only; the native library and GGUF must be mounted.
The runtime user is non-root. Mount:

- `/opt/facedetect/libfacedetect.so` (read-only)
- `/models/<pack>.gguf` (read-only)
- `/tmp/faceverify-engine` (writable, **encrypted tmpfs/emptyDir with size limit**)

The CUDA path needs the NVIDIA container runtime and the same driver major version as the
build. Mount the CUDA libraries or use an NVIDIA runtime base image if you build a GPU image.

---

## 3. Generate secrets

```powershell
function New-Secret32 { [Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)) }

$kek       = New-Secret32
$pepper    = New-Secret32
$auditHmac = New-Secret32

$admin     = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant()
$adminHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($admin))).ToLowerInvariant()

"KEK=$kek"
"PEPPER=$pepper"
"AUDIT_HMAC=$auditHmac"
"ADMIN_KEY=$admin"
"ADMIN_SHA256=$adminHash"
```

Store each value in your secret manager with a version. Keep:

- at least one previous KEK during rotation,
- the audit HMAC key outside the database,
- the admin **plaintext** only in the operator's vault, never in app config,
- a secure offline copy of the KEK set for disaster recovery.

Losing all KEKs makes every template permanently unreadable. Losing the audit HMAC key makes
past audit rows unverifiable (they remain readable).

---

## 4. Prepare PostgreSQL

Create roles and database:

```sql
-- As a superuser / DBA
CREATE ROLE faceverify_migrate LOGIN PASSWORD '<migration-password>';
CREATE ROLE faceverify_app     LOGIN PASSWORD '<app-password>';
CREATE DATABASE faceverify OWNER faceverify_migrate;

\c faceverify
GRANT CONNECT ON DATABASE faceverify TO faceverify_app;
GRANT USAGE ON SCHEMA public TO faceverify_app;

-- Runtime privileges (adjust if you add tables)
GRANT SELECT, INSERT, UPDATE, DELETE ON tenants, api_keys, subjects TO faceverify_app;
GRANT SELECT, INSERT ON audit_events TO faceverify_app;
GRANT USAGE, SELECT ON SEQUENCE audit_events_id_seq TO faceverify_app;

-- Audit must be append-only for the runtime role
REVOKE UPDATE, DELETE ON audit_events FROM faceverify_app;
```

Notes:

- The migration role owns the schema and needs DDL. The runtime role must not.
- `Storage:AutoMigrate=true` runs the embedded, idempotent schema under an advisory lock.
  For strict separation, run one migration with the DDL role and set
  `Storage:AutoMigrate=false` for runtime pods. The provided Kubernetes ConfigMap sets it to
  false; `deploy/k8s/migrate-job.example.yaml` runs the one-off migration.
- The schema is applied by running the API once with `--migrate-only` and a DDL connection
  (or by extracting the embedded `schema.sql` from the assembly in your build pipeline).
  `--migrate-only` applies the schema, creates audit partitions, then exits without serving
  traffic.
- Enable TLS to Postgres (`SSL Mode=VerifyFull`) when the DB is not on a trusted local network.
- Set connection limits and plan PgBouncer sizing (§8).

Minimal readiness check:

```sql
SELECT 1;
SELECT count(*) FROM schema_migrations;
SELECT relname, n_live_tup FROM pg_stat_user_tables ORDER BY n_live_tup DESC;
```

---

## 5. Configure the service

Use environment variables in containers (double underscore for nesting):

```bash
ASPNETCORE_ENVIRONMENT=Production
ASPNETCORE_HTTP_PORTS=8080
DOTNET_TieredPGO=1

Storage__Mode=Postgres
Storage__AutoMigrate=false
Storage__CommandTimeoutSeconds=5
# Trust X-Forwarded-For/Proto from exactly one ingress hop. Enable only when the API cannot
# be reached directly; otherwise clients can spoof source IP/scheme.
Http__TrustForwardedHeaders=true
ConnectionStrings__Postgres="Host=pgbouncer;Port=6432;Database=faceverify;Username=faceverify_app;Password=...;SSL Mode=VerifyFull;Maximum Pool Size=40;Minimum Pool Size=5;Timeout=5;Command Timeout=5;Application Name=faceverify"

Engine__Mode=Native
Engine__ModelId=buffalo_l
Engine__EmbeddingDimension=512
Engine__SupportsLiveness=true
# Set true only after you have confirmed commercial rights for buffalo_l.
# Otherwise keep false and use the Apache-2.0 yunet-sface pack instead.
Engine__CommercialUseAcknowledged=true
Engine__Native__LibraryPath=/opt/facedetect/libfacedetect.so
Engine__Native__ModelPath=/models/buffalo_l-f16.gguf
Engine__Native__Workers=4
Engine__Native__QueueCapacityPerWorker=64
Engine__Native__QueueTimeoutMs=250
Engine__Native__TempDirectory=/tmp/faceverify-engine

Face__MatchThreshold=0.35
Face__RequireLivenessOnVerify=true
Face__Enrollment__MinImages=2
Face__Enrollment__MaxImages=5
Face__Enrollment__RequireLiveness=true

Images__MaxBytes=4194304
Images__MaxPixels=16000000

Limits__VerifyRequestsPerSecond=500
Limits__VerifyBurst=1000
Limits__EnrollRequestsPerSecond=20
Limits__EnrollBurst=40
Limits__RequestTimeoutSeconds=30

Audit__Enabled=true
Audit__VerificationSampleRate=0.1
Audit__QueueCapacity=100000

Security__Keys__1="<base64 32-byte KEK>"
Security__CurrentKekVersion=1
Security__ApiKeyPepperBase64="<base64 >=32 bytes>"
Security__AuditHmacBase64="<base64 >=32 bytes>"
Security__AdminKeySha256="<sha256 hex>"
Security__ApiKeyCacheSeconds=60
```

Production guard failures are fatal at startup; see `docs/SECURITY.md` §8. In particular, do
not set `Security__AdminKey` in Production.

---

## 6. Deploy

### Docker

```bash
docker build -t faceverify:1.0.0 .

docker run --rm -p 8080:8080 \
  -e ASPNETCORE_ENVIRONMENT=Production \
  -e ASPNETCORE_HTTP_PORTS=8080 \
  -e Storage__Mode=Postgres \
  -e ConnectionStrings__Postgres="Host=host.docker.internal;..." \
  -e Engine__Mode=Native \
  -e Engine__ModelId=yunet-sface \
  -e Engine__EmbeddingDimension=128 \
  -e Engine__SupportsLiveness=false \
  -e Engine__CommercialUseAcknowledged=true \
  -e Engine__Native__LibraryPath=/opt/facedetect/libfacedetect.so \
  -e Engine__Native__ModelPath=/models/yunet-sface.gguf \
  -e Security__Keys__1="<base64>" \
  -e Security__ApiKeyPepperBase64="<base64>" \
  -e Security__AuditHmacBase64="<base64>" \
  -e Security__AdminKeySha256="<sha256>" \
  -v /opt/facedetect/libfacedetect.so:/opt/facedetect/libfacedetect.so:ro \
  -v /models:/models:ro \
  --tmpfs /tmp/faceverify-engine:rw,size=256m,mode=700 \
  --read-only \
  faceverify:1.0.0
```

`ASPNETCORE_HTTP_PORTS=8080` keeps the container non-root (no privileged port).

### Docker Compose (Postgres + API, Development/Mock)

`deploy/docker-compose.yml` runs PostgreSQL 16 and the API with **Postgres storage + mock
engine** for local integration testing. See `deploy/README.md`.

### Kubernetes

Manifests are in `deploy/k8s/`:

```
namespace.yaml              faceverify namespace
configmap.yaml              non-secret settings (AutoMigrate=false)
secret.example.yaml         runtime secret template (do not commit real values)
migrate-secret.example.yaml DDL-role connection string for the one-off migration
migrate-job.example.yaml    one-off schema/partition migration (--migrate-only)
serviceaccount.yaml
deployment.yaml             API replicas, probes, security context, volumes
service.yaml                ClusterIP :80 -> :8080
hpa.yaml                    CPU-based autoscaling
pdb.yaml                    PodDisruptionBudget
ingress.yaml                TLS termination and limits (adapt to your controller)
kustomization.yaml
```

Apply order (runtime role has no DDL, so migrate first):

```bash
kubectl apply -f deploy/k8s/namespace.yaml

# Create real secrets from your secret manager / sealed-secrets / external-secrets.
# The example files are templates only.
kubectl -n faceverify create secret generic faceverify-secrets --from-env-file=.env.production
kubectl -n faceverify create secret generic faceverify-migrate-secrets --from-env-file=.env.migrate

# Model/native PVCs and artifacts must exist before the Deployment schedules.
kubectl -n faceverify apply -f deploy/k8s/pvc.example.yaml
# copy the GGUF and libfacedetect.so into the volumes, or pre-provision equivalent storage

# One-off schema + partition creation using the DDL role.
kubectl apply -f deploy/k8s/migrate-job.example.yaml
kubectl -n faceverify wait --for=condition=complete job/faceverify-migrate --timeout=300s

kubectl apply -k deploy/k8s/
kubectl -n faceverify rollout status deploy/faceverify-api
```

Re-run the migration Job before a Deployment that changes the schema. A completed Job is not
re-executed by `kubectl apply`; delete it first or use a unique name per release.

If migrations are run outside Kubernetes, run the API once with `--migrate-only` and the DDL
connection string, then deploy the runtime pods with `Storage:AutoMigrate=false`.

Checklist before exposing traffic:

- [ ] `faceverify-models` PVC is bound and contains the GGUF; `libfacedetect.so` is present.
- [ ] Secret keys match the ConfigMap expectations (`Security__*`, `ConnectionStrings__Postgres`).
- [ ] `Engine__Native__Workers` matches the CPU/GPU request and does not oversubscribe.
- [ ] Pod security context: non-root, read-only root FS, `/tmp` emptyDir with `sizeLimit`.
- [ ] Probes: `/health/live` (no dependencies), `/health/ready` (Postgres).
- [ ] Ingress body limit ≥ 21 MiB, timeouts ≥ 30 s, TLS configured.
- [ ] HPA max replicas respects database and engine capacity.
- [ ] `PodDisruptionBudget` keeps at least one pod during drains.
- [ ] NetworkPolicy restricts ingress → API → Postgres (optional but recommended).

---

## 7. First-deployment verification

```bash
BASE=https://faceverify.example.com

curl -fsS "$BASE/health/live"
curl -fsS "$BASE/health/ready"

# Create a tenant; save the key exactly once
curl -fsS -X POST "$BASE/v1/admin/tenants" \
  -H "X-Admin-Key: $ADMIN_KEY" -H "Content-Type: application/json" \
  -d '{"name":"smoke"}'

# Enroll two images of the same person with consent
curl -fsS -X POST "$BASE/v1/subjects" \
  -H "Authorization: Bearer $API_KEY" \
  -F "externalId=smoke-1" -F "consent=true" -F "consentVersion=v1" \
  -F "image=@front.jpg;type=image/jpeg" -F "image=@side.jpg;type=image/jpeg"

# Genuine probe: expect verified=true
curl -fsS -X POST "$BASE/v1/verify" \
  -H "Authorization: Bearer $API_KEY" \
  -F "externalId=smoke-1" -F "image=@probe.jpg;type=image/jpeg"

# Impostor probe: expect verified=false with 200
curl -fsS -X POST "$BASE/v1/verify" \
  -H "Authorization: Bearer $API_KEY" \
  -F "externalId=smoke-1" -F "image=@other.jpg;type=image/jpeg"

# Liveness (only if the pack supports it)
curl -fsS -X POST "$BASE/v1/liveness" \
  -H "Authorization: Bearer $API_KEY" \
  -F "image=@probe.jpg;type=image/jpeg"

# Metrics (admin key required)
curl -fsS "$BASE/metrics" -H "X-Admin-Key: $ADMIN_KEY" | head
```

Then verify persistence and audit:

```sql
SELECT id, external_id, engine_id, transform_version, template_version, created_at
FROM subjects WHERE external_id = 'smoke-1';

SELECT occurred_at, event_type, outcome, request_id
FROM audit_events ORDER BY occurred_at DESC LIMIT 20;

SELECT count(*) FROM audit_events WHERE integrity IS NULL; -- must be 0
```

Clean up the smoke subject and revoke its key.

---

## 8. Sizing and database tuning

### Connection budget

```
pods × Npgsql MaxPoolSize ≤ PgBouncer max_client_conn
PgBouncer default_pool_size × PgBouncer replicas ≤ Postgres max_connections × 0.8
```

Example: 6 pods × 40 = 240 client connections; two PgBouncer replicas with
`default_pool_size=60` → 120 server connections, under a `max_connections=200` Postgres.

PgBouncer (transaction mode) starting point:

```ini
[pgbouncer]
pool_mode = transaction
max_client_conn = 1000
default_pool_size = 60
reserve_pool_size = 10
server_idle_timeout = 60
query_wait_timeout = 10
```

If you enable Npgsql auto-prepare, use PgBouncer ≥ 1.21 with `max_prepared_statements=200`;
otherwise leave auto-prepare off.

### PostgreSQL starting point (dedicated host)

```
shared_buffers = 25% RAM
effective_cache_size = 60% RAM
maintenance_work_mem = 1GB
work_mem = 16MB          # point lookups; do not over-allocate
random_page_cost = 1.1   # NVMe/SSD
effective_io_concurrency = 200
max_connections = 200
synchronous_commit = on
```

Monitor:

- connection count and waits (PgBouncer `SHOW POOLS`, `pg_stat_activity`)
- lock waits and long transactions
- `subjects` bloat and autovacuum
- audit partition sizes and default-partition row count
- replication lag if using a replica

### Engine workers

Start with `Workers = min(4, physical cores reserved for inference)` per pod. Benchmark; more
workers than cores increases p99. On GPU, use one pod per GPU (or an exclusive GPU per pod) and
verify memory for one context per worker.

---

## 9. Monitoring and alerts

Scrape `/metrics` with the admin key from an internal network only.

| Signal | Suggested alert |
|---|---|
| `faceverify_requests_total{status=~"5.."}` | > 1% of requests for 5 min |
| `faceverify_requests_total{status="503"}` | Any sustained 503 (engine/DB) |
| p99 of `faceverify_request_duration_ms` | > 100 ms app tier for 5 min |
| `faceverify_audit_dropped_total` | Increase > 0 |
| readiness | Failing for 1 min |
| Postgres connections | > 80% of max |
| PgBouncer `cl_waiting` | Sustained > 0 |
| CPU throttling (container) | Any sustained throttling |
| Pod restarts | > 0 outside rollout |
| Disk (models, temp, Postgres) | > 80% |

Log alerts:

- repeated `401`/`403` from one tenant (credential stuffing)
- repeated `429` (capacity or abuse)
- `template_unreadable` (tamper/corruption)
- startup guard failures (bad deploy)
- native engine load/ABI failures

---

## 10. Routine operations

### Daily

- Check readiness, 5xx rate, p99, engine 503s.
- Check `faceverify_audit_dropped_total` and Postgres connection headroom.
- Check the default audit partition row count; create/split if non-zero.

### Weekly

- Review 401/403/429 patterns and key inventory (`GET /v1/admin/tenants/{id}/keys`).
- Verify backups completed and test a restore in staging.
- Check model/library hashes against the release record.

### Monthly

- Ensure the next 24 months of audit partitions exist (startup creates them, but verify).
- Review/rotate API keys approaching expiry.
- Export and verify audit HMACs; move to WORM/SIEM.
- Apply OS, .NET, Postgres, and native library patches.

### Quarterly

- KEK rotation (add version → rewrap → remove old).
- Restore drill, incident tabletop, penetration test or threat-model review.
- Re-run the load/soak benchmark after capacity or model changes.

---

## 11. Runbooks

### 11.1 Engine saturation (`503 engine_unavailable`)

Symptoms: 503s, high p99, queue wait timeouts; CPU/GPU saturated.

1. Confirm with metrics (`status=503`) and logs ("engine is saturated").
2. Scale out API pods only if CPU/GPU capacity exists; otherwise add engine capacity/GPU.
3. Reduce per-tenant rate limits if a single tenant is flooding.
4. Reduce liveness usage if policy allows (it roughly doubles work).
5. Do not increase `QueueTimeoutMs` to hide saturation; it only grows latency.
6. Check for a stuck worker (GPU error, driver reset); restart the pod if inference never
   returns.

### 11.2 Liveness unavailable (`503 liveness_unavailable`)

- The configured pack has `SupportsLiveness=false` (e.g. `yunet-sface`), or liveness was
  requested but not evaluated.
- Either disable `Face:RequireLivenessOnVerify`/`Enrollment:RequireLiveness` for that
  deployment, switch to a `buffalo_l` pack with acknowledged licensing, or add a dedicated
  liveness engine and implement it behind `IFaceEngine`.

### 11.3 Database unavailable / readiness failing

1. Check `/health/ready` and the `detail` field (`postgres:<Exception>`).
2. Check Postgres status, connections, disk, and PgBouncer pools.
3. If connections are exhausted, reduce pool sizes or add PgBouncer capacity; restarting pods
   is a last resort.
4. If the primary is down, fail over per your Postgres HA procedure; the API reconnects via the
   connection string (use a stable endpoint/VIP, not a pod IP).
5. Watch for `template_unreadable` after a partial restore (key mismatch).

### 11.4 Audit drops (`faceverify_audit_dropped_total` increasing)

1. Check Postgres write latency, disk, and locks on `audit_events`.
2. Check `Audit:QueueCapacity` and batch settings; increase cautiously.
3. Lower `Audit:VerificationSampleRate` to reduce volume (lifecycle events are never sampled).
4. Never disable audit silently; record the change and restore when healthy.
5. Export remaining audit rows and verify HMACs.

### 11.5 `409 template_engine_mismatch` after a model change

The engine fingerprint (model id, dimension, SHA-256 prefix) changed. This is expected.

1. Confirm the intended model change and license.
2. Keep the old deployment available for reads during migration if needed.
3. Re-enroll affected subjects through the normal enrollment path (`replace=true`).
4. Do not edit `engine_id` in the database; it would break AAD/decryption and verification.
5. Plan model upgrades as re-enrollment events; communicate in advance.

### 11.6 `409 template_rotation_required`

A transform key rotation occurred. Re-enroll subjects; old templates are intentionally
unusable. If the rotation was accidental, you cannot recover old templates unless you still
have the previous transform key and version — which the service does not retain. Restore from
backup only if policy allows and keys match.

### 11.7 Revoked key still works

`Security:ApiKeyCacheSeconds` (default 60) delays revocation. Set it to 0 and restart/roll out
for immediate effect, or wait out the TTL. Confirm the key is revoked in `api_keys.revoked_at`.

### 11.8 KEK rotation

1. Add the new KEK under a new version; keep the old.
2. Set `CurrentKekVersion` to the new version; roll out.
3. `POST /v1/admin/kek/rewrap`; require `failures=0`.
4. Verify a sample of tenants can enroll/verify.
5. Keep the old KEK for at least one backup/restore cycle, then remove and roll out.
6. If rewrap fails, do **not** remove the old KEK. Investigate `kek_version` on tenants.

### 11.9 Audit partition maintenance

The initializer creates monthly partitions from the previous month through 24 months ahead,
plus `audit_events_default`. To add future partitions:

```sql
CREATE TABLE IF NOT EXISTS audit_events_2028_01 PARTITION OF audit_events
  FOR VALUES FROM ('2028-01-01') TO ('2028-02-01');
```

If `audit_events_default` has rows, create the corresponding monthly partitions and move rows
(within a transaction) before detaching/truncating the default. Never drop a partition that
still holds data required by retention.

Archive old partitions by `DETACH PARTITION`, export, verify, then drop, according to policy.

### 11.10 Backup and restore

Back up:

- PostgreSQL with continuous archiving / PITR (or nightly logical + WAL).
- The KEK set, API pepper, audit HMAC key, and admin hash from the secret manager.
- Model and library versions/hashes (not necessarily the files).
- Deployment manifests and image digests.

Restore:

1. Restore Postgres to a point in time.
2. Restore the **same** KEK versions that were active at that point. A newer KEK cannot unwrap
   old tenant keys unless the old one is still configured.
3. Deploy the same service/image and model files; the engine fingerprint must match the
   restored templates, or verification returns 409.
4. Run `/health/ready`, then enroll/verify a test subject.
5. Verify audit HMACs on a sample.

Test restores quarterly. Document RPO/RTO; the service stores no images, so the database and
keys are the only state.

### 11.11 Suspected key/data compromise

1. Revoke admin and tenant keys; set `ApiKeyCacheSeconds=0` and roll out for immediate effect.
2. Rotate the admin key hash.
3. Rotate tenant transform keys for affected tenants (forces re-enrollment; invalidates
   templates).
4. Rotate the KEK: add new version, rewrap, remove old after verification. If the old KEK may be
   compromised, assume templates are exposed and notify per policy.
5. Preserve logs and audit exports; do not delete evidence.
6. Review ingress, DB, and secret-manager access logs.
7. If images may have been retained in temp storage, follow your incident/privacy process.

### 11.12 High latency without 5xx

- Check engine queue depth/latency, CPU/GPU throttling, and DB latency.
- Check GC pauses and thread-pool starvation (large multipart uploads, slow clients).
- Confirm the load balancer is not buffering or reusing a single upstream connection.
- Check for a noisy neighbor or a single tenant flooding the verify bucket.
- Scale out if capacity is the cause; lower rate limits if abuse.

### 11.13 Pod fails to start

Read the first log lines; production guards are explicit. Common causes:

- `Storage:Mode` not `Postgres`, or connection string missing.
- `Engine:Mode=Mock` in Production.
- Plaintext admin key set, or `AdminKeySha256` missing.
- Missing/short KEK, pepper, or audit HMAC.
- Model pack licensing not acknowledged, or `SupportsLiveness` mismatch.
- Library/model path missing or unreadable (permissions, mount).
- ABI mismatch or missing symbol.
- Postgres unreachable during `AutoMigrate` (startup blocks/fails).

Fix configuration; do not weaken guards to get a pod running.

---

## 12. Upgrade and rollback

### Application upgrade

1. Build/test (`dotnet build`, `dotnet test`), scan the image, record digests.
2. Roll out one pod at a time; readiness gates traffic.
3. Watch 5xx, p99, readiness, and engine errors.
4. Migration is idempotent and additive; it runs at startup unless `AutoMigrate=false`.
5. Keep the previous image for rollback. A rollback is safe for schema-compatible releases.

### Model upgrade

Changing the model changes the engine fingerprint and invalidates templates. Plan it as a
re-enrollment project:

1. Validate the new model and licensing in staging.
2. Decide whether to run old and new side by side (separate tenants/deployments) or a
   maintenance re-enrollment window.
3. Deploy, expect `409 template_engine_mismatch` until subjects re-enroll.
4. Re-enroll, verify, and monitor match rates.
5. Keep the old model only as long as needed for rollback; old templates cannot be read by the
   new engine.

### Rollback

- App rollback: redeploy the previous image. If the schema was migrated forward, confirm the
  old version tolerates the new schema (migrations are additive in v1).
- Model rollback: redeploy the old model/library; templates created under the new model will
  then mismatch and require re-enrollment.
- KEK rollback: keep old versions configured; do not delete them during the rollback window.

---

## 13. Troubleshooting reference

| Symptom | Likely cause | Action |
|---|---|---|
| Startup: `Security:AdminKeySha256 is required` | Production without admin hash | Configure hash; remove plaintext key |
| Startup: `mock face engine is not permitted` | `Engine:Mode=Mock` in Production | Use Native or run in Development |
| Startup: `LibraryPath does not exist` | Bad mount/path/permissions | Fix mount; verify file mode |
| Startup: `Failed to load face model` | Corrupt/incompatible GGUF | Verify hash; rebuild/download |
| `401` on every call | Wrong key format/header, revoked/expired, cache lag | Check prefix, scopes, revocation, TTL |
| `403` missing scope | Key lacks required scope | Issue a key with the scope |
| `404` on an existing subject | Different tenant | Subject ids are tenant-scoped |
| `409 subject_exists` | Re-enrollment without `replace=true` | Send `replace=true` |
| `415 invalid_image` | Format/type/dimension mismatch | Use JPEG/PNG/WebP within limits |
| `422 low_quality` at enrollment | Blurry/small/mismatched images | Use sharper, same-person, front-facing images |
| `422 liveness_failed` at enrollment | Spoof veto | Use a live capture; check lighting/camera |
| `200 verified=false` | Genuine non-match or quality/liveness veto | Inspect `reason` and `distance` |
| `409 template_*` | Model change or rotation | Re-enroll |
| `500 template_unreadable` | Tampered/corrupt ciphertext or wrong keys | Restore correct KEK; investigate tamper |
| `503 engine_unavailable` | Queue saturation/inference failure | Scale, reduce load, check worker logs |
| `503 liveness_unavailable` | Pack lacks liveness | Disable requirement or change pack |
| `429` | Rate limit | Back off with jitter; raise limits if capacity allows |
| `504 request_timeout` | Slow engine/DB/large image | Check latency sources; reduce timeout |
| Audit table not growing | Sampling 0, audit disabled, or writes failing | Check config, metrics, DB permissions |
| Default partition has rows | Missing monthly partitions | Create partition and move rows |

---

## 14. Known limitations

- Native inference and live PostgreSQL were not exercised in the build workspace; validate on
  target hardware before production.
- Liveness is a veto bit from `verify_paths`; there is no calibrated liveness score. Thresholds
  need validation on spoof datasets.
- The signed permutation is a cancellation/unlinkability control, not a formal proof of
  irreversibility.
- Rate limiting is per process; use ingress/global limiting for hard limits.
- API-key revocation can lag by `ApiKeyCacheSeconds`.
- There is no built-in KMS/HSM integration; KEKs are injected from configuration.
- There is no automated retention job; implement deletion/export per policy.
- Secure deletion of temp files is best effort on SSDs/COW filesystems; use encrypted ephemeral
  storage.
- Model licensing is an operator responsibility; guards are technical attestations only.
