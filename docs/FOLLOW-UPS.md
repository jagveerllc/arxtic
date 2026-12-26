# Follow-ups

Open questions, known gaps and work not built yet, by area, each with why it matters. Limits of the product as it is
are described where they apply ([ARXTIC.md](ARXTIC.md#limits-worth-knowing), the known limits under
[Safety](ARXTIC.md#safety), [connectors.md](connectors.md)); this page is what's left to do about them. Why things are
the way they are is in [DECISIONS.md](DECISIONS.md).

- [Open questions](#open-questions)
- [Connectors and sources](#connectors-and-sources)
- [Live sections, AI and retrieval](#live-sections-ai-and-retrieval)
- [Editor, collaboration and embedded sections](#editor-collaboration-and-embedded-sections)
- [Collab service and scale](#collab-service-and-scale)
- [Tests](#tests)
- [Not built yet](#not-built-yet)

## Open questions

Product choices still to make. The first three are about connected accounts, described in
[connectors.md](connectors.md#connected-accounts).

- **Replacing someone else's connection.** May an editor who isn't allowed to disconnect a project's connected account
  connect another account over it?
- **Connections of people who leave.** When the person who connected an account leaves the workspace or loses edit
  rights, should their connections stop serving the project, or at least be flagged to Owners and Admins?
- **One provider install across workspaces.** Should one install at a provider (a Slack team's bot token, for one) be
  able to serve projects in several workspaces of the same server?
- **Inbound email and `source_hooks`.** Inbound email doesn't need the plan's `source_hooks` key. Should a plan
  without hooks lose it too? ([configuration.md](configuration.md#inbound-email))
- **Mailgun's retries.** Does Mailgun sign a retried forward again? Arxtic refuses a signature older than 5 minutes and
  uses each token once, so if it doesn't, retries are lost. connectors.md's checklist expects them re-signed;
  confirm against Mailgun ([self-hosting.md](self-hosting.md#inbound-email)).

## Connectors and sources

- **Check each connector against the real provider.** They were built against fixtures and a stub service, never
  real accounts, and a fixture can drift from what a provider really answers. The steps are in
  [connectors.md](connectors.md#checking-against-the-real-providers).
- **Google Drive push notifications.** Drive sources are polled (or given a Token hook); Drive's own change channels
  would bring a check as soon as a file changes, with no hook to set up per source.
- **Jira OAuth.** Jira takes pasted tokens only; signing in with Atlassian's OAuth would spare people making an API
  token, at the cost of an app the operator registers.
- **Notion databases with several data sources.** A source reads a database's first data source; it should be able to
  name the one it wants.
- **Counters change a web page's hash.** A comment count or a view counter makes a check find a change and a run call
  the model, though nothing a reader cares about changed ([the noise study](../eval/RESULTS.md#web-page-change-noise)).
  Relative times and emphasis are already ignored for web pages ([CONTRACTS.md C10](CONTRACTS.md#c10-source-checks));
  ignoring digits-only changes wholesale would hide price changes, so a selector is the answer for such pages today.
- **The GitHub App's repository list never expires.** Setting up the App records the repositories the person can see
  (with their IDs, so a rename can't swap one for another), and sources may read only those. Someone who later loses
  access on GitHub keeps the list working until the project reconnects: the person's user token isn't kept, so the
  list can't be refreshed without them. Treating an old list as needing a refresh would close that, at the cost of
  asking people to reconnect.
- **Switching a project to another GitHub App installation** needs a disconnect first, which only the person who
  connected it, an Owner or an Admin can do (the connect dialog says so). Switching in one step would spare that.
- **One installation, several projects.** A second project can't connect an installation that's already connected
  elsewhere on the server.
- **Hook rate limits per address.** Each kind of hook route has its own per-address bucket of
  `Sources:Hooks:RequestsPerMinutePerIp`. The provider routes (GitHub App, Slack, email) could deserve a higher limit
  than per-source hooks; they share the one setting today.

### Reading PDFs

PDF text is read in a child process with a hard heap limit and a kill timeout (`Sources:Pdf`), on top of the parser's
own measures ([CONTRACTS.md C40.3](CONTRACTS.md)), which still apply inside the child.

- **The parser's caps could be raised again for ordinary documents** now that the child bounds memory: a page with more
  than 512 KB of drawing (a dense chart or map) is still skipped with a note; an unsubset CJK font over 8 MB is read
  with a stand-in font; a PDF with an unfiltered font, character map or function over its cap isn't read at all; and a
  long PDF can still have its later pages skipped against its 256 MB decoding budget.
- **Each PDF starts a .NET process** (a fraction of a second and some tens of MB before the PDF is read). A pool of
  warm children would save that if PDFs become frequent.

## Live sections, AI and retrieval

- **Try a local model in the eval.** Three hosted models meet every bar ([eval/RESULTS.md](../eval/RESULTS.md)). No local
  model ever ran, though an installation can choose one.

## Editor, collaboration and embedded sections

- **Copy here in Suggesting mode** hasn't been tested on an embedded section.

## Collab service and scale

- **One collab replica.** Open documents live in its memory; several replicas would need Hocuspocus's Redis extension
  ([self-hosting.md](self-hosting.md#the-collab-service)).
- **Search ranks every document of the workspace** with a vector built per query, which can't use the index: about
  0.5 s for 10,000 documents of 600 words (it was 0.5 to 1 s before each vector was built once). Going to the GIN
  index first is up to 15 times faster for rare words in a large workspace, but the index covers every workspace and
  a prefix term's row estimate is a fixed guess, so a common word would read the matches of the whole database. Large
  workspaces need an index that starts with the workspace (the workspace id on `document_projections` and
  `btree_gin`, or a stored, weighted vector on the document).

## Tests

- **Inbound email runs end to end in Mailgun's format.** Postmark and raw MIME can be chosen with
  `INBOUND_EMAIL_FORMAT`; SES is covered by the backend's tests only.
- **The hostile-HTML inbound email API test** watches every outgoing request in the process, so a test running at the
  same time that fetches a matching host can fail it. The corpus test was moved to its own async flow for that reason;
  this one starts its requests on the test server's flows, so it needs another way to tell them apart.
- **Not covered end to end:** real Safari (WebKit runs a smoke test only); see
  [test/e2e/README.md](../test/e2e/README.md). The collab connection's lifetime has its own project, run with a
  short-lived collab service (step 4 there), so a plain `npm test` doesn't cover it.

## Not built yet

- **Server-written text in the person's language**: what a notification or an email says, problem details and the built-in
  templates are English ([ARXTIC.md](ARXTIC.md#languages)). The server would need to know each person's language.
- **Nested folders**, and a source library for the whole workspace.
- **Letting search engines index a public page.** It needs server-rendered pages.
- **Web pages built by JavaScript.** Reading them needs a headless browser.
- **Editing an embedded section where it's shown** ([DECISIONS.md](DECISIONS.md#embedded-sections-are-a-read-only-mirror)).
