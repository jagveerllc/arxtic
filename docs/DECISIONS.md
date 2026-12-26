# Decisions

Why Arxtic is shaped the way it is: the choices behind its architecture and its defaults, what each one decided, why,
and what follows from it. What the product does is in [ARXTIC.md](ARXTIC.md), the interfaces between its parts in
[CONTRACTS.md](CONTRACTS.md), and what is still open in [FOLLOW-UPS.md](FOLLOW-UPS.md).

- [Living documents and live sections](#living-documents-and-live-sections)
- [Tiptap and Yjs, with a Node collab service](#tiptap-and-yjs-with-a-node-collab-service)
- [Every AI change is a tracked suggestion with citations](#every-ai-change-is-a-tracked-suggestion-with-citations)
- [Modes and trust levels](#modes-and-trust-levels)
- [MCP and the assistant share one tool layer](#mcp-and-the-assistant-share-one-tool-layer)
- [Connected accounts belong to the project](#connected-accounts-belong-to-the-project)
- [A GitHub App instead of an OAuth app](#a-github-app-instead-of-an-oauth-app)
- [Hooks are off by default](#hooks-are-off-by-default)
- [Embeddings without pgvector](#embeddings-without-pgvector)
- [Embedded sections are a read-only mirror](#embedded-sections-are-a-read-only-mirror)
- [Smaller decisions](#smaller-decisions)

## Living documents and live sections

**Decision.** Arxtic is a collaborative document editor in which chosen parts of a document, **live sections**, keep
themselves current. A live section has a title, a one-line instruction, inputs (sources or other live sections), a
mode, a changes setting and a rhythm. When its inputs change, Arxtic proposes an update to that section and nothing
else. Projects stay as folders of documents plus the sources they share.

**Why.**
- The people it's for keep a document current by hand today (a competitor brief, a project status page, a research
  digest, release notes) and resent it. Writing a whole document with AI is common; keeping one part of a document
  true to its sources while people keep writing the rest isn't.
- Scoping the AI to a section keeps people's words theirs: no run edits text outside its own live section.
- Changes drive runs, not clocks. A section runs only when what it reads actually changed, so most checks end with no
  model call.

**Consequences.**
- Documents have to be real documents (rich text, tables, images, diagrams, real-time co-editing, comments, sharing,
  version history), though that isn't what sets Arxtic apart. The editor's scope is fixed to keep that from growing
  without end: page layout and pagination, headers and footers, custom fonts, spreadsheets and slides, offline
  editing, native mobile apps, per-character authorship and the AI typing live into the document are out of scope.
- A source gets a check interval and a change signal of its own, and is fetched once however many sections read it;
  a section gets a rhythm. Sections can read other sections, up to 16 hops, and cycles are refused.
- Projects stay simple folders rather than nested folders with a workspace-wide source library: a smaller change,
  which can still come later.

## Tiptap and Yjs, with a Node collab service

**Decision.** The editor is Tiptap 3 (ProseMirror) on Yjs, bound to Angular with ngx-tiptap. A fourth process, the
**collab service** (Node, Hocuspocus 4), holds open documents, stores their state and makes every server-side change.
One TypeScript package, `@arxtic/doc-core`, holds the schema, the Markdown dialect, projections, block patches and
diffs, and both the web app and the collab service build on it. The .NET API and worker never parse Yjs: the collab
service writes a **projection** of each document (blocks with stable IDs and hashes, Markdown, plain text, a search
vector) that they read.

**Why.**
- ProseMirror and Yjs are mature and open source, and give real-time co-editing, carets and presence almost for free.
- The document code (schema, Markdown, Word conversion, word diffs) is TypeScript shared with the editor, so code that
  parses or writes documents never exists twice. Collaboration in .NET would have meant a pre-1.0 Yjs port and the
  ProseMirror schema and conversions written again in C#.
- Tiptap's paid extensions (comments, snapshots, AI, tracked changes) are tied to its cloud service. Comments,
  suggestions and versions are built on the open-source core instead, and no paid extension is used.

**Consequences.**
- A fourth process to run: WebSockets on `/collab`, its own image and health checks, proxies whose timeouts allow
  long-lived WebSockets, and an internal API that only the API and the worker reach, with a shared secret. The API
  signs 15-minute collab tokens.
- One collab replica: open documents live in its memory, and several replicas would need Hocuspocus's Redis
  extension, which isn't wired up ([self-hosting.md](self-hosting.md#the-collab-service)).
- `@tiptap/y-tiptap` is pinned exactly, and the web app carries a fix for a caret bug in it (a remote change to your
  paragraph restored your caret by its old offset), with a test that catches a change of behaviour.
- EF Core migrations own every table, the collab service's included.

## Every AI change is a tracked suggestion with citations

**Decision.** A live section's run answers with a **block patch**: replace, insert or delete whole blocks of its
section, each edit citing excerpts of its sources ([C8](CONTRACTS.md#c8-block-patch-the-model-contract)). The server,
not the model, compares old and new text word by word (tables cell by cell, lists item by item) and marks only what
changed, as a suggestion people accept or reject, whole or block by block. Suggestions are Arxtic's own marks in the
document, with their metadata in PostgreSQL; accepting and rejecting go through the API, and only the collab service
changes the marks.

**Why.**
- Models produce whole replacement blocks reliably; exact search-and-replace strings, much less so. Diffing on the
  server means readers see only the real change, however the model phrased the block.
- A citation keeps its quote, link and fetch time, so "why does this say $15" is answerable after the source has moved
  on.
- Every edit is checked before anything changes: a quote must be found in the cited source, and a new figure or link
  must be in the source or the old text. Otherwise the edit is flagged and waits for a person
  ([ARXTIC.md](live-sections.md#suggestions-and-citations)).
- One mark model serves section runs, the assistant, agents and people in Suggesting mode. An existing suggest-changes
  library was evaluated and would have meant a second mark model ([C20.1](CONTRACTS.md#c201-why-c2s-marks)).
- Accepting and rejecting go through the API, so the web app and agents do it with one permission check, and the
  collab service stays the only place that changes suggestion marks.

**Consequences.**
- People's suggestions come first: a run replaces only its own section's earlier pending suggestion, and waits
  (Skipped) rather than overwrite anyone else's.
- People with View access and public pages never receive unreviewed text. They get a separate document built from
  the accepted view, since Yjs updates can't be filtered per connection
  ([C18.1](CONTRACTS.md#c181-why-a-separate-document)).
- Suggestion and comment marks a browser writes are kept only under IDs the server handed out.
- The default model is the one that passed an eval of patch quality ([eval/RESULTS.md](../eval/RESULTS.md)).

## Modes and trust levels

**Decision.** A live section has a **mode**:
- **Keep current:** the model keeps it true to its inputs.
- **Add new items:** new feed entries, releases, issues or messages are found by their IDs, without a model, and
  added; old ones stay.
- **Watch:** Arxtic never edits it. When its inputs change it is marked Stale and the people responsible are told.

Separately, a **changes** setting: **Ask first** (every change waits as a suggestion), the default, or **Apply
automatically**, with guardrails. Without AI, Watch is the default and Keep current can't be chosen.

**Why.**
- Not every part of a document should be written by a model. A person's analysis should only be flagged when what it
  rests on changes (Watch); a changelog should only grow (Add new items).
- Add new items finds new entries deterministically. Without an instruction it writes them in a built-in format and
  makes no model call, so it costs nothing and works without AI, as Watch does.
- Trust is given per section. Ask first keeps a person in the loop until they choose otherwise, and Apply
  automatically keeps the checks that matter. Changes applied directly sit between a version before and a version
  after, so they can always be compared and undone.

**Consequences.**
- Under Apply automatically some edits still wait as suggestions: flagged ones; a run that would delete more than 40%
  of the section; deletions adding up past 40% since a person last reviewed the section (the deletion ledger); and
  edits to a block someone changed while the run was working.
- Agents and the assistant follow the same ladder. Their edits are suggestions unless an API key has the Apply
  scope; flagged edits and large deletions wait for a person even then; and an agent accepting or rejecting doesn't
  count as a review.
- A section can be paused; Update now still runs it.

## MCP and the assistant share one tool layer

**Decision.** One set of tools in the API (read, search, comment, propose or apply edits, manage live sections and
sources) serves two clients: an MCP server at `/mcp`, for any agent (Claude Code, Codex, an IDE, your own), and the
editor's Assistant tab ([C26](CONTRACTS.md#c26-the-tool-layer)).
- Agents sign in with **API keys**: one workspace, scopes (Read, Comment, Suggest, Apply, Manage), an expiry,
  stored only as a hash. Keys also work on [selected HTTP routes](agents.md#http-api) that use
  the same workspace permissions. An assistant such as Claude or ChatGPT connects through Accounts instead, with a
  smaller set of tools ([C27.7](CONTRACTS.md#c277-connected-assistants)).
- The assistant is a JSON step loop on the structured-output call every AI provider has, with read-only tools. What
  it changes is always a suggestion.

**Why.**
- Agents are collaborators. Their edits arrive as attributed suggestions ("Claude Code (Alice's agent)"), in the same
  patch format and through the same checks as the built-in AI's. One tool layer means one permission check: a tool
  does what its person could do through the API, at the time of the call.
- Keys, because every MCP client can send a bearer header. The connection through Accounts, because an assistant's web app
  can only sign in, and Accounts does that once for every app.
- A step loop rather than native tool calling works on every provider, local models included, and goes through the
  structured-output path the eval measures ([C28.2](CONTRACTS.md#c282-the-loop)).
- Read-only tools and suggestion-only output mean text injected into a source can't change anything by itself: what
  the assistant reads is data, and a person decides.

**Consequences.**
- Section runs have no tools at all: their only output is a patch to their own section.
- Tool calls are logged without their content, and agents are rate-limited per token and per person.
- The assistant needs the plan's `ai` feature and is metered on `ai_tokens`; agents need the `agents` feature.
- A client that shows the assistant's answers must keep only the links the run allows
  ([agents.md](agents.md#showing-the-assistants-answers-in-your-own-client)).

## Connected accounts belong to the project

**Decision.** Notion, Slack, Jira and Linear sources read through one account per provider that the **project** connects,
and Google Drive sources through the account of whoever chose the file; GitHub sources can read through the project's GitHub App installation. Everyone who can edit the
project can add sources from it. It shows who connected it, and only that person, an Owner or an Admin can disconnect
it. Tokens are encrypted at rest with `App:SigningSecret`, and secrets live only in these accounts, never in a source's
settings.

**Why.**
- A project shares its sources, and the worker checks them with nobody signed in, so the account can't depend on any
  one person being present.
- Credentials per person would need a row per person and provider, and a source would break when the person who added
  it left.
- The key comes from a secret the operator sets, never one made up at startup, so a restart never loses a connection.

**Consequences.**
- Connecting a personal account lends its reach to the project's other editors, so the docs advise a dedicated account
  (a bot, a service account, an integration) that can read only what the project should
  ([connectors.md](connectors.md#connected-accounts)).
- Changing `App:SigningSecret` needs the old one in `App:PreviousSigningSecrets` for as long as an account connected with
  it is in use ([self-hosting.md](self-hosting.md#changing-the-signing-secret)). Encrypting every row again was more code
  than a rare step deserves.
- What should happen to a connection when people come and go is still open
  ([FOLLOW-UPS.md](FOLLOW-UPS.md#open-questions)).

## A GitHub App instead of an OAuth app

**Decision.** A GitHub source reads a public repository with no sign-in, any repository with a fine-grained personal
access token in the source's settings, or, when the operator registers one (`GitHub:App:*`, off by default), through
the project's GitHub App installation. There is no OAuth app ("Connect GitHub", `scope=repo`).

**Why.**
- An OAuth app's `repo` scope reaches every repository the account can read, and its token would serve the whole
  project.
- An App is installed on chosen repositories, and each check reads through a token minted for one repository with
  read-only permissions, cached for less than an hour and never stored.
- The App's own webhook delivers pushes and releases, so nothing is registered per repository.
- A fine-grained token needs no server setup at all, and reaches only the repositories its owner picks.

**Consequences.**
- With the App ([self-hosting.md](self-hosting.md#the-github-app)), pushes reach sources through its webhook with
  nothing set up per repository; without it, a token source's hook is pasted into the repository's webhook settings by
  hand.

## Hooks are off by default

**Decision.** Source hooks (a URL and a secret that a sender posts to so that a source is checked at once) stay off
until the operator sets `Sources:Hooks:Enabled`, and a plan can still leave them out with the `source_hooks` key. A
hook never runs anything and never calls the model: it asks for a check, and the usual check, rhythm and debounce do
the rest.

**Why.**
- A hook only works when the sender can reach the server, which a private install often can't, and every open route
  is more surface.
- Checking on an interval already works everywhere; hooks only make it sooner.
- Because a hook can only ask for a check, a forged or replayed one costs at most one more check, never a model call
  or a change. A source is checked at most once every `Sources:Hooks:MinSecondsBetweenChecks`, and only while an
  active live section reads it.

**Consequences.**
- Every refusal is the same 404, so a hook URL reveals nothing. Hook secrets are stored encrypted, not hashed,
  because checking a provider's signature needs the secret itself.
- The GitHub App's webhook and inbound email don't depend on the switch: each is on when its own settings are. The
  Slack app's Events need it.

## Embeddings without pgvector

**Decision.** [Retrieval](CONTRACTS.md#c43-retrieval) (embedding long sources, to give a run the passages most relevant to
it, and documents, to find them by meaning) is optional and off by default. Turned on, embeddings are stored packed in a
`bytea` column and the API scores them itself. There is no pgvector mode.

**Why.**
- A search covers one source's chunks, at most `Retrieval:MaxChunksPerSnapshot` (2,000), few enough to score in the API
  in milliseconds. A search for documents reads those of one workspace: about 5 MB for 1,000 documents. A second path in
  the database gave the same results with an image, a setting and tests of its own.
- pgvector isn't in the official PostgreSQL image, and creating it needs a superuser.
- An embedding model costs tokens, so turning it on is the operator's choice.

**Consequences.**
- When retrieval can't answer (not embedded yet, the provider failing, the model changed), runs fall back to excerpts.
  Citations always verify against the whole text.
- A workspace of tens of thousands of documents would need an index, and with it pgvector or a search service.
- Anthropic has no embeddings API, so with `Ai:Provider=anthropic` retrieval needs another provider for embeddings.

## Embedded sections are a read-only mirror

**Decision.** A live section can be shown in other documents of the same workspace as an **embedded section**. The
host document stores only a reference; each reader gets the section through their own access to its document, as
that document's readers see it. It is edited only in its own document, and **Copy here** turns an embed into ordinary
text.

**Why.**
- Editable everywhere would need two Yjs documents sharing part of a tree, a new sync path in the collab service, and
  an access model for writes across documents.
- A read-only mirror reuses the reader view and the access resolver: nobody sees through an embed what they couldn't
  open themselves, and pending suggestions, comments and settings never cross over.
- Within one workspace, as a section's inputs are.

**Consequences.**
- A public page shows an embedded section only while its own document has a public page too, so publishing a document
  never publishes another one behind its editors' backs.
- An embed can't sit inside a live section, so embeds never chain. A run in the host never sees embedded content,
  and searching the host doesn't find it.
- Embeds follow changes by polling while they're visible (`Embeds:PollSeconds`), not live.

## Smaller decisions

| Decision | Why |
|---|---|
| **Guests never edit.** They are signed-in people outside the workspace, who view or comment, take no seat, never trigger AI, and use routes of their own (`/api/shared/...`). Only a member named on a restricted document can be given Edit there | Editing, seats and AI stay tied to workspace membership, and no member route can become reachable to a guest by mistake |
| **Comment is a level on one document**, given by a share or the link; the four workspace roles are unchanged | Roles are shared with other apps through the `workspaces` claim, and people at Comment see pending AI suggestions, which Viewers shouldn't |
| **Commenters and guests can't use Suggesting mode** | Proving that every change from a read-only connection is a suggestion is a large security surface |
| **Only Owners and Admins publish public pages**, which ask search engines not to index them; the footer listing sources is off by default | A page on the open internet is a bigger step than sharing. An opt-in to indexing would need server-rendered pages |
| **A document's link is off until someone turns it on**, then "can view" with no expiry | Nothing is reachable by link unless someone chose it |
| **Files are stored in PostgreSQL by default**, with any S3-compatible store optional | The simplest self-hosted install has one database to run and back up |
| **PDF is the browser's print**, with a print stylesheet | No server-side renderer to run or secure |
| **Web pages are read without running JavaScript**, by Readability-style extraction, optionally narrowed by a CSS selector | No headless browser in the worker; a page built by JavaScript fails clearly instead |
| **Any AI provider, or none**: Gemini, Vertex AI, Anthropic, or any OpenAI-compatible API including local models; without one, Arxtic is still a collaborative editor | Self-hosters choose their model, and Watch and Add new items work without one |
| **Client-written marks Arxtic didn't issue are removed, not refused** (the text stays) | Refusing the update would make a client send it again on every reconnect |
| **Every outbound request goes through one guard**: addresses checked after DNS, no proxy, size and time caps, internal hosts only by an explicit list and metadata addresses never | Sources are written by users, so every fetch is a possible server-side request forgery |
| **A provider's rate limit postpones a check** (up to 15 minutes); it doesn't fail it | A busy provider shouldn't make sections go Failing |
| **Inbound email is stored, then read like any source** | Add new items works unchanged, and nothing on the webhook's path calls the model |
| **Guests see a citation's address only for web pages, feeds and GitHub**, never for APIs, Google Drive, Notion, Slack, Jira, Linear or email | Those addresses can carry tokens or point into a workspace's private tools |
| **Connector tests run against fixtures written from each provider's API reference**, served by one stub service | No real accounts or keys in tests; checking against the real providers is a manual step ([connectors.md](connectors.md#checking-against-the-real-providers)) |
| **Mentions in a document's text are found by a sweep over projections** | The collab service never calls the API, so dependencies stay one-way |
