<p align="center">
  <a href="https://github.com/hasanmonsur/professional-face-verify">
    <img src="banner-image.jpeg" alt="FaceVerify — privacy-first 1:1 face verification service" width="100%">
  </a>
</p>

# FaceVerify

A privacy-first, production-oriented **1:1 face verification service** for .NET 10 and
PostgreSQL, built around the [`mudler/face-detect-gguf`](https://huggingface.co/mudler/face-detect-gguf)
model packs and the `mudler/face-detect.cpp` native engine.

FaceVerify provides **enrollment**, **1:1 verification**, **passive anti-spoof / liveness**,
**cancellable biometric templates**, **envelope encryption at rest**, **HMAC-integrity audit
logs**, tenant-scoped API keys, rate limiting, Prometheus metrics, and a horizontally scalable
API tier that has been load-tested well beyond 1,000 requests/second at the application layer.
A server-rendered **Razor Pages integration client** exercises the same public API over real HTTP.

> **Model licensing is your responsibility.** The `buffalo_*` and `antelopev2` packs are
> **non-commercial**. Commercial deployments should use the Apache-2.0 `yunet-sface` pack, or
> explicitly acknowledge separately obtained commercial rights with
> `Engine:CommercialUseAcknowledged=true`. This repository does not grant rights to any weights.

---

## Status

| Area | State |
|---|---|
| Core, Infrastructure, API, web client, tests, load tool | Implemented |
| Unit + integration tests | 171 tests, all passing |
| Local load run (mock engine, in-memory) | **12,678 req/s**, 0 failures, p99 38.8 ms |
| Native GGUF inference | Implemented via P/Invoke; **not executable in this workspace** (no C++ toolchain/model) |
| PostgreSQL integration | Implemented; **not executed here** (no local PostgreSQL/Docker) |
| Container + Kubernetes assets | Provided under `deploy/` and `Dockerfile` |

The native engine and live PostgreSQL paths must be validated on a host that has the model
artifacts, `libfacedetect`, and a PostgreSQL instance. See `docs/RUNBOOK.md`.

---

## Architecture at a glance

```
                  TLS / mTLS (ingress)
                         │
             ┌───────────▼───────────┐
             │      FaceVerify.Api   │  stateless, N replicas
             │  auth · limits ·      │  ASP.NET Core minimal API
             │  metrics · audit      │
             └───┬────────────┬──────┘
                 │            │
      ┌──────────▼──┐   ┌─────▼──────────────────┐
      │ PostgreSQL  │   │ In-process engine pool │
      │ (+ PgBouncer│   │ native GGUF workers    │
      │  in prod)   │   │ or deterministic mock  │
      └─────────────┘   └────────────────────────┘
```

- **Stateless API pods.** No session state; scale horizontally behind a load balancer.
- **One engine abstraction.** `IFaceEngine` hides the model. `NativeFaceEngine` owns a pool of
  long-running workers, each with its own GGUF context and a bounded queue. `MockFaceEngine`
  is deterministic and is rejected outside Development/Testing.
- **No biometric images stored.** A streaming multipart parser keeps uploads in bounded managed
  buffers (never ASP.NET Core's disk-backed form temp files); the native engine stages them in a
  restricted temp file and overwrites it before deletion. Point that temp directory at an
  encrypted tmpfs/emptyDir in production.
- **No ORM on the hot path.** Dapper + Npgsql, indexed point reads for the subject row and
  tenant key material per verification.
- **Audit asynchronously.** A bounded channel batches rows into PostgreSQL with binary `COPY`.

More detail: [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md).

---

## Quick start (development, no model required)

Requirements: .NET SDK **10.0**.

```powershell
dotnet build FaceVerify.slnx -v minimal
dotnet test  FaceVerify.slnx -v minimal

$env:ASPNETCORE_ENVIRONMENT = "Development"
dotnet run --project src/FaceVerify.Api --urls http://127.0.0.1:5080
```

Development uses **InMemory storage + MockFaceEngine + liveness disabled**, with the admin key
`dev-admin-key-change-me`. With no `X-Dev-Face-Key` header (the client default) the mock derives
a distinct embedding from each image's bytes, so different images do **not** match. Send the same
persona on every request only when you want to simulate one person across several photos; a
different persona does not match.

In another terminal (PowerShell 7+ or Windows PowerShell):

```powershell
pwsh scripts/smoke.ps1
# Windows PowerShell: powershell -ExecutionPolicy Bypass -File scripts/smoke.ps1
```

Or run the whole pipeline (build all projects, all test projects, start the API, smoke test,
then the load generator in `verify`, `liveness`, and `mixed` modes) with one command:

```powershell
# Windows PowerShell / cmd.exe
scripts\run-all.cmd
# or, with options
powershell -ExecutionPolicy Bypass -File scripts/run-all.ps1 -Configuration Debug -LoadConcurrency 100
```

`run-all.ps1` stops the API when it finishes; pass `-KeepApiRunning` to leave it running and
`-SkipTests`, `-SkipSmoke`, or `-SkipLoadTest` to skip stages.

Or call it manually:

```powershell
$admin = @{ "X-Admin-Key" = "dev-admin-key-change-me" }
$tenant = Invoke-RestMethod -Method Post -Uri http://127.0.0.1:5080/v1/admin/tenants `
  -Headers $admin -ContentType application/json -Body '{"name":"demo"}'
$key = $tenant.apiKey

curl.exe -s -X POST http://127.0.0.1:5080/v1/subjects `
  -H "Authorization: Bearer $key" -H "X-Dev-Face-Key: alice" `
  -F "externalId=user-1" -F "displayName=Alice" -F "consent=true" `
  -F "consentVersion=v1" -F "image=@face.png;type=image/png"
```

API reference: [`docs/API.md`](docs/API.md).

---

## Web client (integration consumer)

`src/FaceVerify.Client` is a Razor Pages app that consumes the API exactly as a third-party
service would: a server-side typed `HttpClient` sends multipart enrollment/verification requests,
forwards the tenant key as `Authorization: Bearer`, and renders the API's structured errors and
request IDs. The key never reaches the browser.

With the API running in another terminal:

```powershell
# Creates a demo tenant, exports the key to the client process, and runs the UI.
powershell -ExecutionPolicy Bypass -File scripts/run-client.ps1
# http://127.0.0.1:5090
```

Or supply your own key:

```powershell
dotnet user-secrets set "FaceVerifyApi:ApiKey" "fv_..._..." --project src/FaceVerify.Client
dotnet run --project src/FaceVerify.Client --urls http://127.0.0.1:5090
```

Pages: overview/health, enroll, verify, liveness, and subject lookup/delete. Uploads are relayed
from bounded in-memory buffers (no disk-backed form temp files), antiforgery is enforced, and the
client sends a strict CSP. Development builds expose mock-engine persona controls through
`X-Dev-*` headers; disable them with `FaceVerifyApi:EnableDevHeaders=false`.

The client is an integration sample, not an identity portal: put it behind your own
authentication before exposing it. Details: [`docs/CLIENT.md`](docs/CLIENT.md).

---

## Load test

The load generator pre-builds multipart bodies and runs a closed loop with warmup.

```powershell
dotnet run --project tools/FaceVerify.LoadTest --no-build -- `
  --url http://127.0.0.1:5080 --mode verify --concurrency 200 --duration 15 --warmup 2
```

Measured on the development machine (mock engine, in-memory storage):

```
Requests           : 190345
Throughput         : 12677.9 req/s
Failures           : 0 (0.00%)
Latency ms         : p50=14.83  p95=27.64  p99=38.80
```

This number demonstrates the **application tier** (HTTP, auth, crypto, JSON, in-memory
lookup). It is not a native face-inference benchmark. See
[`docs/PERFORMANCE.md`](docs/PERFORMANCE.md) for capacity math and caveats.

---

## Configuration

Configuration is standard ASP.NET Core configuration (JSON, environment variables, secrets).
Environment variables use `__` as the separator, e.g. `Security__Keys__1`.

Minimum production shape:

```jsonc
{
  "Storage": { "Mode": "Postgres", "AutoMigrate": true },
  "ConnectionStrings": { "Postgres": "Host=db;Database=faceverify;Username=faceverify;Password=..." },
  "Engine": {
    "Mode": "Native",
    "ModelId": "yunet-sface",
    "EmbeddingDimension": 128,
    "SupportsLiveness": false,
    "CommercialUseAcknowledged": false,
    "Native": {
      "LibraryPath": "/opt/facedetect/libfacedetect.so",
      "ModelPath": "/models/yunet-sface.gguf",
      "Workers": 4,
      "QueueCapacityPerWorker": 64,
      "QueueTimeoutMs": 250,
      "TempDirectory": "/tmp/faceverify-engine"
    }
  },
  "Security": {
    "Keys": { "1": "<base64 32-byte KEK>" },
    "CurrentKekVersion": 1,
    "ApiKeyPepperBase64": "<base64 >=32 bytes>",
    "AuditHmacBase64": "<base64 >=32 bytes>",
    "AdminKeySha256": "<sha256 of admin key, hex or base64>",
    "ApiKeyCacheSeconds": 60
  }
}
```

Production startup **refuses** to run unless all of the following hold:

- `Storage:Mode=Postgres`
- `Engine:Mode=Native`
- `Security:AdminKeySha256` is set and the plaintext `Security:AdminKey` is empty
- at least one 32-byte KEK exists and `CurrentKekVersion` resolves
- API-key pepper is at least 32 bytes; audit HMAC key is at least 32 bytes
- `Engine:Native:TempDirectory` is set (point it at an encrypted, size-limited tmpfs/emptyDir)
- non-commercial model packs are explicitly acknowledged
- `SupportsLiveness=true` is only used with a `buffalo_l` pack

Generate secrets:

```powershell
# KEK / pepper / audit HMAC (32 bytes each)
[Convert]::ToBase64String([Security.Cryptography.RandomNumberGenerator]::GetBytes(32))

# Admin key + its SHA-256 (hex)
$admin = [Convert]::ToHexString([Security.Cryptography.RandomNumberGenerator]::GetBytes(32)).ToLowerInvariant()
$hash  = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($admin))).ToLowerInvariant()
```

Full operations guide: [`docs/RUNBOOK.md`](docs/RUNBOOK.md).

---

## Security highlights

- **Template protection:** per-tenant AES-256-GCM DEK, wrapped by a versioned KEK; AAD binds
  tenant, external id, engine, and transform version.
- **Cancellable biometrics:** a per-tenant keyed signed permutation preserves cosine similarity
  exactly but makes templates unusable across tenants or after key rotation.
- **API keys:** `fv_<16 hex prefix>_<43 char base64 secret>`; only a prefix and an
  HMAC-SHA256 (server pepper) are stored, compared in constant time. Scopes, expiry, revocation,
  and a bounded TTL cache.
- **Audit:** every admin/lifecycle event plus sampled verification events, HMAC-integrity per
  row, append-only monthly partitions.
- **Input hardening:** byte, pixel, dimension, and magic-byte checks before any engine work;
  Kestrel/form limits; request timeouts; fail-closed decisions.
- **Transport:** TLS at ingress; the API always emits CSP, `nosniff`, `no-store`, and strict
  referrer headers, and emits HSTS when it terminates HTTPS itself. Enable HSTS at the ingress
  when TLS is terminated there.

Details and residual risks: [`docs/SECURITY.md`](docs/SECURITY.md).

---

## Repository layout

```
src/FaceVerify.Core            Domain models, services, verification policy, crypto primitives
src/FaceVerify.Infrastructure  Dapper/PostgreSQL, native/mock engines, security, audit
src/FaceVerify.Api             Minimal API, auth/rate limiting, middleware, metrics
src/FaceVerify.Client          Razor Pages integration client with a typed API HttpClient
tests/FaceVerify.Tests         Unit and service-level tests
tests/FaceVerify.Api.Tests     API contract tests via WebApplicationFactory
tests/FaceVerify.Client.Tests  Client + API in-memory integration tests
tools/FaceVerify.LoadTest      Closed-loop load generator and percentile report
scripts/smoke.ps1              End-to-end development smoke test
scripts/run-client.ps1         Start the web client against a running API
scripts/run-all.ps1            Build + test + run API + smoke + load test (run-all.cmd wrapper)
deploy/                        Docker Compose and Kubernetes manifests
docs/                          Plan, architecture, security, API, client, performance, runbook
```

---

## Documentation

| Document | Contents |
|---|---|
| [`docs/PLAN.md`](docs/PLAN.md) | Original plan, model findings, delivery phases |
| [`docs/ARCHITECTURE.md`](docs/ARCHITECTURE.md) | Full architecture: C4 views, flows, security, data, scaling, deployment |
| [`docs/MEDIUM-ARTICLE.md`](docs/MEDIUM-ARTICLE.md) | Publish-ready Medium article on the design and the “everyone matched” bug |
| [`docs/SECURITY.md`](docs/SECURITY.md) | Threat model, key hierarchy, rotations, residual risk |
| [`docs/API.md`](docs/API.md) | Endpoints, payloads, errors, examples |
| [`docs/CLIENT.md`](docs/CLIENT.md) | Razor Pages client: configuration, pages, security, tests |
| [`docs/PERFORMANCE.md`](docs/PERFORMANCE.md) | Measured results, methodology, capacity and tuning |
| [`docs/RUNBOOK.md`](docs/RUNBOOK.md) | Build, deploy, operate, rotate, troubleshoot |

---

## Explicit non-goals (v1)

- No 1:N identification or watchlists (the schema leaves room for pgvector).
- No raw image, face crop, or embedding export.
- No mobile SDK or production-ready operator portal; the included Razor Pages client is an
  integration sample that must sit behind your own authentication.
- The mock engine is **not** a face recognizer; it exists for deterministic tests and load runs.
