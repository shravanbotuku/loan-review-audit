#!/usr/bin/env bash
# The checks shared by pull requests and main: tests (unit tests, and the PostgreSQL store tests against
# a real PostgreSQL 18 started here), then build both images (amd64 and arm64) and scan each one with
# Trivy. Needs docker with buildx.
# It never logs in to AWS and never pushes. Run it with: bash scripts/check.sh
set -euo pipefail

# Trivy runs from a container pinned by digest, so no extra GitHub Action is needed.
# Dependabot does not see this line: update the version and digest by hand.
TRIVY_IMAGE="ghcr.io/aquasecurity/trivy:0.77.0@sha256:6c905f47039ccead7e05e9c452b9a880e02d5a410d7eb6b70fa71fd9f7f54a36"
# PostgreSQL 18 for the store tests, pinned by digest (the index, so amd64 and arm64 both work). This is
# 18.7; to update, look up the digest of a newer postgres:18 and change both here. Dependabot does not see this line.
POSTGRES_IMAGE="postgres:18@sha256:5bf055c7e002b432aea71501b03b09c53097f68e4456a87529efb48637fae579"
BUILDER="ci-builder"
IMAGE="loan-review-audit"

cd "$(dirname "$0")/.."

# 1. Tests, inside the same .NET SDK image the Dockerfile builds with (the runner's SDK may differ).
# Taking the name from the Dockerfile keeps one pin, which Dependabot keeps current.
sdk_image=$(grep -m1 -o 'mcr.microsoft.com/dotnet/sdk:[^ ]*@sha256:[0-9a-f]*' Dockerfile)
echo "Tests with ${sdk_image%%@*}"
work=$(mktemp -d)

# A throw-away PostgreSQL on its own docker network, with a random password that exists only in this run.
# The test container joins the same network, so it reaches the database by its name (no published port).
run_id="audit-check-$$"
DATABASE_PASSWORD=$(head -c 16 /dev/urandom | od -An -tx1 | tr -d ' \n')
export DATABASE_PASSWORD
cleanup() {
  # Remove only what this script created.
  docker rm -f "$run_id-db" > /dev/null 2>&1 || true
  docker network rm "$run_id" > /dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT
docker network create "$run_id" > /dev/null
docker run -d --name "$run_id-db" --network "$run_id" \
  -e POSTGRES_PASSWORD="$DATABASE_PASSWORD" -e POSTGRES_DB=loan_review "$POSTGRES_IMAGE" > /dev/null
# Over TCP (127.0.0.1), because while the image sets itself up its temporary server only listens on a socket.
for _ in $(seq 60); do
  docker exec "$run_id-db" pg_isready -h 127.0.0.1 -U postgres -d loan_review -q && break
  sleep 1
done
docker exec "$run_id-db" pg_isready -h 127.0.0.1 -U postgres -d loan_review -q
# dotnet writes bin/ and obj/, so it works on a throw-away copy of the sources (without any
# old bin/obj) and never dirties the checkout or the Docker build context.
tar -c --exclude=bin --exclude=obj src tests | tar -x -C "$work"
# Run as the current user so the files in the copy can be deleted afterwards; HOME and
# DOTNET_CLI_HOME point at the copy because the user has no home directory in the container.
docker run --rm --user "$(id -u):$(id -g)" -v "$work:/work" -w /work \
  -e HOME=/work/.home -e DOTNET_CLI_HOME=/work/.home \
  -e DOTNET_NOLOGO=1 -e DOTNET_CLI_TELEMETRY_OPTOUT=1 \
  --network "$run_id" -e DATABASE_HOST="$run_id-db" -e DATABASE_NAME=loan_review \
  -e DATABASE_USER=postgres -e DATABASE_PASSWORD \
  "$sdk_image" dotnet test tests/Audit.Tests

# 2. A builder that can make multi-platform images and keeps its layer cache,
# so the push build later in the workflow reuses what is built here.
docker buildx inspect "$BUILDER" > /dev/null 2>&1 || docker buildx create --name "$BUILDER" --driver docker-container > /dev/null

# 3. Build each platform into the local docker, save it as a file and scan it.
# The scan fails the script on any HIGH or CRITICAL finding that has a fix available.
# --ignore-unfixed skips findings with no fixed version yet (nothing here can fix those); they stay visible in a plain Trivy run.
mkdir -p scan
for arch in amd64 arm64; do
  echo "Build and scan linux/$arch"
  docker buildx build --builder "$BUILDER" --platform "linux/$arch" \
    --provenance=false --sbom=false --load -t "$IMAGE:scan-$arch" .
  docker save -o "scan/$arch.tar" "$IMAGE:scan-$arch"
  docker run --rm -v "$PWD/scan:/scan:ro" "$TRIVY_IMAGE" image \
    --input "/scan/$arch.tar" --severity HIGH,CRITICAL --ignore-unfixed --exit-code 1 --no-progress
done
