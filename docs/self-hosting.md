---
title: Self-hosting Arxtic
description: "Run Arxtic on Kubernetes next to Accounts: what it needs, secrets, routing, connectors, backups and upgrades."
---

Arxtic runs next to **Accounts**, which holds people, teams, plans and usage, and doesn't start without it. This page
covers the Helm chart and what surrounds it. The settings are in [Shared settings](shared-settings.md) (Accounts, the
instance's name and look, proxies) and [configuration.md](configuration.md) (everything else).

## What runs

| Component | Image | Notes |
|---|---|---|
| API | `arxtic-backend` | Port 8080, `/health/live` and `/health/ready` |
| Worker | same image, `App__Role=worker` | Source checks, live section runs, embedding and the sweeps |
| Frontend | `arxtic-frontend` | nginx with the web app and public pages, port 8080 |
| Collab | `arxtic-collab` | Document editing over WebSockets on `/collab` (port 8080), and an internal API (port 8081). Always one replica |
| PostgreSQL | your own, or the chart's `postgres:17-alpine` | Holds everything, uploaded files too unless you use [an object store](configuration.md#file-storage) |

Run all components at the same version. If you have access to the published images, you can use them directly.
To build your own, run the following from the repository root. The Dockerfiles install their dependencies.
Replace the example registry and `X.Y.Z` with a registry your cluster can read and the version you are building.

```bash
(
  set -e
  prefix=registry.example.com/team/images
  version=X.Y.Z
  for component in backend frontend collab
  do
    image="$prefix/arxtic-$component:$version"
    docker build -f "docker/$component.Dockerfile" --build-arg VERSION="$version" -t "$image" .
    docker push "$image"
  done
)
```

## Prepare Accounts

Accounts can set this up from [one file](shared-settings.md#one-file-for-the-whole-installation) that describes the whole
installation. It also writes the Helm values below, or a Compose file for a single server. Without that file, add Arxtic to its
catalog, with [what each plan includes](workspaces.md#arxtics-keys), and create the clients `arxtic` and `arxtic-service`,
[as for every app](shared-settings.md#prepare-accounts).

A second Arxtic next to the same Accounts has a name of its own in `Instance:Id`, which takes the place of `arxtic` in
both client names. People are known by their subject at `config.accounts.issuer`, so keep that issuer for good. The web app stores
its session in the browser's `localStorage`; the strict Content-Security-Policy (`script-src 'self'`) protects it, so add origins to
`frontend.csp.scriptSrc` sparingly.

## Install with Helm

Kubernetes 1.27 or later and Helm 3.8 or later. A values file for a real installation:

```yaml
global:
  imageRegistry: registry.example.com
image:
  repositoryPrefix: team/images
  tag: X.Y.Z

config:
  publicUrl: https://arxtic.example.com        # the address people open; links, hooks and sign-ins use it
  accounts:
    url: https://account.example.com             # the account center
    apiUrl: http://accounts-api.accounts:8080    # its service API, as the server reaches it
    issuer: https://id.example.com/realms/example
  ai:
    provider: gemini

secrets:
  existingSecret: arxtic-secrets

postgresql:
  enabled: false
externalDatabase:
  host: postgres.example.internal
  name: arxtic
  username: arxtic
  sslMode: Require

ingress:
  enabled: true
  className: nginx
  annotations:
    nginx.ingress.kubernetes.io/proxy-body-size: 101m
    nginx.ingress.kubernetes.io/proxy-read-timeout: "3600"
    nginx.ingress.kubernetes.io/proxy-send-timeout: "3600"
    nginx.ingress.kubernetes.io/proxy-buffering: "off"
  hosts: [arxtic.example.com]
  tls:
    - secretName: arxtic-tls
      hosts: [arxtic.example.com]

backend:
  replicaCount: 2
frontend:
  replicaCount: 2
podDisruptionBudget:
  enabled: true
networkPolicy:
  enabled: true
```

Save the edited values as `my-values.yaml`. Use the same registry, repository prefix and tag as the images above.
The chart in this checkout has a placeholder `appVersion`, so set `image.tag` explicitly.
Before installing, create the namespace if needed (`kubectl create namespace arxtic`), prepare the external
database and [create the Secret](#secrets) in that namespace. The migration Job needs the password at install time.

```bash
helm install arxtic ./charts/arxtic --namespace arxtic --wait --values my-values.yaml
helm test arxtic --namespace arxtic
```

To scale by load, set `replicaCount: null` and add a HorizontalPodAutoscaler of your own under `extraObjects`. Scale the
worker on its queue (`arxtic.job.queue.oldest_wait`) rather than on CPU. On Kubernetes 1.30 or later a stopping pod keeps answering for `shutdownDelaySeconds` (60)
while the load balancer drains it: raise it, and `terminationGracePeriodSeconds`, if yours takes longer.

**The database.** PostgreSQL 16 or later (17 recommended) with a user that owns the database. Without
`externalDatabase.existingSecret`, the password is `database-password` in the main Secret. The bundled PostgreSQL
(`postgresql.enabled`, the default) is one pod with a volume, no replication and no backups: for a trial.

## Secrets

```bash
kubectl -n arxtic create secret generic arxtic-secrets \
  --from-literal=database-password='...' \
  --from-literal=accounts-client-secret='...' \
  --from-literal=collab-internal-secret="$(openssl rand -hex 32)" \
  --from-literal=collab-token-secret="$(openssl rand -hex 32)" \
  --from-literal=signing-secret="$(openssl rand -hex 32)" \
  --from-literal=ai-api-key='...'
```

The [full key list](configuration.md#helm-secret-keys) has the connectors' keys too. A key your settings need must be
there, or the pods stay in `CreateContainerConfigError`. The migration Job runs before the release's other resources,
so create the Secret (or its `ExternalSecret`) first. Without `existingSecret` the chart generates the two collab
secrets, the signing secret and the bundled database's password on the first install and reads them back later; tools
that render without cluster access (Argo CD, `helm template`) can't do that, so set them there.

The collab secrets protect nothing stored: change both and restart the API, the worker and the collab service together.
`signing-secret` is different:

### Changing the signing secret

Connected accounts' tokens, hook secrets, inbound addresses, channels' URLs and document links are stored encrypted with
`signing-secret`. Keep it with your backups: without it all of these have to be connected or made again. To change it:

1. Put the current value in `secrets.previousSigningSecrets` (at most 3; with `existingSecret`, the keys
   `previous-signing-secret-0` to `-2`).
2. Set the new `signing-secret` and roll out the API and the worker.
3. Keep the previous value for as long as anything made with it is in use: nothing is encrypted again. To retire a value
   that someone else may know, connect the accounts and make the hooks, addresses, channels and links again, then remove it.

## Routing

The web app asks search engines to leave its pages out of results with `noindex, follow`.
[Public pages](sharing.md) also request `nofollow`. Anyone with a public link can still open it.

The chart's Ingress (`ingress.enabled`) or HTTPRoute (`httpRoute.enabled`) sends `/api`, exactly `/mcp` and the prefix
`/.well-known/oauth-protected-resource` to the API, exactly `/collab` to the collab service, and the rest to the
frontend. Nothing may route to the collab service's port 8081. Whatever is in front has to allow:

- request bodies of 16 MiB for regular uploads. For zip imports, allow a little more than
  `Archives:MaxImportBytes` for the multipart form. The default 100 MiB zip needs a 101 MiB proxy limit.
  When the frontend proxies requests, adjust `frontend.archiveMaxBodySize` too.
- unbuffered, long responses on `/api/jobs/{id}/stream`, `/api/workspaces/{slug}/assistant/runs/{runId}/stream` and `/mcp`
- WebSockets on `/collab` that stay open for an hour. On GKE's Gateway that is a `GCPBackendPolicy` with
  `timeoutSec: 3600` for the collab Service, which `extraObjects` can create;
- request headers of 32 KB: access tokens with the `workspaces` claim reach about 13 KB (ingress-nginx:
  `large-client-header-buffers: "4 32k"`).

Health endpoints aren't routed; a load balancer's health check targets the Services directly. With
`networkPolicy.enabled`, limit `networkPolicy.ingressFrom` to your ingress controller, and add a
`networkPolicy.extraEgress` rule when Accounts runs in the same cluster.

### Behind a load balancer

The API trusts `X-Forwarded-For` and `X-Forwarded-Proto` only from `config.forwardedHeaders.knownNetworks` (loopback by
default). Unless you list your proxies there, every anonymous client shares one rate limit. Count one `forwardLimit`
for each proxy. Google Cloud's external Application Load Balancer adds two entries, so trust its front ends and its
forwarding rule's address:

```yaml
config:
  forwardedHeaders:
    knownNetworks: [35.191.0.0/16, 130.211.0.0/22, 203.0.113.10/32]   # last: your forwarding rule's IP
    forwardLimit: 2
```

List only addresses that clients can't use themselves.

### Public pages behind a proxy

A public page (`/p/<token>`) is readable by anyone with its address. Pass the API's and the frontend's headers through
(`X-Robots-Tag`, `Referrer-Policy`, `Cache-Control: no-cache`) and cache neither: revalidation is what makes
unpublishing take effect at once. The API allows `Public:RequestsPerMinutePerIp` (120) requests a minute per address.
Public pages, share links and hooks carry their secret in the address (`/p/`, `/l/`, `/api/public/`, `/api/links/`,
`/api/hooks/`): keep those paths out of your proxy's access log.

## The collab service

It holds open documents in memory, stores them in PostgreSQL 2 seconds after edits stop (at least every 10 seconds
while they go on), and needs no volume. The chart runs exactly one replica and replaces it on an upgrade: the old pod
stores every open document first, and editors reconnect by themselves. It needs 1344 MiB by default
(`collab.resources`, `collab.settings.conversionThreads`). Keep the hosts' clocks on NTP: revoking access compares times.

A mismatched `collab-internal-secret` shows as 502 `collab-unavailable` when a document opens; a mismatched
`collab-token-secret` as an editor that never connects, with "connection refused" in the collab service's log. Its
settings and limits are in [configuration.md](configuration.md#collab-service).

## AI and retrieval

| Provider | Values | Secret |
|---|---|---|
| Gemini API | `config.ai.provider: gemini` | `ai-api-key` |
| Anthropic | `config.ai.provider: anthropic`, `config.ai.model` | `ai-api-key` |
| OpenAI-compatible | `config.ai.provider: openai`, `config.ai.baseUrl`, `config.ai.model`; the server must support strict `json_schema` output | `ai-api-key` if it needs one |
| Vertex AI | `config.ai.provider: vertex`, `config.ai.projectId`, `config.ai.location` | none: workload identity through `serviceAccount.annotations` |

Without a provider, Arxtic is a collaborative editor with sources, Watch sections and Add new items in its built-in
format. The default model, `gemini-3.5-flash-lite`, is the one the [patch eval](../eval/README.md) chose; run the eval
before you use another. The API and the worker both call the provider, so in-cluster model servers need a
`networkPolicy.extraEgress` rule.

Retrieval lets a run or the assistant read the passages of a long source that matter, and search find documents by what
they mean: set `config.retrieval.enabled` and
`config.retrieval.model` (an embedding model).

## Connectors and hooks

Web pages, feeds, APIs, public GitHub repositories, and GitHub, Notion, Confluence, Slack, Jira and Linear with a pasted token work
as installed. What each connector reads is in [connectors.md](connectors.md); this is what the server adds.

### Hooks: a public URL and the proxy

`config.sources.hooks.enabled: true` lets a source be checked the moment it changes. Senders post to
`https://arxtic.example.com/api/hooks/…`, so `config.publicUrl` must be the address they reach. The GitHub App's webhook
and inbound email have their own switches. The API limits hooks per client address
(`Sources:Hooks:RequestsPerMinutePerIp`, 120 a minute for each kind of hook), so
[list your proxies](#behind-a-load-balancer), and raise it if one mail provider or GitHub sends you more.

### The GitHub App

With the App, people install it on chosen repositories instead of pasting tokens, and pushes arrive at once. Create it
under GitHub's Developer settings:

- **Callback URL** and **Setup URL**: `https://arxtic.example.com/api/connectors/github/setup`, with **Request user
  authorization (OAuth) during installation** on: that is how Arxtic checks that an installation is the person's own.
- **Webhook**: `https://arxtic.example.com/api/hooks/github` with a secret (`openssl rand -hex 32`).
- **Permissions**: *Contents* and *Metadata*, read-only. **Events**: *Push* and *Release*.

Set `config.github.app.appId`, `slug` and `clientId`, and the keys `github-app-client-secret`,
`github-app-private-key` and `github-app-webhook-secret`: all six, or none.

### Google Drive

Enable the Google Drive, Google Sheets and Google Picker APIs, configure the consent screen with the one scope
`https://www.googleapis.com/auth/drive.file`, and create a **Web application** client with the redirect URI
`https://arxtic.example.com/api/connectors/google/callback`. Set `config.sources.google.clientId` and
`google-client-secret`. People choose each file in Google's picker, and Arxtic can read no other, so the scope isn't a
sensitive or restricted one. While the consent screen is in *Testing*, connections expire after 7 days: publish the app.

### The Slack app

People can paste a bot token without any server setup. For events and **Add to Slack**, create one internal app in your
Slack workspace with the bot scopes `channels:history`, `channels:read`, `groups:history`, `groups:read` and
`users:read`:

- **Events**: Request URL `https://arxtic.example.com/api/hooks/slack`, bot events `message.channels` and
  `message.groups`, the app's signing secret in `slack-signing-secret`, and hooks on.
- **Add to Slack**: redirect URL `https://arxtic.example.com/api/connectors/slack/callback`,
  `config.sources.slack.clientId` and `slack-client-secret`.

### Notion and Linear OAuth

Optional, in place of a pasted token. Create a public Notion integration or a Linear OAuth application with the redirect
URI `https://arxtic.example.com/api/connectors/notion/callback` or `…/linear/callback`, and set
`config.sources.notion.clientId` with `notion-client-secret`, or `config.sources.linear.clientId` with
`linear-client-secret`.

### Inbound email

Email sources read mail sent to addresses of their own. Your mail provider receives it and posts each message to
`https://arxtic.example.com/api/hooks/email`:

```yaml
config:
  sources:
    inboundEmail:
      format: mailgun                         # postmark, mailgun, ses or mime
      addressTemplate: "{token}@in.example.org"
```

`{token}` stands for each source's own 20 characters: use a subdomain whose MX records point at the provider, or
plus-addressing on one mailbox (`arxtic+{token}@example.org`).

| Format | At the provider |
|---|---|
| `postmark` | An inbound stream whose webhook is `https://postmark:<secret>@arxtic.example.com/api/hooks/email`; the secret is `inbound-email-secret` |
| `mailgun` | A route on the domain with `forward("https://arxtic.example.com/api/hooks/email")` and `stop()`; the HTTP webhook signing key in `inbound-email-mailgun-signing-key` |
| `ses` | A receipt rule with an **SNS** action, and a topic subscription to the URL over HTTPS without raw delivery (Arxtic confirms it); the topic's ARN in `config.sources.inboundEmail.snsTopicArn`. Messages up to 150 KB |
| `mime` | Any mail server that can run a command: post the raw message as `message/rfc822` with `Authorization: Bearer <inbound-email-secret>` |

Every accepted delivery is an empty 200, whether it was stored or dropped, so nobody learns which addresses exist.

### Reaching internal hosts

Connectors never reach private addresses. List an internal Jira or GitHub Enterprise Server in
`config.outbound.allowedHosts` (exact host names, without a port). Anyone who can add a source can then
read what that host serves. With `networkPolicy.enabled`, it needs an egress rule too.

## Backups

Back up PostgreSQL, and right after it the bucket when `config.storage.provider` is `s3` or `gcs`. One database dump is
consistent: documents, versions, suggestions and sections are all in it. Protect backups like secrets, and keep
`signing-secret` with them.

For bundled PostgreSQL, take a dump from the database pod.

```bash
kubectl -n arxtic exec arxtic-postgresql-0 -- \
  sh -c 'pg_dump -U "$POSTGRES_USER" -d "$POSTGRES_DB" --format=custom' > arxtic.dump
```

**Before restoring**, ask people to close Arxtic. The collab service and open editors could merge their own copies
into the restored documents. Record the current replica counts, then stop all three services.

```bash
kubectl -n arxtic scale deploy/arxtic-backend deploy/arxtic-worker deploy/arxtic-collab --replicas=0
```

Wait for those pods to terminate. Check the database and dump before continuing. This command replaces existing
objects in the target database with the versions from the dump.

```bash
kubectl -n arxtic exec -i arxtic-postgresql-0 -- \
  sh -c 'pg_restore -U "$POSTGRES_USER" -d "$POSTGRES_DB" --clean --if-exists --exit-on-error' < arxtic.dump
```

After a successful restore, including the matching bucket if used, return to the previous replica counts.
This example assumes one of each.

```bash
kubectl -n arxtic scale deploy/arxtic-backend deploy/arxtic-worker deploy/arxtic-collab --replicas=1
```

## Upgrades and migrations

Read the releases you pass in `CHANGELOG.md`, back up, and run `helm upgrade` with the new chart and images. With an
external database a Job migrates it before the new pods start (`database.migrate: job`); if it fails, the old version
keeps running and `kubectl -n arxtic logs job/arxtic-migrate` says why. With the bundled one the API migrates as it
starts. Migrations only move forward: `helm rollback` doesn't bring the old schema back.

By default, the chart creates a service account for the migration Job (`arxtic-migrate` in this example).
Set its name with `database.migrationJob.serviceAccount.name`. With `serviceAccount.create=false`, the Job uses
the app's service account unless you give it a separate name. Grant the Job's account access if the database
requires a cloud identity.

## Operator cutover

Upgrade the API, worker and browser together. Two more variables, set on the backend and the worker, are off by default:

- `AdministrationSupport__SendCopies=true` sends reviewers a copy of what was reported, and the picture, browser logs and
  page of a bug report. Without it they get the title and ID of an item, and only the text of a bug report.
- `AdministrationSupport__AllowPrivateHttp=true` accepts an `http` origin. Use it only inside a cluster whose network
  policy admits nobody but the apps.

Configure independent `Support.Review` and `Support.Ownership` credentials for workspace-backed cases.
Check that an independent reviewer can see the queue and a current owner can discover the decision and
appeal. Use a unique queue key of 32–64 random bytes encoded in single-line Base64. The selected queue
also receives bug reports. Isolate the database and all public serving paths during feed replay.
Before reopening traffic, verify the final feed acknowledgement and the actual visibility of every item.

Accounts handles reports by default. Before switching page decisions, prepare a matched release of Accounts,
Administration and the shared runtime with `AdministrationSupport`. Preserve and reconcile the document, workspace
and feed tables in **one PostgreSQL database**. Freeze old writers, drain notices and verify every restriction
before changing authority. Keep an independent urgent contact open.

- Configure `page` as the only item kind for this instance's private Support queue. Set
  `AdministrationSupport__Enabled=true`, `AdministrationSupport__Origin` and
  `AdministrationSupport__ItemKinds__0=page` on the backend and worker. Use a private HTTPS origin and inject
  `AdministrationSupport__ServiceKey` from a dedicated Secret. Keep the key out of collab, the browser and logs.
- Allow only the private Administration service to call `POST /internal/support/v1/{instance}/verify-item`.
  Deny `/internal/` to public traffic. The service must authenticate its reviewer and obtain the document ID
  independently. Arxtic checks the current public link and Accounts checks reviewer independence. Unpublished,
  expired, invitation-only and hidden pages cannot be verified. Neither a link token nor page content leaves
  Arxtic during verification. People reporting a page still need its public address.
- Keep direct `profile` decisions on the Accounts feed. The worker applies them to the matching external workspace
  ID without a profile directory. Verify the matched version still emits them for this instance. Scope the projection
  to the workspaces the installation serves and omit unrelated identity fields.
- Hide a synthetic page, rotate its token and retry the page, embedded section, file URL and old ETag. Repeat with
  a publisher hold. Releasing the page alone must leave a restricted publisher offline. Confirm an unhidden page
  requires an active link, valid plan and eligible publisher. Do not copy bearer links into test records or logs.
- Replay a stale release, restore the backup under an access freeze, then reconcile cursor and restriction receipts
  before serving. After the first new decision, reconcile all newer writes before any rollback.

## Google Analytics

Google Analytics 4 (GA4) is **off by default**. To count the actions below, use your own web stream and
[configure the API and website consent flow](shared-settings.md#google-analytics). The API counts successful actions by
signed-in visitors who opted in. The first eligible action also sends `activation`.

These events are separate from the API and worker [OpenTelemetry metrics](configuration.md#telemetry).

| Event | When Arxtic counts it |
| --- | --- |
| `document_created` | Someone creates a document |
| `source_connected` | Someone adds or uploads a source |
| `collaboration_enabled` | Someone shares a document with a person or a group |

## Monitoring

The API, the worker and the collab service log one JSON object per line, with `time`, `severity` and `message`. An `ERROR`
is something broken that doesn't mend itself, or work that has kept failing for ten minutes: alert on it. A `WARNING`
failed and is tried again.
`config.telemetry.otlpEndpoint` sends traces and metrics (requests, jobs, model calls and tokens, source checks, open
documents and connections) to an OpenTelemetry collector; [configuration.md](configuration.md#telemetry) lists them.

## Running with Docker Compose

`compose.yaml` builds and runs the same services on one machine, for development. Copy `.env.example` to `.env`, fill in
its **Accounts** and **Secrets** parts, and run `docker compose up -d --build --wait`. Accounts' own development stack
starts Accounts and Arxtic together, already connected.

## External profile images

Images load from the app itself, local data and browser blobs by default. If your identity provider
serves profile pictures elsewhere, set the frontend environment variable `CSP_IMG_SRC` to the exact
HTTPS origins you trust, separated by spaces. For example, set it to `https://images.example.org` for
that host alone. In Helm, list them in `frontend.csp.imgSrc`. Leave it empty if you only use local images.
