# loan-review-audit

> Work in progress. Nothing here is a measured result.

Audit trail of the synthetic loan-review application (.NET, ASP.NET Core): who approved or rejected
what. Part of a synthetic lending example on a multi-team EKS platform. Related repos:
`eks-platform-infra` (cloud and cluster) and `eks-platform-gitops` (platform services, policies,
tenancy). All data is synthetic.

## What it does

`POST /v1/events` records one event: who (a reviewer id or `system`), action (`submitted`, `scored`,
`approved` or `rejected`), the application id, the time and an optional reason. `GET /v1/events?applicationId=`
returns the events of one application, so the trail can be checked.

The trail is append-only: there is no update and no delete endpoint. The caller chooses an `eventId`
for each event; sending the same one again (a retry) stores nothing new and answers 200 instead of 201.

Only the loan-review `api` service calls it, inside the cluster, at
`http://audit.loan-review.svc.cluster.local`. It has no ingress and calls no other service. The
contract is in [`openapi.yaml`](openapi.yaml).

| Endpoint | Purpose |
|---|---|
| `POST /v1/events` | record one event |
| `GET /v1/events?applicationId=` | events of one application |
| `GET /healthz` | liveness |
| `GET /readyz` | readiness (does not depend on other services) |
| `GET /metrics` | Prometheus text format |

Phase 1 keeps events in memory behind the small `IEventStore` interface in
[`src/Audit/EventStore.cs`](src/Audit/EventStore.cs), so they are lost when the pod restarts.
Phase 2 swaps in a PostgreSQL `audit_events` table.

Logs are one JSON object per line on stdout, with a request id (taken from `X-Request-Id` or
generated, and returned in the same header). Only the method, path, status and duration are logged:
never the body or the query string, so reviewer ids and reasons stay out of the logs.

## Run locally

Needs the .NET 10 SDK.

```bash
dotnet test tests/Audit.Tests
dotnet run --project src/Audit --urls http://localhost:8080
```

```bash
curl -s -X POST http://localhost:8080/v1/events \
  -H 'Content-Type: application/json' \
  -d '{"eventId":"33333333-3333-3333-3333-333333333333","who":"reviewer-1","action":"approved","applicationId":"11111111-1111-1111-1111-111111111111","at":"2026-01-01T10:00:00Z","reason":"synthetic example"}'

curl -s 'http://localhost:8080/v1/events?applicationId=11111111-1111-1111-1111-111111111111'
```

## Container

```bash
docker build -t audit .
docker run --rm -p 8080:8080 --read-only --user 10001 audit
```

The base images are pinned by digest. The image runs as numeric user 10001, listens on 8080 and
works with a read-only root filesystem. The Dockerfile is built for both platforms by the workflow below; it has not been built on the machine used so far (Docker is not installed there).

## Deploy

This repo holds code only. The values for the `charts/app` chart in `eks-platform-gitops` live in the `loan-review-deploy` repo, folder `audit/`. The image digest is written there by the release pipeline (phase 2).

## Build and release

The workflow is [.github/workflows/ci.yml](.github/workflows/ci.yml); the shared checks are in [scripts/check.sh](scripts/check.sh) (needs Docker with buildx: `bash scripts/check.sh`).

- **Pull request** (job `ci`): unit tests (`dotnet test`, run inside the .NET SDK image that the Dockerfile pins), then the image is built for `linux/amd64` and `linux/arm64` and each is scanned with Trivy; any HIGH or CRITICAL finding that has a fix available fails the job (findings with no fix yet are ignored). Nothing is pushed and the job never logs in to AWS.
- **Main** (job `release`, on push or a manual run): the same checks, then a login to AWS with GitHub OIDC (no stored keys), and a push of one multi-platform image to the ECR repository `loan-review-audit` in us-east-1. If the tag already exists in ECR the job stops without pushing. The job summary shows the digest of the pushed image index.
- **Tag**: `git-<full commit sha>`, one per commit and nothing else (no `latest`). Tags are immutable in ECR.
- **Not done yet**: image signing, an SBOM, and writing the digest into the deploy repository. The workflow is new and has not run yet.

## Known limits

- Service-to-service authentication relies on network policy only (phase 1).
- Events are in memory and unbounded in phase 1; a restart loses them.
- A repeated `eventId` is not compared with the stored event: the first one wins.
- Malformed JSON gets the framework's default 400 body, not the `{"error": ...}` shape.
