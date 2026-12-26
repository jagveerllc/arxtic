---
title: "Write together"
description: "Documents, the editor, versions, suggestions, comments, notifications, files in and out, and templates."
---

Everything about a document but its live sections. For a first one, follow [Getting started](getting-started.md).

- **Lost some text?** [Versions](#versions) keeps the document's history, and any version can be restored.
- **Want a second pair of eyes first?** Write in [Suggesting mode](#suggesting-mode), and someone accepts your changes.
- **Too many messages, or too few?** [Notifications](#notifications) says what reaches you and where to change it.

- [Documents](#documents)
- [The editor](#the-editor)
- [Versions](#versions)
- [Suggesting mode](#suggesting-mode)
- [Comments](#comments)
- [Notifications](#notifications)
- [Word files, printing and PDF](#word-files-printing-and-pdf)
- [Zip export and import](#zip-export-and-import)
- [Templates](#templates)

## Documents

- **Creating.** A new document is blank (**New document** on a project page opens an "Untitled" one in the editor;
  on the home page it first asks for the project and title), imported from a Markdown or Word file, or made from a
  [template](#templates). Each belongs to one project; a document can be moved to another project.
- **The first one.** Until a workspace has a document of its own, home asks "What should stay up to date?". A link to a
  web page, a feed or a GitHub repository makes a project ("Getting started", unless there is one) and a document whose
  live section is written from it. **Show me a sample** makes a document whose source, a note, already says something
  else, so the first suggested change arrives within a minute. Home asks only when AI is available.
- **Title and brief.** The title (up to 200 characters) and the optional brief (up to 2,000) sit above the text and
  are edited in place.
- **Trash.** Deleting a document moves it to the trash, where it is read-only for everyone: its live sections don't
  run and nobody can edit it. It can be restored for 30 days. After that, or when someone deletes it for good
  from the trash, it goes with its history, live sections, suggestions and files.
- **Import and export.** Markdown files import as a new document, or into an open one at the caret (an empty
  document is replaced); Word files (`.docx`) import as a new document ([below](#word-files-printing-and-pdf)). The
  API also imports HTML. Markdown and HTML imports are at most 2 MiB, Word files 10 MiB by default. A document
  exports as Markdown, as an HTML page or as a Word file, and prints or saves as PDF from the browser. Exports are the
  accepted text, without pending suggestions or comments. Live sections survive a Markdown round trip through Arxtic
  as `<!-- live:… -->` markers, which other tools ignore. A whole project, or workspace, exports as a zip, and a zip
  of Markdown files imports into a project ([below](#zip-export-and-import)).
- **Duplicate.** **Duplicate…** (the editor's More menu, or a document's row on its project page; Members and above)
  makes a copy in the same project or another one of the workspace, titled "Copy of …" unless named. The copy has the
  accepted text (pending suggestions left out), the brief and the images, which are copied and count against the
  workspace's storage. Its live sections come along with the same settings and inputs, but they ask first: a section
  that applied changes directly switches to **Ask first** in the copy, and one that had changes waiting is marked as
  behind, so it runs again before it suggests anything. Entries an Add new items section had queued are copied as they
  were. Comments, versions, sharing, the link and the public page stay with the original, and people mentioned in it
  aren't told again. A document in the trash is restored before it can be copied; ten copies a minute per person.
- **Starred and recent.** Workspace members, including Viewers, can star a document using the star in the editor's
  top bar or on its row. A star is personal. Starred documents appear newest star first on Home and in the sidebar (the
  first eight; the rest are on home), up to 200 per person and workspace. Opening a document puts it first in the
  person's recent documents, which home shows as **Opened by you** next to **Edited by anyone** (the documents
  anyone edited last); each person keeps their latest 100. Documents in the trash leave both lists, and a star comes
  back when the document is restored.
- **Reviews.** Live sections keep parts of a document current; a review keeps a person answering for the rest. An
  Owner or Admin gives a document an **owner** (a member who can edit it) and, if it shouldn't use its project's
  default, its own **review interval** (7 days to a year in the web app, 1 to 730 days through the API). A project's
  default is on its Settings tab; without one it is 90 days. Anyone who can edit the document can **Verify** it: they
  checked it and it's right, optionally with a note. The line under the title says where it stands: **Verified**
  (and by whom, when), **Review due** once the interval has passed since the last verification, or **Review overdue**
  a week after that; a document with an owner that was never verified is due from the day the owner was set.
  **Edited since** shows when people (not live sections) changed the text after it was verified. Its owner gets a
  **Due for review** notification when the review falls due and again when it is overdue, and home lists the documents they own that are due under **Needs review**. A project's document list
  has a **Due for review** filter while any are due, and every row shows its review state. Clicking the line opens the
  review: its state, Verify, the owner and interval, and the history of verifications. Guests see the line only; a
  [public page](sharing.md#public-pages) says when it was last verified, without a name. Reviews stay with the original when a
  document is duplicated.
- **Weekly checks.** An Owner or Admin can turn on **Check documents against their sources every week** on a project's
  Settings tab. AI then reads each document that changed, or whose sources changed, next to the project's sources, and
  suggests corrections where they disagree, as the assistant does when you ask it to check a document. They wait like
  any other change, by **Weekly check**, and the document's owner is told. A correction someone rejected isn't made
  again while the source says the same, and live sections are left to keep themselves current. A workspace's documents
  are checked one after another, at most one an hour, and the review says when a document was last checked. Each check
  uses the workspace's AI usage, so this is off until someone turns it on.
- **Weekly reports.** **Weekly report…** in the editor's More menu picks a day, a time and the members who get it. Every
  week at that time a dated copy of the document, "Report of 21 December 2026", goes into its [history](#versions), and
  its readers get a notification and an email that says under which headings it changed since the last report, with the
  updates that went in. The link opens the report beside the one before it. The project's
  [channel](#notifications) can get it too. Reports use no AI, stay as long as the document does, and go on until
  someone who can edit stops them. Someone who can't open the document any more gets none.
- **Search.** The search page finds documents by their title and text, title matches first. Every word must match, and
  the last one also matches as a prefix, so results appear while you type. When nothing matches, a word that is in no
  document is taken for the one spelled most like it, and the page says so. Below the box, a search can be narrowed to a
  project, to the person who edited last, to the past week, month or year, and to documents with changes to review.
  With [retrieval](live-sections.md#retrieval) on, up to five **Related documents** follow, which say something similar in other words.
  Documents in the trash are left out, and a search returns at most 50 documents. Text that looks like an HTML or XML
  tag (`<section>` written in a sentence) is searchable as its words. When the workspace can [ask](ARXTIC.md#ask-your-workspace),
  the search page offers to ask the same words as a question.
- **Search and commands.** **Ctrl+K** (**⌘K** on a Mac), or the search button in a phone's top bar, opens the command
  palette from any page of a workspace. Empty, it lists the documents the person opened last (else their starred
  ones), the actions (New document, Import a document and New project for people who can edit, Toggle sidebar,
  Keyboard shortcuts) and the workspace's pages. Typing filters all of that, ignoring accents and case,
  and from the second character finds documents by title and, under **Mentioned in**, by their text, with projects and
  the person's other workspaces; **Search documents for "…"** opens the search page, and **Ask your workspace** asks
  the text as a question (offered first when it reads like one). Arrow keys move, Enter opens and Escape closes. Inside
  a document's text Ctrl+K stays the editor's link shortcut. **?** (outside a text field, or in the empty palette) lists
  every keyboard shortcut, with the Mac's keys on a Mac.

## The editor

Documents are edited together in real time. Everyone with the document open sees the others' changes as they type,
their avatars and named, coloured carets.

Changes save automatically. Press Enter or move out of the title to save it, or Escape to cancel. Move out of
the brief to save that field. You can keep typing while a previous save finishes. Wait for **Saved** before
closing the tab.

- **Offline · changes kept on this device** means the edits wait in this browser. They sync when the editor reconnects.
  If you close the tab first, they are added when you open the document in this browser again, within seven days.
  Signing out removes them. When somebody moved, replaced or removed the paragraph you were writing in meanwhile, your
  words have no place to go: the editor shows that paragraph as you had it, to copy, until you discard it.
- **Offline · changes not synced** means the browser couldn't keep them: its storage is full or turned off. Keep the tab
  open while the editor reconnects.
- **Unsaved changes** can also mean that a title or brief still needs saving, or that a whiteboard or a diagram's source
  is still open. When somebody else changed the title or brief since you started, both versions show and you choose
  one. When you navigate away, the editor tries
  to finish saving. If **Leave this document?** appears, choose **Stay** to keep the draft. **Leave anyway** can
  discard unconfirmed edits.
- **View only** or **Access removed** can appear when permissions change. Editing stops when the session loses edit
  access. A change of access does not confirm a save.

What a document can hold:

- **Text:** paragraphs, headings (three levels), bold, italic, underline, strikethrough, inline code, links and
  highlight, plus @mentions of members and documents, and emoji.
- **Blocks:** bulleted, numbered and check lists, quotes, dividers, code blocks with syntax highlighting, callouts
  (info, warning, success, danger), collapsible sections, tables, images, Mermaid diagrams and whiteboards.
- **Images** are uploaded with the toolbar button, by pasting or by dropping a file: PNG, JPEG, GIF or WebP, up to
  the server's upload limit (10 MiB by default). They are stored by Arxtic and served only to people who can open
  the document, through addresses signed for 15 minutes (renewed while the document is open). A plan can limit how much a
  workspace stores. Deleting documents for good, in the trash, makes room again, and so does the trash by itself after 30 days.
- **Diagrams** are Mermaid (12) source, rendered in place; editors switch between the source and the diagram. When
  somebody else changed the diagram meanwhile, Apply shows their source first and replaces it the next time. Mermaid
  renders in its strict security mode, in the page's theme (light or dark), with the dagre layout and the classic look; a diagram's front
  matter can choose another layout (`elk`, `cose-bilkent`) or look (`neo`).
- **Whiteboards** (`/whiteboard`) are drawings in the document: pen strokes, lines and arrows, rectangles, ellipses and
  diamonds (outlined or filled), text and sticky notes, in eight colours and three sizes. **Edit whiteboard** (or a
  double click) opens the board in a large dialog with its tools: select and move, the drawing tools, an eraser,
  Undo and Redo, and Taller or Shorter for the board. The keyboard works too: each tool has a letter (V, P, L, A, R, O,
  D, T, N, E), arrow keys move the selected item, Delete removes it, and Enter adds text or a note. Done (or Escape)
  puts the board back in the document as one change, which in suggesting mode is one suggestion; Cancel drops it.
  What others change on the same board meanwhile shows up in the dialog and is kept. When two people finish at the
  same moment, or one of them was offline, everything both drew is kept, and something that only one of them erased or
  moved can be back where it was. History draws a board as it was and as it is. A board's words are searchable
  and read by Ask, live sections and screen readers (the drawing is named by them); Markdown keeps a board as a
  ```` ```whiteboard ```` block, HTML and public pages draw it, and Word export writes its words.

Tools: a toolbar, a menu over selected text, a slash menu (`/`) for every block type, a drag handle to move blocks,
Markdown shortcuts as you type, find and replace, an outline (table of contents) with a word count, undo and redo,
and keyboard access to every menu. Pasting from other editors and web pages keeps the structure and drops
everything the document model doesn't allow. On a phone a document opens for reading, and **Edit** in the top bar is for
light editing; a new document is ready to write in.

The **More** menu at the end of the top bar is for the whole document: copy its link (it opens for people who already
have access), duplicate it, save it as a template, move it to another project, bring in a Markdown or Word file, download
it as Markdown, HTML or Word, print it, and move it to the trash.

The top bar shows who else has the document open (a **G** badge marks a guest, a grey ring someone who can only read),
the save status, **Share** ([Sharing](sharing.md#sharing)), and for people who can edit or suggest a mode switch (below). For people
who can't write, the save status reads **View only** (with a **Can comment** badge beside it at Comment level), and
**Access removed** when their access is taken away while the document is open. The **More** menu imports Markdown or a Word file (for people who can edit), downloads Markdown, HTML or Word, and has
**Print or save as PDF**.

The right-hand panel opens on **Changes** when something waits there. It has **Changes**, the suggestions waiting in
the document ([Suggestions and citations](live-sections.md#suggestions-and-citations)),
**Comments** ([below](#comments)), **History**, its versions ([below](#versions)), and when AI is available the
**Assistant** ([The assistant](ARXTIC.md#the-assistant)). **Sources** lists what the document's live sections read and how fresh it
is ([The Sources tab](live-sections.md#the-sources-tab)). People the document is
shared with who aren't members see only Changes and Comments.

### Editing, Suggesting and Viewing

People who can edit choose how they work on a document with the mode switch in the top bar. For people who can only
suggest, the editor opens in Suggesting, and there is no Editing:

- **Editing** (the default): changes go straight into the document.
- **Suggesting**: changes become the person's suggestion, for others to accept or reject
  ([Suggesting mode](#suggesting-mode)).
- **Viewing**: the document as it would read with every pending suggestion rejected, read-only. It's a way to read
  the accepted text without the marks; it changes nothing for anyone else, doesn't change the person's access, and
  isn't remembered (the editor opens in Editing).

## Versions

Arxtic records versions of a document on its own:

- after 5 minutes without edits, and at least every 30 minutes while people keep editing (operators can change both,
  `Collab:VersionIdleMinutes` and `Collab:VersionMaxIntervalMinutes`);
- before and after an AI change is applied directly or accepted, so "what did Arxtic change" is always one
  comparison;
- when a document is created or imported, and on restore;
- for a [weekly report](#documents), with its date as the name.

Anyone who can edit can also **name** the current state ("Name current version"). The History tab lists versions with
their reason, name and the people who edited in that window. **This version** shows what changed from the preceding
version (for a weekly report, from the report before it), including when a document started blank. **Compare with now**
compares it with the current document. Both views show added, removed and changed blocks, with word-level changes inside
them. **Restoring** a version writes its content as a new change (after saving
any unversioned edits as a version first), so history stays linear and the restore can itself be undone by
restoring again. Versions are kept for as long as the document exists, unless the operator limits that
([`Documents:VersionRetentionDays`](configuration.md#documents-and-the-collab-service)).

## Suggesting mode

In Suggesting mode, what a person changes becomes their suggestion, which people who can edit accept or reject like any
other ([Suggestions and citations](live-sections.md#suggestions-and-citations)).

- **Starting.** Choose **Suggesting** in the mode switch. Each person has one open suggestion per document, used for
  everything they suggest until someone resolves part of it; then their next change starts a new one.
- **What it records.**

  | Change | Becomes |
  |---|---|
  | Typed or pasted text | An insertion |
  | Deleting accepted text | A deletion: the text stays, struck through |
  | Deleting what you inserted in this suggestion | Really deleted |
  | A new block (Enter at the end of a block, pasted blocks) | An inserted block |
  | Deleting a whole block | A deleted block |
  | Splitting or joining a paragraph, a formatting change, a heading level, a task's checkbox, a callout's tone, a table's structure | The block is replaced: the old one is marked deleted and the new one inserted |

- **Refused, with a hint for a few seconds:** changing text inside someone else's pending suggestion ("Accept or
  reject it first"), adding, removing or moving a live section ("Switch to Editing to do that"; Keep this current and
  `/live` are hidden while suggesting), and splitting or reformatting a block the suggestion already deletes.
- **Undo** works on the suggestion's marks.
- **Reviewing.** The suggestion is listed in Changes as "Alice suggested changes to 3 blocks". People who can edit
  accept or reject it, whole or block by block. Its author sees "(you)" and **Withdraw**, which rejects it; it then
  shows as Withdrawn. The document's creator is notified that changes wait (unless they wrote them), and the author
  when someone else settles it.
- Several suggestions can hold parts of the same block; each is resolved on its own. A suggestion that never held
  anything is removed after a day.
- **People at Suggest** (Viewers, guests, and members on a restricted document) always work like this. They write text and
  change blocks as above, but can't add images, embedded sections or live sections, rename the document or change it any
  other way. The server checks every change they send: one that isn't their own suggestion is refused, and the editor
  stops and says so.

Live section runs leave people's suggestions alone ([What makes a section run](live-sections.md#what-makes-a-section-run)).

## Comments

Anyone at Comment level or above can comment: members who can edit, and Viewers and guests a share or the link raises
to Comment ([Sharing](sharing.md#sharing)). People with View access don't see comments at all.

- **Starting a thread.** Select text and choose **Comment** (in the selection menu for editors, in a small menu over
  the selection for people who can only comment), or press Mod+Alt+M. A selection with no text a comment can hold
  (only code, only a mention) gets a thread on the whole document instead, as does **New comment** in the Comments
  tab.
- **Unsent comments.** Move between panels or close Comments and reopen it to continue writing. Choose **Resume reply**
  or **Resume edit** on the original thread. Drafts stay in memory only while this document is open and you have
  comment access. Send or discard them before leaving.
- **Highlights.** Text with an open thread is highlighted; clicking it opens the thread. With the Comments tab open,
  moving the caret into a thread selects it. A thread follows its text while people edit around and inside it. Copying
  and pasting text doesn't copy its comments; dragging it within the document keeps them. When all of a thread's text
  is deleted, the thread stays, with its quote and "The text was deleted".
- **The Comments tab** lists **Open** and **Resolved** threads, newest activity first, each with its quote ("On the
  whole document" for a document-level one). People reply, resolve and reopen threads, and edit or delete their own
  comments (a deleted comment stays as "Comment deleted"). Replying to a resolved thread reopens it. A thread's author,
  the person it's assigned to, or anyone who can edit resolves it; anyone who can comment reopens it. Its author deletes a thread nobody else
  replied in; editors delete any. The tab refreshes every 20 seconds while it's open, and at once when a new thread's
  highlight arrives.
- **Writing.** Comments are plain text, at most 10,000 characters: web addresses become links, and nothing else is
  formatted. Type `@` to mention someone who can comment on the document (names only, never email addresses), at most
  20 per comment. Mentioning someone who can't comment tells nobody and leaves the text as it is. Mod+Enter sends.
- **Reactions.** Anyone who can comment reacts to a comment with one of six reactions (👍 ❤️ 😄 🎉 👀 ✅), each
  shown once with how many people added it; pressing it again takes yours back, and hovering it names who reacted.
  Reactions tell nobody.
- **Assigning a thread.** **Assign** on a thread picks someone who can comment on the document (or yourself); they're
  told in their inbox, the thread shows "Assigned to …", and they can
  resolve it. Assigning a resolved thread reopens it; **Unassign** takes the assignment off.
- **Links.** `?panel=comments&thread=<id>` on a document's address opens a thread; notifications use it.
- **Mentions in the document** (an `@` mention typed into the text, not a comment) tell the person once per document,
  when they can at least view it, a minute or two after the text is saved. A mention inside a pending suggestion
  tells nobody until it's accepted.

Comments never reach exports, the reader view, public pages or a printed page's margins (printed highlights are plain
text). Each person may post 30 comments a minute.

## Notifications

The **Notifications** page (`/notifications`, in the sidebar with how many came since it was last opened) lists what
needs each person, across all their workspaces and the documents shared with them, with the workspace each one comes
from. It can show only what is unread, only comments and mentions, or only changes and reviews:

| Kind | Sent when | To | Needs (at the time it's read) |
|---|---|---|---|
| Changes waiting | A live section has a suggestion to review (from its run or an agent), or a person, an agent or a weekly check suggested changes outside one. The assistant's suggestions don't notify: they answer your own request | The document's owner; without one, the section's and the document's creators; without those, the workspace's Owners and Admins (never the person who made the suggestion) | Edit |
| Section stale | A Watch section's inputs changed | The same people | Edit |
| Section failing | A section's run failed for good | The same people | Edit |
| Source can't be read | A source its live sections read can't be read any more. One per document | The same people | Edit |
| Mention | Someone mentioned the person in a comment, or in the document's text | The person mentioned | Comment (in a comment), View (in the text) |
| Reply | A reply in a thread | The thread's author and everyone who replied, except the new comment's author | Comment |
| New comment | Someone else started a thread | The document's creator | Comment |
| Assigned to you | Someone else assigned a comment thread to the person | The assignee | Comment |
| Shared with you | Someone shared the document with the person by name, or with a group they are in when it gives them something (not by link) | That person | View |
| Due for review | A document's review fell due, and again a week later when it's overdue ([Reviews](#documents)) | The document's owner | Edit |
| Review asked for | A member who can't accept changes asked for a review of those waiting in the document | The document's owner; without one, the same people as for Changes waiting | Edit |
| Suggestion reviewed | Someone else accepted, rejected or partly accepted the person's suggestion | Its author | View |
| Weekly report | A document's [weekly report](#documents) was made | The members it goes to | View |

Each person has at most one unread notification per section, thread, suggestion or document of a kind; a newer event
refreshes it, and nobody is told about their own action. A notification shows only while the person's access to its
document allows it. Opening one marks it read and goes to the document, at the section, thread
(`?panel=comments&thread=`) or suggestion (`?panel=changes&suggestion=`). Once somebody has dealt with a section or a
source, its notifications are read for everyone. **Mark all read** does it for the whole list.

**By email.** Accounts emails a person what they haven't seen after ten minutes, everything in one message, and the next
one a day later, or an hour later when they have looked at the page since. Changes waiting and stale sections come often,
so they aren't emailed (a weekly report comes in an email of its own): they are in the **summary**, every day or every week for those who ask for one. It lists the
changes that came and still wait for the person's review, and what went into the documents they starred or opened lately,
each with a link, and there is none without news. Emails quote what the page shows and nothing the person can't open.
Everyone chooses both in Accounts, for all apps at once: messages about them are on until they turn them off, summaries
are off until they turn them on.

**On a phone or computer.** Where the operator has turned it on (`Features:push`), the page has **Notify me on this device**.
That device then shows, also while the app is closed, the same kinds as the emails, each when it comes and at most 30 an
hour. They travel through the service of the browser's maker, encrypted. Signing out ends it on that device, and so do 30
days without opening the app there.

The workspace's home page shows everyone but Viewers **Needs review**: up to five documents with changes waiting or stale sections, or whose
review is due and the person owns them, and a link to the Review page, alongside recent documents, up to five documents
shared from other workspaces (first while there is nothing else) and the template gallery.

**Health**, next to Changes on the Review page, lists what keeps documents from staying current: sources that can't be
read, with the reason and the live sections that read them (**Check now**); live sections that fail, are stale, were never
filled in or have nothing to be checked against (**Try again**, **Suggest an update**, **Keep as it is**, **Fill it in**);
and documents whose review is overdue, or that have live sections and nobody who reviews them.

**Channels.** A project can also post its live sections' events and weekly reports to a chat in Slack or Teams, or to a server of the
team's own. Editors connect it on the project's Settings tab, choose what it hears (changes waiting, sections updated
directly, stale sections, failed updates, weekly reports), send a test, and see the last post that went through and why the last one
failed. Posts carry titles, a link back into Arxtic and the run's one-line summary, never a document's content.

A server of the team's own gets this as JSON, signed as [Standard Webhooks](https://www.standardwebhooks.com) describes
with the secret the Settings tab shows. A post that fails is tried again for about seventeen hours, so the same
`webhook-id` can come twice. Titles and `detail` come from documents, sources and the model: treat them as untrusted text.

```json
{
  "type": "changes-waiting",
  "timestamp": "2026-12-10T09:30:00Z",
  "data": {
    "text": "Changes waiting for review in Pricing",
    "url": "https://arxtic.example.org/w/acme/d/…?panel=changes&suggestion=…",
    "place": "Pricing page · Website",
    "detail": "Starter rose to $19.",
    "item": { "workspace": "acme", "projectId": "…", "documentId": "…", "sectionId": "…", "suggestionId": "…" }
  }
}
```

`type` is `changes-waiting`, `updated`, `stale`, `failing`, `report` (`item` then has a `versionId` in place of the last two) or
`test`.

## Word files, printing and PDF

**Importing a Word file** (`.docx`): **Import** on the home or project page, or **Import Word as a new document…** in
the editor's More menu (for people who can edit). The file becomes a new document titled after it, in the same
project; at most 10 MiB by default (`Documents:MaxDocxImportBytes`). What comes across:

- headings (levels 4 to 6 become level 3), paragraphs, bulleted and numbered lists, tables (merged cells are split
  back into ordinary cells, and a table without a header row gets its first row as the header), quotes, code;
- bold, italic, underline, strikethrough, highlight and links (only web, mail and in-document links survive);
- images in PNG, JPEG, GIF or WebP, stored as files of the new document; others (EMF, WMF, SVG …) are left out, and
  the import says so in a warning;
- footnotes and endnotes, appended as a list. Comments are left out, and tracked changes read as their current text.

A file that isn't a plain Word document (encrypted, damaged, another kind of package, or one that declares XML
entities) is refused, as is one that would unpack into far more than it holds.

**Downloading a Word file** (**Download Word (.docx)**, for anyone who can open the document, guests included): the
accepted view, with headings, lists, task lists, tables (with merged cells), quotes, code, callouts, collapsible
sections, images (scaled to the page width) and links. The file's title is the document's, its author "Arxtic", and
it holds no email address.

What doesn't survive a round trip (export, then import):

| | |
|---|---|
| Merged table cells | Split into ordinary cells on import |
| A numbered list's starting number | Not read on import; the list starts at 1 |
| Task lists | Exported as ☐ and ☑ text |
| Callouts and collapsible sections | Exported as a bold label (or summary) with shaded paragraphs, so they come back as ordinary text |
| Horizontal rules, image width | Not kept |
| WebP images, and images past 20 MiB in all | Exported as a placeholder line (Word files can't hold WebP) |
| Mermaid diagrams | Exported as their source in a code block captioned "Mermaid diagram"; imported as a code block |
| Whiteboards | Exported as one line with their text ("Whiteboard: …"); Markdown and HTML exports keep the drawing |
| `#fragment` links and links into Arxtic | Exported as their text |
| Mentions | Exported as `@Name` text |
| Live sections | Exported as their content; imported as ordinary text |

**Print or save as PDF** (the More menu) uses the browser's print, with a print layout: the app's bars, panels,
menus, carets and cards are left out, as are pending insertions; pending deletions and comment highlights print as
plain text, and each live section's header becomes one line of caption. Tables, images and diagrams aren't split
across pages, and headings stay with what follows them. People with View access print the reader view. PDF is the
browser's "Save as PDF"; there is no server-side PDF.

## Zip export and import

**Exporting.** **Export** on a project's Documents tab, or **Export project** on its Settings tab, makes a zip of the
project for anyone in the workspace, Viewers included; **Export** in the workspace's [settings](workspaces.md#settings) does the same
for every project, for Owners and Admins. The zip has a folder for each project and a Markdown file for each document
(its accepted text, as in a Markdown export, with its title in front matter and its live sections between their
markers), the images each document shows in a folder named after it, and `arxtic.json`: each document's brief and its
live sections' settings, and the sources they read, with every password, token and key left out. Links between the
exported documents and to their images are relative paths, so the files read well in Obsidian, on GitHub or in any
editor. Documents in the trash are left out.

**Importing.** **Import a zip** on the Settings tab, or a `.zip` chosen in the Documents tab's **Import**, brings a zip
of Markdown or HTML files into the project: a Notion, Obsidian or Outline export, or a folder of notes. Each file
becomes a document, titled from its front matter, its first heading or its file name (without Notion's page ids). The
images the files show become files of the new documents, and links between the files, Obsidian's `[[wikilinks]]`
included, become links between the new documents. A zip exported from Arxtic also brings back each document's brief
and its live sections, set to **Ask first** whatever they were, so nothing changes the documents before someone has
looked; and the sources those sections read, where that is safe: a source that held a secret, needs a connected
account the project doesn't have, or uses a connector this server lacks is listed instead, to add by hand. Images count
against the workspace's storage and live sections against its plan.

**While it runs.** Both run in the background; the dialog shows their progress and can be closed (the work goes on),
and the Settings tab lists the person's recent exports and imports with their state. An export ends with a
**Download** that works for 24 hours by default (`Archives:RetentionHours`); an import ends with links to the new
documents and a list of everything left out, with why: CSV databases, other kinds of files, images too large or of
another type, links to files that weren't in the zip.

**Safety.** A zip is untrusted. Before anything is stored, the server reads its directory and refuses the whole zip
for a path that leaves it, a symbolic link, an encrypted entry, two names that differ only in case, more than 10,000
entries, more than 1 GiB unpacked, or an entry compressed more than 100 to 1; nothing is ever unpacked past the size the
zip declares. At most `Archives:MaxImportBytes` (100 MiB by default) and `Archives:MaxImportDocuments` (1,000)
documents an import, and two exports or imports running per workspace at a time.

## Templates

A template is a document with live sections already set up. Creating from one asks for a project, a title and its
inputs, each a new source (a page address, a feed, a repository) or one the project already has, then creates the
document, the new sources in its project, and the sections, and starts their first fills. An input marked optional can
be **None**: the document then goes without the sections that read only it. Daily and weekly rhythms use the reader's
time zone.

The first five templates have **Show me a sample**: a document with real text about a made-up company, whose sources are
notes that come with it. One of them is a step ahead of the document, so a change arrives by itself. A link to
`/templates/<name in the address>`, such as `/templates/battlecard`, opens a template's form for whoever follows it.

The built-in templates:

| Template | Live sections |
|---|---|
| **Sales battlecard** | How we win (your own text, Watch on the other two), Pricing (Keep current, from the competitor's pricing page), What they shipped (Add new items, from their changelog feed, optional, weekly on Monday at 09:00) |
| **Help article** | Steps and Limits (Keep current, from your product's page and, optionally, its release notes), If it doesn't work (your own text, Watch on both) |
| **Vendor register entry** | Our decision (your own text, Watch on the next three), Terms, Subprocessors and Personal data (Keep current, from the vendor's terms and, optionally, its subprocessor list and privacy policy), Record of changes (Keep current: a dated line for each change on those pages) |
| **Investor update** | Highlights (your own text, Watch on the figures), Figures (Keep current, a table from a spreadsheet anyone with the link can open), What they say (Keep current, from Figures) |
| **Runbook** | When it breaks (your own text, Watch on the other two), Commands (Keep current, from a file of a GitHub repository), Owners (Keep current, from its CODEOWNERS file, optional) |
| **Project status** | Milestones (Keep current, from a GitHub repository), This week (Add new items, from its releases, weekly on Monday at 09:00), Risks (Watch, on the other two) |
| **Research digest** | New papers (Add new items, from an arXiv or journal feed, weekly on Monday at 08:00), Themes (Keep current, from New papers) |
| **Topic tracker** | Latest (Add new items, from a news feed), State of play (Keep current, from a web page and Latest, daily at 09:00) |
| **Release notes** | Unreleased changes (Keep current, from a GitHub repository's latest commits and its releases), Released (Add new items, one entry per new release). Asks for the repository twice: once for commits, once for releases |
| **Repository guide** | Overview (Keep current, from a GitHub repository's README: what it is and how to run it), Layout (Keep current, a table of its top-level folders and files from the repository's tree, weekly on Monday at 09:00), Recent changes (Keep current, from its latest commits, grouped by area, daily at 09:00), Team notes (your own text, Watch on Overview and Layout). Asks for the repository once; the tree and the commits take the same one unless told otherwise |
| **Policy page** | Summary (Keep current, from a Google Drive file, weekly on Monday at 09:00), Policy (your own text, Watch on the file). The file is chosen in Google Drive |
| **Team digest** | This week (Add new items, one entry per message of a Slack channel, weekly on Friday at 16:00), Decisions (Keep current, from the channel, daily at 09:00), Open questions (your own text, Watch on Decisions). Needs the project's Slack account, with its app invited to the channel |
| **Sprint status (Jira)** | Open issues (Keep current, a table from a JQL query of open issues), Done this week (Add new items, from a second query of done issues, weekly on Friday at 16:00), Risks (your own text, Watch on the other two). Needs the project's Jira account |
| **Sprint status (Linear)** | The same, from a Linear team: its Todo, In Progress and In Review issues, and its Done ones (edit the states on the sources if the team names them differently). Needs the project's Linear account |
| **Web page brief** | What it says (Keep current, from one web page: what it is about, then its facts, prices and dates) |
| **Inbox digest** | Latest messages (Add new items, one entry per message sent to a new Email source's address), Summary (Keep current, from Latest messages, daily at 09:00). Needs inbound email set up on the server; the address is with the source in the project's sources |

Every template section starts as Ask first, and Add new items sections write their entries in the built-in format, so
they work without AI. Templates are JSON files in `templates/` of the repository, and their samples in
`templates/samples/`, built into the backend image.

A built-in template whose connector this server hasn't set up isn't offered. One of the workspace's own stays in the
gallery, disabled, with "Needs Slack set up on this server" (or whichever is missing). When a new source would read
through an account the project hasn't connected, the create form shows **Connect** in place of its fields, and the
server refuses to create it until the account is connected.

### Your own templates

Any document can become a template of its workspace: **Save as template…** in the editor's More menu (Members and
above) asks for a name and a description. The template keeps the document's accepted text (without pending
suggestions or comments), its brief, and its live sections with their settings. Each source those sections read
becomes an input, filled in with the source's settings (never its tokens or headers: the form says when it had some),
and the form offers that same source first when the new document's project has it. A section that reads a section of
another document is kept without that input, and saving says so. Images are copied, so the template keeps them when the
document changes or goes.

The gallery shows the workspace's templates under **Made in this workspace**, with who made them. Their maker, Owners
and Admins rename or delete them; documents made from a template keep everything they got from it. A workspace keeps
up to 100 templates.
