# Arxtic

[![License: AGPL-3.0-only](https://img.shields.io/badge/license-AGPL--3.0--only-blue.svg)](LICENSE)

Arxtic is a document editor for teams in which **parts of a document keep themselves current**. Connect a section to its
sources, and when one changes, Arxtic suggests the edit and shows the quote behind it.

**[Open Arxtic](https://app.arxtic.ai) · [Website](https://arxtic.ai) · [Getting started](docs/getting-started.md) · [Run it yourself](#run-it-on-your-computer)**

![A sales battlecard in Arxtic. A price in it has changed at its source, and the panel beside it shows the suggested edit, the quote and buttons to accept or reject it.](.github/screenshot.webp)

## What it does

- **Live sections** stay true to their sources, collect new entries from a feed, or only tell you when what you wrote may
  be out of date ([how](docs/live-sections.md)).
- **You decide.** An AI change is a suggestion, word by word, with its source. A section applies changes by itself only if
  you tell it to.
- **Many sources**: web pages, GitHub, Google Drive, Notion, Confluence, Slack, Jira, Linear, email, RSS, APIs, files and
  notes ([connectors](docs/connectors.md)).
- **Writing together** in real time, with comments, suggestions, tables, diagrams, whiteboards, versions to compare and
  restore, and Word import and export ([writing](docs/writing.md)).
- **Sharing** with people, groups, a link or a public page ([sharing](docs/sharing.md)).
- **An assistant** that answers questions about a document or the whole workspace with citations, and drafts new ones.
- **Your own tools**: an HTTP API, and an MCP server for ChatGPT, Claude, Gemini and others ([connect](docs/connect.md)).
- **Your choice of AI**: Gemini, Vertex AI, Anthropic, or any API like OpenAI's, a model on your own machine included. Without
  one it is still a full editor.

## How it fits together

```mermaid
flowchart LR
  people([People]) --> web[Web app<br>Angular]
  tools([Assistants, scripts]) -- MCP, HTTP --> api
  web --> api[API<br>.NET]
  web -- WebSocket --> collab[Collab service<br>Node.js, Yjs]
  api --> accounts[Accounts<br>sign-in, teams, plans]
  api --> collab
  worker[Worker<br>.NET] -- suggestions --> collab
  sources([Sources]) --> worker
  worker --> ai([AI model])
  api & worker & collab --> db[(PostgreSQL)]
```

## Run it on your computer

You need Docker with Compose v2, Make and Node.js 22.22.3+ (22.x) or 24.15+ (24.x). Arxtic runs next to
[Accounts](https://github.com/jagveerllc/accounts), which signs people in and keeps their teams and plans, so its
repository starts both:

```bash
git clone https://github.com/jagveerllc/accounts.git
git clone https://github.com/jagveerllc/arxtic.git
make -C accounts/dev up APPS=arxtic    # builds everything from source, so the first time takes a while
make -C accounts/dev seed           # people, a team and plans
```

Open <http://localhost:17610> and sign in as `alice@example.com` with the password `dev-password-alice`.
Choose **Show me a sample**: it writes a document whose source has just changed, with a suggested edit to accept or reject. AI
answers come from a stand-in here. Set `GEMINI_API_KEY` before `make up` for real ones.

`make -C accounts/dev down` stops it and keeps the data.

## Read on

- [What Arxtic is](docs/ARXTIC.md), with all its guides.
- [Self-hosting](docs/self-hosting.md) with Helm, [Arxtic settings](docs/configuration.md) and [shared settings](docs/shared-settings.md).
- [How the parts talk to each other](docs/CONTRACTS.md), [why it is built this way](docs/DECISIONS.md) and
  [what is still open](docs/FOLLOW-UPS.md).
- [Changelog](CHANGELOG.md): what changed in each release. [Upgrades](docs/self-hosting.md#upgrades-and-migrations) says how to take one.
- [Contributing](CONTRIBUTING.md): the development setup, the tests and how to send a change.
- [Security](SECURITY.md): how to report a vulnerability in private. Fixes go into the latest release.

## License

Arxtic is free software under the [GNU Affero General Public License, version 3 only](LICENSE) ([NOTICE](NOTICE)). You may run
it, change it and charge for it. If people use your changed version over a network, offer them its source code: the
**Source code** link in the footer is there for that ([setting](docs/shared-settings.md)). The parts it shares with other apps
are in [packages](https://github.com/jagveerllc/packages), under the same license.

The name and the logo aren't covered by the license. [TRADEMARKS.md](TRADEMARKS.md) says how you may use them.
