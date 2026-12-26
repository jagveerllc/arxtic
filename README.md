# Arxtic

[![License: AGPL-3.0-only](https://img.shields.io/badge/license-AGPL--3.0--only-blue.svg)](LICENSE)

Arxtic is a collaborative document editor in which **parts of a document keep
themselves current**.

Write documents together in real time. Then make any part of one a **live
section**: link it to sources (web pages, GitHub repositories, Google Drive,
Notion, Confluence, Slack, Jira, Linear, email, RSS feeds, APIs, uploaded files, notes, or
other live sections). With AI enabled, give it an instruction and review
suggested changes with citations. Without AI, you can track changes with
**Watch** or collect new feed entries with **Add new items**.

- A real-time editor: headings, lists, tables, images, Mermaid diagrams,
  whiteboards, callouts, mentions, find and replace, presence and carets, and a version
  history you can compare and restore
- Comments with replies and @mentions, a suggesting mode for people, an inbox,
  Word (.docx) import and export, and printing to
  PDF
- Share a document with people or groups to view, comment or suggest, restrict it
  to the people added to it, give signed-in readers a link, or publish a
  read-only public page
- An assistant that answers questions about a document or across a workspace
  with citations, rewrites a selection, drafts documents and proposes live
  sections for review
- [API keys](docs/agents.md#api-keys) for one workspace. Use them with the [HTTP API](docs/agents.md#http-api) or MCP.
- [Connections](docs/connect.md) for ChatGPT, Claude, Gemini, Codex and Claude Code.
  Create projects and documents, compare versions, propose or apply changes
  and update live sections within the permissions you grant.
- Live sections in three modes: **Keep current** (stays true to its sources),
  **Add new items** (adds new feed entries and releases, keeps the old ones)
  and **Watch** (never edits; tells you when what you wrote may be out of date)
- Every AI change is a suggestion with word-level insertions and deletions and
  the source excerpts behind it; accept or reject it block by block, or opt a
  section in to applying changes automatically, with guardrails
- Sources are checked on an interval, or at once through a hook (a webhook, the
  GitHub App, Slack's events, mail arriving), and a section only runs when its
  inputs actually changed: no change, no model call ([connectors](docs/connectors.md))
- Show a live section in other documents, read-only and kept current, each
  reader seeing only what they may see
- Templates for sales battlecards, help articles, vendor registers, investor
  updates and runbooks, each with a sample to look at, and for project status
  pages, research digests, release notes, policy pages, team digests from Slack,
  sprint status from Jira or Linear, and more
- A personal workspace for everyone, and teams with Owner, Admin, Member and
  Viewer roles, kept in Accounts with their plans and usage
  ([workspaces](docs/workspaces.md))
- A choice of AI providers (Gemini, Anthropic, Vertex AI or any
  OpenAI-compatible API, including local models); without one it's still a
  collaborative editor

## Quick start

Arxtic runs with **Accounts**, which holds people, teams, plans and usage.
Accounts' development stack starts the two together, already connected, on one
machine. With its checkout next to this one:

```bash
make -C ../accounts/dev up
make -C ../accounts/dev seed   # people, a team and plans to sign in with
```

It prints every address and login. Sign in, create a project, open
**New document** and follow [Getting started](docs/getting-started.md).

To run Arxtic against an Accounts you already have, copy `.env.example` to
`.env`, fill in its **Accounts** and **Secrets** parts and run
`docker compose up -d --build --wait`. The images build with shared packages
from a private registry until those are published: with access to it, run
`python3 -I cloudbuild/packages.py` and `export NPMRC="$HOME/.npmrc"` first.
Set `POSTGRES_PASSWORD` before the first start: it only applies when the
database volume is created.

To try AI, set `AI_PROVIDER=gemini` and `AI_API_KEY` to a key from
[Google AI Studio](https://aistudio.google.com/apikey) (or point it at a local
model, see [configuration](docs/configuration.md#using-a-local-model-with-ollama)).
Watch sections and the built-in format for Add new items both work without AI.

## Install on Kubernetes

Build the three images from one checkout, push them under one tag to a registry
your cluster can read, and install `charts/arxtic` with your Accounts settings.
[docs/self-hosting.md](docs/self-hosting.md) has the values file to start from,
and covers the database, Ingress or Gateway API with WebSockets, secrets,
storage, backups and upgrades.

## Configuration

Everything is configured at runtime through environment variables, Helm values
or an optional JSON file; nothing is baked into the images. Accounts and three
secrets are required. AI, S3 storage, connectors, source hooks, inbound email,
retrieval and links are off until you set them; API keys and MCP are on.
[Shared settings](docs/shared-settings.md) has Accounts, the name and look,
links and proxies, and [docs/configuration.md](docs/configuration.md) every
other setting, each with its environment variable, Helm value and secret key.

## Development

Install the .NET 10 SDK, Node.js 22 (22.22.3 or newer in the 22.x line)
and Docker, and follow the [development setup](CONTRIBUTING.md#development-setup).

Run the unit tests with `./test.sh` (backend, frontend, collab service, and the
e2e stubs); `ARXTIC_FUZZ_SELECTORS=1000000 ./test.sh` also runs the full
million-selector web page fuzz instead of the default 100,000.
The end-to-end suite runs against a compose stack: see
[test/e2e/README.md](test/e2e/README.md). The repository layout:

```text
backend/            .NET 10 API and worker (Clean Architecture: Api, Application, Domain, Infrastructure, Tests)
spa/arxtic/         Angular 22 web app with the Tiptap editor
collab/             Collab service (Node.js 22.22.3+ (22.x) or 24.15+ (24.x), Hocuspocus): real-time editing, document content, versions
packages/doc-core/  Document schema, Markdown, projections and patches, shared by the web app and the collab service
templates/          Built-in document templates
eval/               Evaluations for AI patches, the assistant and workspace answers
test/               End-to-end tests, stub model and connector stub
docker/             Dockerfiles and the frontend's nginx configuration
charts/arxtic/      Helm chart
docs/               Getting started, product spec, configuration, self-hosting, connectors, workspaces, agents and contracts
```

The product is described in [docs/ARXTIC.md](docs/ARXTIC.md) and the guides it lists, and the
interfaces between its parts in [docs/CONTRACTS.md](docs/CONTRACTS.md).
Why it's built this way is in [docs/DECISIONS.md](docs/DECISIONS.md),
and what's still open in [docs/FOLLOW-UPS.md](docs/FOLLOW-UPS.md).
Contributions are welcome; see [CONTRIBUTING.md](CONTRIBUTING.md).

## Security

Please report vulnerabilities privately as described in
[SECURITY.md](SECURITY.md).

## License

Copyright (C) 2026 The Arxtic Authors.
SPDX-License-Identifier: `AGPL-3.0-only`

Arxtic is licensed under the [GNU Affero General Public License, version 3
only](LICENSE) (not "or any later version"); see [NOTICE](NOTICE).
If you run a modified version as a network service, the AGPL requires you to
offer its source code to the service's users.
