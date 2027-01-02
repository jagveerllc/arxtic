# Changelog

Notable changes to Arxtic, newest first. Versions follow [Semantic Versioning](https://semver.org/); one version
covers everything a release publishes (the backend, frontend and collab images and the Helm chart). What an
upgrade needs is said here; the steps are in [self-hosting.md](docs/self-hosting.md#upgrades-and-migrations).

## 0.43.4 (2027-01-02)

- Text fields and lists have an edge that is easy to see on both themes, with at least 3:1 against what is around them (WCAG 1.4.11). So do the lists in the editor's toolbar.
- The web app serves the licenses of its npm dependencies at `/3rdpartylicenses.txt`. Whoever passes on its image passes them on too.
- The shared packages are 0.1.11.

## 0.43.3 (2026-12-30)

- Saving or discarding edits in one tab keeps unsent changes from another tab on the device.
- If someone else changed the title or brief, Arxtic waits for your choice before applying later edits to that field. Returning to a tab can no longer replace a newly saved title with an older one.
- Concurrent AI requests and large documents now respect the workspace's daily call limits.
- The shared packages are 0.1.10.

## 0.43.2 (2026-12-30)

- The account menu has one link to Accounts, **Account**. Billing and usage are in the menu of the page it opens.
- What offers a larger plan leads to the page in Accounts where plans are compared. This needs Accounts 0.43.0: update it first.
- The shared packages are 0.1.9.

## 0.43.1 (2026-12-29)

- The footer ends with Terms, Privacy, Support and Preferences, in that order. Preferences was "Analytics preferences".
- A visitor who reports a copy of their work is led to the installation's support page when its support link is one.
- The shared packages are 0.1.8.

## 0.43.0 (2026-12-29)

- Use the shared 0.1.7 backend, worker and browser packages together. The
  [optional Support integration](docs/self-hosting.md#reports) for reports and decisions is off by default.
- A stale worker can no longer release page or publisher holds after another replica advances its feed.

## 0.42.0 (2026-12-29)

- **An installation with a website of its own can count a few actions with Google Analytics**, for people who accepted it there. It is off
  by default, and then nothing goes to Google. The actions are a new document, a connected source and a share. The app never loads a script
  of Google's, and API keys and assistants never count ([the settings](docs/shared-settings.md#google-analytics)).
- Search engines leave the app's pages out, and links to them have a clearer description. There are icons in 48 and 96 pixels too.
- The shared packages are 0.1.6.

## 0.41.0 (2026-12-28)

- **AI has no hourly or daily cap in a workspace without limits.** These are the workspaces of the people whom Accounts 0.34.0 names in
  `Operator:Unlimited`: the assistant, live sections, weekly checks and search by meaning run there without a count. Everybody else keeps the
  caps.
- **A workspace without a download limit can be protected from a single visitor.** `RateLimits:VisitorDownloadsMb` (chart
  `config.rateLimits.visitorDownloadsMb`) is what one visitor may download at once of such a workspace, and again over 15 days. It is off by
  default, and the same in every app that keeps files ([the settings](docs/shared-settings.md)).

## 0.40.2 (2026-12-28)

- What people with Can suggest send is checked in a short time, however much it is. **We recommend this upgrade** to everyone who
  shares documents with Can suggest.
- A large file has the time to be sent to an S3-compatible store: 30 seconds, and more for its size. It was stopped after 30 seconds.
- Profile pictures load faster: the server keeps them in memory for ten minutes.

## 0.40.1 (2026-12-28)

- Editing with suggestions is checked more strictly. **We recommend this upgrade** to everyone who shares documents with Can suggest.
- People who can only suggest can press Enter within a paragraph, make text bold, and add line breaks, lists, headings and mentions.
  Such suggestions closed their connection.
- With the keyboard, everything in Report a bug can be reached.
- When Gemini's safety rules stop an answer, the update ends there instead of asking the model once more.

## 0.40.0 (2026-12-27)

- **A key in a source's address is stored encrypted** and shown as `***`, like `https://api.example.com/v1/status?api_key=***`
  ([the guide](docs/connectors.md)). This is for pages, feeds and APIs. **Enter such keys again after the upgrade**: until then, those
  sources say that the saved key can't be read. Older versions can't read the new ones.
- The form of an API source offers GET and HEAD, the two that are read.
- Editing with suggestions holds for code, lists and live sections as for all other text, and blocks of the accepted text keep their
  IDs next to suggested ones. So links to them, their comments and citations stay where they were.
- The progress of an update is open to those who can open its document.
- A version whose saving was cut off and tried again is there once.

## 0.39.1 (2026-12-27)

- **Connecting Gemini starts on its new page**, Customize → Connectors. The Connect page and the guide have the steps, and the
  button opens that page.

## 0.39.0 (2026-12-27)

- A note has at most 600,000 characters, the most that a check ever read of one, and notes count towards the workspace's storage as
  uploaded documents do. A note that is longer already stays as it is and is still read; shorten it before you change it.
- Guests and readers of public pages see a link to a GitHub repository only while anybody can read it. Disconnecting GitHub doesn't
  bring the link of a private one back. After the upgrade, a repository's link shows again once its source has been checked.
- The guide to [connecting an assistant](docs/connect.md) has the steps of Gemini's new page.
- For self-hosters:
  - The web server's rules for shared links, public pages, hooks and signed downloads hold for an address in any mix of upper and
    lower case, and the error log has none of them either.
  - With `networkPolicy.enabled` and no Ingress or HTTPRoute, only the web app reaches `/collab`, as only it reaches the API: name
    anything else in `networkPolicy.ingressFrom`.

## 0.38.0 (2026-12-27)

- **Secrets in a source's settings are stored encrypted**: a GitHub source's own token and the headers of an API source. **Enter them
  again after the upgrade**: until then, those sources say that the saved token or headers can't be read. Older versions can't read
  the new ones.
- API and feed sources are checked when they are saved. An API source is read with GET or HEAD, needs `https` when it sends headers,
  and can't set headers that belong to the request itself. A feed gives at most 100 entries.
- Citations never show a password or a key from a source's address, and the AI model doesn't get them either. Guests and readers of
  public pages see no link to a repository that is read with a token or the project's GitHub connection.
- Documents uploaded as sources count towards the workspace's storage.
- An archive or a Word file with anything after its end is refused.
- `deploy/product.json` lists only what a plan catalog may use: features, limits and meters.
- For self-hosters:
  - The web server's log has no queries and no referrers any more, and nothing at all of shared links, public pages and signed
    downloads. `/health/` isn't public: probes and monitors ask the API's own port.
  - Compose publishes PostgreSQL on this computer only, also when `BIND_ADDRESS` opens the app to others.
  - The chart's network policies keep pods away from the metadata servers of more clouds, also over IPv6. Without an Ingress or
    HTTPRoute, only the web app and the release itself reach the API: name anything else in `networkPolicy.ingressFrom`.
  - `frontend.csp.imgSrc` in the chart lists other sites whose pictures the app may show.
  - Only a token that says it is an access token signs anyone in (`typ` is `Bearer` or `at+jwt`), as Keycloak's do.
  - Every request limit counts an IPv6 network as one visitor.

## 0.37.0 (2026-12-26)

- **Source code** in the footer leads to the source of exactly the release that runs. If you host Arxtic with changed code, set
  `Links:source` to yours ([settings](docs/shared-settings.md)).
- [TRADEMARKS.md](TRADEMARKS.md) says how the names and logos may be used.
- Anyone can build this release from its source. What the apps share comes from npmjs.com and nuget.org, so a build needs no login.

## 0.36.1 (2026-12-26)

- The notice says who the authors are.

## 0.36.0 (2026-12-26)

- Images in a shared DOCX export count towards the workspace’s download allowance. When the allowance runs out,
  guests must wait for the next period to export those images.
- Live sections check figures next to dates and source entries more carefully.
- If an identity provider hosts profile pictures elsewhere, add its trusted HTTPS origins to
  [`CSP_IMG_SRC`](docs/self-hosting.md#external-profile-images).
- A bug report says which page it is about, and leaves private links, keys and what an object holds out of the browser's log.
- **Settings → Files** shows sizes in MiB and GiB, as the plans do.
- Shared packages 0.1.0-rc.37. Update Accounts to 0.30.0 first.

## 0.35.0 (2026-12-26)

- **Report a bug** in the account menu writes to the people who run the instance, with a screenshot and the browser's logs unless
  you leave them out.
- For self-hosters: it appears once Accounts 0.29.0 has an address for the reports (`config.bugReports.email`). Without one
  nothing changes.

## 0.34.0 (2026-12-26)

- **Files** in a workspace's settings shows how much of the plan's storage and downloads its images and files take.
- **Downloads have a limit where the plan sets one** (`monthly_delivery_mb`): images and files in documents, counted by calendar month for
  each workspace. At the limit, guests and visitors of public pages can't open its files until the 1st. Members still can, up to twice as
  much. A plan without the limit has none.
- **Search by meaning counts toward a workspace's usage**, like any other AI. It takes a small part of what writing does. Without usage left, search
  finds documents by their words.
- A public page says so where a picture can't be shown, instead of leaving it blank.
- For self-hosters with `Retrieval` on: `Retrieval:UsageMultiplier` says how much of a workspace's usage an embedded token takes
  ([configuration.md](docs/configuration.md#retrieval)). nginx and Alpine have their newest security fixes. Shared packages 0.1.0-rc.35.

## 0.33.1 (2026-12-25)

- For assistants: `/mcp` says which icon Arxtic has, so an assistant that shows one has the right one. An instance with its own name or
  `Branding:Favicon` shows those.
- **A live section fed by news applies its updates by itself**, when it is set to. An update that gave the date of a post used to wait for you with
  "It has a figure the sources don't show", because a feed has the date on a line of its own, which the update hadn't quoted. A quote from a
  post, or from a release on GitHub, now covers its title and date too. Any other number still needs a quote that has it.
- For assistants: `list_suggestions` gives the text that each waiting change would write (`markdown`), so an assistant can say what you would
  accept. The API's suggestions have it too. A document with a block that a person suggested no longer breaks the answer in assistants that
  check it.

## 0.33.0 (2026-12-25)

- **Arxtic goes on the home screen of your phone**, where it opens full screen under its own icon. Choose "Add to home screen" in the menu with
  your name or in the settings: an Android phone asks you to confirm, and on an iPhone or iPad Arxtic shows which buttons to press
  ([how it works](docs/getting-started.md#on-your-phone)). Arxtic suggests it once, on your second day.
- An assistant works from the moment you connect it, also when you have never opened Arxtic. It used to answer that you had
  to sign in here first.
- "Powered by Jagveer" in the footer is a link.
- For self-hosters: the manifest has icons for the home screen. An instance with its own `Branding:Favicon` has that one there, so choose a
  picture of 512 pixels or an SVG. Shared packages 0.1.0-rc.31.

## 0.32.0 (2026-12-25)

- The Apps menu, which led to the other apps, is gone from the sidebar. Your account has one, under **Account** in the menu with your name.
- **Connect an assistant** has the steps for Gemini.
- For self-hosters: update Accounts first. The setting `Navigation:ShowAppSwitcher` (`config.navigation.showAppSwitcher`) is gone, and
  the app doesn't start with it. `CSP_CONNECT_SRC` no longer needs the address of Accounts, only that of its sign-in.
  Shared packages 0.1.0-rc.29.

## 0.31.0 (2026-12-24)

- **Settings are in one place, the same as in every app.** "Settings" in the account menu has your pages and the workspace's: theme,
  language, shortcuts and the AI model under General, then Notifications, API keys, Connect an assistant, Groups, Activity and
  Export. Groups, Activity and Settings are no longer in the sidebar, and are found with Ctrl+K as before. What you choose is kept with
  your account, so it is the same in every browser. For self-hosters: update Accounts first.
- A reference to another document’s attachment no longer grants access through a shared or public page.
  Copies, templates and exports respect the reader’s access to the document that owns each attachment.
- Search now allows 90 text searches and 12 related searches per person per minute. Spelling suggestions use a
  sample of recent documents, and ordinary results still cover all documents you can read.
- CSV sources show a truncation note when a table exceeds 2,000 rows, 50 columns or 500,000 characters.
- Workers coordinate permanent deletions. A failed deletion no longer blocks the next document.
- Canceling the Google Drive file picker now requests revocation of the unused grant. When API keys are
  disabled, the command palette leaves them out.

## 0.30.0 (2026-12-23)

Update to 0.29.0 first: this version drops two columns that 0.28.0 still uses.

- **API keys have to be made again.** Keys made before this version don't work any more: make new ones under "API keys" and
  put them where the old ones were. A key can now be replaced in one go, and the page says how to use it. Somebody can have 20 active
  keys in a workspace (409 `too-many-api-keys`), and a name has up to 80 characters. The API answers `{items}` for the list
  and `{secret, key}` for a new key. `/w/<workspace>/agents` is gone; the page is `/settings/api-keys`.
- **Lists go on the same way everywhere.** Comments, notifications and the activity log answer `{items, nextCursor}`, 50 a page and
  at most 100: `cursor` asks for the next page, `limit` for another size. Comments were a bare list with an `X-Next-Cursor` header, and
  the activity log had `before` and `nextBefore`. MCP's `list_documents` no longer skips or repeats a document that
  somebody changes while an assistant reads the list.
- **Dialogs** all look and close the same way. A click beside one in which you have typed something no longer closes it.
- **AI models.** `Ai:Model` is required with `openai` and `anthropic`, and `Ai:FastModel` is gone. With AI, the assistant or answers
  turned off, their routes answer 404 `feature-disabled` in place of 503 `ai-disabled`. An answer that failed costs nothing.
- A workspace whose file storage is full links to an upgrade.
- **Chart.**
  - The database is always `externalDatabase.*` or the bundled one. `secrets.databaseConnectionString` and the key
    `database-connection-string` are gone, and `externalDatabase.sslMode` is `Require` unless you set it.
  - The migration Job gets the database's settings alone. Its ServiceAccount has none of `serviceAccount.annotations`, and
    `database.migrationJob.serviceAccount.annotations` is gone.
  - `autoscaling` and `serviceAccount.automountServiceAccountToken` are gone. Set `replicaCount`, or add an autoscaler of your own.
  - An update adds a new pod before it stops an old one.

## 0.29.0 (2026-12-23)

- **Reporting public pages.** Every public page has "Report this page". When a moderator in Accounts hides a page, or
  everything of a person or Team, it stops opening until they show it again.
- **Nobody's work is dropped without a word.** Two people who draw on one whiteboard at the same time both keep their drawing.
  A diagram, a title or a brief that somebody else changed while you were editing it isn't replaced before you have seen
  their version. Words written offline in a paragraph that somebody else moved or removed, or in a document you can't
  write in any more, are shown to copy. Leaving the page asks first when a whiteboard or a diagram's source is open, and a
  whiteboard stays open while the document can't take it.
- History draws whiteboards instead of listing their numbers.
- **The trash empties itself.** A document that has been in the trash for 30 days is deleted for good, with its history and
  files. The first worker of this version does it for everything that is older: restore what you want to keep before you upgrade.
- **Markdown.** Bold, italic, strikethrough and highlight in the middle of a word, two styles on the same words, empty check
  list items, and lists, tables and pictures that follow each other come back from an export or an assistant's reading as they were.
- Find, the outline and a comment's quote open a collapsed section when what they lead to is in it.
- **Reasons.** A live section that is paused because the plan's limit is reached says so, and a suggestion that couldn't be
  applied says why.
- **Word files.** An imported list goes on counting after a picture or a paragraph between two steps.
- **More dependable.** One document that can't be opened no longer holds up the live values of the others or the search
  index. Readers hear of a weekly report once, also after a failure on the way. A file from Google Drive that a source reads
  stays connected, however many were chosen since.
- **Clearer messages.** The sidebar says when projects couldn't be loaded, a page that shows an error doesn't show it a second
  time in a corner, and more texts are translated. A document in an archived project can be moved to another one.
- Arxtic needs PostgreSQL 16 or later.
- `config.xygnal` and `secrets.xygnalSecret` are gone.

## 0.28.0 (2026-12-23)

- **Files in a storage bucket.** Uploaded files and archives can go to Google Cloud Storage: `Storage:Provider=gcs` and
  `Storage:Gcs:Bucket` (`config.storage.gcs.bucket`), without a key where the backend has a Google identity. Files that are in
  the database already stay there.
- **Logs for alerts.** The backend and the collab service write one JSON object for each line, with `time`, `severity` and
  `message`. `config.logFormat` is gone.
- **Writing.** A picture, code block or table in a list item or a numbered step stays what it is when a change is suggested, in
  Markdown and in an archive, and so does an empty list item. Restoring an older version always keeps the text it replaces as a
  version of its own.
- **Live sections.** A GitHub repository is read whole, or its source says why not. A source that is edited while it is read is
  read again with its new settings. Live values catch up when their document comes out of the trash or is opened up again.
- **Teams.** Someone who was removed from a Team gets no more weekly reports, and no messages on their phone or computer. An
  export says nothing about documents that are hidden from whoever asked for it.
- A file that can't be a source says why.
- Long texts from people, sources and the AI are checked in a time that depends on their length alone.
- `Ai:Location` is `global` unless you set it: Google serves the default model only there.
- **Chart.** Stopping pods answer requests for 60 seconds (`shutdownDelaySeconds`), because a cloud load balancer goes on sending
  them for a while.

## 0.27.3 (2026-12-23)

- **Security: a feed can't keep the server busy.** Reading an RSS or Atom source takes a time that depends on its length alone.
  Update soon.
- Very long runs of spaces, line breaks or symbols in a document no longer hold up live editing.
- The search box says when some results couldn't be loaded, and shows the others.

## 0.27.2 (2026-12-23)

- **Fixed: a damaged whiteboard could stop live editing** for everyone on a server. Update soon.
- A full workspace says how much it holds and how to make room.

## 0.27.1 (2026-12-23)

- **A page loads itself again** when a file of it is gone, as happens while an update runs or in a tab that stayed open over
  one. After five times it says so and has a button.
- **Guides by task.** The first guide is one short exercise that needs no AI. What the product guide said about
  [writing](docs/writing.md), [live sections](docs/live-sections.md) and [sharing](docs/sharing.md) has a page each, with steps
  to share a document and to stop sharing it.
- An empty Projects page tells Viewers who can create the first project. The Share dialog says what to check before a document
  is published, and that only unpublishing ends a public page.

## 0.27.0 (2026-12-23)

- **Google Drive by the file.** People choose files in Google's own picker, for a source, a template or an import, and Arxtic
  can read those and nothing else in their Drive. Several people can choose files for one project. A folder can't be a source
  any more, and a source made from a link needs its file chosen again. The OAuth client needs the Picker API and only the
  scope `drive.file` ([self-hosting](docs/self-hosting.md#google-drive)).
- **Notify me on this device**, on the Notifications page: mentions, replies, reviews and sources that can't be read show on
  your phone or computer, also while the app is closed. An operator turns it on with `Features:push`
  (`config.features.push`). Signing out ends it on that device.
- **All of Arxtic in German, Spanish and French.** The editor and its panels, sources, templates, sharing, reviews, Ask and
  every other page follow the language too. Notifications, emails and the built-in templates are still in English.
- Viewers no longer see **Needs review** on the home page, since they can't review.
- The keyboard shortcuts for headings and lists can be read again: each has its own line.
- A page opened during an update no longer stays blank afterwards: browsers were told to keep the "not found" of a file for
  a year. Script files are cached now too.
- **Connecting an account opens a new window**, so a form that is being filled in stays as it was.
- `Sources:Google:MaxFolderFiles` (`config.sources.google.maxFolderFiles`) is gone.

## 0.26.0 (2026-12-23)

- **Offline edits stay.** Edits made without a connection are kept in the browser when the tab closes, and added when the
  document opens there again.
- **Fresh for readers.** A live section's header says when its sources were last checked, for guests too, and marks what
  changed since your last visit.
- **New sources.** Confluence: a page, and the pages below it, through a connected account (Cloud or Data Center). A web page
  source can be a Google Doc or Sheet that anyone with the link can open, or a range of one, without a Google account. An
  RSS source can be a public Zendesk help center ([connectors](docs/connectors.md)).
- **Templates for a use.** Sales battlecard (in place of Competitor watch), help article, vendor register entry, investor
  update and runbook. Each has **Show me a sample**, a finished document with a change to review, and an address to link to,
  such as `/templates/battlecard`. A source a template marks optional can be left out.
- **Tables are read as tables.** A CSV file and a Google Sheet reach a section as a table with one figure to a cell, so that
  a change to one figure can be checked against its source.
- A Watch section names only the inputs that changed since it was last brought up to date.
- A change's sources are listed once each, with every quote from them, and **Sources (2)** counts sources, not quotes.
- Paragraphs in a document have space between them again, and the side panel is wide enough for all its tabs.
- The save status speaks German, Spanish and French too.
- `Api:MaxStreamsPerUser` (`config.api.maxStreamsPerUser`) is gone. A person can follow ten jobs and answers at once.

## 0.25.0 (2026-12-23)

- **Weekly reports.** A document can go into its history once a week as a dated copy, and the members chosen for it hear by
  notification and email what changed since the last one ([how it works](docs/writing.md#documents)). Channels have a new
  event, `report`.
- **Sources that disagree.** A section with two or more sources follows the one its settings put first, unless another
  announces something newer. When they disagree, the change waits for review with both quotes, even in Apply
  automatically.

## 0.24.0 (2026-12-22)

- **Live values.** A price, date or count from a source can stand in sentences and tables of many documents (`/value`), and
  accepting its change once changes it in all of them ([how it works](docs/live-sections.md#live-values)). A suggestion says how
  many other documents show its section.
- The arrow keys select a mention, as a click does.

## 0.23.0 (2026-12-22)

- **Invite by email.** The share dialog sends an invitation to an address nobody in Arxtic has. The document opens for
  whoever signs in with that address, for 30 days, and the address is gone once the invitation is accepted, removed or
  over. Accounts sends the email, so this needs Accounts 0.18.0; without it the sender gets a link to pass on.
- What someone types to find a person is sent in the request's body, so that addresses stay out of access logs:
  `POST …/share-candidates` and `POST …/groups/{id}/candidates` with `{q}` instead of `GET`.

## 0.22.0 (2026-12-22)

- **Search finds related documents**: up to five that say something similar in other words, under those with the words.
  Ask your workspace and the MCP tools `search` and `find_passages` find them too. It needs retrieval on and a plan with
  AI, and nobody is charged for it. Every document of such a workspace is embedded shortly after it changes
  ([what is sent](docs/live-sections.md#retrieval)). `Retrieval:MinSimilarity` says how alike is related.
- Retrieval no longer has a pgvector mode: `Retrieval:Pgvector` and `compose.retrieval.yaml` are gone, and embeddings take
  a fifth of the space. On Vertex AI it uses `gemini-embedding-2`, at the location `global`. What a run or a person
  looks for isn't metered any more.
- On a phone, the button that asks the workspace instead stays inside its card, however long the search is.

## 0.21.0 (2026-12-22)

- **Only people added here**, in a Team document's share dialog, restricts it to the people and groups it is shared with
  and the workspace's Owners and Admins. Nobody else finds it, in search and Ask either, its live sections no longer
  feed other documents, and nothing about it is posted to a channel. Members can be given **Can edit** on it.
- **Can suggest**, for people, groups and the link, lets Viewers and people outside the workspace write in a document.
  What they change waits as their own suggestion, and the server refuses anything else.
- **Email.** Accounts emails people what concerns them and they haven't seen after ten minutes: mentions, replies,
  documents shared with them, reviews that are due or asked for, and sections and sources that need repair. Those who
  want one get a summary, daily or weekly, of the changes that wait for them and what went into the documents they
  starred or opened lately. Both are chosen in Accounts.
- **Search** forgives a misspelled word and says what it looked for instead. It can be narrowed to the person who edited
  last, to the past week, month or year, and to documents with changes to review. `GET …/search` answers
  `{hits, corrected}` instead of a list. The database needs PostgreSQL's `fuzzystrmatch` extension, which comes with it
  and which the app's database user may create.

## 0.20.0 (2026-12-22)

More parts now come from the shared packages, and Arxtic's own are gone: the search box on Ctrl+K, the share dialog,
the accounts projects connect at other services, the conversation in the Assistant tab and on the Ask page, posts to a
channel, the notifications page, and the languages with the words of every shared part. A language chosen before has
to be chosen once more at the foot of the page.

- Connected accounts have to be connected once more, and hooks, inbound addresses and document links made again:
  they are encrypted in a new way.
- Projects can post to a channel without a server setting (`Channels:*` is gone), also in Teams. A channel set up before
  has to be connected once more. A server of your own gets
  [another format](docs/writing.md#notifications), signed as Standard Webhooks describes.
- `App:PreviousSigningSecrets` has to keep an old secret for as long as something made with it is in use. Nothing is
  encrypted again in the background any more.
- An account that a service no longer accepts shows **Reconnect**, also when a GitHub App was uninstalled or suspended.
  Its message is "… isn't connected any more. Connect it again.", with the problem `connect-again`.
- `GET …/credentials` no longer has `scopes`, `expiresAt` and `legacy`, and there is no status `Revoked`. Connecting ends
  without the reasons `missing_params` and `credentials_unavailable`.
- The share dialog has the search for people, groups and the link in one place. Ctrl+K also finds the person's other
  workspaces.
- Home asks a new workspace "What should stay up to date?". A link to a web page, a feed or a GitHub repository makes the
  project and a document written from it; **Show me a sample** shows a suggested change without one. Two new templates:
  Web page brief and Sample.
- **Live section** is in the toolbar and first in the `/` menu. Its form starts with the source and shows how a page you
  add starts; the mode, the rhythm and how changes arrive are under **More options**.
- A new section is written in one edit. A table or list the model put in a second edit used to be lost.
- **Review** in the sidebar lists every change that waits in the workspace, with the words that go and come in, to accept
  or reject there or from the keyboard. Notifications moved next to it, both with their number.
- **Undo** takes back an accept or a reject for a few minutes while the text is unchanged. After a reject, one tap says
  why, and the section's next updates are told.
- **Health**, next to it, lists sources that can't be read, live sections that fail, are stale or were never filled in,
  and documents that nobody reviews, each with what fixes it.
- **Notifications** shows everything, only what is unread, only comments and mentions, or only changes and reviews, and
  loads older ones. The number in the sidebar counts what came since the page was last opened, and each notification is a
  whole sentence. `/api/notifications` answers in pages of another shape, with `/count` and `/seen`; the routes under a
  workspace are gone.
- People who only read can ask for a review of the changes waiting in a document.
- **Check documents against their sources every week**, in a project's settings, has AI compare the project's documents
  with its sources and suggest corrections where they disagree. Off by default, since it uses the workspace's AI usage.
- The editor's **More** menu copies the document's link, moves it to another project and moves it to the trash. On a
  phone a document opens for reading, with **Edit** in the top bar.
- **Ask** is in the sidebar. Home shows documents shared from other workspaces. A Personal workspace has no Groups and
  Activity in its sidebar, and built-in templates this server can't fill are left out.
- A section says **Waiting on …** while a change to a section it reads waits for review (`WaitingOnInput`).
- A web page that asks people to sign in, or shows nothing without JavaScript, isn't read as if it were the page: the
  source says why. Deleting a source names the live sections that read it (`readBy`).
- A public page says when each live section was checked and updated and what changed since the reader's last visit. It
  can say **Under review** while a change waits (`showWaiting`, off by default).
- The assistant's answers list their sources with the words they quote. A request that failed stays with its reason and
  **Try again**.
- New routes: `GET …/review`, `GET …/health`, `POST …/suggestions/{id}/undo`, `PUT …/suggestions/{id}/reason` and
  `POST …/documents/{id}/review-request`, with the problem `undo-expired`.
- Documents in a list say which template they were made from (`templateKey`), and one source says how what it last read
  starts (`preview`). `PUT …/review-settings` takes `weeklyChecks` with `intervalDays`.

## 0.19.0 (2026-12-22)

The database starts with one migration per part instead of 63. A database that 0.18.2 has migrated is told so once, before
the update: add the row for each `Initial` to its history table. Otherwise the migration Job stops at the first table, and
the old version keeps running.

## 0.18.2 (2026-12-22)

- `Ai:ThinkingLevel`, and `ThinkingLevel` on an `Ai:Models` entry, say how much a Gemini 3 or later model thinks before it
  answers. With `low`, Gemini Helium answers in half the time with a third of the output tokens and does as well in the
  [eval](eval/RESULTS.md#how-much-the-model-thinks). Unset, nothing changes.
- A long draft is no longer cut off and lost: the assistant may write 16,384 tokens per call, up from 8,192. The usage held
  before each call grows with it; what is charged doesn't.
- An answer that quotes what a search found in another document no longer shows that quote as unverified.
- The assistant sees each step it took beside its result, and the same step isn't run twice.

## 0.18.1 (2026-12-22)

- A new account no longer stays on "Your account isn't ready yet" until the person presses Try again: the page goes on
  waiting for the first workspace, then opens it.

## 0.18.0 (2026-12-22)

Arxtic now shares its sign-in, workspaces, plans, usage, settings, menus and chart with the other apps that run with
Accounts ([Shared settings](docs/shared-settings.md)). Its own copies of all that are gone, which makes it about 21,000
lines smaller. It takes new values: the chart refuses the old names.

| Before | Now |
|---|---|
| `Auth:Oidc:Authority` (`config.auth.oidc.authority`) | `Accounts:Issuer` (`config.accounts.issuer`) |
| `Auth:Oidc:MetadataAddress` | `Accounts:MetadataAddress` |
| `Usage:ControlPlane:BaseUrl` | `Accounts:ApiUrl` |
| `Usage:ControlPlane:ClientSecret` (Secret key `usage-client-secret`) | `Accounts:ClientSecret` (`accounts-client-secret`) |
| `App:Links:Account`, `Members`, `Billing`, `Usage`, `Upgrade`, `Connectors:Issuer` | `Accounts:Url` |
| `App:Links:Docs`, `Support`, `Terms`, `Privacy`, `Repository` | `Links:documentation`, `support`, `terms`, `privacy`, `source` |
| `App:Name` | `Instance:Name` |
| `Mcp:Enabled` | `Features:mcp` |
| `Mcp:CallsPerMinute`, `Mcp:WritesPerMinute` | `RateLimits:Agent` |
| `Sources:Outbound:AllowedHosts` (with ports) | `Outbound:AllowedHosts` (without) |
| `config.publicPages.*` | `config.public.*` |

- The clients' names in Accounts follow `Instance:Id`: `arxtic` for the web app and `arxtic-service` for the server.
  `App:PublicUrl` is required, and connected assistants are on by default.
- Removed settings: `Auth:*`, `Usage:*`, `Workspaces:*`, `Mcp:*`, `Connectors:*`, `Cors:*`, `Analytics:*`,
  `App:Links:Status` and `customization` in the chart. In the chart, `config.<section>.<name>` is always the setting
  `<Section>:<Name>`, and the app checks its own settings when it starts.
- The migration Job gets only the database's settings.
- Removed pages: Members, Usage, Invitations, Create team and Profile, with handles. The workspace menu and the user
  menu lead to the same things in Accounts, and people are found by name or exact email. The language can be chosen in
  the footer, beside the theme. Workspace settings hold the export and a link to Accounts.
- Groups, Activity and Settings are in the sidebar only for Owners and Admins, who can use them.
- An AI answer or a section run that fails costs nothing. A charge Accounts didn't confirm is kept and sent again.
- API keys follow a change of role, team or plan in Accounts within 10 minutes, without anyone signing in. A key whose
  plan no longer includes API keys gets 402 instead of 401. Requests with keys and from connected assistants share the
  same limits, 60 a minute each, on MCP and the HTTP API alike.
- `account-not-ready` is 403. A field that is missing or wrong answers `invalid-request` with `errors`. Refused hooks
  answer the same 404 problem as everything else that isn't there.
- `GET /api/config` has the shared shape: `signIn`, `account`, `customization` and Arxtic's own `settings`.
- A renamed instance no longer reads "Arxtic" in the web app's dialogs and hints.
- The project tabs work with the arrow keys.
- The end-to-end tests sign in at the shared stand-in for Accounts. Keycloak and our own stand-in are gone.

## 0.17.0 (2026-12-22)

Arxtic now always runs with **Accounts**, which holds people, teams, plans and usage. Everything that ran it
without Accounts is gone, and this version is about 2,800 lines smaller than the last.

- Required: the sign-in settings (`Auth:Oidc:Authority`, `Auth:Oidc:ClientId`), Accounts' service API
  (`Usage:ControlPlane:BaseUrl`, `TokenUrl`, `ClientId`, `ClientSecret`), and `App:SigningSecret`,
  `Collab:InternalSecret` and `Collab:TokenSecret`.
- Removed: the installation without sign-in (`Auth:Mode`, `Auth:LocalUser:*`), sending ID tokens to the API
  (`Auth:Oidc:UseIdToken`), managing teams, members, roles and invitations in the app (`Workspaces:Source`), local
  plans (`Entitlements:*`), local usage and running on when usage can't be reported (`Usage:Meter`, `Usage:FailOpen`,
  `Usage:StrictReservationResponses`), admission lists (`Instance:Admission` and its lists, `Operator:Subjects`), and
  MCP sign-in at the identity provider (`Mcp:OAuth:*`; connections through Accounts and API keys stay).
  `Workspaces:Product` is now `Instance:Id`. The chart refuses the removed keys.
- Removed: `compose.oidc.yaml`, `compose.release.yaml` and the Keycloak demo. Accounts' development stack runs the two
  together ([README](README.md#run-it-on-your-computer)).
- Removed: reading connected GitHub accounts and migration history from before 0.6.
- Removed: community profiles, with their tables and data. The chart refuses the `community` switch of
  `config.features`. The database no longer records which issuer it belongs to.
- Removed: Arxtic's own email (mention emails, share invitations and the daily digest), with the SMTP settings
  (`Email:*`, `config.email`, `secrets.emailSmtpPassword`), the email preferences and the unsubscribe links. The
  inbox in the app is unchanged.
- The name beside another person's caret is readable in every caret colour.
- A live section says **Up to date** only when that was checked. It now also says when it can't be checked (its source
  is gone or can't be read, with the reason), when it was never filled in, when an update is due, and when someone kept
  it as it was written. "Last changed" is when the text changed, not when a change was suggested.
- A change someone rejected isn't suggested again until the fact it was based on changes in the source. **Keep as it
  is** does the same for a section that is only watched.
- Notices about live sections go to the document's owner, then to the people who made them, then to the workspace's
  Owners and Admins, and are read for everyone once somebody deals with them. A source that stops being readable has a
  notice of its own, and is tried again sooner than its schedule says.
- A project reads each address once: adding the same source again is refused, and templates and imports use the one that
  is there. The separate "Check health" of a source is gone, because every check says whether it could be read.
- The web app runs on Angular 22, and sends requests, says what went wrong and loads its fonts with the code the other
  apps share.

## 0.16.2 (2026-12-22)

- Assistants connected through an account service keep working when a workspace is renamed or its catalog changes
  without changing its plan. When the role or the plan did change, Arxtic now answers 403 `connection-needs-sign-in`
  instead of a 401, so the assistant keeps its connection while the person signs in again.
- The light theme is readable everywhere: code highlighting, Mermaid diagrams, whiteboard colours and the assistant's
  warnings have their own light colours, and diagrams redraw when the theme changes. Task boxes are easier to hit in
  the editor, and a screen reader names them on public pages.
- A change to a live section that turns out to have nothing to apply no longer throws away the suggestions already
  waiting on it. Naming or restoring a version that fails gives everyone their editor back, and a restore that is
  sent twice makes one version.
- Pasted or imported code that itself contains a code fence stays one code block.
- Choosing images in the editor's file dialog adds them again, removing the last comment from a thread keeps the
  thread closed, and trying a failed "keep this up to date" again reuses the sources it had already added.
- A project whose documents or sources can't be loaded says so and offers to try again, instead of looking empty.
  "Not found" now only appears when the project really is gone.
- The interface follows the browser's language before the installation's default. Pages that need AI say whether the
  plan or the installation leaves it out.
- Public pages show a renamed title, a section's new state and changed citations right away. Browsers could keep the
  earlier copy, because only the document's own text counted as a change.
- An import that stops half way continues where it was: its images, briefs and missing files are counted once, and
  everything it had already created is connected. A section's chosen model travels with the archive.
- The AI usage of long sources counts what the summaries cost at the model's own rate, and embeddings count the
  tokens they really use.
- One failing background task no longer holds up the others.
- Sources on hosts with several addresses are tried on each of them when one doesn't answer.
- When the control plane refuses a usage report, the log says why.
- Addresses of public pages and share links stay out of the frontend's access log, and other sites only learn the
  installation's host from a followed link, never the page.
- A request with a read-only key or connection that would change a document's content answers `insufficient-scope`,
  like every other tool.
- Removed: the model call without a schema that nothing used, duplicate settings reads, the upgrade notes for versions
  up to 0.16 and an unused collab dependency. docs/workspaces.md lists every problem type again, and a test keeps it so.

## 0.16.1 (2026-12-22)

- Building from source now gets the shared packages (0.1.0-rc.2) from a private registry instead of archives in the
  repository. Run `python3 -I cloudbuild/packages.py` before `npm ci`, a .NET restore or an image build
  (CONTRIBUTING.md). The published images and chart work as before.

## 0.16.0 (2026-12-22)

Arxtic now builds on versioned shared packages, with a few fixes to sign-in and consent. There are no changes to
settings, the API, the chart or the database schema.

- The design tokens, shared controls and shared app code (sign-in, footer, settings, community pages, workspace
  home) now come from two versioned packages, `@jagveerllc/design` and `@jagveerllc/platform`, and the shared backend code
  from the `Jagveer.Platform` .NET packages. The repository carries the exact archives (`spa/arxtic/vendor/`,
  `backend/vendor/`), so building from source needs no extra registry or token.
- Sign-in state is kept per identity provider and client, so installations that share an origin no longer disturb
  each other's sign-in. A sign-in that is under way during the upgrade still completes.
- A 401 ends the session only when it comes from the app's own API. Before, a 401 from any address did.
- Permission to measure a campaign belongs to the person who gave it. Someone else signing in on the same tab is
  asked again, and permission saved by an earlier version is dropped.
- With `Workspaces:Source=token`, a claim that lists more than 50 workspaces is refused as a whole, like any other
  malformed claim.
- Builds install exactly the locked .NET dependencies (`packages.lock.json`, restored with `--locked-mode`). After
  changing a dependency, run `dotnet restore` and commit the lock files.

## 0.15.0 (2026-12-22)

Arxtic gets optional community profiles and a light theme, and self-hosters can brand an installation and switch
features off.

- Community profiles: people who sign in through OIDC can choose a handle, a display name, a short bio and links under
  **Community profile** in the footer. A profile is private until its owner makes it public, and then only other
  signed-in members see it. People can follow, block and report each other, export their community data and withdraw
  the profile. Operators (`Operator:Subjects`) review the reports, so set at least one before you rely on them.
  `Features:community=false` turns it off and still lets people export or delete what they had.
- People can choose the System, Light or Dark theme in the footer. Dark stays the default. `Branding:Theme` changes
  the default and `Branding:AllowUserTheme=false` hides the choice.
- Operators can set the logo, favicon, social image, tagline, accent color and font (`Branding:*`), order or hide menu
  entries, add links and hide the app switcher or the "Powered by" line (`Navigation:*`, `Links:*`). In Helm these are
  `config.branding`, `config.navigation` and `config.links`. An invalid value stops startup and names the key.
- Feature switches (`Features:*`, all on by default): `community`, `apiKeys`, `teamCreation`, `connectors` and
  `publicPages`. A switched-off feature answers 404 or refuses its credentials, and existing keys can still be listed
  and revoked.
- One control plane can serve several Arxtic installations. Each has its own `Instance:Id`, database, browser client
  and service client. Leave `Instance:Id` unset on an existing installation. The database records the ID with the
  identity provider at startup and refuses a different one later.
- Unpublishing a page stops its images at once. Browsers now check again before they reuse an image, where they used
  to keep it for up to five minutes.
- The chart's images can be pinned by digest (`backend.image.digest`, `frontend.image.digest`, `collab.image.digest`).

## 0.14.0 (2026-12-21)

Self-hosters can control who joins and what each workspace gets, and the database is tied to one identity provider.

- Before upgrading, check that `Auth:Oidc:Authority` still names your existing issuer. The first OIDC start after the upgrade records
  it in the database (`IdentityAuthority`), and later starts refuse a different issuer before they serve requests or
  run jobs, because the same subject at another issuer can be another person ([self-hosting.md](docs/self-hosting.md)).
- Operators can restrict who may join. `Instance:Admission` is `open` (the default), `invite`, `approval` or `closed`,
  with exact OIDC subjects in `Instance:InvitedSubjects`, `Instance:ApprovedSubjects` and `Operator:Subjects`. People who
  already have an account keep it, and the workspace screen explains a refused sign-in and lets people try again.
- In local mode, `Entitlements:Grants` gives one workspace its own tier, features and limits, with a reason and an
  optional end date, instead of the installation's default.
- With a control plane, the assistant, drafts and workspace questions can require a separate purchase (`Commerce:Resources:Assistant`). It is off unless you set it.
  A refused check answers 402 `purchase-required` with a link to buy, and nothing is spent.
- The control plane's account and team sync and assistant connections work without usage metering
  (`Usage:ControlPlane:Enabled` with `Usage:Meter=none`). `Usage:Meter=http` works as before.
- Switching from local workspaces to a control plane never drops a team's members. A person in a local team that isn't
  linked yet gets 409 `workspace-migration-required`, and nothing changes until an operator links the team
  ([workspaces.md](docs/workspaces.md)). `deploy/migration-inventory.sql` lists users, workspaces and memberships to compare
  before the switch.
- Workspace claims with an end date stop giving access when it passes, in workers too. Claims with duplicate entries are
  refused, and so are version 2 claims that leave out a limit.

## 0.13.2 (2026-12-21)

MCP clients signed in with OAuth need Apply for changes that apply themselves, and web page extraction keeps to its
nesting limits.

- Self-hosted MCP clients using OAuth now need Apply to create a document from a live template or
  update or run an automatically applying section, just as workspace API keys do.
- Web page extraction enforces the configured nesting limits on the page copy and extracted article.

## 0.13.1 (2026-12-21)

Pages no longer fail or sign people out when a session ends, and rolling updates no longer drop requests.

- A request made while the app starts goes out as whoever is signed in once startup ends. Before, when the stored
  session turned out to be over, the request failed with "The signed-in account changed" before it reached the server,
  and the page showed an error instead of loading. When a session can't be renewed for the moment (the identity
  provider unreachable, a laptop waking up), requests fail as network errors and the session is kept, instead of going
  out without a token, answering 401 and signing the person out.
- Helm chart: a stopping API or frontend pod keeps serving for `shutdownDelaySeconds` (20 s, a preStop sleep, on
  Kubernetes 1.30 and later) while the load balancer or ingress stops sending it requests, then gets SIGTERM;
  `terminationGracePeriodSeconds` (API 50, frontend 30) covers the wait and the shutdown after it. The chart refuses a
  grace period that doesn't outlast the wait, and 0 turns the wait off
  ([self-hosting.md](docs/self-hosting.md)). A new pod also has to stay ready for
  `minReadySeconds` (30) before an old one stops, so the load balancer is already sending it requests (a zone the
  Service had no pods in can take that long to join).

## 0.13.0 (2026-12-19)

- Choose the **AI model**: with `Ai:Models` set, the assistant, drafts and Ask your workspace get a Model menu
  (remembered in the browser), and a live section can keep a model of its own in its settings. `Ai:Model` stays the
  default. Each listed model can count its input, output and cached input tokens at their own multipliers, so a
  dearer model, or output that costs more than input, uses more of the workspace's `ai_tokens`
  ([Choosing a model](docs/configuration.md#choosing-a-model), CONTRACTS C51). The LiveSections migration
  `LiveSectionAiModel` adds the section's model.
- Gemini and Vertex usage now counts tool-use prompt tokens as input and reports context-cache hits, which
  `CachedInputMultiplier` can count for less.

## 0.12.0 (2026-12-19)

- The assistant's **Draft** works on Gemini again: it failed with "The model's answers weren't usable steps"
  because Gemini's structured output let the model write a draft's title and then no longer its text. Schemas sent
  to Gemini and Vertex now keep their properties in the order they are declared (`propertyOrdering`).
- Optional, off by default: Xygnal campaign measurement
  reports a consenting person's first successful live section run to a Xygnal endpoint (`Xygnal:*`).

## 0.11.0 (2026-12-19)

- Open **API keys** in the account menu or workspace settings to create a key for one workspace.
  The same key works with MCP and [selected HTTP routes](docs/agents.md#http-api). Keys default to
  read-only access for 90 days.
- The Agents migration `RetireMcpOnlyTokens` permanently revokes `arxtic_pat_` tokens. Create an API key
  for each affected client. Scripts that manage keys should use `api-keys` in place of `agent-tokens`
  under the workspace URL. Existing `arxtic_key_` keys, OAuth connections and webhooks keep working.

## 0.10.1 (2026-12-18)

Dependency updates.

- SmartReader 0.12.0 (AngleSharp 1.11), AWSSDK.S3 4.1.100, Google.Apis.Auth 1.80.0, OpenTelemetry 1.22.0 and
  refreshed .NET 10 base images. Web page sources still refuse pages nested deeper than their limit: the parser
  keeps one level past it instead of flattening deeper elements.

## 0.10.0 (2026-12-17)

Fixes and cleanup from the December audit.

- A running job writes a heartbeat, so recovery no longer takes a long job for a stuck one. Interrupted permanent
  deletions finish on their own ten minutes after their claim.
- The API refuses ID tokens (`typ`, `at_hash`, `c_hash`) and tokens issued to other clients (`azp`); list extra
  clients in `Auth:Oidc:AuthorizedParties`.
- `/api/config` adds `mcp: {url, auth}` and `connectors.name` (`Connectors:DisplayName`). Helm sets connections with
  `config.connectors.issuer` and `config.connectors.displayName`.
- A taken handle is 409 `handle-taken`; profile updates answer 200 with the profile.
- The chart refuses the GitHub OAuth app's old keys (`config.github.clientId`, `secrets.githubClientSecret`).
- Deletion words count combining marks and letters outside the Basic Multilingual Plane the same in the API and
  the collab service.
- Images: the chart has no default registry (set `global.imageRegistry`), and `compose.release.yaml` needs
  `ARXTIC_REGISTRY` (was `ARXTIC_IMAGE_PREFIX`) and `ARXTIC_VERSION`. The bundled PostgreSQL and the `helm test`
  image are pinned by digest. The collab service reports its image's version instead of 0.6.0.
- Home, Projects, Search and Trash say when they couldn't load and offer Try again, instead of looking empty.
- A deleted account is signed out with one notice. Members, Settings, share groups and the error notices are
  translated. Pressed toggles and selected options keep a visible highlight in forced colours.
- The Connect page names the account service from `Connectors:DisplayName`.

## 0.9.0 (2026-12-16)

Safer permanent deletion, plus fixes for live sections, comments, navigation and phone layouts.

- Permanent deletion now claims the trashed document before cleanup. Retry interrupted deletes to finish cleanup.
- Fixed missed live section updates, lost comment pages, project tab navigation and phone layouts.
- Connector setup remembers the chosen client. A failed suggestion after document creation returns the existing
  document ID. Temporary verification failures return 503. Hosted usage checks can require strict reservation receipts.

## 0.8.0 (2026-12-14)

Connect ChatGPT, Claude, Codex or Claude Code to one Personal or Team workspace
through an account service (`Connectors:Issuer`). Open `/connect` on an enabled server to get started.

- Browse templates, create projects and documents, and read previous versions
  through MCP. Compatible clients can show a document preview.
- Choose whether a connection can comment, suggest or apply edits. A separate
  permission lets it manage web and feed sources and refresh live sections.
- Flagged changes and large deletions still need human review. Accepting a
  suggestion through an agent now enforces the same deletion limits as a direct
  edit. Changing live section settings preserves the deletion history.
- For self-hosters, connections are optional and off by default. See the
  [operator setup](docs/agents.md#for-operators) before enabling them.

## 0.7.2 (2026-12-14)

Editor controls stay within reach on smaller screens.

- Formatting and link controls fit within the window. On phones, the
  replacement field sits below the search box and navigation buttons.
- Close the document outline with its close button or press Escape while
  the outline has focus. Focus returns to the outline button.
- The sharing dialog explains who can read the document and what becomes
  public when you publish. Templates now describe the documents they create.

## 0.7.1 (2026-12-13)

Workspace switching, dialog accessibility, assistant hold and usage delivery fixes.

- Switching workspaces keeps the Members, Usage or Settings page when available.
  It clears query strings, fragments and resource paths.
- Dialogs keep toast feedback accessible while the rest of the page is inert.
- The assistant releases its hold if saving the local attempt fails or the
  request is cancelled before calling the provider. It charges no prompt tokens
  in either case.
- Usage delivery retries incomplete receipts with the original reservation or
  record key. Concurrent workers skip locked reports, and a disconnect or the
  end of a sweep no longer interrupts a local acknowledgement in progress.

## 0.7.0 (2026-12-13)

Workspace switching, keyboard navigation and durable usage delivery. Apply the additive `QueueUsageDelivery` migration before the new API and worker.

- Switching workspaces clears drafts, member actions, search results and
  archive links from the previous workspace. The collapsed sidebar now
  identifies the active workspace.
- Added keyboard navigation for menus, page announcements and a skip link.
  Sign-in retries keep the original destination. Hosted installations can
  show an Apps menu from their account center.
- Apply workspace role changes across replicas and refuse deleted subjects during
  sign-in. Owners can still revoke agent tokens after a plan downgrade.
- Keep usage delivery pending across outages. The additive `QueueUsageDelivery`
  migration must run before the new API and worker. Existing records stay settled.
  After account erasure, commits still use their reservation ID. Reports that
  require a missing subject log the operation ID for manual reconciliation.
- Check archive sizes without overflow, resume interrupted jobs, and read current
  image and section references when exporting. Public renders now verify the
  document revision before caching.
- Preserve unsaved guest edits, reconnect progress streams, reset live sections on
  navigation, and rebuild queued mail against current document access.
- Production and sign-in require `App:SigningSecret`. Existing Helm Secrets must
  include `signing-secret`. Earlier configured keys still verify their links.

## 0.6.1 (2026-12-13)

A patch release: the API starts faster and the MCP call limits no longer leak timers.

### Fixes

- Disposing the MCP call limits now disposes the per-token and per-user limiters they chain, and their replenishment
  timers.

### Operations

- The API's endpoints are compiled when the image is built (ASP.NET Core's request delegate generator), not when the
  API serves its first request.

## 0.6.0 (2026-12-13)

The first release since 0.2.0. Arxtic moves from generated artifacts to documents that people write together and that
keep parts of themselves current. The docs number these changes 0.3.0 to 0.6.0 by the stage that brought them; none of
those versions was published, so a 0.2.x installation upgrades straight to 0.6.0.

### Breaking changes

- **Artifacts are gone, for good.** Documents replace them, with no conversion: the upgrade drops every artifact with
  its versions, generation runs, source updates and jobs. Users, workspaces, members, projects, sources, credentials
  and usage records are kept. Back up the database first; once migrated, 0.2.x can't run on it again.
- **A new service, collab** (`arxtic-collab`), holds open documents and makes every server-side
  document change. The API, the worker, the migration Job and collab need two new secrets, `collab-internal-secret`
  and `collab-token-secret` (the chart generates them unless you bring `secrets.existingSecret`; compose reads
  `COLLAB_INTERNAL_SECRET` and `COLLAB_TOKEN_SECRET`). Run every image at the same version.
- **`signing-secret` is load-bearing**: it signs file, export and unsubscribe links and encrypts connected accounts,
  hook secrets, inbound addresses and share-link tokens (links are found by a hash of their token, so a database
  backup opens no document). Set it once (`openssl rand -hex 32`) and keep it with your backups; rotate it only
  through `previousSigningSecrets`.
- **The GitHub OAuth app is replaced by the GitHub App.** `GitHub:ClientId` and `GitHub:ClientSecret` are ignored (with a
  startup warning) and the `/api/github/*` OAuth routes are gone. Tokens the OAuth app stored keep working as a legacy
  connection until someone disconnects them.
- **New plan features** `public_pages`, `agents` and `source_hooks`. In local mode every feature is on unless
  `config.entitlements.default.features` lists them: add the new ones to keep them. In token mode the workspaces claim
  must list them.
- **`/api/config`** reports `features.connectors` instead of `features.githubConnector`, and adds `features.hooks`,
  `features.inboundEmail` and `features.retrieval`.
- **Routing.** Besides `/api/*`, the API serves exactly `/mcp` and `/.well-known/oauth-protected-resource`, and the
  collab service exactly `/collab` (WebSockets). The chart's Ingress and HTTPRoute and the frontend's nginx route them;
  a proxy of your own must too.

### Documents and the editor

- Real-time editing (Tiptap on Yjs, synced by the collab service): headings, lists, tables, images, Mermaid diagrams,
  callouts, mentions, emoji, find and replace, presence and carets.
- The editor keeps edits to the title and brief in order, warns before leaving with unsaved changes and stops
  editing when access is lost. Restoring a document after an interrupted purge allows new edits to save.
  The collab service rejects NUL characters and unpaired UTF-16 surrogates before accepting a change.
- Rapid star and unstar actions follow click order, even if an earlier refresh returns late.
- **Whiteboards** (`/whiteboard`): drawings inside a document (pen, lines, arrows, shapes, text and sticky notes) edited
  in a dialog, written back as one change (one suggestion in suggesting mode) that keeps what others drew meanwhile.
  Markdown keeps them as ```` ```whiteboard ```` blocks of JSON, HTML exports and public pages draw them as SVG, and
  their words are searchable ([CONTRACTS C2](docs/CONTRACTS.md#c2-document-schema)).
- A version history: automatic versions while people edit, named versions, comparison and restore.
- Comments with replies, @mentions, reactions and assigned threads, and an inbox with optional email (SMTP), batched and
  with unsubscribe links.
- Suggesting mode for people: their edits become suggestions others accept or reject, block by block.
- Word (.docx) import and export, Markdown and HTML import and export, and printing to PDF.
- Sharing with people at View or Comment, by name or with a link, and public pages (`/p/…`, read-only, kept current,
  `noindex`).
- **Groups** (`/w/:slug/groups`): Owners and Admins make named groups of members and guests (a client's team, the
  board), and anyone who can edit shares a document with a whole group at View or Comment. People joining or leaving
  a group gain or lose its documents at once. Three new tables, `share_groups`, `share_group_members` and
  `document_group_shares` ([CONTRACTS C16.8](docs/CONTRACTS.md#c168-groups)).
- **Languages**: the interface in English, German, Spanish and French, following the browser's languages unless the
  person picks one on their profile, with dates and numbers to match. Documents and what people write are never
  translated. The sidebar, the command palette, Home, projects, Search, Trash, Shared with me, the inbox and the
  profile are translated so far; the editor and the other pages follow ([ARXTIC.md](docs/ARXTIC.md#languages)).
- Eleven templates: documents with their live sections set up (Competitor watch, Project status, Research digest, Topic
  tracker, Release notes, Repository guide, and five that read through connectors: Policy page, Team digest, Sprint status for Jira and
  for Linear, Inbox digest).
- Embedded sections: a live section of one document shown read-only in others, kept current, each reader seeing only
  what they may see.
- Starred and recent documents: each person stars documents (Viewers too) and finds them on home and at the top of the
  sidebar; home lists the documents they opened last ("Opened by you") next to those anyone edited last.
- Duplicate a document into the same or another project: the accepted text, brief, images and live sections, which keep
  their settings and inputs but ask first in the copy.
- Document reviews: a document can have an owner and a review interval (its own, or its project's default, else 90
  days). People who edit it Verify it; it shows Verified, Review due or Review overdue, and Edited since when people
  changed it after it was verified. Owners get a Due for review notification (and a digest line) when it falls due,
  home's Needs review lists them, a project's documents filter by it, and public pages say when the document was last
  verified. The MCP `list_documents` tool gives each document's review state.
- Zip export and import: a project (or, for Owners and Admins, the whole workspace) downloads as a zip of Markdown files
  with their images and a manifest of live sections and sources (without secrets), and a zip of Markdown or HTML files
  from Notion, Obsidian, Outline or another Arxtic imports into a project, its images and links between files kept.
  An Arxtic export imported again brings back its live sections, set to ask first, and the sources they read where
  that is safe. Both run in the background with progress, a report of what was left out, and a download link that
  expires.
- Accessibility: every page, dialog and menu, and the editor with each panel tab, passes axe's WCAG 2.2 AA checks (the
  e2e scenario `local/a11y` keeps it so, with keyboard-only walkthroughs). Windows high contrast marks the selected tab,
  page, option and toolbar button; reduced motion also stops smooth scrolling; Enter in a title moves on to the text;
  on phones the editor's title has a row of its own and the toolbar shows that it scrolls.
- A command palette (⌘K or Ctrl+K): jump to a document by its title or text, a project, a page or another workspace;
  New document, Import, New project, Ask your workspace and the sidebar from the keyboard; the documents opened last
  when it opens. "?" lists every keyboard shortcut, the editor's included.
- Mermaid 12 (from 11), which brings KaTeX 0.18 (math labels) and newer diagram kinds (use case, BPMN shapes, a
  grid layout). Diagrams look as they did: dagre layout, the classic look, labels wrapped at 200 px. A diagram can ask
  for Mermaid 12's ELK layout or `neo` look in its front matter (`config: {layout: elk}`). Mind maps are now drawn as
  trees; `layout: cose-bilkent` in a mind map's front matter brings back the radial layout.
- Home, "Show in another document", `@` mentions of documents, Needs review and the `list_documents` tool read only
  the documents they show (`GET documents?limit=`, 1 to 200; the picker searches titles on the server), not the whole
  workspace's list.

### Live sections

- Any part of a document can be made live, with sources and a one-line instruction, in three modes: Keep current, Add
  new items and Watch.
- Every AI change is a tracked suggestion with word-level changes and the source excerpts behind it; a section can opt
  in to applying changes automatically, with guardrails (a person's edit, large deletions).
- A section runs only when its inputs changed: unchanged inputs finish without a model call.
- Optional retrieval over long sources (`config.retrieval.enabled`, PostgreSQL with pgvector): a run reads the most
  relevant passages instead of the whole source.
- Templates: a document from the gallery with its live sections and the sources they read. The sources a template
  makes are named after the document when the project already has one of that name, Release notes reads its releases
  from the commits' repository unless told otherwise, a new inbox's address is shown as soon as the document exists,
  and signing in to Google (or any account) from a template's form comes back to that form, filled in.
- Your own templates: "Save as template…" keeps a document's accepted text, brief, images and live sections as a
  template of the workspace, its sources becoming inputs filled in with their settings (never their secrets); the
  gallery shows them under "Made in this workspace", and their maker, Owners and Admins rename or delete them.
- The editor's Sources tab: every source the document's live sections read, with its health, last check, last change
  and next check, the sections reading it, and Check now; what needs attention comes first.
- Project channels: a project can post its live sections' events (changes waiting, updated, stale, failing) to Slack or
  another chat app's incoming webhook, or to a service of its own as signed JSON, from its Settings tab. Off unless
  `Channels:Enabled` (`config.channels.enabled`, `CHANNELS_ENABLED`) is set.

### Sources and connectors

- Connectors for Google Drive and Docs (with Import from Google Docs), Notion, Slack, Jira, Linear and inbound email,
  next to web pages, GitHub, RSS and Atom, APIs, uploaded files and notes.
- Connected accounts per project, signed in with OAuth or with a pasted token, stored encrypted.
- The GitHub App, with its webhook and installation tokens, limited to the repositories the person can see, and minted
  for each repository's ID, so a renamed repository and a new one under its old name never trade places.
- Source hooks: a check at once when a source changes (a webhook per source, the GitHub App, Slack's events, mail
  arriving), with a per-address rate limit for each kind of hook route. A Slack message edited or deleted shows at once
  too: the check its event brings reads the whole channel.
- A web page whose only change is a relative time ("19 days ago") or emphasis counts as unchanged, so it no longer
  marks its sections stale or spends a model run.
- Every outbound request goes through one guard (public addresses only, size and time caps, redirects checked); PDF
  text extraction measures each page before reading it and has stream and font budgets.
- A source's diff that would take too long (many edits in a long text, or lines moved around) is summarized as
  `content replaced (N lines)` before it is computed, instead of after two seconds while the work went on.
- The Sources page loads every project's sources in one request (`GET /api/workspaces/{slug}/sources`) instead of one
  per project, says when they couldn't be loaded, and clears the last workspace's while the next one's load.
- Source responses leave out an uploaded document's text, which every project and Sources list carried (up to a few
  megabytes per upload); an upload's settings never change on update, so a client sending back what it got loses
  nothing.

### Agents and the assistant

- An MCP server (`/mcp`) and agent tokens, so agents such as Claude Code or Codex can read, comment and suggest edits
  as the person who connected them; optional sign-in with the identity provider (OAuth).
- The assistant in the editor: answers questions about a document with citations, rewrites a selection, drafts
  documents and proposes live sections, always as suggestions. Its model calls are metered on `ai_tokens`, with a
  daily cap per workspace. A request still running when the page reloads is followed again (its steps and Stop).
- **Check** in the Assistant tab: the assistant checks the document against its project's sources, lists what they
  contradict or show out of date with citations for both sides, and proposes the corrections as one suggestion.
- **Ask your workspace**: a question answered from the workspace's documents (or one project's) that the person can
  open, citing each block it used; a citation opens the document at that block. Follow-up questions continue the
  conversation, and recent questions can be opened again. Reached from the command palette and the search page;
  members only (not Viewers), metered and limited as the assistant is. Finding the passages takes no model call (the
  full-text search, and with retrieval on its embeddings). The MCP tool `find_passages` gives agents the same passages.
  `Answers:*` settings (`config.answers`, `ANSWERS_ENABLED`); an answers eval in CI.

### Accounts

- **Deleted accounts are erased.** With `Usage:Meter=http`, the worker reads the control plane's account-deletion
  feed every minute and erases each deleted person: their Personal workspace's documents (for good), projects,
  sources, templates and workspace files, then the workspace itself, and everywhere their tokens, conversations,
  notifications (and those they or their agents caused in others' inboxes), memberships, connector credentials (their
  OAuth grants revoked at the provider) and user. The person is refused at once, before anything is erased: a token
  issued before the deletion gets 403 `account-deleted`. Teams keep their content, shown as by a former member,
  suggestions too, and the Usage page lists their usage under "Former member"
  ([workspaces](docs/workspaces.md#deleted-accounts-and-teams)).

- The worker validates each deletion page before saving events. Repeated accounts advance the cursor without
  restarting completed erasures. The `AccountSubjectLength` migration accepts subjects up to 255 characters.
- **Workspace activity log** (Owners and Admins, `/w/:slug/activity`): who shared, linked or published documents,
  connected or disconnected accounts, made or revoked agent tokens, exported, and invited, removed or changed members,
  newest first and filtered by kind, kept for a year. A new table, `workspace_activity`; the worker prunes it, and an
  erased account's entries forget the person ([CONTRACTS C50](docs/CONTRACTS.md#c50-workspace-activity-log)).
- **Deleted Teams are hidden, then erased.** With `Usage:Meter=http`, the worker asks the control plane's workspace
  state API every five minutes about each linked Team; one it answers `deleted: true` is deleted here at once (its
  documents, public pages, links, agent tokens and source checks stop, its people's collab connections end), then
  its content is erased, waiting for a running export, import or source check to end so nothing writes into it
  after. An unknown ID, a refusal (403 until the service client has `workspaces:read`) or an
  unreachable control plane deletes nothing. A token issued before the deletion no longer restores the Team
  ([workspaces](docs/workspaces.md#deleted-accounts-and-teams)).
- **Only access tokens open the API.** A token whose `typ` claim is anything but `Bearer` (Keycloak's ID, refresh
  and logout tokens) is refused on `/api` and `/mcp`, so the web app's ID token no longer works as a bearer; with
  `Auth:Oidc:UseIdToken` the API takes ID tokens as before. With a provider that sends no `typ`, set an API audience
  of its own ([self-hosting](docs/self-hosting.md)).

### Operations

- A worker counts a job attempt when it claims the job. Recovering that job after an interruption no longer
  counts it twice, and a late result cannot replace the next attempt's result. When someone takes over a queued
  live section update, the usage reservation follows the new requester.
- Daily and weekly runs advance skipped local times by the clock change, including in time zones such as
  Europe/Dublin. Repeated times use the first occurrence.
- Traces and metrics over OpenTelemetry (`Telemetry:*`, chart `config.telemetry`), off until an OTLP endpoint is set:
  requests by route (never the raw path), outgoing calls, database commands, the runtime, and Arxtic's own job,
  model call, token and source check metrics, and the job queue (due, scheduled and running jobs, and the oldest due
  job's wait) ([configuration.md](docs/configuration.md#telemetry)). The collab
  service exports metrics too (`arxtic-collab`: open documents and connections, stores, documents not stored yet,
  heap, refused connections by reason), with the same endpoint.
- The chart's API, worker and migration Job log JSON lines by default (`config.logFormat`: `json` or `simple`).
- The chart can autoscale the API, the worker and the web app (`<component>.autoscaling`: a HorizontalPodAutoscaler on
  CPU, memory or your own metrics, such as the job queue's oldest wait for the worker); off by default. The collab
  service stays at one replica.
- New settings, all with defaults that keep startup working: `Files:*`, `Public:*`, `Email:*`, `Sources:Outbound:*`,
  `Sources:Hooks:*`, the connectors' OAuth clients, `Sources:InboundEmail:*`, `GitHub:App:*`, `Embeds:PollSeconds`,
  `Retrieval:*`, `Mcp:*`, `Assistant:*`, `Answers:*`, `Channels:*`, `Archives:*` and the collab service's `Collab__*` tuning
  ([configuration.md](docs/configuration.md)). The frontend image takes `NGINX_ARCHIVE_MAX_BODY_SIZE` (101m) for zip
  imports; an Ingress's body limit must allow them too.
- Old document versions can be pruned: `Documents:VersionRetentionDays` and `Documents:VersionsKeptPerDocument` (named
  versions and each document's latest are kept). Off by default.
- A workspace's files can be capped with the `storage_mb` limit ([workspaces.md](docs/workspaces.md#arxtics-keys)).
- PDFs are read in a child process with a hard heap limit and a kill timeout (`Sources:Pdf:*`), so a crafted PDF
  can't exhaust the server's memory. The backend's and the worker's memory limits must hold `Sources:Pdf:MaxMemoryBytes`
  (512 MiB by default) on top of their own use, and the chart refuses memory limits below it times
  `MaxConcurrentExtractions` plus 256 MiB; `Sources:Pdf:Isolation=None` reads them in the server as before.
- The collab service's database pool can be sized apart from the API's and the worker's: `collab.maxPoolSize` in the
  chart, `COLLAB_DATABASE_MAX_POOL_SIZE` in compose. Left empty, collab takes `externalDatabase.maxPoolSize`, else 10.
- The chart adds the collab Deployment (one replica, `Recreate`) and its two Services (`<fullname>-collab` for
  `/collab`, `<fullname>-collab-internal` for the internal API, never routed), with its NetworkPolicy.
- An AI patch eval (`eval/`) with a stub, an oracle and recorded real-model answers.
- Images are built for `linux/amd64` only (0.2.0 also had `linux/arm64`), without SBOM or provenance attestations,
  and a release has no GitHub Release: this file holds the release notes.

### Known issues

Open questions and known gaps are listed in [FOLLOW-UPS.md](docs/FOLLOW-UPS.md). The connectors were built against
fixtures and a stub service; check each against the real provider before relying on it
([connectors.md](docs/connectors.md#checking-against-the-real-providers)).

## 0.2.0 (2026-11-01)

Removed billing (its tables are dropped), the `firebase` sign-in mode and the landing and about pages: a hosted
deployment keeps those outside the app and reaches it through configuration. Added workspaces (Personal and Team,
teams kept with their members) with the roles Owner, Admin, Member and Viewer, workspaces from an access token's claim
(token mode), entitlements and a usage meter that can report to a control plane.

## 0.1.0 (2026-10-29)

The first open-source release: artifacts generated from sources by an AI model, with the backend and frontend images
and the Helm chart.
