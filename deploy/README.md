# Deployment assets

| Path | Purpose |
|---|---|
| `docker-compose.yml` | Local integration stack: PostgreSQL + API (Development, mock engine) |
| `k8s/` | Kubernetes manifests for a production-shaped deployment |

---

## 1. Docker Compose (local integration)

```bash
docker compose -f deploy/docker-compose.yml up --build
```

- API: <http://127.0.0.1:5080>
- Postgres: `127.0.0.1:5433`, database/user `faceverify`, password `faceverify_dev_password`
- Admin key: `dev-admin-key-change-me`
- Storage: PostgreSQL (the real schema, repositories, and audit pipeline)
- Engine: **Mock** (deterministic; no model required)

Smoke test:

```powershell
# pwsh (PowerShell 7+) or Windows PowerShell:
pwsh scripts/smoke.ps1 -BaseUrl http://127.0.0.1:5080
powershell -ExecutionPolicy Bypass -File scripts/smoke.ps1 -BaseUrl http://127.0.0.1:5080
```

Verify the database path:

```bash
docker compose -f deploy/docker-compose.yml exec postgres \
  psql -U faceverify -d faceverify \
  -c "select event_type, outcome, count(*) from audit_events group by 1,2;"
```

This stack is **not** a production configuration: it uses plaintext development secrets,
the mock engine, and a development environment. Production rejects all three.

Tear down, including data:

```bash
docker compose -f deploy/docker-compose.yml down -v
```

---

## 2. Kubernetes

The manifests describe a production-shaped deployment but intentionally require you to supply:

1. A PostgreSQL instance (or operator) and its connection string.
2. Real secrets (KEKs, API pepper, audit HMAC, admin key hash, DB credentials).
3. A model volume (`faceverify-models`) containing the GGUF pack.
4. A native-library volume (`faceverify-native`) containing `libfacedetect.so` for your
   architecture and GPU/CPU backend.
5. An ingress controller with TLS and a 21 MiB body limit.

The example ConfigMap targets **`yunet-sface`** (Apache-2.0, 128-d, liveness disabled) so it is
commercial-friendly by default; it sets `Engine__CommercialUseAcknowledged=false`. Set that flag
to `true` only when you have confirmed rights for the selected pack. For passive anti-spoof, use
`buffalo_l` (512-d, `SupportsLiveness=true`) only if you have the required rights; then set
`Engine__CommercialUseAcknowledged=true` and enable the liveness settings.

### Apply in order

Run the schema migration **before** the first rollout. The runtime Deployment uses
`Storage__AutoMigrate=false`, so replicas will pass readiness (`SELECT 1`) but fail queries if
they start against an empty schema. The one-off Job applies the schema under an advisory lock
and exits without serving traffic.

```bash
# 1. Namespace
kubectl apply -f deploy/k8s/namespace.yaml

# 2. Runtime secret (least-privilege app role) and migration secret (DDL role).
#    Do not apply secret.example.yaml or migrate-secret.example.yaml as-is.
kubectl -n faceverify create secret generic faceverify-secrets \
  --from-env-file=.env.production
kubectl -n faceverify create secret generic faceverify-migrate-secrets \
  --from-env-file=.env.migrate

# 3. Model/native volumes must exist before the Deployment schedules.
kubectl -n faceverify apply -f deploy/k8s/pvc.example.yaml
# copy libfacedetect.so and the GGUF pack into the volumes with a one-off pod/job,
# or provision equivalent ReadWriteMany storage in advance.

# 4. Apply the schema and audit partitions with the DDL role.
kubectl apply -f deploy/k8s/migrate-job.example.yaml
kubectl -n faceverify wait --for=condition=complete job/faceverify-migrate --timeout=300s
kubectl -n faceverify logs job/faceverify-migrate

# 5. Runtime manifests and rollout.
kubectl apply -k deploy/k8s/
kubectl -n faceverify rollout status deploy/faceverify-api
```

On upgrades that change the schema, re-run the Job before rolling the Deployment. A completed
Job is immutable: `kubectl -n faceverify delete job faceverify-migrate --ignore-not-found`
before applying an updated manifest (or generate a unique Job name per release).

`secret.example.yaml` and `migrate-secret.example.yaml` document the required keys; using
External Secrets, Sealed Secrets, or your cloud secret manager is strongly preferred. The
migration Job reuses the runtime secret for KEK/pepper/audit validation but overrides
`ConnectionStrings__Postgres` from the DDL secret. It sets `ASPNETCORE_ENVIRONMENT=Development`
with the mock engine only to avoid requiring native model files; it never serves traffic and
does not weaken the runtime Deployment's production guards.

The Deployment references two PVCs by name:

- `faceverify-models` → `/models` (GGUF)
- `faceverify-native` → `/opt/facedetect` (shared library)

Create them with a storage class that supports the access mode you need. For multiple nodes,
`ReadWriteMany` (or a per-node cache DaemonSet) is required; for a single GPU node,
`ReadWriteOnce` is enough. Both are mounted **read-only** into the pod. See
`k8s/pvc.example.yaml`.

### Verify

```bash
kubectl -n faceverify get pods
kubectl -n faceverify port-forward svc/faceverify-api 8080:80
curl -s http://127.0.0.1:8080/health/live
curl -s http://127.0.0.1:8080/health/ready
```

### Important notes

- **Readiness** (`/health/ready`) requires PostgreSQL. **Liveness** (`/health/live`) does not;
  a DB outage must not restart every pod.
- `/metrics` requires `X-Admin-Key`. Configure your Prometheus scrape job (or a ServiceMonitor)
  to send it from a secret; a plain `prometheus.io/scrape` annotation will get `401`.
- The container runs non-root with a read-only root filesystem. Only `/tmp` is writable
  (`emptyDir`, size-limited). Point `Engine__Native__TempDirectory` at that volume.
- The engine temp directory holds transient images. Use an encrypted node filesystem; Kubernetes
  `emptyDir` is node storage, not necessarily encrypted. On cloud providers, enable node disk
  encryption.
- HPA scales on CPU. Native inference and GPU workloads may not correlate with CPU; tune the
  metric or scale on a queue/latency metric before relying on HPA for engine capacity.
- The PDB assumes at least 3 replicas. If you run fewer, adjust `minAvailable`.
- Adjust `resources` to your instance type. `Engine__Native__Workers` should not exceed the
  CPU allocation (or GPU concurrency) reserved for inference.
- Add a NetworkPolicy so only the ingress can reach the API and only the API can reach
  PostgreSQL. This is environment-specific and intentionally not included.
- For GPU nodes, use an NVIDIA runtime class, a GPU device plugin, and a GPU-specific image
  that contains the CUDA runtime libraries required by your `libfacedetect` build.

Full operational procedures: [`../docs/RUNBOOK.md`](../docs/RUNBOOK.md).
