---
title: Configuration reference
description: "Every setting of the API, the worker, the collab service and the web app, with its Helm and Compose names."
---

Arxtic is configured at runtime. The backend uses standard ASP.NET Core configuration.
The web app reads its settings from the backend (`GET /api/config`). The API and the worker
run from the same image.

Accounts, this instance's name and look, the links and menus, the proxies in
front and the request limits work the same in every app of the family: they
are in [Shared settings](shared-settings.md). This page has Arxtic's own.

[Google Analytics](shared-settings.md#google-analytics) is optional and off by default. Set `Analytics:*` only
on the API. The [self-hosting guide](self-hosting.md#google-analytics) lists the events.

The pages of the menu, for [`Navigation:Order` and `Hidden`](shared-settings.md#links-and-menus), are `home`, `review`, `ask`,
`search`, `sources`, `templates`, `trash`, `shared` and `notifications`. `Navigation:LandingPage` takes `search`, `sources`,
`templates`, `trash` or `projects`. Without it, a workspace opens on Home.

- [How settings are supplied](#how-settings-are-supplied)
- [Application](#application)
- [AI](#ai)
- [Retrieval](#retrieval)
- [Sources](#sources)
- [Connector credentials](#connector-credentials)
- [Source hooks](#source-hooks)
- [GitHub](#github)
- [Google Drive](#google-drive)
- [Notion](#notion)
- [Slack](#slack)
- [Jira, Confluence and Linear](#jira-confluence-and-linear)
- [Inbound email](#inbound-email)
- [Live sections](#live-sections)
- [Zip export and import](#zip-export-and-import)
- [Documents and the collab service](#documents-and-the-collab-service)
- [Collab service](#collab-service)
- [File storage](#file-storage)
- [Sharing, signed links and public pages](#sharing-signed-links-and-public-pages)
- [Agents and MCP](#agents-and-mcp)
- [Assistant](#assistant)
- [Database](#database)
- [Telemetry](#telemetry)
- [Worker](#worker)
- [Frontend container](#frontend-container)
- [Helm Secret keys](#helm-secret-keys)

## How settings are supplied

| Where | How keys are written | Notes |
|---|---|---|
| Environment variables | `Accounts__ApiUrl` (`:` becomes `__`) | What docker compose and the Helm chart use |
| `/app/config/appsettings.extra.json` | Normal JSON (`{"LiveSections": {...}}`) | Optional. Loaded **after** environment variables, so a key set here wins over the same key in the environment. The Helm chart renders `config.extraAppSettings` into it, for settings that have no value of their own |
| `appsettings.json` in the image | | Defaults only; don't edit |

Lists are indexed: `Outbound__AllowedHosts__0`, `Outbound__AllowedHosts__1`. ASP.NET
Core merges lists from different sources by index, so a shorter list in a
later source does not remove trailing items from an earlier one. Put a whole
list in one place.

The tables name a setting as `Section:Name`. Its other names follow from that:

- **Environment variable**: `__` in place of `:`, so `Ai:Provider` is `Ai__Provider`.
- **Helm**: `config.<section>.<name>`, each with a small first letter, so `Ai:Provider` is `config.ai.provider`
  (`GitHub` is `github`, `OAuth` at the start is `oauth`). A secret comes from a Secret instead:
  [Helm Secret keys](#helm-secret-keys).
- **Compose**: the variable in `.env`, where `compose.yaml` passes one through, is in the table.

Settings marked **secret** should never be put in a ConfigMap or committed.

[Accounts](shared-settings.md#accounts), a database, the
[collab service](#documents-and-the-collab-service) and
[`App:SigningSecret`](shared-settings.md#server) are required. Optional integrations default to off. An integration
that is off, or left unconfigured, never stops the backend from starting; it
reports itself disabled in `/api/config`. Choosing a provider explicitly without its
required settings does stop startup with an error (for example
`Ai:Provider=gemini` without `Ai:ApiKey`), as does an unknown value for any
of the mode settings. The Helm chart refuses unknown values, and the
secrets and memory limits it can check, before anything is deployed. A refused startup (an invalid
setting, an unreachable database) exits with code 1 after one line on stderr,
`Startup failed: …`, which gives the cause and, for a database failure that
doesn't name it, the database host and port (never the password).

## Application

| Key | Default | Compose | Notes |
|---|---|---|---|
| `App:PublicUrl` | | `APP_PUBLIC_URL` | **Required.** The address people open, without a path. Used for connectors' sign-in redirects and hook URLs, for the addresses the share dialog shows (`/l/…` links and `/p/…` public pages), and for the signed image addresses in exported HTML. Helm: `config.publicUrl`; empty means the first Ingress host or HTTPRoute hostname |
| `App:Role` | `api` | set per service | `api`, `worker` or `all` (both in one process; what `dotnet run` uses). Only `api` and `all` apply migrations. The chart and Compose set it per container |
| `ASPNETCORE_ENVIRONMENT` | `Production` | fixed `Production` | `Development` is for development on your own machine. Helm: `config.environment` |
| `Logging:LogLevel:*` | `Information` | | Standard ASP.NET Core logging. Helm: `backend.extraEnv` or `config.extraAppSettings.Logging` |
| `Logging:Console:FormatterName` | `lines` | | `lines` writes one JSON object per line with `time`, `severity`, `category` and `message`, which log services and their alerts read; `simple`, the default of `Development`, is plain text. At the default levels (`Microsoft.AspNetCore` at `Warning`) request paths aren't logged either way. Helm: `backend.extraEnv` |

Arxtic's names for [`Features:<name>`](shared-settings.md#features) are
`apiKeys`, `mcp`, `connectors` and `publicPages`, all on by default, and
`push`, which is off. With `publicPages` off, nobody can publish a document,
and published ones answer 404. With `push` on, people can turn on
[notifications on their phone or computer](writing.md#notifications).

## AI

The settings are in [shared settings](shared-settings.md#ai). `compose.yaml` takes `AI_PROVIDER`, `AI_MODEL`,
`AI_API_KEY` and `AI_BASE_URL`. Without a provider Arxtic hides live section runs, the assistant, drafts and Ask your
workspace; people still write, review and share.

- **gemini**: an API key from [Google AI Studio](https://aistudio.google.com/apikey). The free tier works with
  `gemini-3.5-flash-lite`, and `Ai:ThinkingLevel` `low` made its answers about twice as fast in the eval, with the same
  quality.
- **openai**: any OpenAI-compatible Chat Completions API.

  | Service | `Ai:BaseUrl` | `Ai:ApiKey` |
  |---|---|---|
  | OpenAI | `https://api.openai.com/v1` | required |
  | OpenRouter | `https://openrouter.ai/api/v1` | required |
  | Gemini (OpenAI-compatible) | `https://generativelanguage.googleapis.com/v1beta/openai` | AI Studio key |
  | Ollama | `http://<host>:11434/v1` | not needed |
  | vLLM | `http://<host>:8000/v1` | if the server requires one |

- **anthropic**: the Messages API with an API key from the Claude Console and a Claude model, for example
  `claude-sonnet-5-5`.
- **vertex**: Application Default Credentials, for example Kubernetes workload identity (annotate
  `serviceAccount.annotations`). The identity needs `roles/aiplatform.user`. `compose.yaml` doesn't offer it: the
  containers would need a credentials file mounted (`GOOGLE_APPLICATION_CREDENTIALS`) and `Ai__ProjectId` set, for
  example in a `compose.override.yaml`.

### Choosing a model

With `Ai:Models` set, people pick the model for the assistant, drafts and Ask your workspace from a **Model** menu
(remembered in their browser, a dearer one as "Gemini 2.5 Pro (2x usage)"), and each live section can keep a model of
its own in its settings. A section whose model is no longer listed runs on `Ai:Model`, and so does background work (the
excerpts of long sources, retrieval).

One answer counts `ceil((input - cached) x UsageMultiplier + cached x CachedInputMultiplier + output x
OutputMultiplier)` `ai_tokens`; what is held before it weighs the estimate the same way, without a cache discount. To
charge for a model at its provider's prices, set the multipliers to its input, output and cached input prices divided
by the price of one `ai_tokens` unit.

```yaml
config:
  ai:
    provider: vertex
    model: gemini-helium
    models:
      - { id: gemini-helium, outputMultiplier: 5 }
      - { id: gemini-4-neon, name: Gemini 4 Neon, usageMultiplier: 2, outputMultiplier: 10 }
```

### Using a local model with Ollama

1. Install [Ollama](https://ollama.com) on the host and pull a model, e.g.
   `ollama pull llama3.2`.
2. With docker compose, set in `.env`:

   ```dotenv
   AI_PROVIDER=openai
   AI_BASE_URL=http://host.docker.internal:11434/v1
   AI_MODEL=llama3.2
   ```

   `host.docker.internal` reaches the host from the containers (compose maps
   it on Linux too). On Linux, make Ollama listen beyond loopback with
   `OLLAMA_HOST=0.0.0.0`.
3. In Kubernetes, run Ollama as a Service and point the chart at it:

   ```yaml
   config:
     ai:
       provider: openai
       baseUrl: http://ollama.ollama.svc.cluster.local:11434/v1
       model: llama3.2
   ```

   With `networkPolicy.enabled`, add an `extraEgress` rule for the Ollama pods.

Small local models produce noticeably weaker updates than hosted models;
use a model with a large context window, because updates include source
content.

### Structured output

Arxtic asks for JSON with each provider's structured output, so an `openai` server has to support the strict
`json_schema` response format (OpenAI, Ollama and vLLM do; others may not). A patch that isn't valid for the schema gets
one more try, and the tokens of both are metered. How well a model writes these patches is measured by the eval in
`eval/` (see [eval/README.md](../eval/README.md)), which sets the default model.

## Retrieval

Off by default. On, a long source is cut into chunks of about `Retrieval:ChunkTokens` tokens (at blank lines,
then at lines), and each chunk is embedded by the worker after the source changes. When a live section run or
the assistant's `read_source` reads a source that doesn't fit its token budget, it gets the source's passages
most relevant to what it's doing, verbatim and in source order, instead of excerpts picked by the model: a
section run looks for its title, instruction and current text, the assistant for its query or the person's
question. Citations still verify against the whole text. It needs AI on (`Ai:Provider`), and an embedding
model. The backend logs whether it is on when it starts.

It also embeds the documents of every workspace whose plan has `ai`, shortly after they change, so that search and Ask
find them by what they mean ([ARXTIC.md](live-sections.md#retrieval) says what is sent). Say so in your privacy policy.

| Key | Default | Compose | Notes |
|---|---|---|---|
| `Retrieval:Enabled` | `false` | `RETRIEVAL_ENABLED` | On needs AI on, a provider and a model; otherwise startup fails |
| `Retrieval:Provider` | `Ai:Provider` | `RETRIEVAL_PROVIDER` | `gemini`, `vertex` or `openai`. Empty uses `Ai:Provider` when it's one of them. **Required with `Ai:Provider=anthropic`**: Anthropic has no embeddings API |
| `Retrieval:Model` | | `RETRIEVAL_MODEL` | Required when on: an embedding model the provider serves, for example `text-embedding-3-small` (OpenAI), `gemini-embedding-2` (Gemini, and Vertex at the location `global`) or `nomic-embed-text` (Ollama) |
| `Retrieval:Dimensions` | `768` | `RETRIEVAL_DIMENSIONS` | The embedding size, sent as OpenAI's `dimensions` and Gemini's `outputDimensionality`. A reply of another size fails the embedding: set the model's own size if it can't be asked for one. 8 to 16,000 |
| `Retrieval:SendDimensions` | `true` | `RETRIEVAL_SEND_DIMENSIONS` | `false` leaves the size out of every embedding request, for models that refuse the parameter (OpenAI's `text-embedding-ada-002`, some vLLM servers). `Retrieval:Dimensions` must then be the model's own size: replies are still checked against it |
| `Retrieval:BaseUrl` | `Ai:BaseUrl` | `RETRIEVAL_BASE_URL` | `openai`: the base URL that serves `/embeddings` (OpenAI, Ollama and vLLM do). `gemini`: optional Gemini API base. `Ai:BaseUrl` is used only when the provider is `Ai:Provider` |
| `Retrieval:ApiKey` | `Ai:ApiKey` | `RETRIEVAL_API_KEY` | **Secret.** Required for `gemini`; optional for `openai`. `Ai:ApiKey` is used only when the provider is `Ai:Provider`, so a key is never sent to another provider. `vertex` uses Application Default Credentials and `Ai:ProjectId` and `Ai:Location` |
| `Retrieval:ChunkTokens` | `400` | | Chunk size in tokens (four characters each). 50 to 2000 |
| `Retrieval:TopK` | `12` | | The most chunks one search returns; those that fit the source's budget are kept. 1 to 100 |
| `Retrieval:MinSourceTokens` | `4000` | | A snapshot shorter than this isn't embedded. 0 to 1,000,000 |
| `Retrieval:MaxChunksPerSnapshot` | `2000` | | A snapshot that makes more chunks isn't embedded, and runs use excerpts for it. 1 to 10,000 |
| `Retrieval:UsageMultiplier` | `1` | | How many `ai_tokens` a token counts as, like the weights of [`Ai:Models`](#choosing-a-model): the embedding model's price divided by that of one `ai_tokens` unit. Above 0 and at most 1000 |
| `Retrieval:MinSimilarity` | `0.65` | | How alike a document and a search have to be for the document to count as related: the cosine of their embeddings, above 0 and at most 1. The default suits `gemini-embedding-2`. Models differ, and OpenAI's score lower |

- **Where embeddings go.** Embedding calls go to the operator's model endpoint, as `Ai:*` calls do, not through
  the source fetcher's address guard: `Retrieval:BaseUrl` may be a model server on a private address.
- **Cost.** Everything that is embedded is metered on `ai_tokens`, times `Retrieval:UsageMultiplier`, and needs the
  workspace's `ai` feature. A source is charged as section runs are, a document to whoever edited it last, and what is looked
  for to whoever looks (it is cached for an hour, so the same search is charged once). A call that fails is free. When a
  workspace has no usage left, runs read excerpts and search finds words only. Documents that changed meanwhile are embedded
  within a day of there being usage again. Each call embeds up to 64 passages. A workspace has 500 document embedding
  calls per UTC day unless the [operator grant](workspaces.md#usage) lifts the cap.
- **Fallbacks.** Whenever retrieval can't answer (the source isn't embedded yet, the provider fails or takes over
  10 seconds, the model or size changed) the run uses excerpts, as with retrieval off, and a
  source that isn't embedded with the current model is queued to be. Chunks of pruned or deleted snapshots are
  pruned once a day.

## Sources

Every source has a **check interval**: `Manual`, `Every15Minutes`, `Hourly`, `Every6Hours`, `Daily` (the
default) or `Weekly`. A source is due one interval after its last check (`nextCheckAt` in the API); a new
source, and one whose connection settings change, is due at once. `Manual` sources are checked only when
something asks for it. Uploaded documents never change, so they are `Manual`.

A check fetches the source once, using the cheapest change signal it has, and asks conditionally when it can:

| Connector | Change signal |
|---|---|
| Web page | `ETag` and `Last-Modified` (a 304 means unchanged), then the content hash |
| GitHub | The branch's head commit SHA: when it hasn't moved nothing else is fetched. `releases` mode: the release list's `ETag` |
| RSS | `ETag` and `Last-Modified`, then the content hash. Items are told apart by GUID, else link |
| API | `ETag` and `Last-Modified`, then the content hash |
| Manual note | The text: editing it makes the source due |
| Uploaded document | The upload |
| Google Drive | The file's Drive `version`: when it hasn't moved, only the metadata is read |
| Notion | A page: the text's hash. A database: its rows' IDs and edit times and its columns |
| Confluence | The text's hash |
| Slack | The channel's newest message (with threads: the text's hash) |
| Jira, Linear | The issues' keys (or IDs) and last updates |
| Email | The newest message stored for the source |

Each connector's settings, change signal and limits are in [connectors.md](connectors.md).

The content hash is the SHA-256 of the text after normalization (Unicode NFKC, straight quotes, `-` for en
and em dashes, whitespace collapsed), so changes in formatting alone don't count. When the hash changes the
check stores a **snapshot**: the text, the hash, a unified diff from the previous snapshot (at most 20,000
characters; `content replaced (N lines)` when most lines differ or there are too many edits for the text's length), the keys of
the items it lists, and the validators for the next conditional request. A failed check stores the error and
keeps the last good content. Deleting a source deletes its snapshots.

**Web pages** are fetched without running JavaScript. The main text is found with SmartReader (a port of
Mozilla's Readability) and converted to Markdown; scripts, styles, `noscript` and `template` content, form
controls, images, media and navigation are dropped (removed before a selector or anything else reads the page),
and links are made absolute. An optional CSS selector watches only part of a page:
`{"url": "https://example.com/pricing", "selector": "#plans"}`; a check fails when the selector matches
nothing, so a redesign doesn't pass unnoticed. Selectors use a small grammar that matches quickly on any page:

| Part | Supported |
|---|---|
| Simple selectors | type (`p`), `*`, class (`.plan`), id (`#plans`), attribute (`[data-x]`, `[a=b]`, `~=`, `\|=`, `^=`, `$=`, `*=`, a quoted or plain value, the `i` flag) |
| Combinators | space, `>`, `+` and `~`, at most 3 spaces or `~` in each comma-separated part; comma lists |
| Pseudo-classes | `:first-child`, `:last-child`, `:only-child`, `:first-of-type`, `:last-of-type`, `:only-of-type`, `:empty`, `:root`; `:nth-child()`, `:nth-last-child()`, `:nth-of-type()` and `:nth-last-of-type()` with `odd`, `even` or An+B (`2n+1`, `-n+3`, `5`); `:not()` around simple selectors (`tr:not(.ad)`) |

Names are ASCII letters, digits, `-` and `_`. Anything else is refused (400 `invalid-config`): other pseudo-classes
(`:is()`, `:where()`, `:has()`, `:contains()`, `:hover` …), pseudo-elements, `of` in `:nth-child()`, namespaces,
comments, and backslash escapes outside quoted values. A source saved with such a selector before this limit fails its
checks until its selector is changed. Pages that build their content with JavaScript, and answers
other than HTML, Markdown or plain text, fail their check. Some sites refuse automated clients (403).

A hostile page can't hold the worker: a page nested deeper than `Sources:WebPage:MaxDepth` or with more than
`Sources:WebPage:MaxElements` elements fails its check before its text is extracted, and extraction runs on its
own thread within `Sources:WebPage:ExtractTimeout`, at most `Sources:WebPage:MaxConcurrentExtractions` at a
time. Most such pages are refused before they are parsed, including pages that leave more than 100 formatting
elements (`b`, `font`, ...) open, which the HTML parser would re-create in every later block; the parse itself
stops when it allocates more than `Sources:WebPage:MaxParseAllocationBytes`, whatever the page does. After
parsing, only the first 400,000 characters of the page's text are read (the Markdown keeps 200,000), and a page
that nests a lot of text very deeply fails its check, since reading it costs time and memory in proportion to
both. When every extraction slot stays taken for 10 seconds, the check is reported busy and retried later; the
source isn't marked unhealthy. Pages with more than 15,000 elements skip SmartReader and use the page's `main` element (or
body) without navigation.

Web page, API and RSS requests use the same safeguards: only `http` and `https`; every address the host
resolves to is checked, and loopback, private, link-local, carrier-grade NAT, reserved and cloud metadata
addresses are refused (including Azure's WireServer, `168.63.129.16`, and the IPv6 forms that carry them: NAT64,
6to4, IPv4-mapped, -compatible and -translated, and Teredo); no proxy and no cookies; at most three
redirects, each checked the same way, and credentials from a source's settings are never sent to a
redirect's target. Each hop gets 10 seconds for its headers and body.

**Reaching internal hosts.** [`Outbound:AllowedHosts`](shared-settings.md#server) lets connectors reach the hosts it
lists (an internal Jira or GitHub Enterprise, or the test stub) on private (10.0.0.0/8, 172.16.0.0/12, 192.168.0.0/16,
fc00::/7), loopback and carrier-grade NAT addresses. An entry matches a URL's host exactly. It applies to every connector, OAuth call and GitHub request. Link-local addresses
(169.254.0.0/16, fe80::/10), the cloud metadata addresses, multicast and unspecified addresses stay refused even for
a listed host. Every member who can add a source can then read what those hosts serve, so list only hosts meant for
that. A provider's server-side base URL must be `https`, or `http` for a listed host.

Requests to the providers (Google, Notion, Confluence, Slack, Jira, Linear, and GitHub's) may send a body (POST, at most 256 KiB,
never redirected), get 30 seconds and 1.5 MB per request unless [connectors.md](connectors.md) says otherwise, and a
provider's rate limit (a 429 with `Retry-After`) postpones the check by that delay, from 1 to 15 minutes; a longer wait
fails the check.

**Credentials in connection settings.** The API never returns secret settings: a GitHub `token`, other known
secret names, and every value of an API source's `headers`. When a client saves settings without them, the
stored values are kept, but only while the settings point at the same place, as the connector reads them (an
API, feed or web page source's scheme, host and port; a GitHub source's owner and repository). Pointing them
elsewhere without sending the secrets again is refused with 400 `secret-required`; send a secret empty to
remove it. Settings with repeated keys, or keys that differ only in case (`url` and `URL`), are refused with 400
`invalid-config`. The URL is visible to every workspace member, Viewers included, but for a key in its query, which is
returned as `***` and handled in the same way ([connectors.md](connectors.md)): put credentials in headers where you can.
Secret settings are stored encrypted, as [connector credentials](#connector-credentials) are.

**API and feed sources** are checked when they are saved and again on every read: an API source is read with GET or HEAD, and
one with headers needs an `https` address (`http` only for a host in `Outbound:AllowedHosts`). It may have 20 headers with 16,000
characters together. Those the request itself decides can't be set (`Host`, `Content-*`, `Proxy-*`, conditions such as
`If-None-Match`). A feed gives at most 100 entries.

| Key | Default | Notes |
|---|---|---|
| `Sources:MinCheckInterval` | `Every15Minutes` | Shortest interval sources may use: `Every15Minutes`, `Hourly`, `Every6Hours`, `Daily` or `Weekly`. A workspace's `min_check_interval` limit ([workspaces.md](workspaces.md#arxtics-keys)) can raise it. Setting a shorter interval is refused (422 `check-interval-too-short`); sources that already have one are checked at the floor |
| `Sources:SnapshotRetentionDays` | `90` | Snapshots older than this are pruned, always keeping each source's latest 20 and its latest successful one. Citations copy what they quote, so pruning never breaks them. 1 or more |
| `Sources:SnapshotMaxPerSource` | `200` | Most snapshots kept per source, however recent, with the same exceptions. 20 to 100,000 |
| `Sources:WebPage:UserAgent` | `Mozilla/5.0 (compatible; Arxtic; +https://github.com/jagveerllc/arxtic)` | The `User-Agent` web page requests send. One line |
| `Sources:WebPage:MaxBytes` | `2097152` (2 MiB) | Largest page body read (after decompression); a larger page fails its check. 64 KiB to 32 MiB |
| `Sources:WebPage:MaxDepth` | `512` | Deepest element nesting read; a deeper page fails its check. 32 to 2048 |
| `Sources:WebPage:MaxElements` | `100000` | Most elements read; a page with more fails its check. 1,000 to 1,000,000 |
| `Sources:WebPage:ExtractTimeout` | `00:00:15` | Longest the text extraction of one page may take, as a TimeSpan. 1 second to 5 minutes |
| `Sources:WebPage:MaxParseAllocationBytes` | 40 × `MaxBytes` (80 MiB), at most 256 MiB | Most memory parsing one page may allocate; a page that needs more fails its check. Dense HTML takes up to about 40 bytes per byte (a plain 1.7 MB page: 57 MB), so the default follows `MaxBytes`; set it only to override that. The whole extraction may use four times this. 8 MiB to 1 GiB |
| `Sources:WebPage:MaxConcurrentExtractions` | `1` | How many pages one process (API or worker replica) extracts at once; others wait. 1 to 64 |
| `Sources:Pdf:Isolation` | `Process` | Where a PDF's text is read (uploads, Drive files, email attachments). `Process`: in a child process of the backend (`dotnet Arxtic.Api.dll extract-pdf-text`) with a hard heap limit and none of the server's environment, killed past the timeout, so a crafted PDF can't exhaust the server's memory. `None`: in the server process, within the parser's own measures only |
| `Sources:Pdf:MaxMemoryBytes` | `536870912` (512 MiB) | The child's heap limit (`DOTNET_GCHeapHardLimit`); a PDF that needs more isn't read ("it needs more memory to read than this server allows"). The backend's and the worker's memory limits must hold it, times `MaxConcurrentExtractions`, on top of their own use: the chart refuses limits below that plus 256 MiB. 64 MiB to 4 GiB |
| `Sources:Pdf:ExtractTimeout` | `00:01:00` | Longest one PDF may take, the child's start included; past it the child is killed and the PDF isn't read. 5 seconds to 10 minutes |
| `Sources:Pdf:MaxConcurrentExtractions` | `1` | How many PDFs one process (API or worker replica) reads at once; others wait. 1 to 16 |

An invalid value stops startup.

## Connector credentials

Accounts a project connects for its sources (Google, Notion, Confluence, Slack, Jira, Linear and the GitHub App)
are stored encrypted with `App:SigningSecret`, and so are the secrets in a source's settings (a GitHub token, the headers of an
API source), hook secrets, inbound addresses, channels' URLs and secrets, and document links. Each value has a key of its own, so one copied to another row can't be read there.

- **Changing it.** Put the old value in `App:PreviousSigningSecrets` and set the new one: what is stored keeps working.
  Nothing is encrypted again, so keep the old value for as long as anything made with it is in use. Without it, each
  account has to be connected again, each secret of a source entered again, and each hook, inbound address, channel and link made
  again.

**Signing in with OAuth.** A provider whose sign-in is set up sends people back to
`{App:PublicUrl}/api/connectors/<provider>/callback` (`google`, `notion`, `slack`, `linear`): register that redirect URI
with the provider. The round trip has to finish in the browser that started it, within ten minutes, and uses PKCE where
the provider does.
Each project keeps one account per provider (of Google, one for each person who chose files), which everyone who can edit
the project can add sources from; it shows who connected it, and only that person, an Owner or an Admin can disconnect it. Disconnecting revokes an OAuth grant at the
provider where it can, unless another project uses the same account; a pasted token is only deleted, since it belongs to
whoever made it.

Access tokens are renewed five minutes before they expire. When the provider refuses that, or refuses a new token, the
account shows **Reconnect**, and the sources that read through it fail their checks saying so, until someone connects it
again.

## Source hooks

A source can have a **hook**: a URL and a secret that something else (a CI job, a repository's webhook, a
script) posts to when the source changes, so Arxtic checks it at once rather than at its next interval. Hooks are
off unless `Sources:Hooks:Enabled` is set (`settings.hooks` in `/api/config`); the server must then be reachable
by the sender, and each workspace's plan needs `source_hooks` ([workspaces.md](workspaces.md#arxtics-keys)).
Secrets are stored encrypted with `App:SigningSecret`'s key.

Members who can edit a source set its hook up on the source (the API: `GET`, `PUT {mode, enabled}`,
`POST …/hook/rotate` and `DELETE` on `…/sources/{id}/hook`). They see the URL,
`{App:PublicUrl}/api/hooks/s/<hook id>`, and the secret again whenever they need them. Rotating gives a new
URL and secret, and the old ones stop at once. **Check now** (`POST …/sources/{id}/check`) asks for a check
without a hook.

| Mode | For | The sender proves itself with |
|---|---|---|
| `Token` (any source that changes outside Arxtic: not a note, an upload or inbound mail) | Anything that can send an HTTP POST | The secret as `Authorization: Bearer <secret>` or `X-Arxtic-Hook-Token: <secret>`. A sender that can only set a URL can use `…/s/<hook id>/<secret>`, but URLs end up in logs, so prefer a header |
| `GitHub` (GitHub sources) | A repository's webhook (Settings, Webhooks): paste the URL and the secret, content type `application/json`, the Push (and for releases, Release) events | `X-Hub-Signature-256`, GitHub's HMAC of the body with the secret. A delivery GitHub sends again (`X-GitHub-Delivery`) within a day asks for nothing. Only a push to the branch the source reads (its `branch`, else the default branch) that touches its `paths` (or `path`) asks for a check; a `releases` source takes published, edited and deleted releases |
| `Jira` (Jira sources) | A Jira webhook (System, WebHooks, Create a WebHook): paste the URL and the secret, choose the issue events, and give it a JQL filter like the source's | `X-Hub-Signature`, Jira's `sha256=` HMAC of the body with the secret. A delivery Jira sends again (`X-Atlassian-Webhook-Identifier`) within a day asks for nothing. Every verified event asks for a check: the webhook's own JQL decides which issues send one |
| `Linear` (Linear sources) | A Linear webhook (Settings, API, Webhooks): paste the URL, choose the Issue events, then paste the webhook's signing secret into Arxtic (`providerSecret`); Arxtic keeps Linear's secret instead of making one | `Linear-Signature`, Linear's HMAC of the body with its signing secret, and the body's `webhookTimestamp` within 60 seconds of arrival either way (keep the server's clock on NTP). A delivery Linear sends again (`Linear-Delivery`) within a day asks for nothing |

**What a hook does.** It never calls the AI model, and never runs anything itself. It asks for a check of the
source, and the check marks the live sections reading it, whose rhythm then decides when they run. A hook asks
for nothing when no active live section reads the source, or for a while after the source's last check failed
(`Worker:FailureBackoffMinutes`). Hooks that arrive while a check is waiting join it; one that arrives while a
check runs brings one more check after it. A check a hook asks for starts no sooner than
`Sources:Hooks:MinSecondsBetweenChecks` after the source's last one, so a burst of pushes is one or two checks.

**Answers.** An empty 200 when the request was accepted, whatever it led to; the same 404 for every refusal (an unknown hook, a wrong secret or signature, a hook turned off, hooks off, a plan without
`source_hooks`, a source or workspace that's gone); 413 over `Sources:Hooks:MaxBodyBytes`; 429 with
`Retry-After` over a limit. The per-address limit counts every request before anything is looked up; the
per-hook limit counts only requests that proved themselves, so nobody else can use up a hook's. The bundled
nginx limits `/api/hooks/` per client address too, has its own body limit (`NGINX_HOOKS_MAX_BODY_SIZE`, see
[Frontend container](#frontend-container)), answering its own 429 and 413 pages past them, and doesn't write those
requests to its access log (nor its error log, except critical errors), since a hook's URL may carry its secret. Behind another
proxy, set `ForwardedHeaders:KnownNetworks` ([Shared settings](shared-settings.md#server)) so the limits see each
sender's address. The API logs the first 6 characters of the hook ID, the mode, the outcome and the time
taken, never a secret, a signature or a body. The limits are per API process.

| Key | Default | Compose | Notes |
|---|---|---|---|
| `Sources:Hooks:Enabled` | `false` | `SOURCES_HOOKS_ENABLED` | Whether sources may have hooks and `/api/hooks/s/…` accepts them. Off: the member routes and every hook answer 404 |
| `Sources:Hooks:MaxBodyBytes` | `5242880` (5 MiB) | `SOURCES_HOOKS_MAX_BODY_BYTES` | Largest hook body read; larger is 413. 64 KiB to 25 MiB |
| `Sources:Hooks:RequestsPerMinutePerIp` | `120` | | Hook requests per minute from one client address to one route family (per-source hooks; signed per-source hooks, in GitHub, Jira or Linear mode; the GitHub App; Slack; email), before anything is looked up. Each family has its own bucket. 1 to 100,000 |
| `Sources:Hooks:RequestsPerMinutePerHook` | `30` | | Requests per minute to one hook that proved themselves. 1 to 100,000 |
| `Sources:Hooks:MinSecondsBetweenChecks` | `30` | | How long after a source's last check one a hook (or Check now) asks for may start. 10 to 3600 |

## GitHub

GitHub sources read a repository through GitHub's REST API, through the same outbound guard as every other
connector (30 seconds and 16 MiB per request). A source's token, first match wins:

1. **A token in its settings** (`"token"`): a fine-grained personal access token with read-only *Contents* access
   to the repositories it needs. It's saved in the source's connection settings and never returned by the API.
2. **The project's GitHub App installation**, when the server has the App (below) and someone installed it for the
   project: each check reads through a token GitHub mints for that one repository, read only (`contents` and
   `metadata`), cached until 5 minutes before it expires and never stored.
3. **A GitHub OAuth token from 0.5** (the old *Connect GitHub*), until someone disconnects it.
4. **None**: public repositories only, at GitHub's limit for unauthenticated requests (60 an hour per server
   address, which the full-repository mode uses up quickly).

GitHub's rate limits make a check wait and try again (a 429, or a 403 with no requests left), as other providers'
do. A 401 to the project's credential marks it *Reconnect*.

**The GitHub App** (off by default; `settings.connectors.githubApp` in `/api/config`) lets a project connect GitHub by
installing the App on chosen repositories: *Install the GitHub App* on the project's Sources tab opens GitHub's
install page, and GitHub sends the browser back to `{App:PublicUrl}/api/connectors/github/setup`. Arxtic checks that
the person who installed it can see that installation (the App's user authorization), so a forged installation ID
connects nothing, then stores the installation as the project's GitHub credential. The App's own webhook,
`{App:PublicUrl}/api/hooks/github`, delivers pushes and releases, so nothing is set up per repository: a push to the
branch a source reads (touching its paths, when it has any) or a release, for a `releases` source, asks for a check of
it in every project connected to that installation, as [source hooks](#source-hooks) do, whatever
`Sources:Hooks:Enabled` says (each workspace's plan still needs `source_hooks`). Uninstalling or suspending the App on
GitHub marks the projects' credentials *Revoked*. Pushes come through the App only for repositories it's installed on;
a source on another repository needs a hook of its own. Registering the App (its callback and setup URL, webhook,
permissions and events) is in [self-hosting.md](self-hosting.md#the-github-app).

Without the App, a token source can still bring pushes: give it a [source hook](#source-hooks) in GitHub mode and paste
its URL and secret into the repository's webhook settings.

| Key | Default | Compose | Notes |
|---|---|---|---|
| `GitHub:ApiBaseUrl` | `https://api.github.com` | | GitHub's REST API, called by the server. `https`, or `http` for a host in `Outbound:AllowedHosts` |
| `GitHub:OAuthBaseUrl` | `https://github.com` | | Where the server exchanges the installing person's code (`login/oauth/access_token`). The same rules |
| `GitHub:WebBaseUrl` | `https://github.com` | | The pages a browser opens (the App's install page): `https`, or `http` for an allowlisted host or this machine |
| `GitHub:App:AppId` | | `GITHUB_APP_ID` | The App's numeric ID. The App's six settings are all set, or none (startup refuses a partial set) |
| `GitHub:App:Slug` | | `GITHUB_APP_SLUG` | The App's URL name (`github.com/apps/<slug>`) |
| `GitHub:App:ClientId` | | `GITHUB_APP_CLIENT_ID` | The App's client ID |
| `GitHub:App:ClientSecret` | | `GITHUB_APP_CLIENT_SECRET` | **Secret** |
| `GitHub:App:PrivateKey` | | `GITHUB_APP_PRIVATE_KEY` | **Secret**. The App's RSA private key in PEM form, as GitHub generates it; `\n` may stand for line breaks. It signs the App's JWTs |
| `GitHub:App:WebhookSecret` | | `GITHUB_APP_WEBHOOK_SECRET` | **Secret**. Checks `X-Hub-Signature-256` on the App's deliveries |

What a GitHub source reads (`owner`, `repo`, `branch`, `mode`, `path`, `paths`, `maxItems`) is in
[connectors.md](connectors.md#github).

## Google Drive

Optional and off by default. With an OAuth client set (`Sources:Google:ClientId` and `ClientSecret`), people choose files
in Google's own file picker, which a project then has as sources, and anyone who may edit content can create a document
from a Google Doc ("Import from Google Docs"). Create the client in Google Cloud as a *Web application*, with
`{App:PublicUrl}/api/connectors/google/callback` as its redirect URI, and enable the Drive, Sheets and Picker APIs
([self-hosting.md](self-hosting.md#google-drive)). The only scope is `https://www.googleapis.com/auth/drive.file`: Arxtic can
read the chosen files and nothing else, offline, so it gets a refresh token. The account is shown as "Google (name)", never
by its email address, and stored encrypted with `App:SigningSecret` ([connector credentials](#connector-credentials)).
Disconnecting revokes the grant at Google.

What a Google Drive source reads, its change signal and its failures are in
[connectors.md](connectors.md#google-drive-and-docs). Requests get 30 seconds each, through the outbound guard
(`Outbound:AllowedHosts` above); Google's rate limits postpone a check.

**Importing a Google Doc** (`POST /api/workspaces/{slug}/documents/import-google {projectId, file}`) exports a chosen Doc
from Drive as a Word file and imports it as an uploaded Word file is
([Documents](#documents-and-the-collab-service): `Documents:MaxDocxImportBytes`, its images kept).

| Key | Default | Compose | Notes |
|---|---|---|---|
| `Sources:Google:ClientId` | (none) | `GOOGLE_CLIENT_ID` | The OAuth client's ID. With `ClientSecret`, or neither; one without the other stops startup |
| `Sources:Google:ClientSecret` | (none) | `GOOGLE_CLIENT_SECRET` | **Secret** |
| `Sources:Google:ApiBaseUrl` | `https://www.googleapis.com` | | Drive API v3. `https`, or `http` for a host in `Outbound:AllowedHosts` (a test stub) |
| `Sources:Google:SheetsApiBaseUrl` | `https://sheets.googleapis.com` | | Sheets API v4, on its own host. The same rule |
| `Sources:Google:OAuthBaseUrl` | `https://oauth2.googleapis.com` | | Its `/token` and `/revoke`. The same rule |
| `Sources:Google:AuthorizeUrl` | `https://accounts.google.com/o/oauth2/v2/auth` | | Where the browser signs in. `https`, or `http` for `localhost` or a listed host |
| `Sources:Google:MaxSheetRows` | `2000` | | Most rows read from a sheet. 1 to 20,000 |
| `Sources:Google:MaxSheetColumns` | `50` | | Most columns read from a sheet. 1 to 200 |

An empty value counts as unset. `/api/config` lists `GoogleDrive` in `settings.connectors.available` once the client
is set and `App:SigningSecret` is.

## Notion

Notion sources read a page or a database through a project's Notion account. They need no server setup: someone who
can edit the project makes an **internal integration** in Notion's integration settings, pastes its secret on the
project's Sources tab (Arxtic checks it with Notion's `GET /v1/users/me`), and shares each page or database the sources
read with the integration. The account is shown as "Notion (<workspace>)". With `Sources:Notion:ClientId` and
`ClientSecret` set, **Connect Notion** also signs in with a public integration's OAuth instead (redirect URI
`{App:PublicUrl}/api/connectors/notion/callback`; Notion has no PKCE, and its tokens don't expire); disconnecting
revokes that token at Notion. Either way the account is stored encrypted ([connector credentials](#connector-credentials)).

Every request sends `Notion-Version: <Sources:Notion:Version>`, pinned to `2026-12-01`: on that version a database is
read through its data source, and a query returns only the properties it names. Change the version only after reading
Notion's upgrade guide for it. Requests are paced to 3 a second per connected account in each process (Notion's
average limit); Notion's 429 postpones the check by its `Retry-After`.

What a Notion source reads (a page, or a database with a filter and sorts), its change signal and its failures are in
[connectors.md](connectors.md#notion).

| Key | Default | Compose | Notes |
|---|---|---|---|
| `Sources:Notion:ClientId` | (none) | `NOTION_CLIENT_ID` | A public integration's OAuth client ID. With `ClientSecret`, or neither; one without the other stops startup. Pasted tokens need neither |
| `Sources:Notion:ClientSecret` | (none) | `NOTION_CLIENT_SECRET` | **Secret** |
| `Sources:Notion:ApiBaseUrl` | `https://api.notion.com` | | The API and its OAuth token and revocation endpoints, without `/v1`. `https`, or `http` for a host in `Outbound:AllowedHosts` (a test stub) |
| `Sources:Notion:AuthorizeUrl` | `https://api.notion.com/v1/oauth/authorize` | | Where the browser signs in: `https`, or `http` for this machine or an allowlisted host |
| `Sources:Notion:Version` | `2026-12-01` | | The `Notion-Version` header, a date |

## Slack

Slack sources read a channel's recent messages through a project's Slack account. Create a Slack app for your workspace
(an internal app: Slack limits `conversations.history` for apps distributed outside its Marketplace to one request a
minute) with the bot scopes `channels:history`, `channels:read`, `groups:history`, `groups:read` and `users:read`,
install it, and either:

- **paste its bot token** (`xoxb-…`) on the project's Sources tab: Arxtic checks it with `auth.test` and refuses a user
  token (`xoxp-…`); or
- with `Sources:Slack:ClientId` and `ClientSecret` set, use **Add to Slack**: redirect URL
  `{App:PublicUrl}/api/connectors/slack/callback` (no PKCE; with token rotation on, Arxtic refreshes the token).

Invite the bot to each channel a source reads (`/invite @your-app`). The account is shown as "Slack (<team>)", by its
workspace's domain, and stored encrypted ([connector credentials](#connector-credentials)). Disconnecting an Add to
Slack install revokes its token (`auth.revoke`), unless another project connected the same workspace (a reinstall
gives the same token); a pasted token is never revoked, since it belongs to your app.

What a Slack source reads (a channel, its window and caps, threads and bots), its text, change signal and failures are
in [connectors.md](connectors.md#slack).

**The Slack app's hook.** With `Sources:Slack:SigningSecret` set and [source hooks](#source-hooks) on, the app's Event
Subscriptions can use `{App:PublicUrl}/api/hooks/slack` as their Request URL (Slack's URL check is answered), with the
bot events `message.channels` and `message.groups`. A message in a channel then asks for a check of every Slack source
that reads it, in every project connected to that workspace whose plan has `source_hooks`. Arxtic checks Slack's
signature (`X-Slack-Signature`, with the signing secret) and refuses a request signed more than 5 minutes ago; an event
it has already seen (`event_id`, Slack's retries included) asks for nothing. An accepted event is answered with an
empty 200, as Slack asks. Every refusal is the same 404, as on every hook route.
Events come through the app only for sources whose project connected this server's Slack app (the one whose signing
secret the server has), and for a `#name` channel only once a check has found it; any other Slack source can use a
Token hook instead. Creating the app, its scopes and its Event Subscriptions are in
[self-hosting.md](self-hosting.md#the-slack-app).

| Key | Default | Compose | Notes |
|---|---|---|---|
| `Sources:Slack:ClientId` | (none) | `SLACK_CLIENT_ID` | The Slack app's client ID, for Add to Slack. With `ClientSecret`, or neither; one without the other stops startup. Pasted tokens need neither |
| `Sources:Slack:ClientSecret` | (none) | `SLACK_CLIENT_SECRET` | **Secret** |
| `Sources:Slack:SigningSecret` | (none) | `SLACK_SIGNING_SECRET` | **Secret**. The app's signing secret: turns on `POST /api/hooks/slack`, with `Sources:Hooks:Enabled` |
| `Sources:Slack:ApiBaseUrl` | `https://slack.com/api` | | The Web API, its OAuth exchange and `auth.revoke`. `https`, or `http` for a host in `Outbound:AllowedHosts` (a test stub) |
| `Sources:Slack:AuthorizeUrl` | `https://slack.com/oauth/v2/authorize` | | Where the browser installs the app: `https`, or `http` for this machine or an allowlisted host |

## Jira, Confluence and Linear

Jira, Confluence and Linear sources read through the account a project connects; every editor of the
project can add sources from it. Neither stores anything secret in a source's settings.

**Jira** takes a pasted token, and has no server settings: the account names its site.

- **Jira Cloud:** an API token from the Atlassian account, with the email address it belongs to (requests are signed
  with Basic `email:token`), and the site `https://<name>.atlassian.net`. Searches use REST API 3's enhanced search
  (`POST /rest/api/3/search/jql`).
- **Jira Data Center:** a personal access token (sent as `Bearer`), and the site's base URL, with its context path if
  it has one (`https://jira.example.org/jira`). Searches use `POST /rest/api/2/search`.
- **The site** is where the token is ever sent, checked against the outbound rules when the account connects and at
  every check: `https`, and an address connectors may reach. A Jira on a private network, or on `http`, works only
  once its host is in `Outbound:AllowedHosts` (see [Sources](#sources)). Connecting calls
  `GET /rest/api/3/myself` (`/2/` on Data Center); a site that isn't reachable, redirects elsewhere or isn't Jira
  answers 400, and a refused token 422 `credential-rejected`. The account shows as `Jira (<host>)`.

**Confluence** takes the same tokens and has no server settings either. Its account names its own site, and connecting
calls `GET /wiki/rest/api/user/current` (without `/wiki` on Data Center).

**Linear** takes a pasted personal API key (sent as `Authorization: <key>`), with nothing set on the server. With an
OAuth application of your own (Linear's Settings, API, OAuth applications; callback
`{App:PublicUrl}/api/connectors/linear/callback`), `Sources:Linear:ClientId` and `ClientSecret` add **Sign in with
Linear** (PKCE, the `read` scope), whose tokens refresh as Linear rotates them, and are revoked on disconnect. Either
way the account is the Linear organization, shown as `Linear (<organization>)`.

What they read (JQL, a page and those below it, or a filter of team, states, labels, project and assignee), their change
signals and hooks are in [connectors.md](connectors.md#jira). Errors name the status, never the provider's own text; a
429 (or Linear's `RATELIMITED`) postpones the check by the provider's `Retry-After`, up to 15 minutes; a refused token
marks the account **Reconnect**.

| Key | Default | Compose | Notes |
|---|---|---|---|
| `Sources:Linear:ClientId` | (none) | `LINEAR_CLIENT_ID` | Linear's OAuth client. With `ClientSecret` it adds Sign in with Linear; set both or neither |
| `Sources:Linear:ClientSecret` | (none) | `LINEAR_CLIENT_SECRET` | **Secret.** Required with `ClientId` |
| `Sources:Linear:ApiBaseUrl` | `https://api.linear.app` | | GraphQL (`/graphql`) and the OAuth token and revocation calls (`/oauth/token`, `/oauth/revoke`). `https`, or `http` for a host in `Outbound:AllowedHosts`; startup refuses an address connectors may not reach. Empty means the default |
| `Sources:Linear:AuthorizeUrl` | `https://linear.app/oauth/authorize` | | Where the browser signs in. `https`, or `http` for `localhost` or a listed host. Empty means the default |

## Inbound email

An **Email** source (connector `InboundEmail`) reads mail sent to its own address: a newsletter, alerts, or messages
people forward to it. Arxtic runs no mail server. Your mail provider receives the mail and posts each message to
`{App:PublicUrl}/api/hooks/email` in one format, set by `Sources:InboundEmail:Format`. Inbound email is **off**
until the format is set; until then the route answers 404 as if absent, the connector shows as not set up
(`available: false` in `GET /api/connectors`), and no Email source
can be made. Once it's on, startup requires the address template and the format's secret.

**Addresses.** Each Email source gets a random token of 20 letters and digits when it's made, and its address is
`Sources:InboundEmail:AddressTemplate` with `{token}` replaced. The template holds `{token}` once, before the `@`:

- `{token}@in.example.org`: a domain (or subdomain) whose MX record points at your mail provider, which forwards
  everything for it to Arxtic.
- `arxtic+{token}@example.org`: plus-addressing on one mailbox your provider forwards to Arxtic, with no DNS change.

Editors see the address on the source (`inboundAddress`; Viewers don't), and can **rotate** it
(`POST …/sources/{id}/inbound-address/rotate`): the old address stops at once. Tokens are stored as their SHA-256
for the lookup, and encrypted with `App:SigningSecret`'s key so editors can see the address again.

**The formats.** Set up the provider to post to `{App:PublicUrl}/api/hooks/email`:

| Format | At the provider | Arxtic checks |
|---|---|---|
| `postmark` | An inbound stream whose webhook URL carries Basic auth: `https://postmark:<secret>@<your host>/api/hooks/email` | The Basic auth password equals `Sources:InboundEmail:Secret` (any user name) |
| `mailgun` | A route whose action is `forward("https://<your host>/api/hooks/email")` | `signature`, Mailgun's HMAC of `timestamp` and `token` with `Sources:InboundEmail:MailgunSigningKey` (the HTTP webhook signing key); `timestamp` within 5 minutes; each `token` used once |
| `ses` | A receipt rule with an SNS action (encoding UTF-8 or Base64) to a topic, and an HTTPS subscription of that topic to the URL (raw message delivery off) | The SNS signature (SignatureVersion 2), by the certificate at the message's `SigningCertURL`, which must be `https://sns.<region>.amazonaws.com/…`; the certificate is fetched through the outbound guard and cached for a day. The `TopicArn` equals `Sources:InboundEmail:SnsTopicArn`, the `Timestamp` is within an hour, and each `MessageId` asks for nothing a second time. Arxtic confirms the topic's subscription itself, by fetching its `SubscribeURL` (same host rule). SNS carries messages up to 150 KB; larger mail needs SES's S3 action, which isn't supported |
| `mime` | Any MTA that can pipe a message to a command, e.g. `curl -fsS --data-binary @- -H 'Content-Type: message/rfc822' -H 'Authorization: Bearer <secret>' https://<your host>/api/hooks/email` | `Authorization: Bearer <Sources:InboundEmail:Secret>` |

Secrets are compared in constant time. A wrong proof, like everything while inbound email is off, is a 404.

**What arrives.** Once the proof holds, the answer is an **empty 200** whatever becomes of the message (Postmark and
Mailgun count only a 200 as delivered and retry anything else for hours), so neither the sender nor the provider
learns whether an address exists. The recipients (`To`, `Cc`, `Delivered-To`, `X-Original-To` and the provider's
own recipient fields, so a Bcc works) are matched against the template, and for each Email source a token names:

- the message is **dropped** when the provider marked it as spam (Postmark's SpamAssassin `X-Spam-Status: Yes`,
  Mailgun's `X-Mailgun-Sflag: Yes`, SES's spam or virus verdict `FAIL`; for the `mime` format SpamAssassin's
  `X-Spam-Flag` or `X-Spam-Status`), when its sender isn't in the source's `allowedSenders`, when the source already
  has its `Message-ID` (or, without one, the same body), and past `MaxMessagesPerSourcePerDay` in a day; an unknown
  address, or a source that's gone, drops it too;
- otherwise it's **stored**: the text part when there is one, else the HTML converted to Markdown by the same
  extractor web page sources use (scripts, styles, comments, forms, event handlers, images and frames removed;
  links kept only for http, https and mailto; nothing is ever fetched), cut at 100 KB; the sender's display name
  (never the address); and the attachments, when the source reads them: text and Markdown decoded, CSV as a table, PDFs read
  as uploads are, forwarded messages read, anything else listed by name, type and size. No attachment is kept as a
  file. Then a check of the source is requested, as a [source hook](#source-hooks) would.

A source's settings (`allowedSenders`, `windowDays`, `maxMessages`, `attachments`) and its text are in
[connectors.md](connectors.md#email). `allowedSenders` matches the message's `From`, which senders can forge: it's a
filter against unwanted mail, not authentication; the address itself is the secret. The worker deletes messages older
than `Sources:SnapshotRetentionDays`, and each source's beyond its newest `MaxMessagesPerSource`, once a day.

The route has the [source hooks](#source-hooks)' per-address limit (a bucket of its own) and nginx's `/api/hooks/` location (whose
body limit, `NGINX_HOOKS_MAX_BODY_SIZE`, 16m by default, must stay above `MaxMessageBytes`), but not
`Sources:Hooks:Enabled`, and a workspace's plan needs no `source_hooks` for it (only to include Arxtic). A provider delivers from a few
addresses, so a server that receives a lot of mail may need a higher `Sources:Hooks:RequestsPerMinutePerIp` (and
nginx's per-address rate): past it the provider gets a 429 and tries again later. The API logs the format, the
outcome and the time taken, never an address, a subject, a token or a secret.

| Key | Default | Compose | Notes |
|---|---|---|---|
| `Sources:InboundEmail:Format` | (empty: off) | `INBOUND_EMAIL_FORMAT` | `postmark`, `mailgun`, `ses` or `mime`: the only format the route accepts |
| `Sources:InboundEmail:AddressTemplate` | | `INBOUND_EMAIL_ADDRESS_TEMPLATE` | Required with a format. `{token}` once, before the `@`; letters, digits and `. + - _ =` around it |
| `Sources:InboundEmail:Secret` | | `INBOUND_EMAIL_SECRET` | **Secret**, 16+ characters. The `postmark` format's Basic auth password, or the `mime` format's bearer secret |
| `Sources:InboundEmail:MailgunSigningKey` | | `INBOUND_EMAIL_MAILGUN_SIGNING_KEY` | **Secret**. The `mailgun` format's HTTP webhook signing key |
| `Sources:InboundEmail:SnsTopicArn` | | `INBOUND_EMAIL_SNS_TOPIC_ARN` | Required for `ses`: `arn:aws:sns:<region>:<account>:<topic>` (or GovCloud's `arn:aws-us-gov:…`; the China regions, whose SNS hosts are `.amazonaws.com.cn`, aren't supported) |
| `Sources:InboundEmail:MaxMessageBytes` | `10485760` (10 MiB) | | Largest delivery read, as the provider posts it; larger is 413. 64 KiB to 25 MiB. Postmark's JSON carries attachments in base64, so its largest message is about three quarters of this |
| `Sources:InboundEmail:MaxAttachments` | `5` | | Attachments kept per message (the first ones). 0 to 20 |
| `Sources:InboundEmail:MaxAttachmentBytes` | `5242880` (5 MiB) | | Largest attachment whose text is read; a larger one is listed only. 1 KiB to `MaxMessageBytes` |
| `Sources:InboundEmail:MaxMessagesPerSource` | `200` | | Messages kept per source; the oldest go in the daily pruning. 1 to 1000 |
| `Sources:InboundEmail:MaxMessagesPerSourcePerDay` | `500` | | More messages to one source in 24 hours are dropped. 1 to 100,000 |

## Live sections

A **live section** is a part of a document that Arxtic keeps current from its inputs: sources of the
workspace, or other live sections (upstream sections; a section can't read itself, directly or through
others). Each has a mode (`KeepCurrent`, `AddItems`, `Watch`), a changes setting (`AskFirst`, the default,
or `ApplyAutomatically`) and a rhythm.

The worker runs these sweeps every `Worker:SweepIntervalMs`:

| Sweep | What it does |
|---|---|
| Source checks | Queues a check for each source that is due (see [Sources](#sources)) **and** read by an Active section in a document outside the trash, or in a project with weekly checks on, in a project that isn't archived, of a workspace that isn't deleted. Sources nothing uses aren't fetched. Every section that reads the source and hasn't seen the snapshot a check reports (new content, or the latest content when nothing changed) is marked "inputs changed", and Add new items sections record the snapshot's items they haven't seen. So a check that failed after storing new content still marks its readers when it is retried |
| Section rhythms | Queues a run for each Active section whose change is due: `OnChange` sections `LiveSections:DebounceSeconds` after the first change (so a burst of changes makes one run); `Daily` and `Weekly` sections at their next slot, a wall-clock time (and weekday) in their IANA time zone. A slot that doesn't exist on a spring-forward day moves forward by the gap; one that happens twice on a fall-back day is the first. A section whose run needs the model waits, still pending, while AI is off or its workspace's plan lacks `ai`; it never holds back sections that can run |
| Section placement | Detaches a section whose node was deleted from its document, and attaches it again when it comes back (undo), paused if the workspace is at its `live_sections` limit; a paused section can't be resumed or run with Update now until the limit leaves room for it. A section that isn't placed yet (the editor inserts it, or the collab service didn't answer when it was created) is placed when its node arrives. If none does within 10 minutes it is detached, so a node that syncs later (an editor that was offline) still brings it back, like an undo, and it then gets its first fill; it is deleted 30 days after it was detached if its node never arrives |
| Orphaned suggestions | Settles a pending suggestion whose text is gone: the document's stored content, saved more than a minute after the suggestion, no longer holds it. One its run applied directly but couldn't record (the worker stopped) is recorded as applied; the others are Orphaned |
| Document review reminders | Tells the owner of a document whose review fell due, once when it is due and once more a week later when it is overdue, in their inbox. The interval is the document's own, else its project's, else 90 days; there is no setting. A reminder is recorded before it is sent, so several workers send it once; documents in the trash and owners who can no longer edit are skipped |
| Weekly checks | In projects with weekly checks on, queues a check of one document per workspace at a time, at most one an hour: one never checked, or changed (itself or a source) since its last check a week ago or longer. Nothing is queued while AI or the assistant (`Assistant:Enabled`) is off or the workspace reached `LiveSections:MaxModelCallsPerWorkspacePerDay` |
| Daily pruning | Once a day per worker: source snapshots (`Sources:SnapshotRetentionDays`, `Sources:SnapshotMaxPerSource`), finished jobs and section runs older than 30 days, keeping the latest of each, and with `Documents:VersionRetentionDays` old document versions ([Documents](#documents-and-the-collab-service)) |

At most one check per source and one run per section is queued or running at a time. Update now takes over a
queued run (it runs at once and is charged to the person who asked); on a running one it is recorded and runs
right after. A check that can't start because every web page extraction slot is taken is queued again a minute
later, without counting as a failed attempt. A new section with inputs runs once at once (its first fill).

A run reads the section's blocks and inputs. With the same inputs as its last run it finishes without a model
call. A `Watch` section only goes stale (and tells the people responsible); "Suggest an update" (Update now on
it) runs one `KeepCurrent` pass as a suggestion. `AddItems` writes at most 25 entries a run, newest first: the
new ones plus those its pending suggestion still holds (a newer suggestion replaces the older one and carries its
entries forward). Without an instruction it uses a built-in format, without the model; with one the model is
told exactly which entries to add, and where, and a patch that goes in counts them all as written (one that
changes nothing leaves them waiting). A first fill writes the newest 10 entries its sources list and passes over
the rest, replacing the section's placeholder. Entries go below the section's title heading: its first block, when
that is a heading whose text equals the section's title (trimmed, whitespace collapsed, case-insensitive), as
templates' headings do; a section renamed so they no longer match treats the heading as content. While
entries wait, no run is skipped as unchanged; a run that wrote newly waiting entries and brought the count down
queues a follow-up, and in `AskFirst` resolving the section's last pending suggestion runs it again at its rhythm. Otherwise the model writes a block patch, which is checked (citations,
the edit limit, `LiveSections:AutoDeleteThreshold`). `AskFirst` sections get a suggestion; `ApplyAutomatically`
ones get their checked edits applied, with versions before and after. Every model call of a run (source
summaries included) is reserved before it and metered. A run that needs the model while AI is off or the
workspace's plan lacks `ai` is skipped (never failing) and keeps its change, which runs once AI is available.

Each worker allows 50 model runs a day per requesting person and section, or per section alone for scheduled runs.
Attempts count once they reserve usage. Separately, `LiveSections:MaxModelCallsPerWorkspacePerDay` caps the workspace's
model calls across all workers and restarts. Arxtic counts each call from a section run or weekly check in the database
before making it, including retries and calls that fail. The count starts over at midnight UTC. Both limits are waived
when Accounts includes unlimited `usage` in the workspace's [operator grant](workspaces.md#usage).

At the daily call cap, runs that need the model end Skipped and keep their change for the next day. Update now returns
402 `limit-reached` (`limit: "model_calls_per_day"`). Watch sections and the built-in Add new items format still run.
Notifications (changes waiting, stale, failing) go to
whoever created the section and the document, and are shown while they can edit content.
Changing a section's instruction, mode, add position or inputs runs it once more at its rhythm, charged to the
editor; a Watch section only notes its new inputs. A run supersedes only its own section's earlier suggestions, never
a person's. When every edit of a run meets text a person (or the assistant, or an agent) is suggesting a change to, the
run is skipped ("Waiting for 1 suggestion in this section to be reviewed."), never failing, and the section runs again
at its rhythm once those suggestions are accepted, rejected or withdrawn. A change of upstream content reaches sections at most 16 hops
away.

| Key | Default | Notes |
|---|---|---|
| `LiveSections:MaxEditsPerRun` | `40` | Edits of one run past this many are dropped. 1 to 40 (the most the collab service takes in one patch) |
| `LiveSections:AutoDeleteThreshold` | `0.4` | Share of a section's text a patch may delete before `ApplyAutomatically` turns the whole patch into suggestions. 0 to 1. Direct patches carry it to the collab service, which measures them again on the document. It also caps what direct patches remove together since a person last reviewed the section (accepted or rejected one of its suggestions, or changed its settings): past that, the patch is a suggestion flagged as a cumulative deletion. Agents' direct edits outside live sections have the same cap over the rest of the document |
| `LiveSections:DebounceSeconds` | `120` | How long an `OnChange` section waits after its inputs first change. 0 to 3600 |
| `LiveSections:SourceTokenBudget` | `6000` | Tokens each source may take in a run's prompt; a larger source is summarized. 500 to 200,000 |
| `LiveSections:MaxModelCallsPerWorkspacePerDay` | `500` | Model calls of section runs and weekly checks, per workspace per UTC day, failed calls and retries included. `0` means no cap; up to 1,000,000 |

An invalid value stops startup. The number of live
sections per workspace is the `live_sections` entitlement ([workspaces.md](workspaces.md#arxtics-keys)).

## Zip export and import

Members export a project, and Owners and Admins the whole workspace, as a zip of Markdown files with their images and a
manifest of live sections and sources (without secrets); members who edit import a zip of Markdown or HTML files from
Notion, Obsidian, Outline or another Arxtic into a project. Both run as jobs on the worker, on a lane of their own beside
the live sections' jobs, so a large export never holds up section runs. The zip is stored where files are
(`Storage:Provider`) until it expires, and downloads through a link signed with `App:SigningSecret`'s key.

An uploaded zip, and each zip a job works on, is written to a temporary file under `/tmp` in the API and worker
containers while it is in use (the chart mounts an `emptyDir` there), so leave them room for a few zips of
`Archives:MaxImportBytes`. A zip is refused whole before anything is stored when it holds more than 10,000 entries,
more than 1 GiB unpacked, an entry that unpacks more than 100 times its size, a path outside the archive, a symbolic
link or an encrypted entry. Images an import stores count against the workspace's `storage_mb` and
`Storage:MaxFileBytes`, and live sections it recreates against `live_sections`.

| Key | Default | Compose | Notes |
|---|---|---|---|
| `Archives:MaxImportBytes` | `104857600` (100 MiB) | `ARCHIVES_MAX_IMPORT_BYTES` | Largest zip an import takes; larger is 413 `file-too-large`. 1 MiB to 2 GiB. The frontend's nginx caps this one route at `NGINX_ARCHIVE_MAX_BODY_SIZE` ([Frontend container](#frontend-container)), and any ingress or gateway at its own limit: raise those with it |
| `Archives:MaxImportDocuments` | `1000` | | The most documents one import creates; the rest are left out and reported. 1 to 10,000 |
| `Archives:RetentionHours` | `24` | | How long a finished export's zip (and an import's report) is kept before it is deleted. 1 to 168 |
| `Archives:MaxConcurrentJobs` | `1` | | Exports and imports one worker process runs at once, besides `Worker:MaxConcurrentJobs`. 1 to 4. A workspace has at most two queued or running at a time (429 `archive-busy`) |

## Documents and the collab service

Document content lives in the collab service, a separate process that keeps
each document's real-time editing state. Browsers connect to it on `/collab`
with a short-lived collab token from the API (`POST
/api/workspaces/{slug}/documents/{id}/collab-token`); the API and the worker
call its internal API, which must never be reachable from outside the
cluster or compose network.

| Key | Default | Compose | Notes |
|---|---|---|---|
| `Collab:Url` | | `COLLAB_URL` (default `http://collab:8081`) | Internal base URL of the collab service (its internal API port), `http` or `https`. Never a public URL. Helm: empty means the chart's own collab Service, `http://<fullname>-collab-internal:8081` |
| `Collab:InternalSecret` | | `COLLAB_INTERNAL_SECRET` | **Secret.** Bearer token on every call to the collab service's `/internal` API. At least 32 bytes |
| `Collab:TokenSecret` | | `COLLAB_TOKEN_SECRET` | **Secret.** Signs collab tokens (HS256 over its UTF-8 bytes; 15 minutes, read-only below Edit access and for documents in the trash). At least 32 bytes, and different from `Collab:InternalSecret` |

The collab service reads the same two secrets, so both sides must have the
same values. The chart generates them on first install (48 random
characters each) and reads them back from the cluster on upgrades; with
`secrets.existingSecret`, add both keys to your Secret. Tools that render
the chart without cluster access (Argo CD, `helm template`) can't read them
back, so they would change on every render: set `secrets.collabInternalSecret`
and `secrets.collabTokenSecret`, or use `secrets.existingSecret`, there.
Generate your own with, for example, `openssl rand -hex 32`.

Left unset, the backend still starts and logs a warning, but documents
can't be created or opened for editing: those requests answer 502
`collab-unavailable`, as they do when the collab service can't be reached.
Setting `Collab:Url` without both secrets, a secret shorter than 32 bytes,
or the same value for both stops startup with an error.

### Embedded sections

A document can show a live section of another document in the same
workspace, read-only (`sectionEmbed`). Each reader sees it through their own
access to the other document; an open document checks each visible embed for
changes.

| Key | Default | Compose | Notes |
|---|---|---|---|
| `Embeds:PollSeconds` | `30` | | How often an open document checks each visible embedded section for changes: 10 to 300 seconds. A check that finds nothing new is a 304. The embed routes allow 120 requests a minute per person in all |

## Collab service

The collab service (`arxtic-collab`, Node) reads
environment variables named like the backend's keys. It needs the database
and the two secrets above; everything else has a default. An invalid value
stops it at startup with a message naming the setting.

| Env var | Default | Helm | Compose | Notes |
|---|---|---|---|---|
| `ConnectionStrings__Database` | |  | | Npgsql connection string, as the backend reads it (keys such as `Host`, `Port`, `Database`, `Username`, `Password`, `SSL Mode`, `Root Certificate`, `Maximum Pool Size`, `Timeout`, `Command Timeout`; others are ignored). Wins over the parts below. `Timeout` (default 15 seconds) bounds opening a connection and waiting for a free one; `Command Timeout` (default 30) bounds each statement: the database cancels it, and collab stops waiting 5 seconds later and closes that connection rather than reuse it |
| `Database__Host`, `__Port`, `__Name`, `__Username`, `__Password`, `__SslMode` | port `5432`, SSL mode `Prefer` | the same as the backend's | the same as the backend's | Used when `ConnectionStrings__Database` is empty. SSL modes as in Npgsql: `Prefer` uses TLS when the server offers it, `Require` encrypts without checking the certificate, `VerifyCA` and `VerifyFull` check it (against `Root Certificate`, when given) |
| `Database__MaxPoolSize` | `10` | `collab.maxPoolSize`, else `externalDatabase.maxPoolSize` | `COLLAB_DATABASE_MAX_POOL_SIZE`, else `DATABASE_MAX_POOL_SIZE` | Most database connections the collab service opens. Its own value lets a small managed database budget collab apart from the API and worker pools; when it's empty collab takes the backend's pool size |
| `Collab__InternalSecret`, `Collab__TokenSecret` | | secret keys `collab-internal-secret`, `collab-token-secret` | `COLLAB_INTERNAL_SECRET`, `COLLAB_TOKEN_SECRET` | **Secrets**, required: the same values as the backend's `Collab:InternalSecret` and `Collab:TokenSecret`, at least 32 bytes and different. The internal API compares the bearer secret in constant time; tokens are HS256 only |
| `Collab__Port` | `8080` | | | Port for WebSockets (`/collab`) and health checks. Anything else there, `/internal` included, is 404 |
| `Collab__InternalPort` | `8081` | | | Port for the internal API, which only the API and the worker should reach (the chart's NetworkPolicy admits only them). Must differ from `Collab__Port` |
| `Collab__SaveDebounceMs` | `2000` | `collab.settings.saveDebounceMs` | | A document is stored this long after edits stop... |
| `Collab__SaveMaxDebounceMs` | `10000` | `collab.settings.saveMaxDebounceMs` | | ...and at least this often while they go on. At least `SaveDebounceMs` |
| `Collab__VersionIdleMinutes` | `5` | `collab.settings.versionIdleMinutes` | | An automatic version is recorded after this long without edits... |
| `Collab__VersionMaxIntervalMinutes` | `30` | `collab.settings.versionMaxIntervalMinutes` | | ...and at least this often while people keep editing. Both accept fractions |
| `Collab__MaxConnectionMinutes` | `60` | `collab.settings.maxConnectionMinutes` | | Longest a WebSocket connection lives; the editor then reconnects with a new token. A connection also ends when its token expires (15 minutes), so this matters only if it is shorter |
| `Collab__MaxConnectionsPerUser` | `50` | `collab.settings.maxConnectionsPerUser` | | Open WebSocket connections one user may have, over all documents (each open document in each tab is one). More are refused with `too-many-connections` |
| `Collab__MaxConnectionsPerUserPerDocument` | `10` | `collab.settings.maxConnectionsPerUserPerDocument` | | Open WebSocket connections one user may have to one document |
| `Collab__HeapGuardPercent` | `70` | `collab.settings.heapGuardPercent` | | Above this share of the main thread's heap (at most 95), averaged over 2 seconds and over now too, no more documents are loaded (editors are told to try again) and open documents take no edits that grow them, so open documents can't run the service out of memory. Halfway from it to the limit, at once |
| `Collab__ConversionTimeoutMs` | `10000` | `collab.settings.conversionTimeoutMs` | | Longest an import, an export or creating a document from Markdown may take (422 past it). They run on worker threads, off the event loop. A near-cap import can take several seconds on a busy host |
| `Collab__ConversionThreads` | `2` | `collab.settings.conversionThreads` | | Conversions that run at once (1–16). Each has a 256 MB heap: the collab container needs 768 MiB (the main thread's 512 MB heap plus other memory) and 288 MiB per thread, 1344 MiB by default. The chart refuses a `collab.resources.limits.memory` below that |
| `Collab__ReaderDebounceMs` | `300` | `collab.settings.readerDebounceMs` | | People with View access read a reader document (the accepted view without comments), which follows the document: it is refreshed this long after the document stops changing... |
| `Collab__ReaderMaxWaitMs` | `2000` | `collab.settings.readerMaxWaitMs` | | ...and at most this long after the first change it hasn't shown yet, so readers see changes up to this late. At least `ReaderDebounceMs`. A refresh reads the whole document (about 20 ms at 20,000 words), and runs only while someone reads it |
| `Collab__RenderCacheEntries` | `200` | `collab.settings.renderCacheEntries` | | Public page renders kept in memory, by document and content: a render whose content didn't change (a pending suggestion or a comment doesn't change it) is answered from memory |
| `Logging__Level` | `Information` | `collab.logLevel` | `COLLAB_LOG_LEVEL` | `Debug`, `Information`, `Warning` or `Error`. Logs are JSON lines on stdout, like the API's |
| `Telemetry__OtlpEndpoint` | empty (off) | `config.telemetry.otlpEndpoint` | | Exports the collab service's metrics over OTLP, as `Telemetry:OtlpEndpoint` does the backend's (see [Telemetry](#telemetry)) |
| `Telemetry__OtlpProtocol` | `Grpc` | `config.telemetry.otlpProtocol` | | `Grpc` or `HttpProtobuf` (`/v1/metrics` is added to the endpoint) |
| `Telemetry__ServiceName` | `arxtic-collab` | `collab.extraEnv` | | `service.name`. `OTEL_RESOURCE_ATTRIBUTES`, `OTEL_EXPORTER_OTLP_HEADERS` and `OTEL_METRIC_EXPORT_INTERVAL` (milliseconds, default 60000) apply too |

Fixed limits:

- Markdown and HTML imports are at most 2 MiB (the API applies the same cap),
  Word files at most 20 MiB here (the API's `Documents:MaxDocxImportBytes`
  is usually lower; see [File storage](#file-storage)). A document that
  converts to more than 20,000 blocks (counting list items and table rows),
  or that a conversion thread runs out of memory on, is refused with 413
  `too-large-to-convert`; nothing is created.
- A patch has at most 40 edits, 64 KiB of Markdown per edit and a 512 KiB
  body, else 413.
- A document holds at most 20,000 blocks (counted as for imports), 100,000
  elements in all, 250,000 Yjs structs and 8 MiB of stored state, nested at
  most 64 levels deep. A change that would pass one is refused before it is
  applied, and the editor stops and says why; reloading drops that change. A
  document stored past one (before these limits) is read-only for everyone
  until a version is restored.
- WebSocket messages from browsers are at most 2 MiB (a larger one closes the
  connection with 1009). Before it authenticates, a connection may queue
  256 KiB and must send a valid token within 10 seconds. A connection with more
  than 16 MiB waiting to be sent to it is closed, as is one that asks for the
  whole document more than about once every 6 seconds (after a burst of 10),
  or that leaves more than 1 MiB of updates that can't apply (what they build
  on never arrived; they are dropped). A user may authenticate to a document
  about once every 2 seconds and ask it for the whole document once every 6
  (after bursts of 10), across connections. Presence messages over 64 KiB, or
  past 30 a second (after a burst of 120), are dropped, and only a user's name,
  colour and caret are relayed.
- A change route answering 503 `unavailable` has applied the change (it is
  live for editors) but not stored it yet; the store is retried. A change's
  versions (Created, Import, BeforeAi, AfterAi, Restore) are written in the
  same database transaction as the state that holds it, so they are stored
  together or not at all. Retrying the same request never applies the change
  twice, also after the document was stored and closed in between, and after
  people accepted or rejected the suggestion: every applied patch and every
  create leaves a row in `document_applied_changes`, stored with the state,
  and an accept leaves its AfterAi version. The retry returns the result (an
  accept its stored versions, a create the stored document) or 409
  `already-applied`.
- While a document holds a change that isn't stored yet, the next server
  change first tries to store it; if that still fails, it answers 503 without
  applying anything, so at most one change per document waits in memory.
- Closing a connection (an access change, the trash, deleting, the hour's
  limit) makes it read-only at once and cuts the socket off after a second.
  After an access change, tokens issued before it are refused for 16 minutes,
  for the document (one user or everyone) or, through the workspace route, for
  a user in every document of a workspace; tokens issued before the service
  started are refused too. Editors reconnect with fresh tokens on their own.
  Revocation compares the token's `iat_ms` with the time the API saved the
  change, both in milliseconds on the API's clock, so a token issued after the
  change is never refused, even in the same second. With several API
  instances, keep their hosts' clocks synchronized (NTP).

Versions are recorded automatically as above, before and after an AI change
is applied directly or accepted (`BeforeAi`, `AfterAi`), on restore (with an
automatic version of unversioned edits first), and when a document is created
or imported; naming one goes through the API.

## File storage

Files uploaded to a workspace, such as images in documents, are kept by the
storage provider. The zips of exports and imports are kept there too. A file
stays where it was stored: after a switch from `database` to `s3` or `gcs`,
older files are still served from PostgreSQL, but files in an object store
need that store to stay configured.

With more than a few people, use an object store. In PostgreSQL, files share
the disk and the backups with everything else, and a database disk that has
grown is hard to make smaller. The plan's `storage_mb`
([workspaces.md](workspaces.md#arxtics-keys)) limits how much each workspace
stores.

| Key | Default | Compose | Notes |
|---|---|---|---|
| `Storage:Provider` | `database` | `STORAGE_PROVIDER` | `database`: the bytes live in PostgreSQL (backed up with it). `s3`: any S3-compatible store. `gcs`: a Google Cloud Storage bucket |
| `Storage:MaxFileBytes` | `10485760` (10 MiB) | `STORAGE_MAX_FILE_BYTES` | Largest upload, at most 100 MiB (uploads are held in memory while they are checked). Larger files are refused with 413 `file-too-large`. Uploads also pass the frontend's nginx, which caps `/api` bodies at `NGINX_API_MAX_BODY_SIZE` (default `16m`; see [Frontend container](#frontend-container)), and any ingress or gateway body size limit: raise those past it too |
| `Storage:S3:ServiceUrl` | | `STORAGE_S3_SERVICE_URL` | Endpoint of a non-AWS store (`http://minio:9000`, `https://<account>.r2.cloudflarestorage.com`). Empty uses AWS |
| `Storage:S3:Bucket` | | `STORAGE_S3_BUCKET` | Required with `s3`. Objects are written as `files/<workspace id>/<file id>` |
| `Storage:S3:Region` | `us-east-1` | `STORAGE_S3_REGION` | The bucket's region (or the signing region of an S3-compatible store) |
| `Storage:S3:AccessKeyId` | | `STORAGE_S3_ACCESS_KEY_ID` | With the secret key. Both empty use the SDK's default credentials (for example IAM roles for service accounts) |
| `Storage:S3:SecretAccessKey` | | `STORAGE_S3_SECRET_ACCESS_KEY` | **Secret** |
| `Storage:S3:ForcePathStyle` | `false` | `STORAGE_S3_FORCE_PATH_STYLE` | Path-style URLs (`endpoint/bucket/key`), which MinIO and most self-hosted stores need |
| `Storage:Gcs:Bucket` | | `STORAGE_GCS_BUCKET` | Required with `gcs`. A private bucket in which the backend's Google credentials (Workload Identity, or `GOOGLE_APPLICATION_CREDENTIALS`) may create, read, list and delete objects |

Uploads accept PNG, JPEG, GIF and WebP images, PDF, and UTF-8 plain text,
Markdown and CSV; the type is read from the file's bytes, not from what the
browser claims, and anything else (SVG included, since it can carry script)
is refused with 415 `unsupported-file-type`. Images are served inline;
everything else is served as a download. Every file response has
`X-Content-Type-Options: nosniff` and a `sandbox` Content-Security-Policy.
The S3 client only sends and checks checksums where S3 requires them, so
MinIO and R2 work. A store that can't be reached answers 502
`storage-unavailable`; deleting a document for good also deletes its files'
objects (a failure there leaves the object, logged).

Setting `s3` or `gcs` without a bucket, a service URL that isn't http(s),
only one of the two keys, or a size cap outside 1 byte to 100 MiB stops
startup.

Word files (`.docx`) import with their own cap:

| Key | Default | Compose | Notes |
|---|---|---|---|
| `Documents:MaxDocxImportBytes` | `10485760` (10 MiB) | `DOCUMENTS_MAX_DOCX_IMPORT_BYTES` | Largest Word file imported, at most 20 MiB (larger is refused at startup); 413 `file-too-large` past it. Markdown and HTML imports stay at 2 MiB. The collab service converts it with its own caps: at most 1,000 ZIP entries, 64 MiB uncompressed and a compression ratio of 100 per entry (413 `too-large-to-convert`), 50 images and 20 MiB of images, and the usual 20,000 blocks and `Collab__ConversionTimeoutMs`. Each image is stored as a file of the new document, so `Storage:MaxFileBytes` applies to it (a larger one is left out, with a warning). Imports also pass the frontend's nginx (`NGINX_API_MAX_BODY_SIZE`, default `16m`) |


A DOCX export embeds the images the document shows, up to 20 MiB of them;
the rest become a placeholder line.

Document versions are kept for as long as the document exists unless a retention is set. Then the worker's daily
pruning deletes versions older than it, keeping each document's latest `VersionsKeptPerDocument` and every named
version (a pruned version can no longer be viewed or restored):

| Key | Default | Compose | Notes |
|---|---|---|---|
| `Documents:VersionRetentionDays` | empty (keep every version) | | Days a version is kept, 1 to 36,500 |
| `Documents:VersionsKeptPerDocument` | `50` | | Newest versions of each document kept however old, 1 to 100,000 |

Uploads and imports are checked against the caller's role before their body
is read, and are limited per user (60 uploads and 20 imports a minute;
past that, 429 `rate-limited` with `Retry-After`). Exports, which the collab
service converts on the same small pool, are limited to 10 a minute per user,
and collab tokens to 30 a minute per user and document. A stored file's name gets the extension of its detected type
(`page.html` sent as text is saved as `page.html.txt`, a PNG named `x.html`
as `x.png`), and Unicode format characters such as bidi overrides are
removed from names.

With the Helm chart's `networkPolicy.enabled`, the API and worker reach the
internet through `allowExternalEgress`. An S3 store inside the cluster (such
as MinIO) needs its own `networkPolicy.extraEgress` rule to its pods, since
some network plugins don't apply `ipBlock` rules to pod addresses:

```yaml
networkPolicy:
  extraEgress:
    - to:
        - namespaceSelector:
            matchLabels: { kubernetes.io/metadata.name: storage }
          podSelector:
            matchLabels: { app: minio }
      ports:
        - { protocol: TCP, port: 9000 }
```

## Sharing, signed links and public pages

Links that work without signing in are signed with [`App:SigningSecret`](shared-settings.md#server), with a key of its
own for each purpose, so a signature for one never works for another. Signed file URLs (`/api/files/{id}?exp=&sig=`) load images
in the editor and in HTML exports without a bearer token; each works until it
expires, even if the person loses access meanwhile. Public pages
(`/p/{token}`, served by `GET /api/public/{token}`) need the workspace's plan
to include `public_pages` ([workspaces.md](workspaces.md#arxtics-keys)), are
never indexed and revalidate on every poll ([behind a
proxy](self-hosting.md#public-pages-behind-a-proxy)).

| Key | Default | Compose | Notes |
|---|---|---|---|
| `Files:SignedUrlMinutes` | `15` | | How long a signed URL from `files/sign` lasts: 1 to 1440 minutes |
| `Files:ExportUrlDays` | `7` | | How long images in an HTML export keep loading: 1 to 7 days |
| `Public:RequestsPerMinutePerIp` | `120` | | Requests to `/api/public/**` (pages and their images) per client address and minute, then 429 `rate-limited`. The client address follows `ForwardedHeaders:*`, like every other limit |
| `Public:PollSeconds` | `30` | | How often an open public page checks for changes: 10 to 300 seconds. A check that finds nothing new is a 304 |

The chart generates `signing-secret` on first install (48 random characters)
and keeps it on upgrades, like the collab secrets; with
`secrets.existingSecret`, add the key yourself.

## Agents and MCP

Agents and the [assistant](#assistant) work through one tool layer, which runs the
API's own commands as the person, so the person's role, the workspace's plan and the API's rate limits apply to them
unchanged.

Agents (Claude Code, Codex, any MCP client) connect to the MCP server at `/mcp` (Streamable HTTP, stateless: every
request carries its token, and there is no standalone GET stream). It offers the tool layer's tools only, acting for
one person in one workspace with what they may do there today. People create [API keys](agents.md#api-keys) at
`/settings/api-keys` for MCP and [selected HTTP routes](agents.md#http-api). Keys expire after
1–365 days (default 90), with up to 20 active keys per person per workspace.
Every request checks the key again: revoking it, removing its person from the workspace, deleting the workspace or a
plan without `agents` ([workspaces.md](workspaces.md#arxtics-keys)) stops it. A key's scopes are narrowed to its
person's role on each call, so a demoted Member's key only reads. Before a key is used, the API asks Accounts for its
person's workspaces, at most every 10 minutes in each process, so a change there reaches the key within 10 minutes;
while Accounts can't be reached, keys get 503 `accounts-unavailable`. Each tool call is logged (tool, user, workspace,
key ID, outcome, time); keys, inputs and outputs never are.

People can also connect an assistant through Accounts instead of making a key
([Set up your assistant](connect.md)). That has to be [turned on in Accounts](connect.md#turn-it-on-for-an-installation), which
checks every connected request.

[Features](shared-settings.md#features) turn keys, `/mcp` and connected assistants off, and
[`RateLimits:*`](shared-settings.md#server) sets how many requests they may make. One more setting is Arxtic's:

| Key | Default | Notes |
|---|---|---|
| `Tools:MaxResultBytes` | `262144` | The most one tool result may hold, its structured JSON and its text together, in bytes, for MCP and the assistant alike. A longer document is read a page at a time, and a longer list is cut and says so. 65536 to 4194304 |

MCP requests are at most 1 MiB. The bundled nginx and the chart's Ingress and HTTPRoute route exactly `/mcp` and
`/.well-known/oauth-protected-resource` to the backend. Live section tools can trigger updates under the same metering and plan
limits as in the app.

## Assistant

The editor's **Assistant** tab answers questions about a document and its sources, refines a selection, drafts
new documents and proposes live sections. It needs AI on (`Ai:Provider`) and, per workspace, the `ai` feature;
its model calls are metered as `ai_tokens`, charged to the person who asked. It runs in the API process (not
the worker), reads only what that person can read through the tool layer's Read tools ([Agents and
MCP](#agents-and-mcp)), and its changes are always suggestions. `/api/config`
reports `settings.assistant`.

| Key | Default | Notes |
|---|---|---|
| `Assistant:Enabled` | `true` | `false` turns the assistant off even with AI on (its routes answer 404 `feature-disabled`) |
| `Assistant:MaxSteps` | `6` | Tool steps (reading the document, a section, a source, searching) per request; then one final step without tools. 0 to 20 |
| `Assistant:MaxModelCalls` | `8` | Model calls per request, repairs of unusable replies included. 1 to 40 |
| `Assistant:MaxPromptTokens` | `60000` | Prompt tokens per request over all its calls (each call sends the steps so far); results are cut to fit. 4000 to 2,000,000 |
| `Assistant:RequestsPerHour` | `30` | Requests one person may start per hour; then 429 `rate-limited`. A person also has one request running at a time. 1 to 10,000 |
| `Assistant:MaxModelCallsPerWorkspacePerDay` | `500` | The assistant's model calls per workspace per UTC day, failed calls and repairs included, counted apart from live sections' cap; then 402 `limit-reached`. `0` means no cap; up to 1,000,000 |
| `Assistant:MaxConcurrentRuns` | `4` | Requests running at once per API process; up to three times as many more wait, and past that a request gets 429. 1 to 64 |
| `Assistant:SourceTokenBudget` | `6000` | Tokens one source, or one page of a document, adds to the prompt; longer ones are read a part at a time. 500 to 200,000 |

For a workspace with unlimited `usage` in its [operator grant](workspaces.md#usage), the hourly request limit and daily model call cap
do not apply. The one-request-at-a-time rule, queue size and per-request limits still apply.

Each request also ends within 120 seconds, a prompt is at most 4,000 characters, a selection at most 40 blocks,
and each call asks for at most 16,384 output tokens. Requests left running by a stopped API process are marked
failed a few minutes later, and requests are deleted after 30 days. An invalid value stops startup.

### Ask your workspace

**Ask your workspace** answers a question from the workspace's documents (or one project's), citing the blocks it
used: the Ask page, reached from the command palette (Mod+K) and the search page. It is one of the assistant's
requests, so it needs AI and `Assistant:Enabled` too, shares the assistant's limits above (requests per hour, one
running request per person, the workspace's daily model calls) and is metered the same way. Viewers can't use it.
The passages come from the workspace's full-text search and, with [retrieval](#retrieval) on, from what documents
mean. `/api/config` reports `settings.answers`. The MCP tool `find_passages` returns the same passages without a model,
for agents.

| Key | Default | Compose | Notes |
|---|---|---|---|
| `Answers:Enabled` | `true` | `ANSWERS_ENABLED` | `false` turns Ask your workspace off while the assistant stays (`/ask` answers 404 `feature-disabled`) |
| `Answers:MaxDocuments` | `8` | | Documents a question reads, best matches first. 1 to 30 |
| `Answers:PassageTokenBudget` | `8000` | | Tokens of passages one question adds to the prompt (about four characters each), never more than a third of `Assistant:MaxPromptTokens`. 1,000 to 200,000 |

## Database

The settings are in [shared settings](shared-settings.md#database). Migrations
create the database if it doesn't exist (the user then needs the `CREATEDB`
privilege; otherwise create the database first).

The chart's `database.migrate` maps onto this:

| `database.migrate` | Behaviour |
|---|---|
| `auto` (default) | `startup` with the bundled PostgreSQL, `job` with an external database |
| `job` | A pre-install/pre-upgrade hook Job runs `Database:Migrate=only`; API pods use `skip` |
| `startup` | API pods migrate when they start |
| `skip` | Nothing runs migrations; you do |

The hook Job gets the database's settings and nothing
else. It runs as its own ServiceAccount, `database.migrationJob.serviceAccount.name`
(default `<fullname>-migrate`), without `serviceAccount.annotations`, or as
an existing one when `serviceAccount.create` is false. See
[self-hosting.md](self-hosting.md#secrets).

## Telemetry

Traces and metrics of the API and the worker, exported over OTLP to an OpenTelemetry collector (which forwards them to
Prometheus, Grafana, Jaeger, a cloud's monitoring or anything else that reads OTLP). Off until `Telemetry:OtlpEndpoint`
is set; nothing is collected then.

| Key | Default | Notes |
|---|---|---|
| `Telemetry:OtlpEndpoint` | empty (off) | The collector, an absolute `http` or `https` URL without credentials, such as `http://otel-collector:4317` |
| `Telemetry:OtlpProtocol` | `Grpc` | `Grpc` (usually port 4317) or `HttpProtobuf` (usually 4318; `/v1/traces` and `/v1/metrics` are added to the endpoint) |
| `Telemetry:TraceSampleRatio` | `1` | The share of traces kept, 0 to 1. A request that arrives with a sampled trace context is always kept |
| `Telemetry:ServiceName` | by role | `service.name`: `arxtic-api`, `arxtic-worker` or `arxtic` (`App:Role=all`). The version and the host name are attributes too; `OTEL_RESOURCE_ATTRIBUTES` adds more |

The exporter's standard variables also apply: `OTEL_EXPORTER_OTLP_HEADERS` for a collector that wants an API key
(in the chart, `backend.extraEnv` and `worker.extraEnv` from a Secret) and `OTEL_EXPORTER_OTLP_TIMEOUT`.

What is collected:

- **Traces**: every request except `/health/*`, named by its route (`GET api/workspaces/{slug}/documents`); its
  `url.path` is the route's template and its query is dropped, since paths and queries can carry secrets (share links,
  hook URLs). Outgoing HTTP calls (sources, connectors, the AI provider, the collab service, Accounts; their
  queries redacted), database commands (Npgsql: SQL text without parameter values), each job attempt
  (`job runsection`) and each model call (`chat <model>`, with the provider and token counts, never the prompt or
  the reply).
- **Metrics**: ASP.NET Core and HttpClient (`http.server.request.duration`, ...), Npgsql (connections, commands), the
  .NET runtime (GC, heap, thread pool), the time and tokens of each model call, metered or not
  (`gen_ai.client.operation.duration`, `gen_ai.client.token.usage`), and Arxtic's own meter `Arxtic`:

| Metric | Tags | What it counts |
|---|---|---|
| `arxtic.jobs`, `arxtic.job.duration` (s) | `arxtic.job.kind` (`checksource`, `runsection`, `embedsnapshot`, `exportarchive`, `importarchive`), `arxtic.job.outcome` (`done`, `retried`, `failed`, `refused`, `postponed`, `no_handler`, `superseded`) | Each job attempt the worker finished. A superseded attempt lost its claim before saving the outcome. |
| `arxtic.job.queue.size` | `arxtic.job.kind`, `arxtic.job.state` (`due`: a worker may claim it now, `scheduled`: waiting for a retry, a postponement or its time, `running`) | The job queue, as the worker counts it every 30 seconds. Every worker replica reports the same queue: take the maximum over replicas, not the sum |
| `arxtic.job.queue.oldest_wait` (s) | `arxtic.job.kind` | How long the longest-waiting due job has been due (0 when none is). When it keeps growing, the workers can't keep up: add replicas or raise `Worker:MaxConcurrentJobs` (`Archives:MaxConcurrentJobs` for exports and imports) |
| `arxtic.source.checks`, `arxtic.source.check.duration` (s) | `arxtic.connector` (`webpage`, `github`, ...), `arxtic.check.reason` (`schedule`, `manual`, `firstfill`, `webhook`), `arxtic.check.outcome` (`changed`, `unchanged`, `failed`, `busy`) | Each source check |

Tags never carry names, content, URLs or IDs other than a span's own job ID.

The collab service exports metrics (no traces) to the same collector, as `service.name` `arxtic-collab`. The chart
passes it `config.telemetry.otlpEndpoint` and `otlpProtocol`; under compose, give the `collab` service the same
`Telemetry__*` variables as the backend in an override file ([its settings](#collab-service)). Its meter is
`Arxtic.Collab`:

| Metric | Tags | What it counts |
|---|---|---|
| `arxtic.collab.documents` | `arxtic.document.kind` (`doc`, `view`: a reader document) | Documents loaded in memory |
| `arxtic.collab.connections` | | Open WebSocket connections |
| `arxtic.collab.documents.unstored` | | Documents whose last store failed: their changes are only in memory until a retry stores them. Alert when it stays above 0 |
| `arxtic.collab.heap.used` | | The share of the heap in use, 0 to 1, which `Collab__HeapGuardPercent` compares against |
| `arxtic.collab.stores`, `arxtic.collab.store.duration` (s) | `arxtic.store.outcome` (`stored`, `deleted`: the document was gone, `failed`) | Each store of a document's state, projection and versions |
| `arxtic.collab.closes` | `arxtic.collab.close_reason` (the reason the client is told: `permission-denied`, `token-expired`, `too-many-connections`, `rate-limited`, `too-slow`, `unavailable`, ...) | Connections refused or closed by the service, not those the client closed |

Its tags carry no document, user or workspace ID either.

## Worker

Tuning for the background worker. The defaults suit most installs.

| Key | Default | Notes |
|---|---|---|
| `Worker:PollIntervalMs` | `5000` | How long the worker waits before it looks again when no job is queued. While jobs are waiting it runs them one after another |
| `Worker:SweepIntervalMs` | `60000` | How often it runs its scheduled sweeps, which enqueue the jobs that are due |
| `Worker:StuckJobTimeoutMinutes` | `15` | A running job whose worker hasn't written its heartbeat (every quarter of this) for so long is queued again, or fails. 0 or less means the default |
| `Worker:FailureBackoffMinutes` | `15` | How long a sweep waits after a failure before it tries the same work again |
| `Worker:MaxConcurrentJobs` | `1` | How many jobs one worker process runs at once, 1 to 16 |
It must be longer than the 10 minutes for which a job's usage reservation is
reused (startup fails otherwise), so a requeued job never runs on a reservation its first run may
still commit.

Source fetches have fixed limits, so one slow source can't hold the worker.
Each source gets 2 minutes to fetch. API, RSS and web page requests get 10
seconds per hop (up to three redirects), headers and body together, and at
most 1.5 MB (web pages: `Sources:WebPage:MaxBytes`); GitHub requests get 30
seconds each and at most 16 MB; Google, Notion, Confluence, Slack, Jira and Linear
requests 30 seconds and 1.5 MB each. A source that runs
out of time fails like any other fetch: the job records the error and uses
the source's last successful update.

## Frontend container

Preserve `Host` including its port at the edge and overwrite `X-Forwarded-Proto` with the original
`https` or `http` scheme. The app ignores `X-Forwarded-Host`. HTTPS responses from the frontend
and the non-development API set one year of HSTS including subdomains. The frontend uses
`Cross-Origin-Opener-Policy: same-origin-allow-popups` to support sign-in windows.

The chart adds the origin of `config.accounts.issuer` to `connect-src`, since the web app signs in there. If you run the
frontend separately, set `CSP_CONNECT_SRC` to it.

The web app image (nginx) takes these environment variables. The chart sets
them; compose sets `API_UPSTREAM`, `COLLAB_UPSTREAM`,
`NGINX_API_MAX_BODY_SIZE`, `NGINX_HOOKS_MAX_BODY_SIZE`, `NGINX_ARCHIVE_MAX_BODY_SIZE` and
`NGINX_COLLAB_MAX_CONNECTIONS_PER_IP`.

| Variable | Default | Helm | Notes |
|---|---|---|---|
| `API_UPSTREAM` | empty | `frontend.apiUpstream` | Backend base URL (`scheme://host:port`). When set, nginx proxies `/api/` to it with buffering off for event streams. Empty returns 404 for that path, for setups where an Ingress or HTTPRoute routes them. The chart points it at the backend Service when neither is enabled. nginx resolves the name at request time and does not use DNS search domains, so use a fully qualified name in Kubernetes |
| `COLLAB_UPSTREAM` | empty | `frontend.collabUpstream` | Collab service base URL. When set, nginx proxies the `/collab` WebSocket to it, on exactly that path, with hour-long timeouts; the collab service's internal API is never proxied. Empty returns 404 for `/collab`, for setups where an Ingress or HTTPRoute routes it. The chart points it at the collab Service when neither is enabled. Use a fully qualified name in Kubernetes |
| `NGINX_API_MAX_BODY_SIZE` | `16m` | `frontend.apiMaxBodySize` | Largest request body for `/api/` (nginx size syntax: `16m`, `64m`). Raise it with `Storage:MaxFileBytes` for larger uploads; an Ingress has its own limit (ingress-nginx: `proxy-body-size`). Compose reads `NGINX_API_MAX_BODY_SIZE` from `.env` |
| `NGINX_HOOKS_MAX_BODY_SIZE` | `16m` | `frontend.hooksMaxBodySize` | Largest request body for the source hooks under `/api/hooks/` ([Source hooks](#source-hooks)). That location also limits requests per client address (5 a second, bursts of 60, then 429), and isn't written to the access log or, except critical errors, the error log, since a hook's URL may carry its secret. The backend caps bodies at `Sources:Hooks:MaxBodyBytes` too. Compose reads it from `.env` |
| `NGINX_ARCHIVE_MAX_BODY_SIZE` | `101m` | `frontend.archiveMaxBodySize` | Largest request body for a zip import (`POST /api/workspaces/{slug}/projects/{id}/import`, [Zip export and import](#zip-export-and-import)), streamed to the backend unbuffered. Keep it a little above `Archives:MaxImportBytes` (the form adds a few hundred bytes); the default suits the default 100 MiB. Compose reads it from `.env` |
| `NGINX_COLLAB_MAX_CONNECTIONS_PER_IP` | `50` | `frontend.collabMaxConnectionsPerIp` | Open `/collab` WebSockets per client address while nginx proxies `/collab`; more get 429. Behind your own reverse proxy every browser has the proxy's address, so raise it to cover everyone editing at once (or limit per client in that proxy). An Ingress or HTTPRoute that routes `/collab` itself needs its own limit. Compose reads it from `.env` |
| `CSP_CONNECT_SRC` | empty | derived, plus `frontend.csp.connectSrc` | Extra `connect-src` sources: the origin of `Accounts:Issuer`. The editor's same-origin `ws:`/`wss:` connection to `/collab` needs nothing here |
| `CSP_FRAME_SRC` | empty | `frontend.csp.frameSrc` | Extra `frame-src` sources |
| `CSP_SCRIPT_SRC` | empty | `frontend.csp.scriptSrc` | Extra `script-src` sources |

The default Content-Security-Policy is `default-src 'self'` with
`script-src 'self'`, local fonts (`font-src 'self'`), `img-src` allowing
`https:` (provider avatars), and `frame-ancestors 'self'`.

With `API_UPSTREAM` set, nginx also proxies the public pages' API
`/api/public/` (5 requests a second per client address, with a burst of 60,
then 429; the API has its own per-address limit), the MCP endpoint `/mcp` (at
most 1 MiB per request) and `/.well-known/oauth-protected-resource` to the
backend. Public pages themselves, `/p/<token>`, are the app shell, sent with
`X-Robots-Tag: noindex, nofollow`, `Referrer-Policy: no-referrer` and
`Cache-Control: no-cache`. Behind your own reverse proxy every browser has the
proxy's address, so the `/api/public/` limit is shared: limit per client in
that proxy.

## Helm Secret keys

The chart reads secrets from one Secret: `secrets.existingSecret`, or a
Secret it creates from the `secrets.*` values. A key marked as required for a
setting is referenced as non-optional, so pods can't start without it. When
the chart creates the Secret, rendering fails if a required value is empty;
with `secrets.existingSecret` the install notes list the keys your values
need.

| Key | Value when the chart creates the Secret | Used for | Required |
|---|---|---|---|
| `database-password` | `secrets.databasePassword` (bundled PostgreSQL: generated once if empty) | `Database:Password` | Yes |
| `ai-api-key` | `secrets.aiApiKey` | `Ai:ApiKey` | With `ai.provider=gemini` or `anthropic`; optional for `openai` |
| `github-app-client-secret` | `secrets.githubAppClientSecret` | `GitHub:App:ClientSecret` | With `github.app` |
| `github-app-private-key` | `secrets.githubAppPrivateKey` | `GitHub:App:PrivateKey` | With `github.app` |
| `github-app-webhook-secret` | `secrets.githubAppWebhookSecret` | `GitHub:App:WebhookSecret` | With `github.app` |
| `google-client-secret` | `secrets.googleClientSecret` | `Sources:Google:ClientSecret` | With `sources.google.clientId` |
| `inbound-email-secret` | `secrets.inboundEmailSecret` | `Sources:InboundEmail:Secret` | With `sources.inboundEmail.format` `postmark` or `mime` |
| `inbound-email-mailgun-signing-key` | `secrets.inboundEmailMailgunSigningKey` | `Sources:InboundEmail:MailgunSigningKey` | With `sources.inboundEmail.format` `mailgun` |
| `accounts-client-secret` | `secrets.accountsClientSecret` | `Accounts:ClientSecret` | Yes |
| `collab-internal-secret` | `secrets.collabInternalSecret` (generated once if empty) | `Collab:InternalSecret` | Yes |
| `collab-token-secret` | `secrets.collabTokenSecret` (generated once if empty) | `Collab:TokenSecret` | Yes |
| `storage-s3-secret-access-key` | `secrets.storageS3SecretAccessKey` | `Storage:S3:SecretAccessKey` | With `storage.s3.accessKeyId` |
| `signing-secret` | `secrets.signingSecret` (generated once if empty) | `App:SigningSecret` | Yes. All API and worker replicas need the same stable secret. |
| `previous-signing-secret-0` to `-2` | `secrets.previousSigningSecrets` (in order) | `App:PreviousSigningSecrets` | No |
| `retrieval-api-key` | `secrets.retrievalApiKey` | `Retrieval:ApiKey` | With `retrieval.provider=gemini` when `ai.provider` isn't `gemini`; optional otherwise |
| `linear-client-secret` | `secrets.linearClientSecret` | `Sources:Linear:ClientSecret` | With `sources.linear.clientId` |
| `notion-client-secret` | `secrets.notionClientSecret` | `Sources:Notion:ClientSecret` | With `sources.notion.clientId` |
| `slack-client-secret` | `secrets.slackClientSecret` | `Sources:Slack:ClientSecret` | With `sources.slack.clientId` |
| `slack-signing-secret` | `secrets.slackSigningSecret` | `Sources:Slack:SigningSecret` | No (optional key; it turns on the Slack app's Events hook) |

An external database password can instead come from its own Secret with
`externalDatabase.existingSecret` and `externalDatabase.passwordKey`.
