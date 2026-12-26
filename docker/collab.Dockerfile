# syntax=docker/dockerfile:1
#
# Arxtic collab service: real-time document editing (Hocuspocus) on port 8080, and the internal API the backend
# and worker call on port 8081. Node 22.
#
#   docker build -f docker/collab.Dockerfile -t arxtic-collab .
#
# Build from the repository root. Settings are environment variables (docs/configuration.md): the database
# (ConnectionStrings__Database, or the Database__* parts), Collab__InternalSecret and Collab__TokenSecret
# (the same values the backend has), and the optional Collab__* tuning.

# doc-core is built once; collab installs a packed copy of it (install-links=true, CONTRACTS C1), so its peers
# resolve to collab's own yjs, ProseMirror and Tiptap. No dependency builds native code, so these stages run on
# the build platform and their output is used as is on every target platform.
FROM --platform=$BUILDPLATFORM node:22-alpine@sha256:83d923b3c7447fd998cbada9d918d67f64efc7375a104f4ce681f0e8cd496400 AS doc-core
WORKDIR /src/packages/doc-core
COPY packages/doc-core/package.json packages/doc-core/package-lock.json ./
RUN --mount=type=cache,target=/root/.npm \
    npm ci --ignore-scripts --no-audit --no-fund
COPY packages/doc-core/tsconfig.json packages/doc-core/tsconfig.build.json ./
COPY packages/doc-core/src ./src
RUN npm run build


FROM --platform=$BUILDPLATFORM node:22-alpine@sha256:83d923b3c7447fd998cbada9d918d67f64efc7375a104f4ce681f0e8cd496400 AS build
# Only package.json and dist/: what collab's npm ci packs.
COPY --from=doc-core /src/packages/doc-core/package.json /src/packages/doc-core/package.json
COPY --from=doc-core /src/packages/doc-core/dist /src/packages/doc-core/dist
WORKDIR /src/collab
COPY collab/package.json collab/package-lock.json collab/.npmrc ./
RUN --mount=type=cache,target=/root/.npm \
    npm ci --ignore-scripts --no-audit --no-fund
COPY collab/tsconfig.json collab/tsconfig.build.json ./
COPY collab/src ./src
RUN npm run build && npm prune --omit=dev --no-audit --no-fund
# The service reports package.json's version (logs, telemetry's service.version): stamp the image's.
ARG VERSION=0.0.0-dev
RUN npm pkg set version="$VERSION"


FROM node:22-alpine@sha256:83d923b3c7447fd998cbada9d918d67f64efc7375a104f4ce681f0e8cd496400 AS runtime
# The base image can be weeks old: Alpine's fixes since then are installed here.
RUN apk upgrade --no-cache

ARG VERSION=0.0.0-dev
ARG REVISION=""
LABEL org.opencontainers.image.title="arxtic-collab" \
      org.opencontainers.image.description="Arxtic collab service (real-time document editing)" \
      org.opencontainers.image.source="https://github.com/jagveerllc/arxtic" \
      org.opencontainers.image.url="https://github.com/jagveerllc/arxtic" \
      org.opencontainers.image.documentation="https://github.com/jagveerllc/arxtic/tree/main/docs" \
      org.opencontainers.image.licenses="AGPL-3.0-only" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${REVISION}"

# The main thread's heap; each conversion thread has its own 256 MB (the memory limit must cover both).
ENV NODE_ENV=production \
    NODE_OPTIONS=--max-old-space-size=512 \
    Collab__Port=8080 \
    Collab__InternalPort=8081

WORKDIR /app
COPY --link --from=build /src/collab/package.json ./
COPY --link --from=build /src/collab/node_modules ./node_modules
COPY --link --from=build /src/collab/dist ./dist

# The base image's unprivileged `node` user, numerically, so Kubernetes can check runAsNonRoot.
USER 1000:1000
# 8080: /collab WebSockets and health checks. 8081: the internal API, for the API and the worker only.
EXPOSE 8080 8081

HEALTHCHECK --interval=30s --timeout=3s --start-period=10s --retries=3 \
  CMD ["wget", "-q", "-O", "/dev/null", "http://127.0.0.1:8080/health/live"]

# Node handles SIGTERM itself: connections close, pending documents are stored, then it exits.
CMD ["node", "dist/main.js"]
