---
title: "Live sections"
description: "Sources, live sections, values used in many documents, and how to review what a section suggests."
---

A **live section** is a part of a document that Arxtic keeps current from its inputs: sources, or other live sections.
[Getting started](getting-started.md#4-make-a-section-live) makes a first one in a few minutes.

- **To be told, not edited,** choose **Watch**. It works without AI. [The three modes](#modes) compares it with
  **Keep current** and **Add new items**.
- **A section doesn't change?** [What makes a section run](#what-makes-a-section-run) and [its states](#states) say why.
- **Before you accept a suggestion,** read [what its citations and flags mean](#suggestions-and-citations).

- [Sources](#sources)
- [Live sections](#live-sections)
- [Embedded sections](#embedded-sections)
- [Live values](#live-values)
- [Suggestions and citations](#suggestions-and-citations)
- [Without AI](#without-ai)

## Sources

A source is something Arxtic reads. Each belongs to a project, which reads an address only once, and the workspace's
**Sources** page lists them all with their health, last change and check interval.

| Source | Reads |
|---|---|
| Web page | A page's main text, as Markdown, without running JavaScript; an optional CSS selector watches only part of the page. A page that asks people to sign in, or shows nothing without JavaScript, is refused with that reason. A link to a Google Doc or Sheet that anyone can open reads the file, or the range the link names |
| GitHub | A repository's files, file tree, commits or releases (public, with a fine-grained token, or through the project's GitHub App) |
| Google Drive | A Google Doc (as Markdown), a Sheet (as a table), a Slides deck, a text file or a PDF, each chosen in Google's own file picker |
| Notion | A page (as Markdown), or a database's rows |
| Confluence | A page (as Markdown), and the pages below it |
| Slack | A channel's recent messages |
| Jira | Issues matching a JQL query |
| Linear | Issues matching a team, states, labels, a project or an assignee |
| Email | Mail sent to the source's own address: newsletters, alerts, forwarded messages |
| RSS | An RSS or Atom feed, or a public Zendesk help center's articles; each entry is an item |
| API | An HTTP endpoint, with headers for authentication |
| Uploaded document | A PDF, CSV or text file (up to 10 MB), read once |
| Note | Text typed into Arxtic |

Feed entries, GitHub releases, a Notion database's rows, the pages below a Confluence page, Slack messages, Jira and
Linear issues and email messages are **items**: what Add new items sections add an entry for. A connector the server hasn't set up
shows as "Not set up on this server".

Every source has a **check interval**: `Manual`, every 15 minutes, hourly, every 6 hours, daily (the default) or
weekly. An operator can set a floor for the whole server, and a plan can raise it. Only sources that an active live
section reads, or in a project with [weekly checks](writing.md#documents) on, are checked. A check fetches the source once, however many sections read it, using the cheapest change
signal the source offers (an HTTP `ETag`, a commit SHA, a Drive file's version, the newest Slack message, feed entry
IDs, or a hash of the normalized text), so a page that only changed its formatting isn't a change. When the content
did change, the check stores a **snapshot** with a diff from the previous one. A failed check keeps the last good
content, marks the source **Can't be read** with the reason, and is tried again after an hour, then after twice as
long each time, up to the source's own interval. A provider's rate limit only postpones a check. **Check now** on a source asks
for a check at once.

**Connected accounts.** Google Drive, Notion, Confluence, Slack, Jira and Linear sources read through an account the project
connects on its Sources tab (**Connect an account**): a pasted token, or the provider's sign-in where the server has it
set up. GitHub sources can read through the project's GitHub App installation. Everyone who can edit the project can
add sources from its accounts, so a dedicated account is best; each shows who connected it, and only that person, an
Owner or an Admin can disconnect it. An account the provider refuses shows **Reconnect**, and its sources' checks fail
until someone connects it again. Tokens are stored encrypted and never shown again. For Google Drive people choose each
file in Google's own picker, and Arxtic can open no other.

**Hooks.** When the server has them on, a source can have a **hook**: a URL and a secret, on the source's **Hook** tab,
that a repository's webhook, a Jira or Linear webhook, a CI job or a script posts to when the source changes, so Arxtic
checks it at once instead of at its next interval. The GitHub App's webhook and the Slack app's events do the same
without a hook per source, and an Email source's address is its own hook. A hook never runs anything itself and never
calls the AI model: it asks for a check, which marks the live sections reading the source as any check does. Every
refusal looks the same, so a hook's URL reveals nothing.

What each connector reads, its settings, change signal and limits, and how hooks are set up, are in
[connectors.md](connectors.md); the safeguards on outbound requests (no private or metadata addresses, size and time
limits) and how secrets are protected are in [configuration.md](configuration.md#sources).

### Retrieval

A source longer than a run's budget for it (`LiveSections:SourceTokenBudget`, 6,000 tokens) is cut to excerpts that
the model picks. With **retrieval** on (an operator's choice, off by default, with an embedding model), Arxtic cuts
long sources into chunks, embeds them after each change, and gives a run the passages most relevant to the section's
title, instruction and current text instead, verbatim and in source order; the assistant's `read_source` does the same
for its question. Citations still verify against the whole text, and when retrieval can't answer (not embedded yet, the
model failing, no usage left) runs use excerpts as before.

Retrieval also lets search and Ask find documents by what they mean, in workspaces whose plan includes AI. For that the
title and text of every document go to the embedding model shortly after they change, and so does what people search
for, even when nobody uses another AI feature. Comments, waiting changes, attached files and earlier versions don't. The
numbers that come back are kept until the document is deleted for good.

All of it counts toward the workspace's usage, at the embedding model's price, which is a small part of what a writing model
costs. When a workspace has no usage left, search finds documents by their words only.

## Live sections

A live section is a part of a document, with a thin header showing that it's live, its title, its mode, its state,
when it last changed, how many inputs it reads and when its sources were last checked. Readers and guests see that too,
but not which sources. When you come back to a document, **Changed since your last visit** marks the sections that did;
only your browser remembers the visit. People who can edit see **Update now** and the settings there.

### Making a section live

- Select some text or a heading and choose **Keep this current** in the selection menu, or type `/live` to start a
  new section at the caret (**Live section** in the toolbar and first in the `/` menu does the same). Check the preview
  before continuing. Selecting even one word includes the entire paragraph, list or other block. Pick the sources, or
  paste a page's address: the form shows how the page starts once it is read. For **Keep current**, write one sentence
  on what the section should say. The mode, the rhythm and how changes arrive are under **More options**. **Ask first**
  leaves changes for review. To enable **Apply automatically**,
  confirm that Arxtic may update the entire section without asking first.
  With two or more sources, pick the one that counts when they disagree.
  [Getting started](getting-started.md#4-make-a-section-live) shows how to try **Watch** without AI.
- Templates create documents that already have live sections.

A live section can't contain another one. Copying and pasting a live section pastes its content as ordinary
content, so a section never appears twice. Deleting the whole section from the document detaches it (it stops
running); undo brings it back. **Stop keeping current** in the settings turns it back into ordinary text,
keeping what it says.

### Settings

| Setting | Values |
|---|---|
| **Title** | Shown in the header; taken from the first heading it wraps when left empty. A template's sections start with their title as a heading |
| **Instruction** | What the section should say, in one or two sentences (up to 2,000 characters) |
| **Inputs** | Up to 20 sources and upstream sections. A section can't read itself, directly or through other sections. With two or more sources, **When they disagree, this one counts** says which the section follows |
| **Mode** | Keep current, Add new items or Watch |
| **Changes** | Ask first (the default) or Apply automatically. Watch sections never edit, so they have none |
| **Rhythm** | On change, Daily at a time, or Weekly on a day at a time, in an IANA time zone |
| **Model** | Which AI model writes it, when the server offers more than one. A change applies from the next run |
| **New items go** | Add new items only: **At the top** (the default) or **At the bottom** |

A section can also be **paused**: it then doesn't run on its own, though Update now still works.

### Modes

- **Keep current.** The section stays true to its inputs. When they change, the model gets the section's blocks, the
  document's title, brief and outline, the instruction, and each input's current text and what changed in it, and
  answers with a **block patch**: replace, insert or delete whole blocks of the section, each edit citing what
  supports it. Blocks it doesn't touch stay exactly as they are. The model may also find that nothing needs to change.
- **Add new items.** New entries in the inputs (feed items, GitHub releases) are found by their ID, without a model,
  and added to the section; old entries are kept. Without an instruction each entry is written in a built-in format,
  a list item `[title](url), date`, with no model call at all. With an instruction the model writes the entries, and
  is told exactly which ones to add and where. A run writes at most 25 entries, newest first; the rest wait for the
  next run. A new section's first fill writes the newest 10 entries its sources list and passes over the older ones.
  Entries go below the section's title heading: its first block, when that is a heading whose text equals the
  section's title (ignoring case and extra spaces), as a template's headings do. Known limit: rename the section so
  the two no longer match, and the heading counts as ordinary content.
- **Watch.** Arxtic never edits the section and never calls a model for it on its own. When its inputs change, the
  section is marked **Stale** with the reason ("Pricing changed since this section was last brought up to date"), and the people
  responsible are notified. When AI is available, **Suggest an update** on a Watch section runs one Keep current
  pass, always as a suggestion, so someone can still ask for help rewriting what they wrote.

A new section with inputs runs once straight away: its **first fill**. A section created empty holds a placeholder
paragraph: an empty one when it is started with `/live`, or "_Arxtic fills this in._" in templates and sections the
API places. A Keep current or Add new items first fill replaces the placeholder with content from its inputs. While a
section holds only its placeholder, a run may only replace it or add below the title heading; the title heading itself
is never changed, and nothing goes above it. A new Watch section's first run only notes what its inputs say
now.

### Changes: Ask first or Apply automatically

- **Ask first** (the default): every change a run proposes is a suggestion that waits for a person.
- **Apply automatically:** a run's changes go straight into the document, between a version before and a version
  after, so they can always be compared and undone by restoring. Some edits still wait as suggestions:
  - an edit flagged by the checks (a citation that isn't found in the source, an edit with no citation, a figure or a
    link the sources don't show, characters that don't show, or sources that disagree; see
    [Suggestions and citations](#suggestions-and-citations));
  - every edit of a run that would delete more than 40% of the section's text (`LiveSections:AutoDeleteThreshold`),
    each marked "It removes much of the section."
    Only text a reader is sure to see counts as kept: words left in a link's address or title, a comment, a code block
    or a diagram's source, or struck through, count as deleted. The collab service checks it again on the document
    itself as it applies the change, and when it finds more removed, nothing goes in and the run's changes wait as one
    suggestion instead;
  - every edit of a run that would take what changes applied directly have removed since a person last reviewed the
    section past the same 40% (the **deletion ledger**): three runs that each remove 30% can't empty a section, since
    the second already waits as a suggestion, marked as a cumulative deletion. Accepting or rejecting one of the
    section's suggestions, or changing its settings, counts as a review and starts the count again. Known limits of
    both checks, which count words, not meaning: a change that rearranges the section's own words, or keeps enough
    of them around new text, isn't counted as removing them; text moved into a collapsed details block counts as kept
    (it is one click away); and a section with no words of letters or digits (only emoji, symbols or images) has
    nothing to count, though the first check still counts a diagram's source and an image's alt text;
  - an edit to a block that a person changed while the run was working: it becomes a suggestion against the block as
    it is now, so nobody's typing is overwritten.

### What makes a section run

- **A source changed.** The worker checks sources at their interval. When a check finds new content, every section
  reading that source is marked "inputs changed".
- **An upstream section changed.** When a section's content changes through an accepted suggestion or a change
  applied automatically, the sections that read it are marked too, up to 16 sections down the chain. Pending
  suggestions don't count until they're accepted.
- **Rhythm.** An On change section runs about two minutes after its inputs first change
  (`LiveSections:DebounceSeconds`), so a burst of changes makes one run. Daily and Weekly sections run at their next
  slot if their inputs changed since their last run. A time skipped by the clock change moves forward by the size
  of the gap (02:30 becomes 03:30 for a one-hour gap). When a time occurs twice, Arxtic uses the first occurrence.
- **Settings.** Changing a section's instruction, mode, add position or inputs runs it once more at its rhythm. A
  Watch section only notes its new inputs.
- **Update now**, on the section header, runs it at once, paused or not.

A run whose inputs are exactly what the last run read finishes without a model call. Only one run per section is
queued or running at a time; Update now during a run is recorded and runs right after it.

**People's suggestions come first.** A run never replaces a suggestion a person, the assistant or an agent made in
the section; it replaces only its own section's earlier pending suggestion. When every edit a run wants to make meets
text someone else is suggesting a change to, the run ends **Skipped** ("Waiting for 2 suggestions in this section to
be reviewed."), never failed, and keeps its change. Once those suggestions are accepted, rejected or withdrawn, the
section runs again at its rhythm.

### States

The header shows the section's state:

| State | Meaning |
|---|---|
| **Up to date** | Its sources were read, and what they say is in it |
| **N changes waiting** | Suggestions wait for review |
| **Kept as written** | Someone rejected the last change, or chose **Keep as it is**. It is suggested again only when that fact changes in the source |
| **Update due** | A source changed and the update hasn't run yet; the header says when it will. When people's own suggestions in the section have to be reviewed first, a banner says so |
| **Waiting on …** | A section it reads has a change that waits for review. Once that is decided, this one follows |
| **Stale** | A Watch section's inputs changed. A banner says which and offers **Suggest an update**, if AI is available, and **Keep as it is** |
| **Can't be checked** | Nobody can say whether it's current: a source was deleted or can't be read, or it reads none. A banner says which |
| **Not filled yet** | It still holds only its placeholder |
| **Updating…** | A run is going; Update now shows its steps (checking sources, writing the update, applying) |
| **Failing** | The last run failed for good (after its retries). A banner shows why and offers **Try again** |
| **Paused** | Someone paused it |
| **Detached** | Its content was deleted from the document; undo brings it back |

While AI is off on the server or the workspace's plan lacks it, a run that needs a model is skipped, never failed:
the section doesn't go Failing, nobody is notified, and its change waits until AI is available
([Without AI](#without-ai)).

### The Sources tab

The editor's **Sources** tab (members only) shows what the document's live sections read, one entry per source, with
those needing attention first: a source that can't be read or a section that is failing, then stale sections, then
changes waiting. Each entry has the source's kind and address, whether it could be read (and if not, why, and when it
last could), when it was last checked and last changed,
when it's checked next ("In 3 hours", "Only when asked" for a manual interval, "When edited" for notes and uploads),
its hook if it has one, and the sections reading it with their state; a section's name goes to it in the document. A
line over the list sums it up ("2 live sections read 3 sources. 1 stale."). People who can edit ask for a check with
**Check now**, as on the project's Sources tab. A source a section still names but the project no longer has is
marked as gone. Sections other sections read are listed after the sources.

## Embedded sections

A live section can be shown in other documents of the same workspace, read-only: one living answer ("Pricing",
"Open risks") kept current in one place and shown wherever it's needed.

- **Showing one.** In a document, **Embed a live section** in the slash menu (`/embed`) opens a picker of the
  workspace's live sections (by their title or their document's, with how many documents show each already); the
  embed goes after the current top-level block, or after the live section the caret is in. From the section itself,
  **Show in another document** on its header picks a document, which opens with the section added at its end.
- **What it shows.** The section as its own document's readers see it: accepted content only, never pending
  suggestions, comments or the section's settings. A thin header reads "Live · <title> · from <document>", with
  **Open** (to the source document) and, for people who can edit the host, **Copy here**. It's edited in its own
  document only; an accepted change there shows in every open document that embeds it within `Embeds:PollSeconds` (30
  seconds) while the embed is visible.
- **Everyone sees it through their own access.** A person who can't open the source document sees "You can't see this
  section." and nothing else: no title, no content. When the source document is in the trash, or the section was
  removed from it, members see "<document> is in the trash." or "This section was removed from <document>." Editors can
  remove the embed from any of these.
- **Copy here** replaces the embed with its current content as ordinary text, which then no longer follows the source.
- **Deleting a section** that other documents show names those documents in its confirmation.
- **Elsewhere.** A public page shows an embedded section only while the source document has a public page of its own
  ("This section isn't public." otherwise). Exports (Markdown, HTML, Word) and print show what the exporting person can
  see, or the placeholder. Searching the host document doesn't find the embedded words, a live section run in the host
  never sees them, and the host's version history keeps only the reference. An embed can't sit inside a live section,
  so embeds never chain.

## Live values

A price, a date or a count that is written in many documents can be kept in one place. When it changes, one approval
changes it everywhere.

- **Putting one in.** **Live value** in the slash menu (`/value`) lists what the workspace's live sections say, for each
  section that says one short text (at most 100 characters). The one you pick goes in at the caret, in a sentence or a table
  cell.
- **Making one.** **New live value** asks for a source and what to look for ("the monthly price of Starter"). Arxtic keeps
  the answer as a live section in the project's **Live values** document. Accept its first text there, and it shows where
  you put it. A value can come from any other live section too, if all it says is one short text.
- **When it changes.** The suggestion says how many other documents change with it. Once it's accepted, they do, within
  a minute or two, without another suggestion. The version history of each shows it.
- **Looking one up.** Click a value, or select it and press Enter, to see which document it comes from and when it last
  changed. **Turn into text** leaves the words and stops following the source.
- **It stays when its source goes.** A value whose live section was deleted, or now says more than one short text, keeps its
  last text. So does one in a document made from a template, until someone who can edit presses **Keep current**.
- **Who sees it.** Everyone who can read the document, guests and public pages included: a value is part of the text.
  A value from a restricted document can be used only in that document.
- **Not inside live sections.** There a value is ordinary text, because the section writes its own.

## Suggestions and citations

A suggestion shows inline: inserted words are marked as insertions and removed words struck through, so readers see
only what really changed (the server compares old and new text word by word; tables cell by cell; lists item by
item). Hovering over a changed block opens a card with:

- who suggested it and when ("Live section · Pricing" for a live section's run, a person's name for their own
  suggestion), and the one-line summary;
- a warning when the change was flagged, and why;
- each citation: the source's name (a link when it has a web address), the quoted excerpt, when the source was
  fetched, and whether the quote was found in it (**Verified** or **Not verified**). A source that says something else
  is listed too, marked **Says otherwise**;
- **Accept** and **Reject** for the block under the pointer.

The **Changes** tab lists every waiting suggestion, grouped by live section (people's suggestions outside sections
on their own), with the blocks each one changes (a click goes there), warnings, citations, and edits that couldn't be
applied because their text changed before the update reached it. From there people who can edit accept or reject a
whole suggestion or one block of it ("Accept this", "Reject this"), or **Accept all** of a section's suggestions at
once. A person sees **Withdraw** on their own suggestion. People at Comment level see pending suggestions but don't
resolve them; Viewers don't see them at all, but can **Ask for a review** on a section where some wait.

The **Review** page (in the sidebar, with the number that waits) lists the same for the whole workspace, for people who
can edit: each change with the words that go and come in, its sources and warnings. What was decided stays in its place
until the page is opened again. With a change in focus, the keys J and K go to the next and the one before, A accepts,
R rejects, U undoes and O opens the document.

**Undo** takes back an accept or a reject for a few minutes, as long as nobody changed that text since. After a reject
the person can say why with one tap (**It's wrong**, **Doesn't belong here**, **The source is wrong**, **Keep our
wording**); the section's next updates are told. A rejected change isn't suggested again while the source says the same.

A run's edits are checked before anything changes:

| Check | Result |
|---|---|
| The edit targets a block outside the section, has empty content, or isn't allowed for the mode (for example a deletion in Add new items) | Dropped |
| More edits than `LiveSections:MaxEditsPerRun` (40) | The extra edits are dropped |
| No citation | Flagged ("No source is cited for it.") |
| A quoted excerpt isn't found in the cited source after normalizing whitespace and quotes, or is shorter than 8 characters | Flagged ("A quote it cites wasn't found in the source.") |
| A number in the new text isn't in the old block or in a verified quote (a number keeps its sign, a comparator such as `>` right before it, and its currency; a quote from an entry of a feed or a release list also covers that entry's title and date), or is read with a symbol right before it that its support doesn't have there (`≳20`, `~20` or `› 20` isn't supported by `20`) | Flagged ("It has a figure the sources don't show.") |
| The new text has characters that don't show (zero-width spaces, joiners, soft hyphens, variation selectors, fillers) next to a digit, sign, comparator, separator or currency symbol, or a direction control anywhere. Joiners inside words and emoji are text | Flagged ("It has characters that don't show, which can change how it reads.") |
| A link in the new text (a diagram's included) isn't in the old block, in a verified quote, or in the cited source's text or address, as a whole address on the same host | Flagged ("It has a link the sources don't show.") |
| Another of the section's sources says something else about the same thing | Flagged ("The sources disagree on this. Check what the other one says."). The change follows the source the settings put first, unless another one announces that the fact has changed since |

Flagged edits are always suggestions, shown with their warning. Citations keep a copy of the quote, its link and the
fetch time, so "why does this say $15" is still answerable after the source has moved on.

Accept and Reject act only on the blocks a suggestion recorded when it was made. Suggestion marks someone adds
elsewhere with the same suggestion's ID aren't part of it: they're neither shown on its card nor accepted with it.

**Statuses.** A suggestion is **Pending** until people resolve every block of it, then **Accepted**, **Rejected** or
**Partially accepted** (a person's suggestion its author rejected shows as **Withdrawn**). A newer run of the same
section replaces its own older pending suggestion, which becomes **Superseded** (an Add new items run carries the
older suggestion's entries forward); nobody else's suggestion is ever superseded. A suggestion whose text people
deleted is **Orphaned**. People can type inside a pending suggestion; what they type in Editing mode is ordinary
text.

Accepting changes the document between a version before and a version after, and marks the sections that read this
one as changed. Rejecting removes the suggested text and keeps the original.

## Without AI

Arxtic works without an AI provider (`Ai:Provider=none`, the default), and in workspaces whose plan doesn't include
AI. It is then a collaborative editor with versions, search, sources and live sections that don't need a model:

- Live sections can still be created, with **Keep this current** on a selection or `/live`. **Watch** is the default,
  and **Keep current** can't be chosen.
- **Add new items** writes its entries in the built-in format, without a model; the instruction is turned off.
- Watch sections go stale and notify as usual.
- Actions that need a model (Update now on a Keep current section, Suggest an update) are hidden, and so are the
  Assistant tab, Draft with the assistant and Ask your workspace (its page says why).
- Keep current sections that already exist, such as those a template creates, keep their text and wait. A run that
  needs a model, a template's first fill included, ends **Skipped** ("AI is off on this server." or "AI isn't
  included in this workspace's plan."): it is never failed, the section never shows Failing, and nobody is notified.
  Its change is kept, so the section runs once AI is available (a plan with AI, or AI turned on).
