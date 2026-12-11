# Performance and capacity

## 1. Measured application-tier result

Environment: single development machine (Windows), API and load generator on the same host,
loopback HTTP, **InMemory storage + MockFaceEngine**, audit disabled, rate limiting effectively
disabled by development configuration.

Command:

```powershell
dotnet run --project src/FaceVerify.Api --urls http://127.0.0.1:5080   # Development
dotnet run --project tools/FaceVerify.LoadTest --no-build -- `
  --url http://127.0.0.1:5080 --mode verify --concurrency 200 --duration 15 --warmup 2
```

Result:

```
Elapsed            : 15.014 s
Requests           : 190345
Throughput         : 12677.9 req/s
Failures           : 0 (0.00%)
Verify matched     : 190345
Verify not matched : 0
Status codes       : 200=190345
Latency ms         : p50=14.83  p95=27.64  p99=38.80  max=...
```

### What this does and does not prove

**Proves:** the HTTP pipeline, multipart parsing, authentication/caching, AES-GCM template
decryption, 512-float cosine math, JSON serialization, and in-memory lookup can sustain more
than an order of magnitude above the 1,000 rps target on one machine. There is no hidden
per-request bottleneck in the managed hot path.

**Does not prove:**

- Native face inference throughput (the mock engine is a hash, not a model).
- PostgreSQL latency/throughput under concurrent reads, upserts, and audit COPY.
- Behavior with real image decode/detection, real liveness, or TLS termination.
- Results on your CPU, network, or container limits.

The loopback client and server also compete for the same CPU, so the number is **not** a
capacity promise. Treat it as a ceiling check for the application layer.

The 1,000 TPS target is defined as the **application tier** at p99 < 100 ms with the mock
engine. End-to-end face capacity is a separate, engine-bound calculation (§4).

---

## 2. Load generator

`tools/FaceVerify.LoadTest`:

- Creates a tenant (or uses `--api-key`), enrolls one subject, then warms up.
- Pre-builds multipart bodies once; workers reuse them, so MIME assembly is not measured.
- Closed-loop concurrency: each worker sends the next request immediately after the previous
  response. Saturation shows up as latency growth.
- Reports elapsed time, throughput, failures, status histogram, and p50/p95/p99/max.
- Modes: `verify`, `liveness`, `mixed` (with `--liveness-ratio`).
- `--spoof-ratio` simulates spoofed liveness headers (Development/mock only).

Options:

```
--url <url>              API base url (default http://127.0.0.1:5080)
--admin-key <key>        Admin key used to create a tenant when --api-key is absent
--api-key <key>          Existing API key with verify scope
--external-id <id>       Subject to enroll and verify (default loadtest-user)
--persona <name>         Dev-only mock persona (default loadtest-persona)
--mode <verify|liveness|mixed>
--concurrency <n>        Concurrent workers (default 200)
--duration <seconds>     Measured duration (default 15)
--warmup <seconds>       Warmup duration (default 2)
--timeout <seconds>      Per-request timeout (default 30)
--spoof-ratio <0..1>
--liveness-ratio <0..1>
```

Guidelines:

- Run the client on a **separate host** from the API for meaningful numbers.
- Match connection count to concurrency; the client sets `MaxConnectionsPerServer` accordingly.
- Start at low concurrency and increase until p99 exceeds the SLO or failures appear. The
  throughput at that knee is your practical capacity.
- For a DB-backed run, use the Postgres development configuration and keep audit enabled to
  measure real write amplification.
- Run a 30–60 minute soak with steady concurrency and watch memory, connection pools, GC, and
  `faceverify_audit_dropped_total`.

Example against a Postgres-backed environment:

```bash
export Storage__Mode=Postgres
export Engine__Mode=Mock
export ASPNETCORE_ENVIRONMENT=Development
export ConnectionStrings__Postgres="Host=db;Database=faceverify;Username=faceverify;Password=..."
```

(Production guards reject the mock engine; use Development for mock+Postgres load tests.)

---

## 3. Application-tier capacity model

The target is 1,000 req/s at p99 < 100 ms. Rough per-request budget:

| Stage | Budget (p99) | Notes |
|---|---|---|
| TLS/ingress + network | 5–10 ms | Depends on edge |
| Kestrel + middleware | 1–3 ms | Correlation id, headers, metrics |
| Authentication | < 1 ms (cached) | Cache hit; DB lookup on miss |
| Multipart + image guard | 2–5 ms | 4 MiB max; header-only validation |
| Postgres subject read | 1–3 ms | Unique index, same AZ |
| Postgres tenant-key read | 1–3 ms | Primary-key lookup, same AZ |
| AES-GCM decrypt + transform + cosine | < 1 ms | 128–512 floats, AES-NI |
| Engine inference | **variable** | Dominates; see §4 |
| JSON + response | < 1 ms | Small payload |
| Audit enqueue | < 0.1 ms | Async; COPY happens off-path |

With the mock engine, the measured p99 (38.8 ms loopback, same host) is dominated by HTTP and
client scheduling, not by crypto. With a native engine, engine time dominates and must be
budgeted separately.

**Replicas:** for 1,000 rps, 2–3 API pods with 4 vCPU each provide headroom for rolling
updates and failure of one pod. Set HPA on CPU with a floor of 2 and a ceiling justified by
database/engine capacity, not just CPU.

**Database:** 2,000 reads/s (subject + tenant keys) is small for PostgreSQL with warm caches
and primary/unique indexes. The write path is the concern:

- Enrollment is rare relative to verification; each enrollment is one upsert + audit row.
- Verification audit at `VerificationSampleRate=0.1` is 100 rows/s; binary COPY batches of 256
  turn that into less than one COPY per 2.5 s per pod. At 1.0 it is 1,000 rows/s, still
  manageable but measure it.
- Keep `synchronous_commit=on` unless your durability policy allows otherwise.

---

## 4. Native engine sizing

Definitions:

- `T_engine` = wall-clock seconds for one image through detect + embed (+ liveness self-verify
  when required) on one worker.
- `W` = workers per pod.
- `R` = API pods with native workers.
- Sustainable engine-bound verifications/s ≈ `W × R / (1 + L)` where `L` is 1 when liveness is
  required (self-verify doubles work), else 0.

Example planning numbers (replace with measured values):

| Deployment | Assumption | Per-worker | 4 workers/pod | Pods for 1,000/s |
|---|---|---|---|---|
| CPU, no liveness | 20 ms/image | 50/s | 200/s | 5 |
| CPU, liveness | 40 ms/image | 25/s | 100/s | 10 |
| GPU, no liveness | 7 ms/image | ~140/s | ~560/s | 2 |
| GPU, liveness | 14 ms/image | ~70/s | ~280/s | 4 |

These are **planning estimates only**. Real throughput depends on image size, detector model,
batch support, CPU/GPU, and whether the engine parallelizes internally. Benchmark with your
pack and hardware.

Practical guidance:

- Size the queue for burst absorption, not for sustained overload:
  `Workers × QueueCapacityPerWorker` (default 4 × 64 = 256).
- Keep `QueueTimeoutMs` low (250 ms default) so saturation returns 503 instead of growing p99.
- Pin one pod per GPU, or split inference into a separate deployment behind a remote
  `IFaceEngine` when API and engine scaling diverge.
- Liveness roughly doubles work; enable it only where the threat model requires it.
- The engine is CPU/GPU-bound; do not co-locate heavy load generators on the same host.

---

## 5. Tuning checklist

### ASP.NET Core / .NET

- `ServerGarbageCollection=true` and `ConcurrentGarbageCollection=false` are set in
  `Directory.Build.props`; keep server GC for multi-core pods.
- Set `DOTNET_TieredPGO=1` (default on modern .NET, but pin it explicitly in containers).
- Keep `DOTNET_gcServer=1` for pods with >1 vCPU.
- Do not enable synchronous IO.
- Keep response compression **off** for tiny JSON; it costs CPU and the payloads are small.
- Set container CPU limits generously above the request; CPU throttling shows up as p99 spikes.
- Keep the request timeout (30 s) above engine tail latency but below ingress timeouts.

### Kestrel / ingress

- HTTP/1.1 keep-alive is enabled; ensure the ingress reuses upstream connections.
- API limits: 21 MiB global body cap; the streaming multipart parser caps enrollment at
  21 MiB and verify/liveness at 5 MiB; 32 KiB headers, 15 s header timeout, 75 s keep-alive.
- Ingress body limit must be ≥ 21 MiB; proxy read/send timeouts must exceed the API timeout.
- Disable buffering of request bodies at the edge if it doubles memory; stream to the API.
  The API reads uploads as a stream into bounded buffers and never spools them to disk.

### PostgreSQL

- `shared_buffers` ≈ 25% RAM; `effective_cache_size` ≈ 50–75% RAM.
- `work_mem` sized for sorts/joins; the hot path is a point lookup, so avoid over-allocating.
- Keep `random_page_cost` low on SSD/NVMe (e.g. 1.1).
- Autovacuum tuned for `subjects` updates and `audit_events` inserts; monitor bloat.
- Partition maintenance: pre-create monthly audit partitions; monitor the default partition.
- Use the unique indexes; do not add functions/casts to the hot predicates.
- Run PgBouncer in **transaction** mode. Npgsql uses protocol-level prepared statements only
  when auto-prepare is enabled; if you enable it, use PgBouncer ≥ 1.21 with
  `max_prepared_statements`.
- Size: `pods × Npgsql MaxPoolSize ≤ PgBouncer max_client_conn`, and
  `PgBouncer default_pool_size × PgBouncer instances ≤ Postgres max_connections` with reserve.
- Set `CommandTimeoutSeconds` (default 5) below the request timeout.

### Application

- `Security:ApiKeyCacheSeconds=60` removes key lookups from the hot path. Set `0` only when
  immediate revocation is required; measure the added DB read per request.
- `Audit:VerificationSampleRate` is the main write-amplification control. 0.1 in production by
  default; 1.0 for full audit.
- Rate limits are capacity guards. Set verify rps per replica to the measured knee, not an
  arbitrary high number.
- Keep `Engine:Native:Workers` ≤ physical cores dedicated to inference; oversubscription
  increases tail latency.
- Zero-copy is not used for request bodies; the 4 MiB cap bounds per-request memory. Watch
  container memory under high concurrency: `concurrency × image size` is the worst case before
  buffers are released.

### TLS

- Terminate at ingress with session resumption and modern ciphers.
- Keep upstream (ingress → API) on a private network; mTLS is optional but adds handshake cost.
- Avoid double TLS termination unless required by policy.

---

## 6. Observability

Scrape `/metrics` with the admin key (or expose it only on an internal port/network).

Key signals:

| Metric | Meaning | Alert idea |
|---|---|---|
| `faceverify_request_duration_ms` p99 | Tail latency | > 100 ms for 5 min (app tier) |
| `faceverify_requests_total{status=~"5.."}` | Server errors | > 1% for 5 min |
| `faceverify_requests_total{status="429"}` | Rate limiting | Sustained > 0 with client impact |
| `faceverify_requests_total{status="503"}` | Engine/DB saturation | Any sustained 503 |
| `faceverify_outcomes_total{outcome="verify_no_match"}` | Match-rate drift | Sudden change |
| `faceverify_audit_dropped_total` | Audit loss | > 0 |
| `faceverify_engine_info` | Deployed model fingerprint | Changes unexpectedly |
| `/health/ready` | Postgres reachability | 503 for 1 min |

Also monitor process metrics (CPU throttling, GC pause, working set, thread pool queue),
Postgres (connections, locks, replication lag, disk), and PgBouncer pool waits.

---

## 7. Benchmarking checklist

- [ ] Client and server on separate hosts; same network zone as production.
- [ ] TLS enabled at ingress, matching production.
- [ ] Postgres and PgBouncer sized like production; audit enabled at production sampling.
- [ ] Native engine loaded with the production pack and worker count.
- [ ] Realistic image sizes and formats (not the 640×480 synthetic PNG).
- [ ] Warm caches, then measure for ≥ 5 minutes; repeat 3 times.
- [ ] Record p50/p95/p99, throughput, failures, CPU, memory, DB connections, engine queue.
- [ ] Run a 30–60 minute soak; check for leaks, pool exhaustion, partition growth.
- [ ] Test one pod failure and a rolling update under load.
- [ ] Test 429/503 behavior at saturation; confirm clients back off with jitter.
- [ ] Validate that liveness on/off changes capacity as predicted.
