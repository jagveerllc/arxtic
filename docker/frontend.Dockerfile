# syntax=docker/dockerfile:1
#
# Arxtic frontend: the Angular SPA served by unprivileged nginx on port 8080.
#
#   docker build -f docker/frontend.Dockerfile -t arxtic-frontend .
#
# Build from the repository root. The SPA has no build-time configuration; it
# reads GET /api/config at startup. Runtime settings (environment variables):
#
#   API_UPSTREAM     Backend base URL (scheme://host:port). When set, nginx
#                    proxies /api/ to it. Leave empty when an
#                    Ingress or HTTPRoute routes those paths to the backend.
#   COLLAB_UPSTREAM  Collab service base URL. When set, nginx proxies the
#                    /collab WebSocket to it (only that exact path).
#   NGINX_API_MAX_BODY_SIZE
#                    Largest request body for /api/ (nginx size, default 16m).
#   NGINX_HOOKS_MAX_BODY_SIZE
#                    Largest request body for the source hooks under
#                    /api/hooks/ (nginx size, default 16m).
#   NGINX_ARCHIVE_MAX_BODY_SIZE
#                    Largest zip import (POST .../projects/<id>/import; nginx
#                    size, default 101m: Archives:MaxImportBytes and the form).
#   NGINX_COLLAB_MAX_CONNECTIONS_PER_IP
#                    Open /collab WebSockets per client address (default 50).
#   CSP_CONNECT_SRC  Extra sources for the Content-Security-Policy, separated
#   CSP_FRAME_SRC    by spaces (for example the OIDC provider's origin in
#   CSP_SCRIPT_SRC   CSP_CONNECT_SRC).

# The SPA build output is platform independent, so build it natively.
#
# @arxtic/doc-core (the document schema the editor shares with the collab service) is built first. The SPA
# depends on it as file:../../packages/doc-core with install-links=true, so npm installs a packed copy: only its
# package.json and dist/ are needed, at the same relative path (CONTRACTS C1).
FROM --platform=$BUILDPLATFORM node:22-alpine@sha256:83d923b3c7447fd998cbada9d918d67f64efc7375a104f4ce681f0e8cd496400 AS doc-core
WORKDIR /src/packages/doc-core

COPY packages/doc-core/package.json packages/doc-core/package-lock.json ./
RUN --mount=type=cache,target=/root/.npm \
    npm ci --ignore-scripts --no-audit --no-fund

COPY packages/doc-core/tsconfig.json packages/doc-core/tsconfig.build.json ./
COPY packages/doc-core/src ./src
RUN npm run build


FROM --platform=$BUILDPLATFORM node:22-alpine@sha256:83d923b3c7447fd998cbada9d918d67f64efc7375a104f4ce681f0e8cd496400 AS build
COPY --from=doc-core /src/packages/doc-core/package.json /src/packages/doc-core/package.json
COPY --from=doc-core /src/packages/doc-core/dist /src/packages/doc-core/dist
WORKDIR /src/spa/arxtic

COPY spa/arxtic/package.json spa/arxtic/package-lock.json spa/arxtic/.npmrc ./
RUN --mount=type=cache,target=/root/.npm \
    npm ci --ignore-scripts --no-audit --no-fund

COPY spa/arxtic/ ./
RUN npm run build -- --configuration=production


FROM nginxinc/nginx-unprivileged:1.31.7-alpine@sha256:b5047b9b76845eac124358373c6852377c52e4b05834a47647e955dd91cb8f1e AS runtime
# The base image can be weeks old: Alpine's fixes since then are installed here.
USER root
RUN apk upgrade --no-cache
USER 101

# The stock server block is replaced by templates/default.conf.template, which
# the image entrypoint renders into /etc/nginx/conf.d/ at startup.
RUN rm -f /etc/nginx/conf.d/default.conf

ARG VERSION=0.0.0-dev
ARG REVISION=""
LABEL org.opencontainers.image.title="arxtic-frontend" \
      org.opencontainers.image.description="Arxtic web app (Angular SPA served by nginx)" \
      org.opencontainers.image.source="https://github.com/jagveerllc/arxtic" \
      org.opencontainers.image.url="https://github.com/jagveerllc/arxtic" \
      org.opencontainers.image.documentation="https://github.com/jagveerllc/arxtic/tree/main/docs" \
      org.opencontainers.image.licenses="AGPL-3.0-only" \
      org.opencontainers.image.version="${VERSION}" \
      org.opencontainers.image.revision="${REVISION}"

COPY --link --chmod=0755 docker/nginx/templates/ /etc/nginx/templates/
COPY --link --chmod=0755 docker/nginx/snippets/ /etc/nginx/snippets/
COPY --link --chmod=0755 docker/nginx/entrypoint/ /docker-entrypoint.d/
COPY --link --from=build /src/spa/arxtic/dist/arxtic/browser/ /usr/share/nginx/html/
# The licenses of the web app's npm dependencies (NOTICE), which Angular writes next to browser/.
COPY --link --from=build /src/spa/arxtic/dist/arxtic/3rdpartylicenses.txt /usr/share/nginx/html/

# Defaults keep envsubst from leaving literal ${...} in the config when a
# variable is unset. The filter limits substitution to these variables, so
# nginx's own $variables are never touched. NGINX_LOCAL_RESOLVERS is exported
# by the entrypoint from /etc/resolv.conf for the proxies' resolver.
ENV API_UPSTREAM="" \
    COLLAB_UPSTREAM="" \
    NGINX_API_MAX_BODY_SIZE="16m" \
    NGINX_HOOKS_MAX_BODY_SIZE="16m" \
    NGINX_ARCHIVE_MAX_BODY_SIZE="101m" \
    NGINX_COLLAB_MAX_CONNECTIONS_PER_IP="50" \
    CSP_CONNECT_SRC="" \
    CSP_FRAME_SRC="" \
    CSP_IMG_SRC="" \
    CSP_SCRIPT_SRC="" \
    NGINX_ENTRYPOINT_LOCAL_RESOLVERS="1" \
    NGINX_ENVSUBST_FILTER="^(API_UPSTREAM|COLLAB_UPSTREAM|CSP_[A-Z_]+|NGINX_API_MAX_BODY_SIZE|NGINX_HOOKS_MAX_BODY_SIZE|NGINX_ARCHIVE_MAX_BODY_SIZE|NGINX_COLLAB_MAX_CONNECTIONS_PER_IP|NGINX_LOCAL_RESOLVERS)$"

# The base image already runs as the unprivileged nginx user (uid 101).
EXPOSE 8080

HEALTHCHECK --interval=30s --timeout=3s --start-period=5s --retries=3 \
  CMD ["wget", "-q", "-O", "/dev/null", "http://127.0.0.1:8080/health"]
