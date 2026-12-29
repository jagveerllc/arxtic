---
title: Connectors
description: "What each kind of source reads, how it signs in, what counts as a change, and its limits."
---

A **connector** is what a source reads through: a web page, a feed, an API, a GitHub repository, a Google Drive file, a
Notion or Confluence page, a Slack channel, Jira or Linear issues, or email sent to an address of its own. This page says, for each
one, how it signs in, what its settings are, what change signal a check uses, and its limits; then how hooks work, and
how to check each connector against the real provider before relying on it.

New here? A [note](#notes-and-uploaded-documents) or a [public web page or feed](#web-page-rss-and-api) needs no account.
**Before you connect one,** remember that everyone who can edit the project can add sources from it: use an account that
can read only what the project needs ([Connected accounts](#connected-accounts)).

Server settings are in [configuration.md](configuration.md); setting up the server side (public URLs, the GitHub App,
the Slack app, mail routing, encryption keys) is in [self-hosting.md](self-hosting.md#connectors-and-hooks).

- [At a glance](#at-a-glance)
- [Connected accounts](#connected-accounts)
- [Checks, change signals and limits](#checks-change-signals-and-limits)
- [Hooks](#hooks)
- [Web page, RSS and API](#web-page-rss-and-api)
- [Notes and uploaded documents](#notes-and-uploaded-documents)
- [GitHub](#github)
- [Google Drive and Docs](#google-drive-and-docs)
- [Notion](#notion)
- [Confluence](#confluence)
- [Slack](#slack)
- [Jira](#jira)
- [Linear](#linear)
- [Email](#email)
- [Known limits](#known-limits)
- [Checking against the real providers](#checking-against-the-real-providers)

## At a glance

| Connector | Reads | Sign-in | Server setup | Change signal | Items | Hook |
|---|---|---|---|---|---|---|
| Web page | A page's main text, or the part a CSS selector picks; a Google Doc or Sheet anyone with the link can open | none | none | `ETag`, `Last-Modified`, then the text's hash | | Token |
| RSS | A feed's entries; a public Zendesk help center's articles | none | none | `ETag`, `Last-Modified`, then the text's hash | each entry | Token |
| API | An HTTP endpoint's answer | headers in the source | none | `ETag`, `Last-Modified`, then the text's hash | | Token |
| Note | Text typed into Arxtic | none | none | editing it | | none |
| Uploaded document | A PDF, CSV or text file, once | none | none | the upload | | none |
| GitHub | Files, a file tree, commits or releases | none (public), a token in the source, or the project's GitHub App | optional: the GitHub App | the branch's head commit; releases' `ETag` | each release | Token, GitHub; the App's own webhook |
| Google Drive | A Doc, Sheet, Slides deck, text file or PDF someone chose | the project's Google account (OAuth) | an OAuth client | the file's Drive `version` | | Token |
| Notion | A page, or a database's rows | a pasted integration token, or OAuth | none (optional OAuth) | a page's text hash; a database's rows and edit times | each database row | Token |
| Confluence | A page, and the pages below it | a pasted API token (Cloud) or personal access token (Data Center) | none | the text's hash | each page below | Token |
| Slack | A channel's recent messages | a pasted bot token, or Add to Slack | none (optional OAuth and Events) | the channel's newest message | each message | Token; the Slack app's Events |
| Jira | Issues matching JQL | a pasted API token (Cloud) or personal access token (Data Center) | none | the issues' keys and update times | each issue | Token, Jira |
| Linear | Issues matching a filter | a pasted API key, or OAuth | none (optional OAuth) | the issues' IDs and update times | each issue | Token, Linear |
| Email | Mail sent to the source's own address | none | a mail provider and `Sources:InboundEmail:*` | the newest message | each message | none: the address is its hook |

"Items" are what **Add new items** sections add one entry for. A connector that isn't set up on the server shows as
"Not set up on this server" in the Add source dialog (`available: false` in `GET /api/connectors`).

## Connected accounts

Google Drive, Notion, Confluence, Slack, Jira and Linear sources read through an account **the project** connects, on the
project's Sources tab under **Connect an account**; GitHub sources may read through the project's GitHub App
installation. One account per provider per project, and one Google account for each person who chose files.

- **Everyone who can edit the project can add sources from it**, and the worker reads through it with nobody present.
  So connect a dedicated account (a bot, a service account, an integration) with access to only what the project
  should read, rather than a person's own account.
- **The list** shows each account's label (the provider's display name, such as "Google (Ada Lovelace)" or "Jira
  (example.atlassian.net)", never an email address), who connected it and when, and its status. Viewers see it too.
- **Disconnect**: the person who connected it, an Owner or an Admin. Disconnecting an account connected through OAuth
  revokes the grant at the provider where it can (Google, Notion, Slack, Linear), unless another project uses the same
  account; a pasted token is only deleted, since it belongs to whoever made it, so revoke it at the provider yourself. A
  GitHub App installation is only removed from the project: uninstall the App on GitHub.
- **Connecting another account** replaces the project's account (not Google's). When the one replaced was connected through OAuth,
  its grant is revoked at the provider as on disconnect; signing in again with the same account revokes nothing.
- **Reconnect** shows when the provider refuses the account (a revoked token, a refused refresh), or when a GitHub App
  installation is uninstalled or suspended. Sources that read through it fail their checks ("… isn't connected any more.
  Connect it again.") until someone does, and their live sections go Failing as for any failed check.
- **Signing in with OAuth** opens the provider's page in a new window, which closes itself when it's done. What was open
  in Arxtic stays as it was. A browser that blocks the window goes to the page in the same tab instead. It has to finish
  within ten minutes, in the same browser. Access tokens refresh by themselves, five minutes before they expire.
- **Stored encrypted.** Tokens are encrypted with the server's `App:SigningSecret`
  ([self-hosting.md](self-hosting.md#changing-the-signing-secret)). No API answer ever holds a token.

## Checks, change signals and limits

A source is checked at its interval (`Manual`, every 15 minutes, hourly, every 6 hours, daily or weekly), when a hook
asks, or with **Check now** on the source, and only while an active live section reads it. A check fetches the source
once, using the cheapest change signal it has: when the signal hasn't moved, nothing more is read. When the text
changed, the check stores a snapshot with a diff, and the live sections reading it are marked to run. Notion,
Confluence, Slack, Jira and Linear sources propose hourly checks; the others daily.

Every connector's requests go through the same outbound guard: only `http` and `https` (providers: `https`), every
address the host resolves to checked, and private, loopback, link-local and cloud metadata addresses refused, no proxy,
and per-request time and size caps. An operator can let connectors reach named internal hosts (an internal Jira, GitHub
Enterprise) with `Outbound:AllowedHosts` ([Shared settings](shared-settings.md#server)).

| | Limit |
|---|---|
| A whole check | 2 minutes |
| Web page, RSS and API requests | 15 seconds, at most five redirects included, 1.5 MB (web pages: `Sources:WebPage:MaxBytes`, 2 MiB) |
| Provider requests (Google, Notion, Confluence, Slack, Jira, Linear) | 30 seconds and 1.5 MB each, unless the connector says otherwise; a POST is never redirected |
| GitHub requests | 30 seconds and 16 MiB each |
| A source's text | 600,000 characters |
| Items a check keeps | 200, each with 2,000 characters of text |
| A diff | 20,000 characters |

**Rate limits postpone, they don't fail.** A provider's 429 (or its own rate-limit answer) makes the check wait for the
provider's `Retry-After`, at least a minute and at most 15 minutes, and try again; the source isn't marked unhealthy. A
longer wait fails the check: "Rate-limited by <Provider> until …".

**Errors say what to check**, never the provider's own text, a token, or a URL's query string: "Connect Google in this
project's sources.", "Reconnect Jira: …", "Google Drive answered 404: the file is gone, or isn't shared with this
account."

## Hooks

A hook makes Arxtic check a source as soon as it changes, rather than at its next interval. Hooks are off unless the
server turns them on (`Sources:Hooks:Enabled`), and each workspace's plan needs `source_hooks`. The
sender must be able to reach the server.

A hook never runs anything itself and never calls the AI model: it asks for a check, and the check marks the live
sections reading the source as any check does. A hook asks for nothing when no active live section reads the source;
hooks that arrive during a check bring one more check after it; a source is checked at most once every
`Sources:Hooks:MinSecondsBetweenChecks` (30 s) however many hooks arrive.

**Per-source hooks.** On a source's **Hook** tab, someone who can edit it chooses **Turn on a hook**, then a mode, and
copies the URL and the secret into the sender. **Rotate URL and secret** gives new ones and stops the old ones at once.
Notes, uploaded documents and Email sources have no hook.

| Mode | For | Set up the sender |
|---|---|---|
| **Token** | Any source except notes, uploads and Email | POST to the URL with `Authorization: Bearer <secret>` or `X-Arxtic-Hook-Token: <secret>`. A sender that can only set a URL can use the URL with the secret appended (`…/s/<hook id>/<secret>`), but URLs end up in logs, so prefer a header |
| **GitHub** | GitHub sources | In the repository's Settings → Webhooks → Add webhook: the URL, content type `application/json`, the secret, and the Push event (Release for a `releases` source). Only a push to the branch the source reads, touching its paths when it has any, asks for a check |
| **Jira** | Jira sources | In Jira's System → WebHooks → Create a WebHook: the URL, the secret, the issue events, and a JQL filter like the source's (every verified event asks for a check) |
| **Linear** | Linear sources | In Linear's Settings → API → Webhooks: the URL and the Issue events; then paste the webhook's signing secret into Arxtic (Arxtic keeps Linear's secret instead of making one). Keep the server's clock on NTP: Linear's timestamp must be within 60 seconds |

**App-wide hooks** need nothing per source:

- **The GitHub App's webhook** brings pushes and releases for the repositories the App is installed on, in every
  project connected to that installation. It's on while the App is set up, even with `Sources:Hooks:Enabled` off. A
  source on a repository the App can't see (read with its own token) needs a hook of its own.
- **The Slack app's Events** bring new messages in the channels Slack sources read, while the server has the app's
  signing secret and hooks are on: only for sources whose project connected this server's Slack app, and for a `#name`
  channel only once a check has found it. Otherwise give the source a Token hook.
- **Email** sources are their own hook: mail arriving at a source's address asks for a check.

Every refusal (a wrong secret, an unknown hook, hooks off, a source that's gone) is the same 404, so a hook URL
reveals nothing. A delivery a provider sends again (GitHub's, Jira's and Linear's delivery IDs) within a day asks for
nothing. **Check now** on a source asks for a check without a hook.

## Web page, RSS and API

**Web page.** `{"url": "https://example.com/pricing", "selector": "#plans"}`: the page's main text as Markdown, read
without running JavaScript (Readability's method, then Markdown), or only the part a CSS selector matches. A selector
that matches nothing fails the check, so a redesign doesn't pass unnoticed. Selectors use a small, fast grammar, and
pages are parsed under depth, element, memory and time caps ([configuration.md](configuration.md#sources)). Pages built
by JavaScript, and answers other than HTML, Markdown, CSV or plain text, fail; some sites refuse automated clients (403).

A link to a **Google Doc or Sheet** that anyone with the link can open reads the file itself, without a Google account: a
Doc as Markdown, a Sheet as a table. A Sheet's link names the tab, and the range when it was copied with **Get link to this
range**. For files that aren't public, connect [Google Drive](#google-drive-and-docs).

**RSS.** `{"feedUrl": "https://example.com/feed.xml", "maxItems": 25}`: an RSS or Atom feed's newest entries (25 by
default, at most 100). Each entry is an item, told apart by its GUID or ID, else its link.

`feedUrl` can also be a public **Zendesk help center**, or one of its categories or sections, as its address shows in the
browser (`https://support.example.com/hc/en-us`). Its newest articles are the entries. No account is needed, so only
articles that anyone can read are read.

**API.** `{"url": "https://api.example.com/v1/status", "method": "GET", "headers": {"Authorization": "Bearer …"}}`: the
answer's text, `GET` or `HEAD` (a HEAD source's text is its validator and length headers). Put credentials in headers:
the API never returns header values, and headers are sent only to the first request, never to a redirect's target.
Pointing the source at another host without sending the headers again is refused (400 `secret-required`).

**A key in the address** of a page, feed or API, as in `https://api.example.com/v1/status?api_key=…`, is stored encrypted
and shown as `***`. Leave the `***` to keep it, or type a new key over it. It is recognized by the parameter's name
(`key`, `token`, `secret`, `signature` and the like), so a key in the path, or under a name that says nothing, stays
visible to every member of the workspace.

## Notes and uploaded documents

A **note** is text typed into Arxtic; editing it makes it due at once. An **uploaded document** is a PDF, CSV or text
file read once when it's uploaded; it never changes, so it's checked only by hand. Neither has a hook. A note has at most
600,000 characters, and the text of both counts towards the workspace's storage.

CSV files from uploads, web pages and email become tables. A table keeps up to 2,000 rows, 50 columns per row and
500,000 characters including formatting. A note marks where it was cut. Individual sources can have smaller limits.

## GitHub

GitHub sources read a repository through GitHub's REST API. `{"owner": "octocat", "repo": "hello-world", "branch":
"main", "mode": "file", "path": "README.md"}`:

| `mode` | Reads |
|---|---|
| `file` (default) | `path` (default `README.md`), or each of `paths`; a directory is listed |
| `repo` | Every text file (at most 80 files and 500 KB), or only those under `paths`. The repository's zip can be at most 64 MB |
| `tree` | The file list, or the part under `paths` |
| `commits` | The latest 20 commits, or the latest that touch `paths` |
| `releases` | The latest releases (`maxItems`, default 20, at most 100), drafts left out; each release is an item |

`branch` is the default branch when empty; `paths` lists up to 20 files or directories.

**Sign-in**, first match wins:

1. **A token in the source's settings** (`token`): a fine-grained personal access token with read-only *Contents*
   access to the repositories it needs. The API never returns it, and moving the source to another repository asks for
   it again.
2. **The project's GitHub App installation**, when the server has the App: **Install the GitHub App** on the project's
   Sources tab (or in Add source) installs it on the repositories you choose. Each check reads through a token GitHub
   mints for that one repository, read only, cached under an hour and never stored.
   - **Only the repositories of the person who connected it.** When the App is installed, Arxtic asks GitHub which of
     the installation's repositories that person can read, and records the list (at most 1,000). Sources may read only
     those: an organization's installation can cover repositories the person can't see, and they stay out of reach.
     Adding a source for another repository, or moving one to it, is refused with "Reconnect GitHub: … isn't among the
     repositories <login> could read …", and so is its check.
   - **Refreshing the list.** After you're given access to more repositories, or the installation adds some, connect
     GitHub again (**Connect an account**, then GitHub): with the App already connected, this goes through the App's
     authorization page instead of its install page, and records the list anew. To use another installation,
     disconnect first. A connection made before Arxtic recorded the list reads nothing until it's connected again.
3. **A GitHub token from 0.5's "Connect GitHub"**, which keeps working until someone disconnects it.
4. **None**: public repositories only, at GitHub's limit for unauthenticated requests (60 an hour per server address,
   which `repo` mode uses up quickly).

**Change signal.** The branch's head commit SHA: when it hasn't moved, nothing else is fetched. `releases` mode uses the
release list's `ETag`. A `paths` filter matches whole path segments.

**Hooks.** With the App, its own webhook brings pushes and releases; without it, give a token source a hook in GitHub
mode and paste it into the repository's webhook settings. Either way only a push to the branch the source reads that
touches its paths (or, for `releases`, a published, edited or deleted release) asks for a check.

**Failures.** GitHub's rate limit (a 429, or a 403 with no requests left) postpones the check. A 401 through the
project's installation mints a new token once; if GitHub refuses that too, only that check fails, and the next one tries
again (the connection isn't marked, since reconnecting wouldn't help). A source on a repository the installation no
longer includes fails its next check, saying so.

## Google Drive and Docs

Needs the server's Google OAuth client ([self-hosting.md](self-hosting.md#google-drive)). **Choose in Google Drive** opens
Google's own file picker in a new window. Arxtic can read the files chosen there and nothing else in the person's Drive
(`drive.file`), without anyone signed in, so it asks for offline access. The account shows as "Google (<name>)" with the
number of files chosen. Several people can each choose files for one project: each is an account of its own.
Disconnecting one revokes its grant at Google, and its files can't be read any more until someone chooses them again.

| Settings | Reads |
|---|---|
| `{"file": "<a chosen file's ID>", "name": "Travel policy"}` | One file (below). The name is only for people |
| `{"file": "<a chosen Sheet's ID>", "sheet": "Prices", "range": "A1:F200"}` | One sheet of a spreadsheet, else its first; optionally an A1 range |

A folder can't be chosen, because Google would give Arxtic none of the files in it.

| File | Read as |
|---|---|
| Google Doc | Markdown (Drive's Markdown export, else plain text) |
| Google Sheet | A Markdown table, at most `MaxSheetRows` (2,000) rows and `MaxSheetColumns` (50) columns, cut with a line that says so |
| Google Slides | Plain text |
| Text and JSON files | As they are, at most 1.5 MB, cut with a line that says so |
| PDF | Its text, at most 10 MB |
| Anything else | The check fails: Arxtic can't read that type |

**Change signal.** The file's Drive `version`: when it hasn't moved, only the metadata is read (a change to the file's
name or sharing also moves it, which costs one export and a hash compare).

**Failures.** A file nobody chose for the project, or whose account was disconnected, fails the check: "This project can't
open that file. Choose it in Google Drive again." So does one that's gone or not shared with the account any more (404), in
the trash, or of a type Arxtic can't read. Google's rate limits (a 429, or Drive's 403 `rateLimitExceeded`/`userRateLimitExceeded`)
postpone it. A refused token is renewed once; when Google refuses that too, the account shows **Reconnect**.
Drive's own push notifications aren't used; a Token hook works.

**Import from Google Docs**, on a project's Documents tab, creates an Arxtic document from a Google Doc
chosen the same way: Drive exports it as a Word file, which is imported as an uploaded Word file is (its images
kept, at most `Documents:MaxDocxImportBytes`).

## Notion

**Sign-in.** No server setup is needed: someone who can edit the project creates an **internal integration** in
Notion's integration settings, pastes its secret under **Connect an account** (Arxtic checks it with Notion's
`GET /v1/users/me`), and shares each page or database the sources read with the integration (in Notion, the page's
connections). The account shows as "Notion (<workspace>)". With the server's `Sources:Notion:ClientId` and
`ClientSecret` set, **Connect Notion** signs in with a public integration's OAuth instead; disconnecting revokes that
token at Notion.

| Settings | Reads |
|---|---|
| `{"page": "<URL or ID>"}` | The page as Markdown: headings, paragraphs, lists and to-dos, toggles, quotes and callouts, code, dividers, equations, tables, bookmarks and links, and the titles of child pages and databases. Read into nested blocks to depth 3, at most 1,000 blocks in 200 requests and 80 seconds, then cut with a line that says so. Images and files are left out: Notion's file links expire |
| `{"database": "<URL or ID>", "filter": {…}, "sorts": […], "maxItems": 50}` | The database's first data source: up to `maxItems` rows (1 to 100), the most recently edited first unless `sorts` says otherwise, as a table of the title and up to 7 more properties. Each row is an item |

An ID is 32 hexadecimal characters, with or without dashes; from a URL, Arxtic reads the ID in its path (never the
view's `v=`) and never opens it. `filter` and `sorts` are Notion's own JSON for querying a data source (at most 8 KiB
and 10 levels deep each), passed through as they are.

**Change signal.** A page is read at every check and compared by its text's hash (Notion's edit time is rounded to the
minute and doesn't follow nested blocks). A database's signal is its rows' IDs and edit times and its columns.

**Limits and failures.** Requests are paced to 3 a second per connected account, and Notion's 429 postpones the check. A
page or database that's gone or isn't shared with the integration (404), one the integration can't read (403), one in
the trash, and a query Notion refuses (400: check the filter and sorts) fail the check saying so; a refused token (after
one refresh, for OAuth) marks the account **Reconnect**. People are shown by name, never by
email address. Every request sends the pinned `Notion-Version` (`2026-12-01`).

## Confluence

**Sign-in: a pasted token**, as for [Jira](#jira): an API token with its email address for Cloud, or a personal access
token for Data Center. The account shows as "Confluence (<host>)", and is connected on its own, also when the project
has a Jira account for the same site.

**Settings:** `{"page": "https://your-team.atlassian.net/wiki/spaces/ENG/pages/98316/Release+runbook", "below": true}`.
`page` is the page's address from the browser, or its number; a space's home page works too. A short link
(`/wiki/x/…`), or an address with only the title (`/display/ENG/…`), doesn't hold the number: open the page and copy the
address from its editor or **Page information**. `below` also reads the newest 50 pages under it, at any depth.

**What a check reads.** The page as Markdown, as people see it, macros included, then each page below it under its title. Each
page below is an item, so **Add new items** lists new pages.

**Change signal.** The text's hash. **Failures:** a page that's gone or that the account can't open fails the check
saying so, a 429 postpones it, and a refused token marks the account **Reconnect**. An answer over 8 MB fails the check.

## Slack

**Sign-in.** Create a Slack app for your workspace, as an internal app (Slack limits the history reads of apps
distributed outside its Marketplace to about one a minute), with the bot scopes `channels:history`, `channels:read`,
`groups:history`, `groups:read` and `users:read`, install it, and either:

- **paste its bot token** (`xoxb-…`) under **Connect an account**: Arxtic checks it with `auth.test` and refuses a user
  token (`xoxp-…`); or
- with the server's `Sources:Slack:ClientId` and `ClientSecret` set, use **Add to Slack**.

Invite the bot to each channel a source reads (`/invite @your-app`). The account shows as "Slack (<team>)".
Disconnecting an Add to Slack install revokes its token, unless another project connected the same workspace; a pasted
token is never revoked. With token rotation on, Slack revokes only that token and keeps the app installed: remove the
app in Slack (Settings → Manage apps) to end it there too.

**Settings:** `{"channel": "C0123ABCD", "windowDays": 7, "maxMessages": 200, "includeThreads": false, "includeBots":
false}`. `channel` is the channel's ID, its link, or `#name`. A check reads the last `windowDays` days (1 to 30), newest
first, until `maxMessages` (1 to 1,000) are kept: people's messages, thread broadcasts and file shares (by file name;
files aren't read). Bot messages are left out unless `includeBots`, and joins and other notices always. With
`includeThreads`, replies are read too (at most 50 threads).

The text is one paragraph per message, `**<display name>** · <time in UTC>: <message>`, with Slack's formatting as
Markdown; names never show email addresses. Each message is an item, with its link in the workspace.

**Change signal.** The channel's newest message: when it hasn't changed, a check reads only that one. With the Slack
app's Events, an edit or deletion of an older message brings a check that reads the whole channel, so it shows at once;
without them it shows with the next new message. With `includeThreads` the channel is read at every check and the text's
hash decides.

**Hooks.** With the server's signing secret and hooks on, the Slack app's Events bring a check of every Slack source
reading a channel when a message arrives there ([self-hosting.md](self-hosting.md#the-slack-app)). Events come only from
the one app whose signing secret the server has; a source reading through another app's token can use a Token hook
instead. A `#name` source matches events once its first check has found the channel.

**Failures.** A channel that's gone or that the bot can't see, a bot that isn't in the channel, a missing scope and
Slack refusing the app access to the channel (`no_permission`, `access_denied` and the like) fail that source's check
saying what to do; the account stays connected for the others. A refused token marks the account **Reconnect**. Slack's
rate limit postpones the check.

## Jira

**Sign-in: a pasted token** under **Connect an account**, with no server setup. The account names its site, which is the
only place the token is ever sent:

- **Jira Cloud:** an API token from the Atlassian account, with that account's email address (requests use Basic
  `email:token`), and the site `https://<name>.atlassian.net`.
- **Jira Data Center:** a personal access token (sent as `Bearer`) and the site's base URL, with its context path if it
  has one (`https://jira.example.org/jira`).

Connecting calls `/rest/api/3/myself` (`/2/` on Data Center); a site that isn't reachable, redirects elsewhere or isn't
Jira is refused, as is a site on a private network or on `http` unless the server lists its host in
`Outbound:AllowedHosts`. The account shows as "Jira (<host>)".

**Settings:** `{"jql": "project = ENG AND status != Done ORDER BY updated DESC", "maxItems": 50, "fields": ["labels"]}`.
`jql` is Jira's query language, at most 2,000 characters, its `ORDER BY` setting the order; `maxItems` 1 to 100 (50 by
default); `fields` up to 15 more field IDs (`labels`, `customfield_10016`), each shown with every issue and as a column.
Summary, status, assignee, priority, updated, created and the description are always read. Cloud uses the enhanced
search (`/rest/api/3/search/jql`), Data Center `/rest/api/2/search`.

**What a check reads.** One page of issues: a Markdown table (key, summary, status, assignee, last update, the extra
fields) and an item per issue (status, assignee, priority, extra fields and the description's first 2,000 characters),
so **Add new items** lists new issues.

**Change signal.** A hash of every issue's key and last update (and the extra fields asked for): the same list is
Unchanged without comparing text.

**Hooks.** A Jira-mode hook ([above](#hooks)), or Token mode. **Failures:** a 429 postpones the check; a refused token
marks the account **Reconnect**.

## Linear

**Sign-in.** A pasted **personal API key** (Linear's Settings → API), with no server setup. With an OAuth application of
the server's own (`Sources:Linear:ClientId` and `ClientSecret`), **Sign in with Linear** works too (the `read` scope);
its tokens refresh as Linear rotates them and are revoked on disconnect. The account is the Linear organization, shown
as "Linear (<organization>)".

**Settings:** `{"team": "ENG", "states": ["In Progress", "Todo"], "labels": ["customer"], "project": "Q4 launch",
"assignee": "me", "maxItems": 50}`. Every key is optional: `team` is the team's key (as in its issue IDs), `states` and
`labels` lists of up to 20 names, `project` a project's name, `assignee` `me` for the key's owner, `maxItems` 1 to 100
(50 by default). Arxtic builds Linear's filter from them for a query of its own; any other setting, raw GraphQL
included, is refused.

**What a check reads.** One page of issues, the most recently updated first: a table (ID, title, state, assignee, last
update) and an item per issue (state, assignee, priority and the description's first 2,000 characters).

**Change signal.** A hash of every issue's ID and last update.

**Hooks.** A Linear-mode hook with Linear's signing secret ([above](#hooks)), or Token mode. **Failures:** a 429 or
Linear's `RATELIMITED` postpones the check; a refused key marks the account **Reconnect**.

## Email

An **Email** source reads mail sent to its own address: a newsletter, alerts, or messages people forward to it. It needs
the server's inbound email set up ([self-hosting.md](self-hosting.md#inbound-email)); otherwise it shows as not set up.

- **The address.** Each Email source gets a random address when it's made, built from the server's template (such as
  `<token>@in.example.org` or `arxtic+<token>@example.org`). Editors see it on the source (Viewers don't) and can
  rotate it: the old address stops at once. **The address is the secret**: anyone who knows it can send to the source.
- **Settings:** `{"allowedSenders": ["alice@example.org", "@example.org"], "windowDays": 30, "maxMessages": 50,
  "attachments": true}`. `allowedSenders` keeps only mail whose `From` is one of these addresses or domains (at most 50;
  empty means anyone). Senders can forge `From`, so it's a filter against unwanted mail, not authentication.
  `windowDays` 1 to 365, `maxMessages` 1 to 200, `attachments` (**Read attachments**) on by default. A new Email
  source's settings open with its address and **Copy**; **Rotate** asks first.
- **What's kept.** The text part when there is one, else the HTML converted to Markdown with scripts, styles, forms,
  images, frames and event handlers removed, links kept only for `http`, `https` and `mailto`, and nothing ever fetched;
  at most 100 KB. The sender's display name, never the address. Attachments, when the source reads them: text
  and Markdown decoded, CSV as a table, PDFs read as uploads are, forwarded messages read, anything else listed by name, type and
  size; the first 5, each at most 5 MiB. No attachment is stored as a file.
- **What's dropped**, silently (the sender learns nothing): mail the provider marked as spam, senders outside
  `allowedSenders`, a message the source already has (by its Message-ID), messages past the server's daily cap per
  source (`Sources:InboundEmail:MaxMessagesPerSourcePerDay`, 500), and mail to an unknown address.
- **The text** is the newest messages first, each as `## <subject>`, the sender's name and time, the body and its
  attachments; each message is an item. **Change signal:** the newest message. A source with no mail in its window
  reads "No email has arrived in the last N days."
- **Retention.** Messages older than `Sources:SnapshotRetentionDays`, and each source's beyond its newest
  `Sources:InboundEmail:MaxMessagesPerSource` (200), are deleted once a day.

## Known limits

These follow from how connected accounts work today; each may change.

- **Anyone who can edit a project can replace its connected account.** Disconnecting takes the person who connected it,
  an Owner or an Admin, but connecting another account over it needs only edit access. The new account then serves
  every source in the project, the list shows the new person as its connector, and the replaced account's OAuth grant
  is revoked at the provider. If that matters in a project, keep its editors to people you'd trust with its accounts.
- **A connection outlives its connector's membership.** When the person who connected an account leaves the workspace,
  or becomes a Viewer, the account keeps serving the project's sources, and they can no longer disconnect it. An Owner
  or Admin should disconnect it (which revokes an OAuth grant) and connect a shared account instead.
- **A Slack bot token is shared by every project that installs the same app into the same Slack workspace**, across
  Arxtic workspaces: Slack gives the same token to each install. Anyone who may install the app in that Slack workspace
  and edits any Arxtic project can then read every channel the bot was invited to, private ones included. Use one
  internal Slack app per Arxtic workspace, or per group of people who may see the same channels.
- **The GitHub App records at most 1,000 repositories per connection**, and only those the person who connected it
  could read at the time. Connect GitHub again to refresh the list; disconnect first to use another installation.

## Checking against the real providers

The connectors were built and tested against the connector stub (`test/connector-stub/`) and fixtures written from
each provider's published API reference, not against real accounts. Before relying on a connector, check it against
the real provider. For each one: connect, a first fill, a change that becomes a suggestion with a citation, a hook that
brings a check, and disconnect. Where a real answer's shape differs from a fixture, re-record the fixture
(`test/connector-stub/fixtures/<provider>/`, whose `README.md` names the API version and reference pages).

Use a test account, a test workspace or site and a test repository, never production data, and a server reachable from
the internet (for hooks) with `App:SigningSecret` set. The provider-side steps in [self-hosting.md](self-hosting.md#connectors-and-hooks)
(the GitHub App, Google's OAuth client and consent screen, the Slack app, Postmark's, Mailgun's and SES's routing, and
the ingress-nginx access-log recipe) follow the providers' documentation and haven't been tried against them yet:
correct them as you go.

| Provider | Create at the provider | Set on the server | Verify by hand |
|---|---|---|---|
| **GitHub** | A GitHub App as [self-hosting.md](self-hosting.md#the-github-app) describes (Contents and Metadata read only, Push and Release events, user authorization during installation), installed on one test repository; a fine-grained token for a second repository | `GitHub:App:*` (all six) | Installing from the Sources tab connects "GitHub (<login>)"; a forged `installation_id` in the setup URL connects nothing; a push to the source's branch brings a check within a minute through the App's webhook, a push to another branch none; a release reaches a `releases` source; a token source with a GitHub-mode hook pasted into the repository's webhooks; uninstalling the App shows **Revoked** |
| **Google** | A Google Cloud project with the Drive, Sheets and Picker APIs enabled, an OAuth client (Web application, redirect URI `{App:PublicUrl}/api/connectors/google/callback`) and a consent screen in testing mode with a test user; a test Doc and Sheet in that user's Drive | `Sources:Google:ClientId`, `ClientSecret` | **Choose in Google Drive** opens Google's picker right in the sign-in and comes back with the chosen files (`picked_file_ids`): Google describes this flow for apps on a computer or phone, so check it with a Web application client first; the account shows "Google (<name>)"; a Doc's first fill is its Markdown; a Sheet range; a file nobody chose can't be read; an edit to the Doc becomes a suggestion; **Import from Google Docs** keeps headings and images; disconnecting revokes the grant (the account's third-party access no longer lists the app) |
| **Notion** | An internal integration shared with a test page and a test database | nothing (or `Sources:Notion:*` to check OAuth with a public integration) | Pasting the secret shows "Notion (<workspace>)"; a page's Markdown and a database's rows; a database `filter`; an edit to the page becomes a suggestion; a page not shared with the integration fails with a clear message |
| **Slack** | An internal app in a test workspace (bot scopes as [above](#slack)), installed, the bot invited to a test channel; for Events, Event Subscriptions with the Request URL `{App:PublicUrl}/api/hooks/slack` and the bot events `message.channels` and `message.groups` | nothing for a pasted bot token; `Sources:Slack:SigningSecret` and `Sources:Hooks:Enabled=true` for Events; `ClientId`, `ClientSecret` for Add to Slack | Pasting the bot token shows "Slack (<team>)", a user token is refused; the channel's messages with display names, a thread reply with `includeThreads`; Slack's Request URL check passes; a new message brings a check within seconds; a mention shows `@name`, never an email |
| **Jira** | A free Jira Cloud site with a test project; an API token for a test account | nothing | Connecting with the site, email and token shows "Jira (<site>)", a wrong token is refused at the field; a JQL source's table and items; a Jira webhook (System → WebHooks) with the hook's URL and secret and a JQL filter brings a check when an issue changes; changing an issue's status becomes a suggestion |
| **Confluence** | A page with two pages below it on the same free site; an API token | nothing | Connecting shows "Confluence (<site>)"; the page's Markdown, then both pages below it as items; an edit to the page becomes a suggestion; a page the account can't open fails with a clear message |
| **Linear** | A free workspace with a test team; a personal API key; for OAuth, an OAuth application with the callback `{App:PublicUrl}/api/connectors/linear/callback` | nothing (or `Sources:Linear:ClientId`, `ClientSecret`) | Pasting the key shows "Linear (<organization>)"; a filter source (team, states) with issues as items; a Linear webhook (Settings → API → Webhooks) with the hook's URL and Linear's signing secret pasted into Arxtic brings a check; Linear shows the webhook's deliveries as succeeded; Sign in with Linear, then disconnect revokes it |
| **Email** | One provider's inbound route ([self-hosting.md](self-hosting.md#inbound-email)): a Postmark inbound stream, a Mailgun route, or SES receiving to an SNS topic, for a test domain or a plus-address | `Sources:InboundEmail:Format`, `AddressTemplate` and the format's secret or topic | A message to a source's address arrives as an item within a minute; an HTML message keeps no images or scripts; an attachment's text; a message from outside `allowedSenders` is dropped; a rotated address stops; the provider shows the delivery as succeeded (Postmark's Basic-auth URL; Mailgun's retries are re-signed; SES confirms the SNS subscription by itself) |
| **Retrieval** | An embedding model: Ollama's `nomic-embed-text` locally, or a hosted one | `Retrieval:*` ([configuration.md](configuration.md#retrieval)) | A long source's run reads retrieved passages (the prompt holds `[...]` between passages); with retrieval off, runs are unchanged |
