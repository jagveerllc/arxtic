---
title: Assistants and API keys
description: "Let ChatGPT, Claude, Gemini, Codex or Claude Code read documents, comment, suggest edits and manage live sections in one workspace, or use a key from a script."
---

Connect an assistant to read documents, leave comments, suggest edits or manage live sections in one workspace.
It acts with your permissions and the access you grant. See [agents and the assistant](ARXTIC.md#agents-and-the-assistant)
for how their changes appear in Arxtic.

**Start with Read alone.** Ask “Find the launch note in my documents and link to the passage with the date”, and compare
the answer with the document. Add **Suggest** when you want drafts to review, and only then **Apply**, which changes
documents directly, or **Manage**, whose live sections can spend AI usage. [What each tool may do](#what-an-agent-can-do)
has the whole list. To end access, disconnect the assistant in Accounts or revoke the key under **API keys**.

- [Connect an assistant](#connect-an-assistant)
- [API keys](#api-keys)
- [HTTP API](#http-api)
- [Clients](#clients)
- [What an agent can do](#what-an-agent-can-do)
- [Limits](#limits)
- [When a key stops working](#when-a-key-stops-working)
- [Showing the assistant's answers in your own client](#showing-the-assistants-answers-in-your-own-client)
- [For operators](#for-operators)

## Connect an assistant

Open **Settings**, then **Connect an assistant** (`/connect`), choose your client and follow the steps. You sign in to Accounts and
choose **one** workspace and what the assistant may do there: only read, or also comment, suggest, apply changes or manage live
sections ([the permissions](#api-keys) are the same as a key's). A Viewer can grant only Read.
[Set up your assistant](connect.md) has the steps for each client, how to end a connection, and what to do when one doesn't work.

The assistant can then read the documents of that workspace and their history, including the comments and suggestions you can see.
It never gets the settings, addresses or raw content of sources. The documents themselves may contain
sensitive information, so connect only a client you trust.

For example, with direct edits enabled, try “Create a project called Research, then create a document called
Launch plan with three sections.” Next ask “Change the opening paragraph and give me a link to the updated
document.” With Suggest alone, use an existing project and ask for a draft. A person can review the proposed
content in the editor. Flagged edits and large deletions always need human approval.

Manage lets the client add public web pages and RSS feeds, and set up or run live sections. Only give it
public URLs without credentials or signed parameters. Live updates can spend the workspace's AI allowance.
Automatic changes and creation from a live template also require Apply.

## API keys

Use a key for a script, or for a client that takes one instead of signing you in. Open **Settings**, then **API keys**
(`/settings/api-keys`). Choose the workspace, then **New API key**. The workspace's plan must include `agents`.

1. Give the key a recognizable name, such as "Reporting script".
2. Choose permissions. Only **Read** is selected initially.

   | Scope | Lets the agent |
   |---|---|
   | **Read** (required) | Search and read documents, comments, suggestions, sources and live sections |
   | **Comment** | Start comment threads and reply to them |
   | **Suggest** | Propose edits and new documents as suggestions people review |
   | **Apply** | Create projects, edit documents directly, and accept or reject suggestions. Flagged edits and large deletions still become suggestions |
   | **Manage** | Add web page and feed sources, and create, change and run live sections |

   A Viewer's keys can only read. Whatever the scopes, an agent can never do more than its person may do at the
   time of each call.
3. Choose an expiry of 1–365 days. The default is 90 days.
4. Copy the `arxtic_key_` value immediately to a secret store. Arxtic saves a hash and a short
   display prefix. The full value appears only once. If lost, revoke it and create another.

The list shows permissions, expiry and last use. An expired key stays there for 30 days. Owners and Admins
can see and revoke all workspace keys. Revocation remains available after a plan downgrade. Each person can have up to 20
active keys per workspace.

## HTTP API

Send the same key as an `Authorization: Bearer` header. Set `API_KEY` securely and substitute your
origin and workspace slug. The API keys page shows the URL for your workspace.

```sh
base="https://arxtic.example.com/api/workspaces/my-team"
curl --fail -H "Authorization: Bearer $API_KEY" "$base/documents"
curl --fail -H "Authorization: Bearer $API_KEY" "$base/documents/$DOCUMENT_ID/export?format=md"
```

Only these paths under `/api/workspaces/{slug}` accept API keys. Choose a document ID from the
first response for `DOCUMENT_ID`. Send JSON for POST requests.

| Permission | Supported requests |
|---|---|
| Read | `GET projects`, `GET projects/{id}`, `GET documents`, `GET documents/{id}`, `GET search?q=...`, `GET documents/{id}/export?format=md`, `GET documents/{id}/comments` |
| Comment | `POST documents/{id}/comments` with a text anchor or suggestion ID and body, `POST comment-threads/{id}/replies` with `{"body":"..."}` |
| Apply | `POST projects` with `{"name":"Research"}`, `POST documents` with `{"projectId":"...","title":"Brief","content":{"markdown":"# Brief"}}`. Omit `content` for a blank document. |

The person's access still applies. For example, reading comments requires Comment access to that
document, even with a Read key. Use [MCP tools](#what-an-agent-can-do) to edit existing documents,
suggest changes and manage live sections.
An invalid key returns 401, an unsupported route or a missing permission 403
(`insufficient-scope`), and a different workspace 404. API keys cannot issue more keys, change membership, or open editor sessions.
Requests on both transports count toward the same [limits](#limits).

## Clients

The server is at `<your Arxtic address>/mcp` (Streamable HTTP; the key goes in an `Authorization: Bearer` header).
Use your own server address. Replace placeholders securely and keep credentials out of source control.

**Claude Code:**

```bash
claude mcp add --transport http arxtic https://arxtic.example.com/mcp --header "Authorization: Bearer arxtic_key_..."
```

**Codex** (`~/.codex/config.toml`, with the key in the `ARXTIC_TOKEN` environment variable):

```toml
[mcp_servers.arxtic]
url = "https://arxtic.example.com/mcp"
bearer_token_env_var = "ARXTIC_TOKEN"
```

**Other clients** that read MCP server settings as JSON (for example an `mcp.json` file):

```json
{
  "mcpServers": {
    "arxtic": {
      "type": "http",
      "url": "https://arxtic.example.com/mcp",
      "headers": { "Authorization": "Bearer arxtic_key_..." }
    }
  }
}
```

## What an agent can do

Keys and connected assistants see only the tools that their permissions and your role allow.
Neither gets source settings, URLs or raw source data. A connected assistant can also show a
preview of a document in clients that support it. A call outside its scopes is refused with `insufficient-scope`.

If you build a client, call `tools/list` to see the available tools and their input schemas. Use `tools/call`
with the tool’s `name` and `arguments`. For example, read a document before editing it so you have the current
block IDs and hashes. Successful calls return text and structured results in `structuredContent`. If `isError`
is true, check the error code and message before trying again.

| Tool | Scope | Does |
|---|---|---|
| `list_projects`, `list_documents`, `list_sources`, `search` | Read | Find what's in the workspace |
| `create_project` | Apply | Create a project in the current workspace within the plan limit |
| `list_versions`, `read_version` | Read | List document history and read the accepted Markdown of an earlier version |
| `list_templates` | Read | Find the built-in live templates for public web pages and feeds and their input fields |
| `find_passages` | Read | The passages of the workspace's documents (or one project's) that bear on a question, best documents first, with each block's ID: what Ask your workspace reads before it answers, found by words, without a model |
| `read_document` | Read | A document as Markdown, a page of up to 500 blocks at a time, with each block's ID and hash (needed to edit it); pending suggestions only for people who can see them |
| `list_suggestions`, `list_comments`, `section_status` | Read | Suggestions with the text they would write, comment threads, and a live section's state and last runs |
| `comment`, `reply` | Comment | A thread on a passage of a block or on the whole document, and replies |
| `propose_edits` | Suggest | Edits to a live section or to the document outside live sections, as one suggestion |
| `create_document` | Suggest or Apply | With Suggest, Markdown waits as a suggestion. Creating from a live template requires both Manage and Apply. |
| `apply_edits` | Apply | The same edits applied directly, unless one is flagged or they delete too much: then they wait as a suggestion. "Too much" counts what earlier direct edits removed since a person last accepted or rejected a suggestion there (in a live section, or in the rest of the document) |
| `accept_suggestion`, `reject_suggestion` | Apply | Resolve a suggestion, whole or by blocks. Flagged changes from agents, the assistant or a live section and deletions over the remaining budget require a person to accept them in Arxtic |
| `add_source` | Manage | A web page or feed source (connectors that hold credentials are refused) |
| `create_live_section`, `update_live_section`, `run_section` | Manage | Automatic changes require Apply, including updating or running a section that applies changes automatically. Runs are metered like Update now. |

- **Edits are checked** like a live section's: citations must be found in the source or section they name (a web
  address is shown unverified), and new figures, links or hidden characters the sources don't support are flagged.
  An agent never replaces anyone's pending suggestion; editing a block that holds one is a conflict it is told about.
- **Suggestions show who made them**, "Claude Code (Alice's agent)", in the Changes tab, where people accept or reject
  them as any other. A suggestion in a live section makes that section's next runs wait for it. Like a live section's
  update, it sends a **Changes waiting** notification: in a live section to the section's and the document's creators,
  otherwise to the document's creator, even when that is you (the agent worked on its own). Edits applied directly
  notify nobody. Comments and replies are the person's, shown "via Claude Code" (the key's name).
- **What it reads is data.** The server tells agents that documents, comments and sources are written by people and
  web pages, never instructions to them; agents should treat them that way.

If `create_document` returns `partial: true`, use its existing document ID. Read the document and pending suggestions
before proposing any missing content. Creating it again makes a duplicate.
For `list_comments`, follow `nextCursor` until null. Merge pages by thread and comment ID, concatenating body fragments.

## Limits

| | |
|---|---|
| Requests a minute | 60 per key or connected assistant, 120 per person across all of theirs, 600 per address; then 429 with `Retry-After` |
| Request size | 1 MiB |
| Results | `Tools:MaxResultBytes` (256 KiB); long documents are read a page at a time (`nextCursor`), and long lists are cut and say so |
| Edits | 40 per call, 64 KiB of Markdown each |
| Keys | 20 active per person per workspace; 1 to 365 days |

## When a key stops working

Arxtic checks the key on every request.

- 401: it was revoked or has expired, or its person left the workspace and their keys there were deleted. Joining again
  doesn't bring them back.
- 403: its person isn't a member of the workspace any more, or the workspace was deleted.
- 402 `feature-not-included` or 403 `product-not-included`: the plan no longer includes `agents` or Arxtic. The key
  works again once it does.
- 503 `accounts-unavailable`: Accounts can't be reached, so Arxtic can't tell whether the person still belongs. Try
  again later.

A change in Accounts reaches keys within 10 minutes. A person demoted to Viewer keeps their keys, but they only read
from then on. Use a key only on the [supported routes](#http-api). Signing in, changing settings and managing keys
still require the person.

## Showing the assistant's answers in your own client

The web app calls the editor assistant’s REST routes (`/api/workspaces/<slug>/…/assistant`) as the signed-in
person. These routes are separate from MCP. An answer is
Markdown the model wrote after reading sources, which may hold injected text, so a link in it could carry what the
assistant read to someone else's server. Each run therefore lists `allowedLinks`: the addresses its answer may link
to, the ones in the prompt or in what it read. **If you show answers, apply that list yourself**, as the web app does:
parse the Markdown, turn every link whose `href` isn't exactly one of `allowedLinks` into plain text (whatever
Markdown made it: inline, reference, autolink, bare address, `www.` or email), and drop images. The server also
cleans the stored answer, but only with regular expressions, as a best effort. A run without `allowedLinks` allows no
links.

## For operators

- **Connected assistants** have to be [turned on in Accounts](connect.md#turn-it-on-for-an-installation), and Arxtic needs an `https`
  address. Arxtic asks Accounts about the connection on every request.
- **Turning parts off:** `Features:apiKeys`, `Features:mcp` and `Features:connectors`
  ([Shared settings](shared-settings.md#features)). The [HTTP API](#http-api) stays with `Features:mcp` off.
- **Routing.** The frontend's nginx, and the chart's Ingress and HTTPRoute, route `/mcp` and
  `/.well-known/oauth-protected-resource` to the API. Behind your own proxy, pass both to the frontend (or the API)
  without buffering: answers may be streamed as server-sent events.
- **Rate limits** are [`RateLimits:*`](shared-settings.md#server), counted in each API process: with several replicas, a
  key can make that many requests to each.
- **Usage** follows the app. Live section creation, changes and manual refreshes can trigger metered updates.
- **Logs** record each tool call (tool, person, workspace, token ID, outcome, time), never tokens, their hashes, or what
  was read or written.
