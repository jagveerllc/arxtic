# syntax=docker/dockerfile:1
#
# Arxtic backend: ASP.NET Core API and background worker in one image.
#
#   docker build -f docker/backend.Dockerfile -t arxtic-backend .
#
# Build from the repository root. The process role is chosen at runtime with
# App__Role=api (default) or App__Role=worker. The container listens on 8080.


# Use the same locked portable framework-dependent build for every runtime image.
# The target runtime selects the appropriate native assets.
FROM --platform=$BUILDPLATFORM mcr.microsoft.com/dotnet/sdk:10.0@sha256:75e4e163eab3277548a21815b44d3ac4aef3ecfd86150ab7543ba9074555dc2e AS build
WORKDIR /src

# Restore in its own layer, so it is reused until a project file changes.
# The wildcards make solution-level files optional.
COPY backend/*.sln backend/*.props backend/*.targets backend/global.jso[n] ./
COPY backend/NuGet.Config ./
COPY backend/vendor/ vendor/
COPY backend/Arxtic.Domain/*.csproj backend/Arxtic.Domain/packages.lock.json Arxtic.Domain/
COPY backend/Arxtic.Application/*.csproj backend/Arxtic.Application/packages.lock.json Arxtic.Application/
COPY backend/Arxtic.Infrastructure/*.csproj backend/Arxtic.Infrastructure/packages.lock.json Arxtic.Infrastructure/
COPY backend/Arxtic.Api/*.csproj backend/Arxtic.Api/packages.lock.json Arxtic.Api/
RUN dotnet restore Arxtic.Api/Arxtic.Api.csproj --locked-mode

COPY backend/ ./
# The built-in document templates, embedded in Arxtic.Application (../../templates from its project).
COPY templates/ /templates/
# Declared here, not earlier: every RUN after an ARG depends on its value, so
# a new version would otherwise invalidate the cached restore.
ARG VERSION=0.0.0-dev
RUN dotnet publish Arxtic.Api/Arxtic.Api.csproj \
      --configuration Release \
      --self-contained false \
      --no-restore \
      --output /app \
      -p:UseAppHost=false \
      -p:Version="$VERSION" \
      -p:InformationalVersion="$VERSION" \
      -p:IncludeSourceRevisionInInformationalVersion=false


FROM mcr.microsoft.com/dotnet/aspnet:10.0@sha256:48d998547a4ababd526e52f9d11420393ca8671648025978813ec7f46feae8b4 AS runtime

ARG VERSION=0.0.0-dev
ARG REVISION=""
LABEL org.opencontainers.image.title="arxtic-backend" \
      org.opencontainers.image.description="Arxtic API and background worker" \
      org.opencontainers.image.source="https://github.com/jagveerllc/arxtic" \
      org.opencontainers.image.url="https://github.com/jagveerllc/arxtic" \
      org.opencontainers.image.documentation="https://github.com/jagveerllc/arxtic/tree/main/docs" \
      org.opencontainers.image.licenses="AGPL-3.0-only" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${REVISION}"

WORKDIR /app
COPY --from=build --link /app ./

# ASPNETCORE_HTTP_PORTS=8080 comes from the base image. Optional settings are
# read from /app/config/appsettings.extra.json (the Helm chart mounts it).
ENV App__Role=api

# Non-root user provided by the base image (uid 1654).
USER $APP_UID
EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=5s --start-period=60s --start-interval=2s --retries=3 \
  CMD ["dotnet", "Arxtic.Api.dll", "--healthcheck"]

ENTRYPOINT ["dotnet", "Arxtic.Api.dll"]
