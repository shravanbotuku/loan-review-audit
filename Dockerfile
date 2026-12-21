# Both base images are pinned by digest (multi-arch index: amd64 and arm64), so a build
# today and a build next month use the same bases. Dependabot proposes new digests.

# Build stage: runs on the build machine's own architecture and cross-publishes for the target.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS build
ARG TARGETARCH
WORKDIR /src
COPY src/Audit/ ./
# Docker says "amd64", .NET says "x64".
RUN case "$TARGETARCH" in amd64) ARCH=x64 ;; arm64) ARCH=arm64 ;; *) echo "unsupported $TARGETARCH"; exit 1 ;; esac \
 && dotnet publish Audit.csproj -c Release -a "$ARCH" --self-contained false -o /app

# Run stage: chiseled Ubuntu image, no shell and no package manager.
FROM mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled@sha256:b0d2fb5222beaf8dd6501192a8cafbef42a04fcfcc72602ecd4c4e756aacc2fb
WORKDIR /app
COPY --from=build /app ./
ENV ASPNETCORE_HTTP_PORTS=8080
EXPOSE 8080
# Numeric user, so Kubernetes can check it is not root.
USER 10001
# The app writes nothing to disk, so a read-only root filesystem works.
ENTRYPOINT ["dotnet", "Audit.dll"]
