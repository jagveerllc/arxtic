---
title: "Arxtic: living documents"
description: "What Arxtic does: documents whose live sections keep themselves current from sources, with suggestions, sharing and agents."
---

Arxtic is a collaborative document editor in which **parts of a document keep themselves current**. People write
and edit documents together in real time. Any part of a document can become a **live section**: it is linked to
sources (web pages, GitHub repositories, Google Drive files, Notion and Confluence pages, Slack channels, Jira and Linear issues,
email, feeds, APIs, files, notes, or other live sections). When a source changes, Arxtic can flag the section for
review or add new items. With AI enabled, it can also propose an edit to that section with citations for people
to review.

People comment on documents, suggest changes for others to review, show a live section in other documents, share a
document with people outside the workspace, or publish it as a public page that keeps itself current.

New to Arxtic? [Getting started](getting-started.md) walks through a first document. The guides say what people see and
do, and how each part behaves:

| You want to | Read |
|---|---|
| Write together, suggest, comment, import, export, or start from a template | [Write together](writing.md) |
| Keep a part of a document current from a source, and review what it suggests | [Live sections](live-sections.md) |
| Share one document, publish it, or stop sharing it | [Share a document](sharing.md) |
| Connect an account or choose a kind of source | [Connectors](connectors.md) |
| Work from ChatGPT, Claude, Gemini or a coding tool | [Set up your assistant](connect.md), and [what it can do](agents.md) |
| Use the API from a script | [API keys](agents.md#api-keys) |
| Know who can do what, what a plan includes, or how the API answers | [Workspaces](workspaces.md) |
| Install and run Arxtic | [Self-hosting](self-hosting.md), with every setting in [configuration.md](configuration.md) |

This page has the rest: the words Arxtic uses, projects, access, the assistant, and what an operator should know about
safety and limits.

- [Words we use](#words-we-use)
- [Workspaces and projects](#workspaces-and-projects)
- [Roles and access](#roles-and-access)
- [Agents and the assistant](#agents-and-the-assistant)
- [Metering](#metering)
- [Languages](#languages)
- [Safety](#safety)
- [How it fits together](#how-it-fits-together)
- [Pages](#pages)
- [Limits worth knowing](#limits-worth-knowing)

## Words we use

| Term | Meaning |
|---|---|
| **Workspace** | Owns everything: a personal workspace per person, or a team with members and roles |
| **Project** | A folder of documents plus the sources they share |
| **Document** | The thing you open, write and share with your workspace |
| **Brief** | A short note on what the whole document is for, its audience and its tone. Every live section's run sees it |
| **Source** | Something Arxtic reads: a web page, a GitHub repository, a Google Drive file, a Notion page or database, a Confluence page, a Slack channel, Jira or Linear issues, email sent to it, a feed, an API, an uploaded file or a note |
| **Connector** | The kind of source, and how Arxtic reads it ([connectors.md](connectors.md)) |
| **Connected account** | A project's account at a provider (Google, Notion, Confluence, Slack, Jira, Linear, the GitHub App), which its sources read through |
| **Hook** | A URL something else posts to when a source changes, so Arxtic checks it at once |
| **Live section** | A part of a document that Arxtic maintains. It has a title, an instruction, inputs, a mode, a changes setting and a rhythm |
| **Embedded section** | A live section of another document, shown read-only in this one and kept current ([Embedded sections](live-sections.md#embedded-sections)) |
| **Live value** | One short text that a live section keeps, such as a price, used inside sentences and tables of any document ([Live values](live-sections.md#live-values)) |
| **Inputs** | What a live section reads: sources, and other live sections (upstream sections) |
| **Mode** | **Keep current**, **Add new items** or **Watch** ([Modes](live-sections.md#modes)) |
| **Changes** | **Ask first** (suggestions wait for a person) or **Apply automatically** |
| **Rhythm** | When a section runs after its inputs change: **On change**, **Daily** or **Weekly** |
| **Suggestion** | A proposed change shown inline, with insertions and deletions marked word by word |
| **Citation** | The source excerpt behind a suggested change, with when it was fetched |
| **Version** | A saved state of the document in its history |
| **Access level** | What a person may do with one document: **View**, **Comment**, **Suggest** or **Edit** ([Roles and access](#roles-and-access)) |
| **Reader view** | What View access sees: the document as it would read with every pending suggestion rejected, without comments |
| **Comment thread** | Comments on a stretch of text, or on the whole document, with replies |
| **Share** | Access to one document given to one person or group |
| **Restricted document** | One that only the people and groups added to it can open, and the workspace's Owners and Admins ([Sharing](sharing.md#sharing)) |
| **Link** | A document's link for signed-in people ("can view", "can comment" or "can suggest"), off until someone turns it on |
| **Guest** | A signed-in person a document is shared with who isn't a member of its workspace |
| **Public page** | A read-only copy of a document on the open internet, at an address of its own, kept current |

## Workspaces and projects

Every person has a **personal workspace**. A **team** is a workspace where members have access to all projects
and documents. You make a team in Accounts, with **Create team** in the workspace menu, and invite people to it there. See
[Roles and access](#roles-and-access) and [workspaces.md](workspaces.md#roles) for details.

A **project** groups documents and the sources they use. A project can be archived. Sources belong to a project,
but a live section may read any source of its workspace.

**Activity** (Owners and Admins; in the [settings](workspaces.md#settings)) is the workspace's log of who shared, linked
or published a document, made or changed a group, connected or disconnected an account, made or revoked an API key, and exported a
project or the workspace: one sentence per change, by day, filtered by kind, kept for a year. A deleted document is still named as it
was; an erased account becomes "a former member". Who joined and left the team is in Accounts.

## Roles and access

Every member of a workspace has a role on all of its documents (Owner, Admin, Member or Viewer;
[workspaces.md](workspaces.md#roles)). On each document, everyone ends up with one **access level**: their role's
(Edit for Members and above, View for Viewers; on a restricted document nothing below Admin), raised by a share or the
document's link ([Sharing](sharing.md#sharing)), never above Suggest for a Viewer or someone outside the workspace, and View for
everyone while the document is in the trash (guests then have none).

| | View | Comment, or Suggest | Edit |
|---|---|---|---|
| Read the document | the reader view (below) | the whole document, with pending suggestions and comment highlights | yes, and edit it |
| See pending suggestions | no | yes | yes |
| Comment, reply, mention | no | yes; resolve their own threads | yes; resolve and delete any thread |
| Suggesting mode | no | at Suggest | yes |
| Accept and reject suggestions, Update now, live section settings | no | withdraw their own | yes |
| History (versions) | Viewers: the accepted view of each version; guests: none | members: the accepted view; guests: none | yes, and name and restore versions |
| Export (Markdown, HTML, Word) and print | yes | yes | yes |
| Export a project as a zip | Viewers: yes; guests: no | members: yes; guests: no | yes, and import a zip into a project; Owners and Admins export the workspace |
| Sources (the Sources page and tab) | Viewers: read them and see connected accounts; guests: no | members: the same; guests: no | yes, and change them, connect accounts, set up hooks and Check now; disconnect the accounts they connected (Owners and Admins: any) |
| Embedded sections | what they can see of the source document | the same | the same, and embed, Copy here and remove |
| Live values | the text; Viewers: where it comes from | the same | the same, and put in, keep current and turn into text |
| Live section headers | the state | the state | everything: settings, Update now |
| Share dialog | Viewers: see who has access; guests: none | the same | change shares and the link; Owners and Admins publish |
| Notifications | mentions in the text, documents shared with them | also mentions in comments, replies, new threads | also changes waiting, stale and failing sections, their suggestions reviewed, documents they own due for review |
| Reviews | the review line; Viewers also open the review and its history | the same | Verify; Owners and Admins also set the owner and the interval, and a project's default |
| AI (Update now, the assistant) | no | no | yes, when the plan includes AI |
| API keys (HTTP and MCP) | Viewers: read-only keys; guests: none | Viewers: read-only keys; guests: none | every scope, when the plan includes `agents` |

**The reader view.** People with View access get a read-only copy of the document that the collab service builds for
them: the document as it would read with every pending suggestion rejected, without comments, kept up to date within
about two seconds of each change. Their browser never receives the pending text, comments or anything that marks
them. A version they open holds none either, and Find, the outline and copying skip pending suggestions too.

Admins and Owners also manage the team ([workspaces.md](workspaces.md#roles)). A document in the trash is read-only for
everyone. When someone loses access or edit rights, their open editors become read-only or close at once, and the
editor reconnects with what they still have: a member demoted to Viewer, for example, switches to the reader view
without a reload.

## Agents and the assistant

Agents and the assistant work through **one set of tools**, in the API, that does exactly what the person could do
through the API, with the same checks:

- **Read:** list projects, documents and sources, search, read a document (as Markdown with each block's ID and hash,
  a page at a time), list suggestions and comments, a live section's state and recent runs. Agents can also read earlier versions
  and browse built-in web and feed templates. The assistant can read a source's latest text.
- **Change:** propose edits as a suggestion, apply edits directly, create a project or document, accept or reject a suggestion,
  comment and reply, add a web page or feed source (connectors that need an account or a secret are left to people),
  create, change or run a live section.

Each tool needs a scope (read, comment, suggest, apply or manage), and what it may do is what both the scope and the
person's role allow now: a Viewer's tools only read, and read the accepted view. Tools never reach another workspace,
and guests have none. Edits are checked like a live section's ([Suggestions and
citations](live-sections.md#suggestions-and-citations)), except that a missing citation isn't flagged; they may cite a source, a live
section or a web address (shown unverified), and they never replace anyone's pending suggestion. An edit applied
directly that is flagged, or that would delete too much, waits as a suggestion instead. Every tool call is logged
(which tool, who, the outcome and how long it took; never what was read or written).

### Agents (MCP)

ChatGPT, Claude, Gemini, Codex, Claude Code and other MCP clients can work in a workspace through Arxtic's MCP server at `/mcp`,
as the person who connected them. **Settings → Connect an assistant** has the steps ([Set up your assistant](connect.md)). You choose
one workspace and the permissions in Accounts, and end the connection there under **Connected apps**. Arxtic checks the
connection and your membership on every request. [Assistants and API keys](agents.md) says what an assistant can do.

For clients that accept a bearer token, open **Settings** in the account menu, then **API keys** (`/settings/api-keys`).
A key belongs to one workspace, defaults to Read and expires after 90 days unless
you choose a different lifetime (1–365 days). It works on MCP and [selected HTTP routes](agents.md#http-api).
Store the value when you create it. Owners and Admins can list and revoke everyone's keys in their workspace.

The agent can use only the scopes and role granted for that workspace. Revocation is immediate. A changed role reaches a
key within 10 minutes. A Viewer retains read access.
[Token expiry and membership checks](agents.md#when-a-key-stops-working) explain the timing.
Delegated connections check Accounts on every request. Without **Apply** its edits are suggestions people review in the Changes tab;
with it, flagged edits and large deletions still wait as suggestions.

### The assistant

The editor's **Assistant** tab works on the open document for people who can edit it, when AI is on and the
workspace's plan includes it. It has four modes:

- **Ask** a question about the document and its sources. The answer comes with the steps the assistant took ("Reading
  …") and its **sources**, each with the words it quotes, marked **Quote not found** when they weren't in what was read.
  A quote from a document opens it at that block. A follow-up question continues the conversation (up to three earlier
  turns); **New conversation** starts over. An answer may come with suggested edits.
- **Refine** the selected text (at most 40 blocks): say how ("Shorter, more formal, a table…"), and the rewrite comes
  back as a suggestion on those blocks only.
- **Live sections:** the assistant proposes parts of the document worth keeping current, each with a title, an
  instruction, a mode and its sources. **Create live section** makes one through the usual settings, as the person;
  a proposed web page becomes a source first, and its address is shown before that.
- **Check** the document against its sources: the assistant reads the document and the project's sources and lists
  what they contradict or show to be out of date (what the document says, what the source says, with a quote of
  both), or says what it checked when everything matches. Its corrections come back as one suggestion. The request
  checks the whole document unless you name what to focus on ("the pricing table"). A follow-up question continues
  from the check.

**Draft with the assistant**, on the home page and a project's Documents tab, writes a new document from a prompt and
up to five of the project's sources. The document opens with the draft as one suggestion to accept, and the Assistant
tab shows the live sections it proposes. A draft that fails says why and offers to open the empty document it left.

What the assistant changes is always a **suggestion**, never a direct edit, shown in the Changes tab as
`Arxtic for <person>` with a card in the Assistant tab (**Accept**, **Reject**, **Show**, and notes on edits it couldn't make). It
never replaces anyone's pending suggestion. **Stop** cancels a request, and **Try again** repeats one that failed. The conversation, and a request still running
with its **Stop**, stay while the person uses another tab or closes the panel; leaving or reloading the document
starts over. A request reads only what the person can read, through the read tools above (it has no way to change
anything itself and doesn't fetch the web), and ends within two minutes. Each person can run one request at a time.
The defaults are 30 requests per person per hour and 500 assistant model calls per workspace per day. Its model
calls are metered like a live section's ([Metering](#metering)).

If the server offers more than one AI model, the assistant, **Draft with the assistant** and **Ask** show a **Model**
menu, and a live section has the same choice in its settings. A model marked “(2x usage)” uses twice as much of the
workspace's AI usage for the same work. What you chose for the assistant is kept with your account, and is also in the
[settings](workspaces.md#settings).

### Ask your workspace

**Ask your workspace** (`/w/<slug>/ask`: **Ask** in the sidebar and the command palette, or from the search page) answers a question from the
workspace's documents, or one project's, for Members, Admins and Owners when AI is on and the plan includes it. Arxtic
finds the documents that mention the question's words (by meaning too, with [retrieval](live-sections.md#retrieval) on), reads the
passages that matter from the best eight, and the model answers from those alone, with each claim's source: the
document's title, linking to the block it quotes (the editor opens with the caret there), and the quote, marked
**Quote not found** when it isn't in that document. When nothing matches, it says so without calling the model. The
steps it took show while it works ("Searching the workspace for …", "Reading 3 documents"), and **Stop** cancels it.
A follow-up continues the conversation; **New conversation** starts over, and the person's recent questions are listed
until they ask one. An answer's address (`?run=`) opens it again later.

It reads only what every member can open (documents outside the trash, never another workspace's) and nothing on the
web, so guests and Viewers can't ask (Viewers see why). Questions share the assistant's request limits,
model call budget and [metering](#metering). Operators can turn it
off alone (`Answers:Enabled`). Agents get the same search as the MCP tool `find_passages`, which returns the passages
without asking a model.

## Metering

Model calls happen only when a section's inputs actually changed: a run whose inputs are unchanged, a Watch section
and an Add new items section without an instruction make none. The tokens of every model call a run makes, including
summaries of long sources, are recorded on the workspace's `ai_tokens` meter, attributed to the member who asked for
the run (Update now, a settings change, creating the section, or running it through a tool) or, for runs nobody asked
for and weekly checks, to the workspace's longest-standing Owner. The assistant's model calls are recorded the same way, each attributed
to the person who asked, with a daily cap per workspace of its own (`Assistant:MaxModelCallsPerWorkspacePerDay`).
With [retrieval](live-sections.md#retrieval) on, search by meaning is recorded on `ai_tokens` too, at the embedding model's own price:
long sources as the section runs reading them are, documents to whoever edited them last, and a search to the person who searches. Guests
never trigger AI, and
comments, sharing and public pages use no model. Accounts shows what was used and sets each plan's budget and its
number of live sections (`live_sections`). How that works is in [workspaces.md](workspaces.md#usage).

## Languages

The app's own words (its menus, buttons, labels and messages) come in English, German (Deutsch), Spanish (Español)
and French (Français). Each person sees the first of their browser's languages the app has, else English. They can pick one
under **Settings → General** or at the foot of the page instead, which starts the app again in that language and is kept with their account.
Dates, times and numbers follow the language too.

Documents and anything people write (titles, comments, names) are never translated. What the server writes is in English in
every language: what a notification or an email says, the details of an error, and the built-in templates with their
samples. [CONTRIBUTING.md](../CONTRIBUTING.md#translations) says how a new text gets its translations.

## Safety

Sources are untrusted, and some will contain text written to steer a model. Arxtic's defences:

- Section runs have **no tools**: the model can only answer with a patch. The assistant's tools only read, as the
  person; its edits are always suggestions checked like a run's, kept to the selection when refining, and its answers'
  citations and links must come from what it read in that request.
- A patch can only change the section it was made for; edits to anything else are dropped.
- **Ask first** is the default, and Apply automatically keeps its guardrails.
- Citations must be found in the source, and new figures and links must appear in it (or in the old text), or the
  edit is flagged. A figure keeps the symbol right before it: comparators and look-alikes such as `≳ › ˃ ~`, and minus
  look-alikes such as `⎯ ━ ╴ ᐨ Ⲻ 一`, must be there in the source too. So is new text with characters that don't show
  next to a figure, or a direction control, which could make it read differently from what was checked.
- Apply automatically never deletes much of a section at once: only text a reader is sure to see counts as kept,
  and the collab service measures it again on the document before anything is applied. Nor does it delete much
  across runs: what direct changes remove since a person last reviewed the section is capped too (the deletion
  ledger), and past the cap the change waits as a suggestion marked as a cumulative deletion. An agent's direct edits
  in a live section count toward the same ledger, and outside live sections toward the document's own, which a person
  accepting or rejecting a suggestion there resets. An agent accepting or rejecting doesn't count as a review.
- A section's first fill can only fill its placeholder or add below its title heading.
- Accepting or rejecting a suggestion changes only the blocks it was recorded for, whatever marks carry its ID
  elsewhere.
- Source text reaches the model as marked-up data, escaped so it can't close or open elements, with instructions to
  treat it as data.
- **Readers never receive unreviewed text.** People with View access, and public pages, get a copy the server builds
  from the accepted view: no pending suggestion (an AI's or a person's), no comment and no mark of either reaches
  their browser, and a public page also leaves out names, mentions' identities and links into Arxtic.
- **Marks a browser writes are checked.** Suggestion and comment marks are kept only under IDs the server handed out:
  an AI or agent suggestion's, the person's own suggestion's, or a comment thread's. Anything else a browser writes is
  removed at once, keeping the text as plain text, and a connection that keeps doing it is closed. So nobody can
  forge a suggestion, borrow someone's name for one, or start a comment thread without the API.
- **Sharing is checked on every request.** One resolver decides each person's level on each document; a document
  someone can't open is "not found", never "forbidden", so its existence isn't revealed. Guests use their own routes
  and never reach a workspace's. Lowering someone's access closes their open editors at once.
- **Links that work without signing in are signed.** Signed file addresses last 15 minutes in the editor and 7 days
  in an HTML export, and each kind of signed link (files, unsubscribing) has its own key, so one can't stand in for
  another. Public pages serve only the images their current content shows.
- **Word files and zips are checked before they are opened**: the archive's entry count, sizes and compression ratios
  before anything is unpacked, each part unpacked only up to its declared size, and XML entity declarations refused.
  Zips imported into a project are also refused for paths that leave them, symbolic links, encryption and names that
  differ only in case; an export's download link is signed and lasts 10 minutes, and its zip is deleted when it
  expires. Imports
  and exports run on worker threads with time and memory limits.
- **API keys** work on the MCP server and [selected HTTP routes](agents.md#http-api). Each key is shown once,
  stored as a hash and expires within a year. Every request checks membership, role and plan. An agent's edits are
  suggestions unless its key has Apply, and even then flagged edits and large deletions wait for a person.
- The document model sanitizes everything: Markdown and pasted HTML outside it don't survive, links keep only safe
  schemes (`javascript:` links are dropped) and open with `rel="nofollow"`, citation links with `rel="nofollow ugc"`,
  and Mermaid renders in strict mode. Whiteboards are drawn from their scene as SVG nodes, never parsed from markup,
  and their text stays text. Nothing in a diagram loads from elsewhere: labels can't hold images, styles or
  form controls, a diagram can't set its own CSS, an image shape is drawn without its image (its shape data is read
  as Mermaid reads it, comments and directives included, and a diagram whose shape data can't be read safely isn't
  drawn), links in a diagram keep only web addresses, and the drawn diagram is sanitized again before it is shown.
  Comments are plain text, and links in them and on public pages open with `rel="nofollow ugc noopener noreferrer"`.
- **Every connector's requests** (web pages, feeds, APIs, GitHub, Google, Notion, Confluence, Slack, Jira, Linear, and the
  providers' sign-in calls) go through the outbound address guard after DNS, with size and time limits: no private,
  loopback, link-local or cloud metadata address, unless an operator lists an internal host, and never metadata
  addresses even then. A Jira or Confluence account's site is the only place its token is ever sent.
- **Connected accounts** are stored encrypted, bound to their row, and never returned by the API; the sign-in round
  trip is tied to the browser that started it and to a signed state, with PKCE where the provider has it, and the
  GitHub App's installation is checked to be the installing person's. Connector settings never hold secrets.
- **Hooks never call the model** and never run anything themselves: they ask for a check. Every refusal is the same
  empty answer, limits apply before anything is looked up, secrets are compared in constant time, and providers'
  signatures and replays are checked.
- **Inbound email** is sanitized before it's stored: scripts, styles, forms, images and frames removed, nothing ever
  fetched, attachments read only as text, and no answer tells a sender whether an address exists.
- **Embedded sections** are read through each reader's own access to the source document, as its readers see it: no
  pending suggestion, comment or setting crosses over, and someone without access learns nothing but that they can't
  see it. Guests never see the addresses of the newer connectors' sources in citations.

**Known limits:**

- The deletion checks count words, not meaning: rearranging a section's own words, or keeping enough of them around
  new text, isn't counted as removing them; text moved into a collapsed details block counts as kept, one click away;
  and a section with no words of letters or digits (only emoji, symbols or images) has nothing to count, though a
  diagram's source and an image's alt text still count in the first check.
- A person's suggestion stays registered to them after it's resolved, so marks they write under its ID afterwards are
  kept; the editor moves them to the person's next suggestion. Someone who can edit can also put a pending AI
  suggestion's ID on any text, which hides that text from readers. Both need edit access, which could change the text
  anyway.
- After deleting all of another person's pending suggestion in a block, undoing the deletion brings the text back as
  plain text.
- A signed file address keeps working until it expires, even after the person loses access.
- Readers see changes up to about two seconds late, and public pages at their next check after the change is saved.
- An identity provider that never says an email address is verified means nobody finds its accounts
  by email in the share dialog.
- An embedded section whose source section was deleted may show "You can't see this section." instead of "This section
  was removed from …" (when the embed's block got a new ID in the meantime), and the version history shows an embed as
  nothing.
- Without the Slack app's Events, a Slack source sees an edit or deletion of an older message only with the next new
  message in the channel; and a Notion database with several data sources is read through its first.

## How it fits together

```text
             browser (the web app)
     HTTPS /api      |      WSS /collab
          +----------+----------+
          v                     v
   +-------------+  internal  +---------------+
   | api (.NET)  |---HTTP---->| collab (Node) |  real-time editing, document content, versions,
   +-------------+            +---------------+  suggestions, import and export
          |  ^                       ^
   jobs   |  |                       | internal HTTP
          v  |                       |
   +---------------+                 |
   | worker (.NET) |-----------------+  source checks, section runs, embeddings
   +---------------+
          |
          v
     PostgreSQL  (plus an optional S3 or Google Cloud Storage bucket for files)
```

- **API** (`App:Role=api`): every `/api` route, migrations, collab tokens, the MCP server, the assistant's
  requests, connected accounts' sign-in, and the hooks and inbound mail that providers post (`/api/hooks/`).
- **Worker** (`App:Role=worker`, same image): the job queue (source checks, section runs and, with retrieval,
  embeddings), the sweeps that queue them, and the sweeps that notify people mentioned in documents, expire links and
  prune old data. Source checks call the providers (GitHub, Google, Notion, Confluence, Slack, Jira, Linear) through the outbound
  guard.
- **Collab service** (Node, Hocuspocus): holds open documents, syncs them to browsers over `/collab` (and each
  document's reader view to people with View access), stores their state, and makes every server-side change
  (applying patches as suggestions, accepting, rejecting, restoring, anchoring comments, importing, exporting, public
  page renders) through an internal API that only the API and the worker reach.
- **Frontend** (nginx): serves the web app and public pages and, in docker compose, proxies `/api`, `/health` and
  `/collab`.
- **PostgreSQL**: everything, including document state and, by default, uploaded files.

The .NET side never parses document state: the collab service writes a **projection** of each document (its blocks
with stable IDs and hashes, Markdown, plain text for search, its live sections, comment threads, mentions and
images) on every store, and the API and worker read that. The schema, Markdown dialect, projection and patch logic live in one TypeScript package,
`packages/doc-core`, shared by the web app and the collab service.

## Pages

| Route | Page |
|---|---|
| `/` | Opens the last workspace used, else the personal one. While a new account is set up, "Setting up your account…" |
| `/signin` | The product name, a Sign in button and help links. Signed-out users are sent here with `?returnUrl=` |
| `/w/:slug` | Home: "What should stay up to date?" until there is a document, Needs review, the person's starred documents, recent documents (Opened by you, Edited by anyone), documents shared from other workspaces and templates; New document, Import and Draft with the assistant (not for Viewers). The sidebar holds the workspace switcher, the workspace's pages, the person's starred documents and the projects, Shared with me, and Review and Notifications with the number that waits; it collapses to icons, and is a drawer on phones |
| `/w/:slug/review` | Every change that waits in the workspace, to accept, reject or undo (people who can edit) |
| `/w/:slug/review/health` | What keeps documents from staying current, each with what fixes it (people who can edit) |
| `/w/:slug/projects` | Every project, archived ones included. Create project (not for Viewers) |
| `/w/:slug/projects/:id` | A project's tabs (`?tab=`): **Documents** (new, import, a zip import, Import from Google Docs, draft with the assistant, star, duplicate, export as a zip, move to trash), **Sources** (connected accounts, add, check interval, health, a source's settings and **Hook**, Check now, delete), **Settings** (name, a channel, Export and import with the person's recent ones, archive) |
| `/w/:slug/d/:docId` | The editor. `?panel=comments&thread=<id>`, `?panel=changes&suggestion=<id>` (with `&assistantRun=<id>` after a draft) and `?panel=history` open a panel |
| `/w/:slug/sources` | The workspace's sources across projects, with health, last change and check interval |
| `/w/:slug/search` | Search documents (`?q=`, narrowed by `?project=`, `?by=`, `?since=` and `?waiting=1`), with a link to ask the same words |
| `/w/:slug/ask` | Ask your workspace: `?q=` fills the question (with `&ask=1` it is asked at once), `?project=` limits it to a project, `?run=` opens an answer |
| `/w/:slug/templates` | The template gallery: the built-in templates and those made in this workspace (rename and delete for their maker, Owners and Admins) |
| `/w/:slug/trash` | Deleted documents, most recently deleted first: restore, or delete for good (not for Viewers) |
| `/settings` | [Settings](workspaces.md#settings): the person's own, with `/settings/notifications`, `/settings/api-keys` and `/connect`, and beside them those of the open workspace |
| `/w/:slug/settings` | The workspace's name, address and the person's role, and a link to Accounts, which has the members, plan and usage |
| `/w/:slug/settings/groups` | Groups for sharing documents. Members can see them, and Owners and Admins manage the groups and their membership |
| `/w/:slug/settings/files` | What the workspace's images and files take of the plan's storage and downloads, for every member |
| `/w/:slug/settings/activity` | The workspace activity log, for Owners and Admins |
| `/w/:slug/settings/export` | Export workspace, for Owners and Admins |
| `/notifications` | Notifications from every workspace and shared document |
| `/shared` | Shared with me: documents shared with the person in workspaces they aren't a member of; Leave |
| `/shared/d/:docId` | A shared document, for guests: the editor, read-only, with Changes and Comments |
| `/l/:token` | Opens a document's link (signing in first when needed), then the document |
| `/invited/:document` | Accepts an invitation by email, then opens the document |
| `/p/:token` | A public page: no sign-in, outside the app |

## Limits worth knowing

These are the default limits. The [operator grant](workspaces.md#usage) can lift the hourly assistant
request limit and daily AI limits. It leaves the limits on each request and on concurrent requests in place.

| What | Limit |
|---|---|
| Document title / brief | 200 / 2,000 characters |
| Live section title / instruction / inputs | 200 characters / 2,000 characters / 20 |
| Upstream chains | A change reaches sections at most 16 hops away; cycles are refused |
| Edits per run | `LiveSections:MaxEditsPerRun`, at most 40 |
| Entries per Add new items run | 25 (a first fill: the newest 10) |
| Model runs | 50 a day per person who asked and section (per section, for runs nobody asked for), counted by each worker process |
| Imports | Markdown and HTML 2 MiB; Word files `Documents:MaxDocxImportBytes`, 10 MiB by default, with at most 50 images and 20 MiB of them; 20,000 blocks (list items and table rows count) |
| Zip imports and exports | `Archives:MaxImportBytes` (100 MiB) and 10,000 entries per zip, `Archives:MaxImportDocuments` (1,000) documents per import; two running per workspace; kept `Archives:RetentionHours` (24) |
| Word exports | Images embedded up to 20 MiB in all; the file at most 64 MiB |
| Uploads | `Storage:MaxFileBytes`, 10 MiB by default; PNG, JPEG, GIF, WebP, PDF and UTF-8 text, Markdown and CSV (SVG is refused) |
| Search | 50 results |
| Starred and recent | 200 starred documents and the latest 100 opened per person and workspace; Duplicate 10 a minute per person |
| Comments | 10,000 characters and 20 mentions each; 30 a minute per person; a thread covers at most 50 blocks and 10,000 characters |
| Sharing | The link expires at most 365 days ahead; finding people needs 3 characters, 30 searches a minute; opening links 30 a minute; 100 open invitations by email per document, each for 30 days; `guests` per workspace when a plan sets it |
| Suggesting mode | Starting or renewing a person's suggestion: 10 a minute |
| Public pages | Checked every `Public:PollSeconds` (30); `Public:RequestsPerMinutePerIp` (120) requests a minute per address |
| Assistant | 30 requests an hour per person, one at a time; a prompt of 4,000 characters; a selection of 40 blocks; 2 minutes and 8 model calls per request; 500 model calls a day per workspace |
| Ask your workspace | Counts as an assistant request; a question of 4,000 characters; `Answers:MaxDocuments` (8) documents and `Answers:PassageTokenBudget` (8,000) tokens of their text per question |
| MCP and API keys | 20 active keys per person per workspace, 1 to 365 days; `RateLimits:Agent` (60) requests a minute per key and twice that per person |
| Embedded sections | Within one workspace; checked for changes every `Embeds:PollSeconds` (30) while visible; 120 embed requests a minute per person; 100 distinct sections per export or public page |
| Sources | A check: 2 minutes, 600,000 characters of text, 200 items; a provider's rate limit postpones it by 1 to 15 minutes. Per connector: [connectors.md](connectors.md) |
