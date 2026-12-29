---
title: Workspaces, entitlements and usage
description: "Workspaces and roles, sharing, what a plan includes, how usage is counted and the problems the API answers with."
---

Everything in Arxtic belongs to a **workspace**: projects and everything under
them (sources, documents, jobs). Workspaces, their members and roles, what
their plan includes and their usage all come from **Accounts**, which Arxtic
runs with. This page says what each of them means here.

**Something you expected isn't there?** Check the workspace in the switcher first, then
[your role](#roles) in it, which an Owner or Admin can change, then
[what the plan includes](#entitlements). To let someone read or edit one document only,
[share it](sharing.md) instead of adding them to the workspace.

How the two are connected is in [Shared settings](shared-settings.md#accounts).

## Switching workspaces

The workspace menu remembers the most recent workspace for each person in this
browser; a link to a workspace takes precedence. **Create team** at its end
leads to Accounts.

## Terms

| Term | Meaning |
|---|---|
| Account | A person's sign-in (the `sub` of their token). |
| Workspace | Owns content and membership. Two kinds: Personal and Team. |
| Personal workspace | Every account has exactly one. Its only member is its Owner. |
| Team | A workspace with members, made and managed in Accounts. |
| Member | An account in a workspace, with a role. |
| Role | Owner, Admin, Member or Viewer (below). |
| Guest | A signed-in account a document is shared with that isn't a member of the document's workspace ([below](#sharing-documents)). |
| Entitlements | What a workspace may use: a tier, features and limits. |
| Usage | Metered consumption, attributed to a workspace and a member. |

## Roles

| | Viewer | Member | Admin | Owner |
|---|---|---|---|---|
| See the workspace's projects, sources and documents | yes | yes | yes | yes |
| Create, edit, archive and delete content (projects, sources, documents) | | yes | yes | yes |
| Manage groups, the public pages and other people's connected accounts and API keys; see the activity log | | | yes | yes |

Members, roles, names and deleting a team belong to Accounts: the workspace
menu links there.

Access changes reach documents that are open at the time. When a membership is
lowered or ends, or a team is deleted, the API asks the collab service
to close that person's document connections in the workspace and refuse their
older collab tokens. The change applies whatever the collab service does: if it
can't be reached, the API retries in the background for about two minutes and
logs an error if it still can't. Either way an open collab connection ends when
its token expires (tokens last 15 minutes), and the editor reconnects with a
fresh token, which only the access the person still has can get.

## Sharing documents

Beyond their role, people can get access to one document at a time: a
**share** given to them by name or through a **group**, or the document's
**link**. Everyone ends up with one level per document, View, Comment, Suggest or
Edit:

| Person | No share | Shared at Suggest | Link at View | Document in the trash |
|---|---|---|---|---|
| Owner, Admin | Edit | Edit | Edit | View |
| Member | Edit | Edit | Edit | View |
| Viewer | View | Suggest | View | View |
| Member or Viewer, on a restricted document | no access (404) | Suggest | View, once they open the link | View if they have a share |
| Guest (signed in, not a member) | no access (404) | Suggest | View, once they open the link | no access |
| Anonymous | no access | | | |

- **A restricted document** opens only for the people and groups it is shared
  with, whoever opened its link, and always for the workspace's Owners and
  Admins. For everyone else it doesn't exist, in lists, search and Ask too.
- **Only a role gives Edit.** A Viewer or a guest gets Suggest at most. A share
  at Edit is for Members, on a restricted document.
- **Commenters** read the whole document with its pending suggestions (people at
  View see it without them) and take part in comments. At **Suggest** they also
  write, as suggestions of their own. Nobody below Edit accepts suggestions or
  rejects someone else's.
- **Guests** are people who aren't members of the workspace but hold a share on
  one of its documents. They take no seat, never trigger AI, never see sources
  or section settings, and reach no `/api/workspaces/...` route: they use
  `/api/shared/...` (below), and see the document at `/shared/d/{id}`. A member
  who is removed but holds a share becomes a guest at once. The `guests` limit
  caps how many a workspace may have.
- **The link** ("signed-in people with the link can view, comment or suggest")
  is off until someone turns it on, and may expire (at most 365 days ahead).
  Opening it (`/l/{token}`) gives the person a share at the link's level.
  Lowering, rotating or turning off the link takes effect at once for everyone
  who used it; an expired link opens nothing, and turning it on again makes a
  new one.
- **Who changes sharing:** members who can edit the document, outside the
  trash. Every member who can open it sees who has access; only those who
  can change it see the link's URL.
- **Groups** share documents with several people at once: a client's team,
  contractors, the board. Owners and Admins make them under Groups in the
  [settings](#settings) and choose who is in them, members and guests alike
  (at most 100 groups of 200 people, names unique in the workspace). Members
  and above see them and share a document with one from its Share dialog.
  People who join a group get access to every document it is
  shared with at once, and people who leave it lose that access (their own
  shares stay); changing or removing the group's share, or deleting the group,
  applies to everyone in it. A group share tells the people it gives something
  by notification; joining a group tells nobody. Someone removed
  from the workspace stays in its groups, as a guest.
- **Finding people:** by name among the workspace's Viewers (on a restricted
  document, Members too), or one person exactly by email. An email only finds
  someone who has signed in to Arxtic with it and confirmed it, and isn't shown.
- **Invitations by email** are for everyone else. Accounts sends the email, and
  the document opens for whoever signs in with that address, as a share from the
  person who invited them. An invitation ends when it is accepted or removed, or
  after 30 days. Until then, those who can change sharing see its address;
  afterwards nothing keeps it, and the activity log never has it.
- **Lowering access closes connections.** Removing or lowering a share or a
  group's share, someone leaving a group or a group deleted, a guest
  leaving, a document restricted, and the link lowered, rotated, turned off or
  expiring close the
  affected people's open editors and refuse their older collab tokens, to the
  millisecond. A raised level applies when the editor next reconnects. Collab
  tokens follow the level: a View connection gets the document without pending
  suggestions or comments, as its own read-only document.
- **Public pages** (`/p/{token}`): Owners and Admins can publish a document
  read-only on the open internet, if the plan includes `public_pages`. The page
  shows the accepted content (no pending suggestions, comments, names, emails,
  workspace or instructions), keeps itself current, is never indexed, and can
  list its live sections' sources (only web page, RSS and GitHub sources show a
  URL). Unpublishing ends it at once; publishing again makes a new URL. It also
  stops when the document goes to the trash or the plan loses the feature.

## URLs

The web app shows a workspace at `/w/{slug}` (home), with its projects at
`/w/{slug}/projects` and `/w/{slug}/projects/{id}`, documents at
`/w/{slug}/d/{id}`, and `/w/{slug}/sources`, `/w/{slug}/search`,
`/w/{slug}/trash` and `/w/{slug}/settings`. `/` opens the last workspace used, else the personal
one. Outside any workspace: `/settings`, `/notifications` (the inbox for every workspace
and shared document), `/shared` ("Shared with me") and `/shared/d/{id}` (a
shared document, for guests), `/l/{token}` (opening a document's link),
`/invited/{documentId}` (accepting an invitation by email) and
`/p/{token}` (a public page, without sign-in). The switcher at the top left lists the personal workspace first, then
teams by name.

Slugs are lowercase `[a-z0-9-]`, 3 to 40 characters, and unique.

## Settings

**Settings** in the account menu has everything about you and, below it, about the open workspace. What you change
there is saved at once.

| Page | What it has |
|---|---|
| **General** | The theme, the language, shortcuts of a single key, and the AI model for the assistant. They follow you to every browser. All but the model are the same in every app |
| **Notifications** | What you hear about, and on which device |
| **API keys**, **Connect an assistant** | [How other programs get in](agents.md) |
| **Account**, **Email** | Your name, sign-in and what you get by email, in Accounts |

Below the workspace's name:

| Page | What it has | Who has it |
|---|---|---|
| **General** | Its name, address and your role. Owners and Admins change it in Accounts | Everyone |
| **Groups** | The [groups that documents are shared with](sharing.md#sharing) | Owners and Admins; Members see them |
| **Activity** | Who shared, linked, published, connected and exported what | Owners and Admins |
| **Export** | [The whole workspace as a zip](writing.md#zip-export-and-import) | Owners and Admins |

## Report a bug

Choose **Report a bug** in the account menu and say what went wrong. Leave out passwords and private data.
On an installation with [Support](self-hosting.md#operator-cutover), the report includes your description,
account identifier and app version. The app skips screenshots and browser logs. Check Support for replies.

On the default Accounts route, review the screenshot and browser logs before sending. You can leave either
out. Replies go to your email address.
If the menu has no reporting option, use the installation's support contact.

## What comes from Accounts

Accounts puts a person's workspaces, their role in each and what each plan
includes into the access token, as the `workspaces` claim. Arxtic keeps a copy
and updates it when someone signs in or their token is renewed. A token older
than the copy changes nothing, and content is never deleted because of a claim.

- **A new account** has no claim for its first few seconds. Workspace routes
  then answer 403 `account-not-ready`, and the web app shows that the account
  is being set up until it is.
- **An API key** has no token of its own, so Arxtic asks Accounts about its
  person, at most every 10 minutes ([agents](agents.md#limits)).
- **A plan with an end** (`validUntil`) counts as Free with nothing in it once
  that has passed, until Arxtic hears about the next one.
- **Deleted people and teams** are asked for once a minute
  ([below](#deleted-accounts-and-teams)).

A token with 50 workspaces is about 13 KB. The bundled nginx and the backend
accept that. An ingress controller or load balancer in front may need larger
header buffers, for ingress-nginx `large-client-header-buffers: "4 32k"`.

## Entitlements

Every workspace has entitlements: a `tier`, a set of `features`, `limits`,
and whether it `included`s Arxtic at all. `GET /api/workspaces` returns them
with each workspace.

A plan without Arxtic (`included: false`) answers **403
`product-not-included`** with a link to the plans, and the web app shows "This
workspace doesn't include Arxtic".

### Arxtic's keys

Accounts' catalog gives each plan these. A limit that is `null` is unlimited,
and one the catalog doesn't name is 0.

| Key | Kind | Enforced | Over the limit / without the feature |
|---|---|---|---|
| `projects` | limit | Creating a project, and unarchiving one, when the workspace already has this many non-archived projects. Creates and unarchives in the same workspace run one at a time, so two at once can't both pass the limit. | 402 `limit-reached`, `limit: "projects"` |
| `live_sections` | limit | Creating a live section when the workspace already has this many (detached sections don't count). Creations in the same workspace run one at a time, so two at once can't both pass the limit. A detached section that comes back (undo, or a node that syncs late) is never refused: past the limit it comes back paused (recorded as paused for the limit). Resuming any paused section (`PUT {status: "Active"}`), or running it with Update now, is refused while the other sections fill the limit | 402 `limit-reached`, `limit: "live_sections"` |
| `min_check_interval` | limit (minutes) | Not a count: the shortest check interval the workspace's sources may use, rounded up to an interval (60 means Hourly). Setting a shorter one on a source is refused; sources that already have one are checked at this floor. `Sources:MinCheckInterval` sets a floor for the whole server, and the larger of the two applies | 422 `check-interval-too-short`, `minimum`, `links.upgrade` |
| `guests` | limit | A new guest in the workspace: sharing a document with someone who isn't a member and isn't a guest yet, or such a person opening its link or accepting an invitation. Members and existing guests never count, nor do anonymous readers of public pages. Changes in the same workspace run one at a time | 402 `limit-reached`, `limit: "guests"` |
| `storage_mb` | limit (MiB) | Not a count: the megabytes of files the workspace holds (uploads, and the images of imported Word files, those of documents in the trash included), and the text of the notes and documents kept as sources. An upload or a longer note that would pass it is refused; a Word import keeps its text and leaves its images out, with a warning. Uploads at the same moment can each pass the check, so the limit can be passed by the files in flight | 402 `limit-reached`, `limit: "storage_mb"` |
| `monthly_delivery_mb` | limit (MiB) | Not a count: the megabytes of the workspace's images and files that were downloaded this calendar month (UTC), whoever opened them. Guests and visitors of public pages stop at it, members at twice as much, and it starts at nothing on the 1st. Document text and members' exports don't count. Images embedded in a guest's Word export do count. A plan without this limit has none | 429 `download-limit` |
| `public_pages` | feature | Publishing a document as a public page, and serving it | 402 `feature-not-included`, `feature: "public_pages"` |
| `agents` | feature | API keys and the MCP server ([configuration.md](configuration.md#agents-and-mcp)): creating keys, using keys over HTTP and every request to `/mcp`. Members may still list and revoke keys after a downgrade | 402 `feature-not-included`, `feature: "agents"` |
| `source_hooks` | feature | Source hooks ([configuration.md](configuration.md#source-hooks)), when the server has `Sources:Hooks:Enabled`: creating, reading, rotating and deleting a source's hook, and every request a hook receives, checked each time, so a plan that loses it stops every hook at once | 402 `feature-not-included`, `feature: "source_hooks"` on the member routes; the hook itself answers a 404 |
| `ai` | feature | Live section runs that need the model: Update now is refused, the sweep doesn't queue them, and one that was already queued (a template's first fill, for example) ends Skipped, never failed and with no notification, keeping its change for when the plan includes AI. Also the assistant: its requests are refused | 402 `feature-not-included`, `feature: "ai"` |

Server-wide AI (`Ai:Provider=none`) still wins: with AI off, AI features
answer 404 `feature-disabled` whatever the plan says.

### Selling the assistant on its own

`Commerce:Resources:Assistant` names a resource of Accounts' marketplace that a
workspace has to buy for the assistant, drafts and workspace questions, on top
of its plan ([Shared settings](shared-settings.md#server)). Without the
purchase they answer 402 `purchase-required` with a link to it.

## Usage

Arxtic meters one thing:

| Meter | Unit | Recorded |
|---|---|---|
| `ai_tokens` | tokens (prompt plus output, as the AI provider reports them; when it reports none, characters / 4) | After each live section run that called the model (its source summaries and repair retries included), against the workspace and the member it is attributed to (below); and after each of the assistant's model calls, against the person who asked, or the attributed Owner for a weekly check. With [retrieval](configuration.md#retrieval) on also what is embedded, times `Retrieval:UsageMultiplier`: a source against the attributed Owner, a document against whoever edited it last, a search against whoever searches. |

A run or an answer that fails costs nothing. An answer that was cut off costs
what the person got to see. The daily caps on model calls
(`LiveSections:MaxModelCallsPerWorkspacePerDay`,
`Assistant:MaxModelCallsPerWorkspacePerDay`) count every call, including retries and failed calls.

**Operator workspaces.** For a workspace created and still owned by someone listed in Accounts' `Operator:Unlimited`,
the product grant can include `usage` in its `unlimited` list. Arxtic then skips the hourly assistant request limit,
the daily section run limit and the daily model call caps for sections, weekly checks, the assistant and document
embedding. Permissions, the `ai` feature, one assistant request at a time and per-request limits still apply.
Turning off billing can give everyone unlimited included usage, but that alone leaves these AI limits in place.

For a plan without a monthly download limit, the operator can still [limit downloads per visitor](shared-settings.md#server)
with `RateLimits:VisitorDownloadsMb`.

**Attribution.** A run is attributed to the member who asked for it (Update
now, a change to the section's settings, creating the section, for its
first fill, or a tool's `run_section` for the person whose token it is) as
long as they are still a member who can edit content.
Otherwise, and for runs nobody asked for (a source or upstream section
changed, a scheduled slot) and weekly checks, it is attributed to the workspace's
longest-standing Owner. When there is no such Owner the run is recorded as
skipped.

**How it is counted.** Nothing that needs the model starts without Accounts'
yes: Arxtic first holds an estimate (the prompt's characters / 4 plus the
largest answer it may give), then charges what the provider reported, or gives the
hold back. When a member asks for a run, the hold is made before the job is
queued, so they hear at once that the included usage is spent (402
`usage-limit`, with links to usage and plans). While Accounts can't be reached,
nothing new starts (503 `usage-unavailable`) and queued jobs wait. A charge that
Accounts didn't confirm is kept and sent again.

## Deleted accounts and teams

The worker asks Accounts once a minute which people and teams were deleted. In
both cases access ends first, then the content goes; an erasure that stops
partway is finished later, and waits for exports, imports and source checks
that still run.

- **A deleted person** is refused with 403 `account-deleted` from then on, and
  never set up again. Their Personal workspace is erased with everything in it.
  Everywhere else go their API keys, connected accounts (revoked at the provider
  where it allows: a team's source that used one needs connecting again),
  conversations with the assistant, notifications, mentions, reactions, stars,
  shares, places in groups and the open invitations they sent. What they wrote
  in a team stays, by "a former member", and so does the record of its usage.
- **A deleted team** is erased with its projects, documents, sources, files,
  groups, templates, exports, API keys and activity log. The record of its usage
  stays.

## Problems

Errors from workspaces, entitlements and usage are RFC 9457 problems
(`application/problem+json`) whose `type` is one of the codes below. `links`
carries the links to Accounts that apply.

| Status | `type` | When | Extra members |
|---|---|---|---|
| 400 | `invalid-request` | A field of the request is missing or wrong | `errors`: the messages for each field |
| 400 | `invalid-config` | A source's connection settings repeat a key, or have keys that differ only in case (at any level, headers included), or its address has `***` in place of a key that isn't saved for that host, or a web page source's CSS selector is invalid or too complex ([configuration.md](configuration.md#sources)) | |
| 400 | `secret-required` | A source's new settings point elsewhere (another host, or another GitHub repository) without sending the secrets they had again | `keys`: the secret settings to send again (or send empty to remove) |
| 402 | `limit-reached` | A limit would be passed: a plan limit; `model_calls_per_day`, the server's daily cap on the model calls of a workspace's section runs and weekly checks (`LiveSections:MaxModelCallsPerWorkspacePerDay`, [configuration.md](configuration.md#live-sections)); or `assistant_model_calls_per_day`, the same for the assistant (`Assistant:MaxModelCallsPerWorkspacePerDay`, [configuration.md](configuration.md#assistant)). The two server caps have no upgrade link | `limit`, `max`, `links.upgrade` |
| 402 | `feature-not-included` | The plan lacks a feature | `feature`, `links.upgrade` |
| 402 | `usage-limit` | The workspace's included usage and credit are spent | `meter`, `links.usage`, `links.upgrade` |
| 402 | `purchase-required` | The workspace hasn't bought this part of the app ([above](#selling-the-assistant-on-its-own)) | `links.upgrade` |
| 403 | `connection-needs-sign-in` | A connected assistant's grant no longer matches the workspace here (the person's role or the plan changed): signing in to Arxtic once brings them together again | |
| 403 | `product-not-included` | The workspace's plan doesn't include Arxtic | `links.upgrade` |
| 403 | `profile-hidden` | Publishing a page for a person or Team whose profile a moderator hid | `links.decisions` |
| 403 | `usage-forbidden` | Accounts says that this member may not use what is metered | |
| 409 | `conflict` | Someone else changed the same item first. Read its current state before retrying. | |
| 409 | `document-changed` | Saving a title or brief that somebody else changed since the caller read it | `current` |
| 409 | `anchor-moved` | The text under a new comment's range changed, or one of its blocks is gone: recompute the points and retry | |
| 409 | `suggestion-resolved` | The suggestion was already accepted, rejected, replaced by a newer run (superseded) or orphaned (its text is gone) | |
| 409 | `undo-expired` | Taking back an accept or a reject whose text changed since, that someone else made, or that is more than a few minutes old | |
| 409 | `source-exists` | The project already has a source with the same connector and settings | `sourceId` |
| 409 | `section-detached` | A live section whose node is no longer in its document was asked to run or change; it can only be deleted | |
| 409 | `document-in-trash` | Sharing a document, changing a share or turning on its link while it is in the trash (removing access works there too); verifying it or changing its review there | |
| 409 | `group-name-taken` | Another group in the workspace has that name (ignoring case) | |
| 404 | `feature-disabled` | AI, the assistant or Ask your workspace is turned off on this server, for every plan | `feature`: `ai`, `assistant` or `answers` |
| 404 | `link-not-found` | Opening a link that is unknown, turned off or expired, an invitation that is over or went to another address, or one whose document is in the trash or can't be opened (one answer for all) | |
| 422 | `share-not-needed` | Sharing with someone whose role already gives at least that level | |
| 422 | `share-level-not-allowed` | Edit on the link, on a document that isn't restricted, or for a Viewer or a guest | |
| 422 | `invalid-expiry` | A link expiry in the past or more than 365 days ahead | |
| 422 | `scope-not-allowed` | An API key asking for scopes beyond the person's role (Viewers may hold `read` only) | `allowed`: the scopes the role may hold |
| 403 | `account-not-ready` | The account is still being set up; try again in a few seconds | |
| 403 | `account-deleted` | The signed-in person's account was deleted | |
| 413 | `file-too-large` | An upload over `Storage:MaxFileBytes`, a Markdown or HTML import over 2 MiB, a Word file over `Documents:MaxDocxImportBytes`, or a zip over `Archives:MaxImportBytes` | `max` (bytes) |
| 413 | `template-too-large` | A document over 4 MiB of content saved as a template | |
| 413 | `too-large-to-convert` | The collab service can't turn the content into a document (an import or new document past its 20,000-block cap, or too much for a conversion worker's memory), or a Word file past its caps (archive entries, uncompressed size, compression ratio, a part unpacking past its declared size, images), named in `detail` | `max` when the collab service gives its limit |
| 415 | `unsupported-file-type` | An upload that isn't an allowed type (read from its bytes), or an import that isn't Markdown, HTML or a Word file (a ZIP that isn't a `.docx` included) | `allowed` (content types) |
| 429 | `rate-limited` | Too many requests of one kind from one user (uploads, imports, exports, collab tokens for one document, share candidates and link redemptions at 30 a minute, comments (30 a minute, threads and replies together), entering suggesting mode (10 a minute), assistant requests (`Assistant:RequestsPerHour`, one running at a time per person, or a full queue)), and MCP and HTTP requests per API key and per person ([configuration.md](configuration.md#agents-and-mcp)); a `Retry-After` header says when to try again | `retryAfter` (seconds) |
| 404 | `content-not-found` | The collab service has no content for the document | |
| 404 | `section-not-found` | The collab service found no live section with that ID in the document now (unknown, detached, or a pending insertion) | |
| 409 | `document-conflict` | The document changed in a way that conflicts with the request; retrying may work | |
| 422 | `invalid-patch` | Accepting or rejecting a suggestion on blocks that don't hold it | |
| 422 | `invalid-comment` | An empty comment, one over 10,000 characters or mentioning more than 20 people and documents, or a range the collab service can't mark (malformed, or over 50 blocks or 10,000 characters) | |
| 422 | `dependency-cycle` | A live section would read itself through its upstream sections | `sectionId`: the upstream section that closes the cycle |
| 422 | `invalid-content` | The collab service couldn't use the content (Markdown or HTML that doesn't convert, or a Word file that is encrypted, damaged, another kind of package, or declares XML entities); `detail` says why | |
| 422 | `hook-mode-not-allowed` | A source hook in a mode its connector doesn't take, or that this server can't verify; or any hook on a note, an upload or an inbound mail source. Token mode works for every other source ([configuration.md](configuration.md#source-hooks)) | |
| 422 | `check-interval-too-short` | A source's check interval is shorter than the floor (`min_check_interval` or `Sources:MinCheckInterval`) | `checkInterval`, `minimum` (an interval name); `links.upgrade` when the plan sets the floor |
| 502 | `collab-unavailable` | The collab service, which keeps document content, isn't configured, can't be reached, timed out or failed (creating a document, a collab token) | |
| 502 | `storage-unavailable` | The object store (`Storage:Provider` `s3` or `gcs`) can't be reached, refused the request, or isn't configured for a file stored in it | |
| 502 | `usage-rejected` | Accounts refused to count usage, which points to its configuration; the details are in the log | |
| 503 | `usage-unavailable` | Accounts can't be reached, so nothing that is metered starts | |
| 503 | `accounts-unavailable` | An API key was used while Accounts can't be reached | |
| 422 | `source-unreadable` | The source can't be read; `detail` says why | |
| 409 | `connect-again` | The provider no longer accepts the project's connected account; `detail` names it | |
| 422 | `credential-rejected` | A pasted token failed the provider's check, or the account can't read what a source's settings name; `detail` says why | |
| 422 | `credential-kind-not-allowed` | A pasted token for a provider that connects through its sign-in (Google), or a sign-in for one that takes a token (Jira) | |
| 422 | `credential-missing` | An action needs the project's connected account for a provider, and there is none | |
| 422 | `invalid-archive` | A zip import refused whole: not a zip or damaged, a path outside the archive, a symbolic link, an encrypted entry, two paths differing only in case, too many entries, too large unpacked or compressed too well, or no Markdown or HTML file; `detail` says which | |
| 429 | `archive-busy` | A workspace already has two zip exports or imports queued or running | |
| 429 | `download-limit` | The workspace's files were downloaded as much as its plan allows this month (`monthly_delivery_mb`); a `Retry-After` header says when the next month starts | |
| 409 | `archive-not-ready` | Removing an export or import whose job is still running | |
| 409 | `too-many-api-keys` | A person already holds 20 active API keys in the workspace | `max` |
| 503 | `connector-not-configured` | A provider's sign-in isn't set up on this server (its client ID and secret) | |
| 422 | `google-file-unavailable` | Importing a Google Doc: nobody chose the file for this project, or Drive won't give it (gone, not shared with the account any more, or in the trash); `detail` says which | |
| 502 | `google-unavailable` | Importing a Google Doc: Google failed, didn't answer in time or is rate-limiting; try again later | |

### Tool errors

The tools agents and the assistant use have no routes of their own.
They refuse with a code taken from these problem types: `not-found` (including another workspace's IDs, and a person
who is no longer a member), `forbidden` (the role or level is too low), `insufficient-scope` (the token lacks the
tool's scope), `invalid-input`, `conflict`, `suggestion-resolved`, `needs-person` (`accept_suggestion` on an agent's
or the assistant's suggestion the guardrails flagged: a person accepts it in the app), `limit-reached`,
`feature-not-included`, `rate-limited`, `collab-unavailable`, `ai-unavailable`, and `internal` for a failure on the
server.

On `/mcp` a refused tool call is a tool error with one of these codes, not an HTTP problem; a missing, expired or
revoked token, or one whose person or plan no longer allows it, is 401 with `WWW-Authenticate: Bearer`, and a client
over its rate is 429 ([configuration.md](configuration.md#agents-and-mcp)).

## API

| Route | Who | |
|---|---|---|
| `GET /api/workspaces` | any account | The caller's workspaces with role and entitlements, personal first |
| `GET /api/workspaces/{slug}` | members | The workspace and its members |
| `GET /api/workspaces/{slug}/activity?category=&cursor=&limit=` | Owner, Admin | The activity log, newest first: who shared, linked or published documents, connected or disconnected accounts, made or revoked API keys, and exported. `category` is `sharing`, `public_pages`, `accounts`, `agents` or `exports`; `{items, nextCursor}`, 50 a page and at most 100. Entries are kept for a year; an erased account's entries forget the person. 403 for Members and Viewers |
| `/api/workspaces/{slug}/projects/...` | members (Viewers read only) | Projects and sources. A source has `hook` (`{enabled, mode, lastReceivedAt}` or null) and, for members who edit, an Email source's `inboundAddress` |
| `GET /api/workspaces/{slug}/sources` | members | Every source of the workspace's projects, archived ones included, as `[{source, project: {id, name, archivedAt}}]`, most recently changed first (the Sources page) |
| `POST /api/workspaces/{slug}/projects/{id}/sources/{sourceId}/check` | members who edit | Check now: 202 `{outcome, jobId}` |
| `GET`, `PUT` `{mode, enabled, providerSecret?}`, `DELETE /api/workspaces/{slug}/projects/{id}/sources/{sourceId}/hook`, `POST .../hook/rotate` | members who edit (needs `source_hooks`, and `Sources:Hooks:Enabled`) | A source's hook: its URL and secret, turn it on (201 when new) or change its mode, rotate both (the old ones stop at once), delete. 404 while hooks are off; 422 `hook-mode-not-allowed` ([connectors.md](connectors.md#hooks)) |
| `POST /api/workspaces/{slug}/projects/{id}/sources/{sourceId}/inbound-address/rotate` | members who edit | An Email source's new address, `{inboundAddress}`; the old one stops at once. 404 for other sources and while inbound email is off |
| `GET /api/workspaces/{slug}/projects/{id}/credentials` | members | The project's connected accounts, one per provider (`notion`, `confluence`, `slack`, `jira`, `linear`, `github`; of `google` one for each person who chose files): `id`, kind, label, account, status (`Active`, `NeedsReconnect`), who connected it and when, `canDisconnect`, and for `google` the chosen `files` (members who edit). Never a token |
| `PUT /api/workspaces/{slug}/projects/{id}/credentials/{provider}` `{token, metadata?}` | members who edit | Connects a pasted token after one call to the provider checks it (422 `credential-rejected`): 201 when new, else 200. Only providers that take tokens (422 `credential-kind-not-allowed`) |
| `DELETE /api/workspaces/{slug}/projects/{id}/credentials/{accountId}` | who connected it, Owner, Admin | Deletes it, and revokes it at the provider where it can, unless another project uses the same account; 403 for anyone else |
| `GET /api/connectors` | any account | The connector catalog: each connector's fields, sign-in and hooks, and whether this server has it set up |
| `GET /api/connectors/{provider}/authorize?projectId=` | members who edit | `{authorizeUrl}`, the provider's sign-in (Google's has people choose files), and a short-lived cookie that ties the flow to this browser (503 `connector-not-configured`, 422 `credential-kind-not-allowed` for a token-only provider) |
| `GET /api/connectors/{provider}/callback`, `GET /api/connectors/github/setup` (the GitHub App) | the browser coming back | Stores the account and sends the browser to the web app's `/connected?connector=<provider>&result=connected`, or `result=error&reason=` one of `invalid_state`, `forbidden`, `denied`, `token_exchange_failed`, `not_configured`, `pending_approval` (an organization's approval of the GitHub App is pending). That page tells the window that opened it, and closes |
| `POST /api/hooks/s/{hookId}` (and `.../{hookId}/{token}`), `POST /api/hooks/github`, `POST /api/hooks/slack`, `POST /api/hooks/email` | anyone (each checks its own proof) | Source hooks, the GitHub App's webhook, the Slack app's events and inbound mail. Empty answers: 200 when accepted, whatever it led to; the same 404 for every refusal; 413; 429 with `Retry-After` |
| `/api/workspaces/{slug}/documents/...` | members (Viewers read only) | Documents: list (`?projectId=&q=&deleted=`, most recently edited first), create, read, change (title, brief, project), trash (`DELETE`), `restore-from-trash`, delete for good (`DELETE ?permanent=true`, only from the trash), `collab-token` (the caller's level: `edit`, `suggest`, `comment` or `view`, and `view` for documents in the trash; a `view` token opens `view:{id}`, the document without pending suggestions or comments), `export?format=md\|html\|docx` (a download; `markdown` is taken for `md`; in HTML, the workspace's images get signed URLs on `App:PublicUrl` that load from a saved file for `Files:ExportUrlDays`, 7 by default; a DOCX file embeds them, up to 20 MiB), `import` (multipart `projectId` and `file`: Markdown or HTML, at most 2 MiB, or a Word `.docx`, at most `Documents:MaxDocxImportBytes`, 10 MiB by default, whose images become files of the new document; the answer carries `warnings` for what a Word file's import left out), and `versions` (list, get with content, name, `restore`; Viewers get a version's content as its accepted view, without pending suggestions; naming and restoring need edit access and a document outside the trash). A document of another workspace is not found |
| `POST /api/workspaces/{slug}/documents/{id}/duplicate` `{projectId?, title?}` | Members and above | A copy of the document in the same or another project of the workspace (201): its accepted text, brief, images and live sections (same settings and inputs, Ask first). 409 for a document in the trash; 402 `limit-reached` (`live_sections`, `storage_mb`); 10 a minute per person |
| `GET`, `PUT /api/workspaces/{slug}/documents/{id}/review` `{ownerUserId, intervalDays}`, `POST .../review/verify` `{note?}`, `GET`, `PUT .../projects/{projectId}/review-settings` `{intervalDays, weeklyChecks}` | members read; members who edit verify; Owners and Admins change owners, intervals and weekly checks | Document reviews: a document's owner (a member who can edit), its review interval (its own, else the project's, else 90 days; 1 to 730), whether it is verified, due or overdue, its newest 50 verifications, when a weekly check last read it, and what the caller may do. Verify records a verification now (a note of at most 500 characters; 10 a minute per person and document). 409 `document-in-trash` for changes to a document in the trash |
| `GET /api/workspaces/{slug}/documents/starred`, `GET .../documents/recent?limit=`, `PUT`/`DELETE .../documents/{id}/star`, `POST .../documents/{id}/visits` | members (Viewers too) | The caller's own starred documents (latest star first, at most 200; 409 past it or for a document in the trash) and the documents they opened last (`limit` 1 to 50, 20 by default; the editor records each opening), both without the trash |
| `/api/workspaces/{slug}/documents/{id}/sections`, `/api/workspaces/{slug}/sections/...` | members (Viewers read only) | Live sections: a document's sections, create (`placement`: `wrapBlocks`, `afterBlock` or `clientInserted`; none puts it at the end), read, change (settings, `inputs`, `status` Active or Paused), delete (unwraps it, keeping its content), `run` (Update now: `202 {jobId, followUp}`, whose progress `/api/jobs/{jobId}/stream` shows; `followUp: true` means that run was already going and another follows it) and `runs`. A run that needs the model is refused up front like other AI requests (404 `feature-disabled` with AI off, 402 `feature-not-included` or `usage-limit`), and with 402 `limit-reached` (`model_calls_per_day`) when the workspace's runs reached the server's daily cap. A section of another workspace is not found |
| `/api/workspaces/{slug}/documents/{id}/suggestions?status=`, `/api/workspaces/{slug}/suggestions/{id}/accept`, `/reject`, `/api/workspaces/{slug}/sections/{sid}/suggestions/accept-all` | members (Viewers read only) | A document's suggestions, newest first (below Comment level, such as a Viewer without a share, only resolved ones, as they see the document without pending changes); accept or reject one, or with `{blocks}` (from `Suggestion.blocks`: what a replace or delete targets, the blocks an insert added) only those blocks (either way, only blocks recorded for the suggestion); accept all of a section's pending suggestions. A resolved suggestion, a per-block call that resolves nothing, and an accept that loses a race with another are 409 `suggestion-resolved`; one whose text people deleted is Orphaned |
| `POST /api/workspaces/{slug}/suggestions/{id}/undo` `{blocks}`, `PUT .../suggestions/{id}/reason` `{reason}` | members who can edit (undo: also a person's own suggestion they withdrew) | Undo takes back the caller's own accept or reject of these blocks: for five minutes, while their text is unchanged (409 `undo-expired`). The reason says why a suggestion was rejected (`Wrong`, `NotRelevant`, `SourceWrong` or `KeepWording`), which the section's next updates are told. Both answer the suggestion |
| `GET`, `PUT`, `DELETE /api/workspaces/{slug}/documents/{id}/report` `{weekday, time, timezone, readers}` | members who can edit | The document's weekly report ([Weekly reports](writing.md#documents)): when it is made and which members get it, with those it can go to. `DELETE` stops it |
| `GET /api/workspaces/{slug}/review?limit=` | members who can edit | Every change that waits in the workspace, for the Review page: `{total, changes: [{document, section, suggestion, changes}]}` with the words that go and come in, at most `limit` (0 to 100, 100 by default; 0 only counts) |
| `GET /api/workspaces/{slug}/health` | members who can edit | What keeps documents from staying current, for the Health page: `{sources, sections, documents}`, at most 100 of each: sources that can't be read with the sections that read them, live sections that need someone with why, and documents overdue for review or with live sections and no reviewer |
| `POST /api/workspaces/{slug}/documents/{id}/review-request` | members | Tells the document's owner (without one, those who made the sections and the document) that its waiting changes need a review: 204, or 409 when none waits. 10 a minute per person |
| `POST /api/workspaces/{slug}/documents/{id}/person-suggestion`, `POST /api/shared/documents/{id}/person-suggestion`, `POST /api/shared/suggestions/{id}/reject` `{blocks}` | anyone at Suggest or Edit; the author | Enters suggesting mode: `{suggestionId}`, the caller's open suggestion on the document (pending, nothing of it resolved yet) or a new one (author kind `Person`, no section), registered with the collab service so the marks the caller's editor writes with its ID are kept. Its blocks and edits follow the document (`insert` for a new block, `replace` for marks inside one). Editors accept or reject it as any suggestion; its author may reject (withdraw) it. One that never holds a block is deleted after a day |
| `/api/workspaces/{slug}/documents/{id}/comments?status=All\|Open\|Resolved&cursor=&limit=`, `POST .../comments` `{anchor: {start, end, quote} \| null, suggestionId?, body}`, `/api/workspaces/{slug}/comment-threads/{tid}/replies`, `/resolve`, `/reopen`, `DELETE .../comment-threads/{tid}`, `PUT`/`DELETE /api/workspaces/{slug}/comments/{cid}`, `GET .../documents/{id}/mention-candidates?q=` | Comment level or more (members who can edit, and Viewers a share raises to Comment) | Comment threads, newest activity first, `{items, nextCursor}`, 50 a page and at most 100. An anchored thread is marked by the collab service (409 `anchor-moved` when the text changed; 502 `collab-unavailable` when it can't be reached, and nothing is kept). A reply to a resolved thread reopens it. Only its author edits a comment; its author or an editor deletes it (it stays as "Comment deleted"). Its author or an editor resolves a thread; anyone who may comment reopens one. Its author deletes a thread nobody else replied in; an editor deletes any. Bodies are plain text with mentions (`@[label](arxtic-user:<uuid>)`); only people who can comment are told, and nobody else is revealed. Mention candidates are names only. Guests use the same paths under `/api/shared/…` |
| `GET /api/notifications?unread=true&kind=<a,b>&cursor=&limit=` | signed in (no `workspaces` claim needed) | The caller's notifications across their workspaces and the documents shared with them: `{items, nextCursor}`, newest first, 50 a page and at most 100. Each is listed only while the caller's level on its document allows it now: changes waiting, a section gone stale or failing, a source that can't be read, a review reminder and a request for a review need edit access; mentions in comments, replies and new threads need Comment; share invitations, mentions in the body and a resolved suggestion need View. `url` is `/w/<slug>/d/<id>` for members and `/shared/d/<id>` for guests, with `?panel=comments&thread=` or `?panel=changes&suggestion=` |
| `GET /api/notifications/count`, `POST /api/notifications/seen` | signed in (no `workspaces` claim needed) | How many unread ones came since the page was last opened (`{count}`, at most 100), and that it was opened now (204) |
| `POST /api/notifications/read` `{ids?}` | signed in (no `workspaces` claim needed) | Marks these read, or all of them without `ids` (204) |
| `GET /api/settings`, `PUT /api/settings/{key}` `{value}` | signed in (no `workspaces` claim needed) | What the person decided in their [settings](#settings) and what is the same in every app, as `{key: value}` without what they left alone; decide one (204), or take a decision back with `null`. Accounts keeps them |
| `GET /api/workspaces/{slug}/needs-review` | members | For people who edit, documents with changes waiting or stale sections; for everyone, those they own whose review is due or overdue. Document summaries |
| `GET /api/workspaces/{slug}/templates` | members | The built-in templates (`templates/*.json`), then the workspace's own: key, name, description, sections and the source inputs a form asks for. `POST documents` with `content: {templateKey, inputs: {<slot>: {sourceId} \| {connector?, config}}, timezone?}` creates the document, any new sources (in the document's project) and its live sections (within `live_sections`; daily and weekly rhythms keep time in `timezone`, an IANA id, UTC when omitted), and queues their first fills; a missing or bad input is 400 and nothing is kept |
| `POST /api/workspaces/{slug}/documents/{id}/template` `{name, description?}` | Members and above | Saves the document as a template of the workspace (201 `TemplateSummary` with `leftOut`, the section inputs it couldn't keep): its accepted text, brief, images (copied as workspace files) and live sections, each source they read becoming an input with its settings (no secrets) as defaults. 409 for a document in the trash or a workspace with 100 templates; 413 `template-too-large`; 402 `limit-reached` (`storage_mb`); 10 a minute per person, with duplicates |
| `PUT /api/workspaces/{slug}/templates/{id}` `{name, description?}`, `DELETE /api/workspaces/{slug}/templates/{id}` | its maker (while a Member or above), Owner, Admin | Rename (200 `TemplateSummary`) or delete (204) one of the workspace's templates; 403 for anyone else in the workspace |
| `/api/workspaces/{slug}/files/...` | members (Viewers read only) | `POST` (multipart `file` and optional `documentId`) stores a file and returns `{id, url, name, contentType, size}`; `GET files/{id}` serves it, inline for images and as a download otherwise; `POST files/sign {fileIds}` (any member, at most 200) answers `{urls: {id: url}}`, signed URLs valid `Files:SignedUrlMinutes` (15) for the workspace's files, leaving others out; `GET files/usage` answers what the files take of the plan's storage and downloads |
| `GET /api/files/{fileId}?exp=&sig=` | anyone with a signed URL | The file, with the same headers; a tampered, expired or other-purpose signature is 404. A signed URL works until it expires, even if the person loses access meanwhile |
| `PUT /api/workspaces/{slug}/documents/{id}/restricted` `{restricted}` | members who can edit it | Restricts the document to the people and groups it is shared with, or opens it to the workspace again. Whoever does it and whoever made the document keep Edit. Answers like `sharing` |
| `GET /api/workspaces/{slug}/documents/{id}/sharing` | members who can open it | Who has access: whether it is `restricted`, the caller's level, `canManage` and `canPublish`, the link (its URL only for those who can manage), the public page, the shares (person with name, level, Direct or Link, whether a member), the groups it is shared with (`{id, group: {id, name, memberCount}, access}`) the open invitations by email (for those who can manage) and the workspace's guests against its `guests` limit |
| `POST /api/workspaces/{slug}/documents/{id}/share-candidates` `{q}` | Members and above | People to share with (`q` at least 3 characters, 30 a minute): members by the start of their name whom a share would give something, plus at most one by their exact verified email; no emails returned |
| `POST /api/workspaces/{slug}/documents/{id}/shares` `{userId, access}`, `PUT .../document-shares/{shareId}` `{access}`, `DELETE .../document-shares/{shareId}` | members who can edit it | Share at View, Comment or Suggest, or Edit for a Member on a restricted document (sharing again changes the level), change, remove |
| `POST /api/workspaces/{slug}/documents/{id}/invitations` `{address, access}`, `DELETE .../document-invitations/{id}` | members who can edit it | Invite an email address (201 `{id, address, access, expiresAt, url, sent}`; `sent: false`: no email went out, pass `url` on; again changes the level and sends another; 30 a minute), withdraw it |
| `POST /api/workspaces/{slug}/documents/{id}/group-shares` `{groupId, access}`, `PUT .../document-group-shares/{id}` `{access}`, `DELETE .../document-group-shares/{id}` | members who can edit it | Share with a group at the same levels (201; sharing again changes the level), change, remove (also in the trash) |
| `GET /api/workspaces/{slug}/groups`, `GET .../groups/{id}` | Members and above | The workspace's groups by name (`{id, name, memberCount, documentCount, createdAt, createdBy}`), or one with its people (name, member or guest, role) and the documents it is shared with that the caller can open (the newest 200) |
| `POST /api/workspaces/{slug}/groups` `{name}`, `PUT .../groups/{id}` `{name}`, `DELETE .../groups/{id}` | Owners and Admins | Make (201), rename or delete a group (deleting takes away what it gave, at once) |
| `POST /api/workspaces/{slug}/groups/{id}/candidates` `{q}`, `PUT .../groups/{id}/members/{userId}`, `DELETE .../groups/{id}/members/{userId}` | Owners and Admins | People to add (members and guests by the start of their name, plus one by their exact verified email; 30 a minute with share candidates), add someone (adding again changes nothing), remove someone (204) |
| `PUT /api/workspaces/{slug}/documents/{id}/link` `{access, expiresAt?, rotate?}`, `DELETE .../link` | Members and above | Turn the link on or change it (`expiresAt` left out means no expiry; `rotate` makes a new token and takes back what the old one gave), turn it off |
| `PUT /api/workspaces/{slug}/documents/{id}/public-page` `{showCitations?, showWaiting?, expiresAt?}`, `DELETE .../public-page` | Owners and Admins | Publish (needs `public_pages`; outside the trash) or change the public page (`url`, `showCitations`, `showWaiting`, `expiresAt`, `indexable: false`), unpublish |
| `GET /api/public/{token}` | anyone | The public page: `{title, updatedAt, content, sections, citations, pollSeconds}` with no names, ids or workspace. `ETag` (the render, the settings version and a hash of everything else the answer says; a 304 when it matches `If-None-Match`), `Cache-Control: no-cache`, `Referrer-Policy: no-referrer`, `X-Robots-Tag: noindex, nofollow`. `Public:RequestsPerMinutePerIp` per address. 404 `link-not-found` for an unknown, unpublished or expired page, a document in the trash, a deleted workspace or one that doesn't include Arxtic, a plan without `public_pages` today, and a page or a publisher that a moderator hid |
| `POST /api/reports` `{kind: "page", id, category, reason?}` | any signed-in account | Report a public page using its address token (204). The [configured queue](self-hosting.md#operator-cutover) receives a stable page ID. 404 when it doesn't open |
| `GET /api/public/{token}/files/{fileId}` | anyone | An image the page's current content shows (PNG, JPEG, GIF or WebP of the document's workspace), revalidated on every request. Disabled and unpublished pages return 404 |
| `POST /api/links/{token}/redeem` | any signed-in account | Open a link: `{documentId, access, url, workspaceSlug}` (the slug for members only); members whose role is enough get no share |
| `POST /api/shared/documents/{id}/accept-invitation` | any signed-in account | Accept the invitation to the caller's verified address: answers like opening a link, also for someone who can open the document already; for everyone else 404 `link-not-found` |
| `GET /api/shared` | any signed-in account | Documents shared with the caller where they aren't a member, newest first, at most 200 |
| `GET`, `DELETE /api/shared/documents/{id}` and its `collab-token`, `sections`, `suggestions?status=`, `export?format=`, `files/{fileId}`, `files/sign` | anyone with View (members too) | One shared document (`DELETE`: leave it, removing the caller's own shares); its collab token (guests' carry `gst`); its live sections as badges (title, mode, state); its suggestions (pending only from Comment; for guests, citations keep a URL only for web page, RSS and GitHub sources); an export (images signed in HTML, embedded in DOCX); its files (uploaded for it, or workspace files with no owning document shown in its content) and signed URLs for them |
| `GET`, `POST /api/workspaces/{slug}/api-keys`, `DELETE .../api-keys/{id}` | members (creation needs `agents`) | API keys ([configuration.md](configuration.md#agents-and-mcp)): the caller's own, newest first (Owners and Admins see everyone's): `{items: [{id, name, prefix, scopes, createdAt, expiresAt, lastUsedAt, owner, mine}]}`; make one `{name (1–80), scopes, expiresInDays (1–365, default 90)}`, answered 201 `{secret, key}` with the secret shown this once; revoke (the key's person, or an Owner or Admin; 204, or 404 when it is gone already). Keys require `read` and are accepted on `/mcp` and [selected HTTP routes](agents.md#http-api). |
| `POST /api/workspaces/{slug}/documents/{id}/assistant` `{mode: ask\|refine\|suggest_sections, prompt, selection?: {blocks}, sourceIds?, previousRunId?}`, `POST /api/workspaces/{slug}/assistant` `{mode: "draft", prompt, projectId, sourceIds?}`, `GET .../assistant/runs/{id}`, `GET .../assistant/runs/{id}/stream`, `POST .../assistant/runs/{id}/cancel` | members who can edit (the document, or the project for a draft), with AI on and the plan's `ai` | The assistant: start a request (202 `{runId}`; a prompt of at most 4,000 characters, a selection of at most 40 blocks, up to 5 sources), read it, follow it as server-sent events (a person can follow ten at once, jobs included; each connection replays from the start), stop it (204). A run is only its requester's (404 for anyone else). AI off or the assistant turned off: 404 `feature-disabled`; a plan without `ai`: 402; a Viewer: 403 |
| `GET /api/workspaces/{slug}/search?q=&projectId=&editedBy=&editedAfter=&waiting=&related=` | members | Full-text search of the workspace's documents outside the trash: `{hits, corrected}`, title matches first, the last word as a prefix; `snippetHtml` holds only `<mark>` tags. When nothing matches, words are taken for the ones spelled most like them, and `corrected` says which were searched for. `related=true` answers documents that say it in other words instead, none without `ai` |
| `POST /api/workspaces/{slug}/projects/{id}/export`, `POST /api/workspaces/{slug}/export` | members who read the project; Owners and Admins for the workspace | A zip export: 201 with the archive (`status`, `jobId`, whose progress `/api/jobs/{jobId}/stream` shows); 429 `archive-busy` |
| `POST /api/workspaces/{slug}/projects/{id}/import` (multipart `file`) | members who edit | A zip import into the project: 201 with the archive, or 422 `invalid-archive` at once; 413 `file-too-large` past `Archives:MaxImportBytes`; 400 for an archived project |
| `GET /api/workspaces/{slug}/archives`, `GET`, `DELETE .../archives/{id}` | who asked for it | The caller's own exports and imports here (the last 50), each with its report and, for a finished export, `downloadUrl`; `DELETE` removes one and its zip (409 `archive-not-ready` while it runs) |
| `GET /api/archives/{id}/download?exp=&sig=` | anyone with the link | An export's zip; the link from `downloadUrl` works for 10 minutes, until the export expires (`Archives:RetentionHours`). Otherwise 404 |
| `POST /api/workspaces/{slug}/documents/import-google` `{projectId, file}` | members who edit | Import from Google Docs: a new document from a Google Doc chosen for the project (`file` is its ID), as a Word import (201 with `warnings`). 409 `connect-again`, 415 `unsupported-file-type`, 413 `file-too-large`, 422 `google-file-unavailable`, 502 `google-unavailable` |
| `GET /api/workspaces/{slug}/documents/{id}/embeds/{sectionId}`, `GET /api/shared/documents/{id}/embeds/{sectionId}` | anyone with View on the host document | An embedded section as the caller may see it: its content (the source document's reader view, cut to the section) or a placeholder with a reason, with an `ETag` (304 on a match); 120 a minute per person |
| `GET /api/workspaces/{slug}/sections?q=&exclude=`, `GET /api/workspaces/{slug}/sections/{sectionId}/embedded-in` | members | Live sections to embed (at most 50, by their title or their document's), and the documents that show a section |

Every `/api/workspaces/{slug}/…` route answers 404 to non-members, 403
`account-not-ready` and 403 `product-not-included` as above. The
`/api/shared/...` and `/api/links/...` routes need only a signed-in account:
no `workspaces` claim either, so someone whose own account has no
workspace yet can still open what was shared with them; a document in a
workspace that doesn't include Arxtic is not found there. The routes outside
that prefix, `GET /api/connectors/{provider}/authorize?projectId=` (GitHub's
App included) and
`GET /api/jobs/{id}/stream`, make the same checks against the workspace of
the project, or of what the job works on.
