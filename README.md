# loan-review-audit

> Work in progress. CI builds and pushes an image to ECR from `main`, but nothing has been deployed to a cluster. Nothing here is a measured result.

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
| `GET /readyz` | readiness (with PostgreSQL: the table exists and the database answers; no other service is checked) |
| `GET /metrics` | Prometheus text format |

Events are kept behind the small `IEventStore` interface in [`src/Audit/EventStore.cs`](src/Audit/EventStore.cs), with
two implementations: in memory (the default, lost when the pod restarts) and PostgreSQL
([`src/Audit/PostgresEventStore.cs`](src/Audit/PostgresEventStore.cs)), chosen by whether `DATABASE_HOST` is set.
See [Database](#database).

Logs are one JSON object per line on stdout, with a request id (taken from `X-Request-Id` or
generated, and returned in the same header). Only the method, path, status and duration are logged:
never the body or the query string, so reviewer ids and reasons stay out of the logs.

## Database

**Which store.** `DATABASE_HOST` not set: events stay in memory. Set: events go to PostgreSQL. If the database
cannot be reached, the service keeps retrying (2 s, 4 s, up to 30 s apart) and `/readyz` answers 503; it does not
crash and does not fall back to memory. `/healthz` never looks at the database.

**What it stores.** One table, `audit.audit_events` (schema `audit`, named after the service). The service only
adds rows and reads them. `event_id` is unique and the insert uses `ON CONFLICT DO NOTHING`, so a repeated `eventId`
stores nothing and still answers 200. The service creates the table itself at start-up (`CREATE TABLE IF NOT EXISTS`
inside a transaction that holds a PostgreSQL advisory lock, so several pods starting together take turns). It does
not create the schema: the schema and the `audit` database user are made by the platform. Every SQL value is a
parameter; the pool holds at most 5 connections.

**How it signs in.** With an IAM token, made locally by the AWS SDK for .NET (`RDSAuthTokenGenerator`): a signature, no
call to AWS. The SDK finds its credentials itself (EKS Pod Identity in the cluster). Npgsql asks for the password every
time it opens a new connection, so each new connection gets a fresh token (valid 15 minutes; a connection that is
already open stays open). The token is never logged.

**How it checks the server.** `DATABASE_CA_FILE` is the AWS RDS certificate bundle. The connection uses TLS with full
verification (`SSL Mode=VerifyFull`): the certificate must chain to that file and match `DATABASE_HOST`.

| Variable | Meaning |
|---|---|
| `DATABASE_HOST` | database address; not set = in memory |
| `DATABASE_PORT` | default `5432` |
| `DATABASE_NAME` | database name (`loan_review`) |
| `DATABASE_USER` | PostgreSQL user (`audit`) |
| `DATABASE_CA_FILE` | path of the CA bundle. Required when signing in with a token |
| `AWS_REGION` | region used to sign the token. Required when signing in with a token |
| `DATABASE_PASSWORD` | only for local runs and CI against a plain PostgreSQL. The platform never sets it. With it, no token is made and, without `DATABASE_CA_FILE`, TLS is off |

A missing `DATABASE_CA_FILE` with no password is a start-up error, so a real deployment cannot lose certificate checks by accident.

## Run locally

Needs the .NET 10 SDK. Without a database, `dotnet test` runs the in-memory tests and skips the PostgreSQL ones.

```bash
dotnet test tests/Audit.Tests
dotnet run --project src/Audit --urls http://localhost:8080
```

With PostgreSQL (needs Docker). Start a throw-away PostgreSQL 18 on a free port with a password you make up for this run
(the image below is the one CI uses, pinned by digest, 18.7):

```bash
export DATABASE_PASSWORD=$(head -c 16 /dev/urandom | od -An -tx1 | tr -d ' \n')
docker run -d --name audit-pg -e POSTGRES_PASSWORD="$DATABASE_PASSWORD" -e POSTGRES_DB=loan_review -p 127.0.0.1::5432 postgres:18@sha256:5bf055c7e002b432aea71501b03b09c53097f68e4456a87529efb48637fae579
export DATABASE_HOST=127.0.0.1 DATABASE_PORT=$(docker port audit-pg 5432/tcp | head -1 | sed 's/.*://') DATABASE_NAME=loan_review DATABASE_USER=postgres
```

```bash
dotnet test tests/Audit.Tests
```

The tests create the schema `audit` first (the platform does that in a real deployment). The same variables make the
service itself use the database: `dotnet run --project src/Audit --urls http://localhost:8080`. Remove the database with
`docker rm -f audit-pg`. The test that checks TLS with full verification runs only when `DATABASE_CA_FILE` points at the CA of
a server that uses TLS (`DATABASE_HOST` must then match that server's certificate); it is skipped otherwise, and CI does not run it.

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
works with a read-only root filesystem. The Dockerfile is built for both platforms by the workflow below.

## Deploy

This repo holds code only. The values for the `charts/app` chart in `eks-platform-gitops` live in the `loan-review-deploy` repo, folder `audit/`. The image digest there is set by hand in a reviewed pull request; CI does not write it.

## Build and release

The workflow is [.github/workflows/ci.yml](.github/workflows/ci.yml); the shared checks are in [scripts/check.sh](scripts/check.sh) (needs Docker with buildx: `bash scripts/check.sh`).

- **Pull request** (job `ci`): tests (`dotnet test`, run inside the .NET SDK image that the Dockerfile pins, against a throw-away PostgreSQL 18 container that `scripts/check.sh` starts, pinned by digest, with a random password that exists only in that run, so the PostgreSQL tests run too), then the image is built for `linux/amd64` and `linux/arm64` and each is scanned with Trivy; any HIGH or CRITICAL finding that has a fix available fails the job (findings with no fix yet are ignored). Nothing is pushed and the job never logs in to AWS.
- **Main** (job `release`, on push or a manual run): the same checks, then a login to AWS with GitHub OIDC (no stored keys), and a push of one multi-platform image to the ECR repository `loan-review-audit` in us-east-1. If the tag already exists in ECR the job stops without pushing. The job summary shows the digest of the pushed image index.
- **Tag**: `git-<full commit sha>`, one per commit and nothing else (no `latest`). Tags are immutable in ECR.
- **Not done yet**: image signing, an SBOM, and writing the digest into the deploy repository. The workflow has run on `main` and pushed an image to ECR; nothing has been deployed to a cluster.

## Known limits

- Service-to-service authentication relies on network policy only.
- Without `DATABASE_HOST` events are in memory and unbounded; a restart loses them.
- The table is append-only because the service has no update or delete code, not because the database forbids it: the `audit` user owns the table and could change it.
- Not yet proven: sign-in with a real IAM token, certificate checks against RDS, Pod Identity credentials, and several pods starting against RDS. Tests so far used a local PostgreSQL container.
- A repeated `eventId` is not compared with the stored event: the first one wins.
- Malformed JSON gets the framework's default 400 body, not the `{"error": ...}` shape.
