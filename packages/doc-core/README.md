# @arxtic/doc-core

The Arxtic document model, shared by the SPA and the collab service: the schema as Tiptap extensions, Markdown
in and out, projections and block hashes, the accepted view, block patches and suggestions, version diffs, the
paste rule and the Yjs bridge. Pure functions:
no DOM, no network. AGPL-3.0-only.

It implements the contracts C2 (schema and Markdown dialect), C3 (API) and C5 (projection). Code that parses or
writes documents lives here and nowhere else.

## Using it from the SPA or the collab service

doc-core is a local package. The consumer depends on it with a `file:` path **and** `install-links=true`, so npm
installs a packed copy and doc-core's peers resolve to the consumer's own packages. A symlinked `file:`
dependency, a TypeScript path alias or `preserveSymlinks` would load a second copy of yjs, ProseMirror and
@tiptap/core ("Yjs was already imported", then `Unexpected content type` errors).

`spa/arxtic/package.json` (`file:../packages/doc-core` from `collab/`):

```json
{
  "scripts": {
    "doc-core:sync": "rm -rf node_modules/@arxtic/doc-core && npm install"
  },
  "dependencies": {
    "@arxtic/doc-core": "file:../../packages/doc-core"
  }
}
```

`.npmrc` next to it:

```ini
install-links=true
```

The consumer also lists every peer below in its own `dependencies`, at exactly these versions:

| Package | Version |
|---|---|
| `@tiptap/core`, `@tiptap/pm`, `@tiptap/starter-kit`, `@tiptap/markdown` | 3.32.2 |
| `@tiptap/extension-code`, `-code-block`, `-details`, `-hard-break`, `-heading`, `-highlight`, `-link`, `-list`, `-paragraph`, `-table`, `-underline`, `-unique-id` | 3.32.2 |
| `@tiptap/extension-text-style` (a peer of `-details`) | 3.32.2 |
| `@tiptap/y-tiptap` | 3.0.12 |
| `yjs` | 13.6.33 |

doc-core's own dependencies are `@noble/hashes` (synchronous sha256), `diff` (word diffs) and `marked` (a
private Marked instance for doc-core's parser; the version @tiptap/markdown uses, so npm keeps one copy).
`yjs` is imported at run time (the Yjs reader checks types), so it must be the consumer's single copy.

### Dev loop

1. Build doc-core first: `cd packages/doc-core && npm ci && npm run build`.
2. Then the consumer: `npm ci`.
3. After changing doc-core: `npm run build` here, then `npm run doc-core:sync` in each consumer. npm doesn't
   re-pack a `file:` dependency whose version hasn't changed, so a plain `npm install` keeps the old copy.
4. When doc-core's dependency lists change, regenerate both consumers' lockfiles.

Docker images build doc-core in a stage of their own and copy only `packages/doc-core/package.json` and `dist/`
to `/src/packages/doc-core` before the consumer's `npm ci`.

## API

```ts
import {
  arxticExtensions, getArxticSchema,
  markdownToDoc, markdownToBlocks, docToMarkdown, blockToMarkdown, InvalidMarkdownError,
  acceptedView, acceptedFragment, normalizeText, blockHash, buildProjection,
  applyBlockPatch, resolveSuggestion, resolvedBlocks, undoResolve, listSuggestions, suggestionChanges,
  sectionDeletion, suggestTransaction, diffDocs,
  readerView, publicView, renderHash, documentRender, sectionRender, substituteEmbeds, InvalidEmbedError,
  pointsFromSelection, resolveTextRange, textOfRange, addCommentMark, removeCommentMarks, listCommentThreads,
  assignBlockIds,
  yDocToNode, writeNodeToYDoc, writeTransactionToYDoc, repairDoc,
} from '@arxtic/doc-core';
```

### Schema

- **`arxticExtensions(opts?)`**: the extensions that define the C2 schema, without UI. Pass
  `{ collaboration: false }` for an editor without Yjs, to keep StarterKit's undo history (with Yjs, undo comes
  from Collaboration). The SPA adds:
  - node views, with `.extend({ addNodeView })` on `liveSection`, `mermaid`, `image`, `mention` and so on (bind
    state attributes such as `data-suggestion-op` from the node inside the component, not through ngx-tiptap's
    `attrs`, which never removes an attribute)
  - `Collaboration`, `CollaborationCaret`, `Markdown` (for `editor.getMarkdown()`), `Dropcursor`, `Gapcursor`,
    menus and the mention suggestion popup.

  Included: StarterKit (without its document, paragraph, heading, hard break, underline, inline code, list item,
  ordered list, code block and link, which are replaced), task lists, tables, highlight, details, `image`, `mermaid`,
  `whiteboard`, `callout`, `mention`, `liveSection`, `sectionEmbed`, the `suggestionInsert`, `suggestionDelete` and `comment` marks,
  the `suggestion` attribute, UniqueID block IDs and the paste rule.
- **`getArxticSchema()`**: the ProseMirror schema of those extensions, built once.
- Node and mark names, and their attributes, are exactly C2's. `BLOCK_ID_TYPES` lists the types with an `id`.
  `TOP_LEVEL_TYPES` (blocks) and `INLINE_SUGGESTION_TYPES` (`mention`, `hardBreak`) have a `suggestion`
  (`null | {id, op: "insert"|"delete"}`): Yjs drops marks on inline elements, so a suggested mention or line
  break is marked by this attribute, never by suggestion marks.
- **`sectionEmbed {id, sectionId}`** (C42.1, added in 0.6.0): another document's live section shown here, read-only.
  The node holds only the reference (an atom, with no content and no text); readers fetch what it shows through the
  API, with their own access to the other document. Like `liveSection`, it isn't in the `block` group: `doc` is
  `(block | liveSection | sectionEmbed)+`, so it is never inside a section, a list, a table, a details block or a
  callout. A section's content can't hold one, so embeds never chain and can't form a cycle. Its HTML is
  `<div data-section-embed data-section-id="…">` with nothing inside. A `sectionId` that isn't a UUID makes it invalid:
  `repairDoc` drops it, and `acceptedView` leaves it out. In suggesting mode it is added and removed like an image
  (`suggestion.op` insert or delete).

### Markdown

- **`markdownToDoc(md)`**: a whole document as ProseMirror JSON, every block with a new ID. Live-section markers
  are kept; a marker nested in another block or section is unwrapped.
- **`markdownToBlocks(md)`**: top-level blocks for a patch, each with a new ID, without empty paragraphs. Throws
  `InvalidMarkdownError` for a live-section marker or an embed marker (anywhere: a patch can't add an embed, which
  people add in the editor) or content that doesn't fit the schema; empty Markdown gives `[]`.
- **`docToMarkdown(doc, { accepted = true })`**: the accepted view by default: no suggestions, no comments.
  With `accepted: false` both sides of a suggestion are written as plain text. Comment marks (and, with
  `accepted: false`, suggestion marks) are removed before writing, so a comment never changes a block's Markdown or
  its hash (a thread's edge inside a bold word used to come out as `**b**<strong>old</strong>`).
- **`blockToMarkdown(block)`**: one block's accepted Markdown, without surrounding blank lines.

The dialect (C2): CommonMark with GFM tables, task lists and strikethrough, plus

| Construct | Markdown |
|---|---|
| Mermaid | a ```` ```mermaid ```` fence |
| Whiteboard | a ```` ```whiteboard ```` fence holding the scene as canonical JSON (`whiteboard.ts`: `normalizeWhiteboard`, `applyWhiteboardOps`, `whiteboardSvg`) |
| Callout | GitHub alerts: `> [!NOTE]` info, `> [!WARNING]` warning, `> [!TIP]` success, `> [!CAUTION]` danger (`> [!IMPORTANT]` reads as info) |
| Details | `<details>`, then `<summary>…</summary>` on one line, then the body |
| Image | `![alt](arxtic-file:<fileId>)`. Any other image becomes a link to it, so nothing is loaded from elsewhere |
| Mention | `@[label](arxtic-user:<id>)`, `@[label](arxtic-document:<id>)` |
| Live section | `<!-- live:<uuid> -->` … `<!-- /live -->` |
| Embedded section | `<!-- arxtic:embed <uuid> -->` on a line of its own. Read only at the top level: inside a section, a list, a quote, a callout or details it is dropped (in a table cell it is text). A marker whose ID isn't a UUID is literal text; an upper-case ID is lower-cased |
| Underline, highlight | `<u>…</u>`, `==…==` |
| Line break | `<br>` (it reads back anywhere: in headings, table cells, at a paragraph's edges, twice in a row) |

- **Raw HTML is literal text**, apart from the forms above and the `<strong>`, `<em>`, `<u>` and `<br>` the
  serializer itself writes. doc-core's parser turns every other HTML token into text, so `markdownToDoc` reads
  Markdown the same in a browser as in Node. Parse Markdown with these functions, not with
  `editor.markdown.parse()`: in a browser, the editor's own manager gives some HTML to the DOM parser.
- **Live-section and `<details>` markers** count only at the start of a line and outside fenced code, as the
  serializer writes them; `</details>` closes only on a line of its own. Markers nest at most 16 deep.
- **Links** keep only `http:`, `https:`, `mailto:` and `arxtic-*:` hrefs, and same-document `#fragment` links
  (letters, digits and `_-.:~%`). Anything else, including other relative URLs, loses its href on import and in
  patches; the text stays. Disallowed hrefs that reach a document some other way (any client can write through
  Yjs) are never written to Markdown, and Tiptap's Link renders them with an empty href.
- Headings deeper than level 3 become level 3. Marks are folded through the schema's exclusion rules, so no
  combination fails: nested marks of one kind (`*a *b* c*`, a link inside a link) keep the outer one, and
  inline `code` drops the formatting around it (`**a `b` c**` reads as `**a** `b` **c**`).
- **Inline `code`** excludes only `bold`, `italic`, `underline`, `strike` and `highlight` (C2). It keeps a link
  (`[`foo()`](url)`), and suggestions and comments can cover code text. (Tiptap's own `code` excludes every
  mark.)
- Text that would read as Markdown is escaped: `*`, `_`, `` ` ``, `~`, `[`, `]`, `==`, block markers at the start
  of a line, and leading spaces or tabs (written `&#32;` / `&#9;`, which a paragraph would otherwise drop, or
  read as code).
- **Import is linear.** Block tokenizers look only at their own first line before doing any work, marker pairs
  are found in one pass, and `start` scans stop at the paragraph's end. marked's own emphasis and strikethrough
  search, quadratic on crafted input, looks at most 10,000 characters ahead, within a budget per paragraph; past
  it a paragraph's remaining `*`, `_` and `~~` are plain text. Deeply nested input that still exhausts the stack
  throws `InvalidMarkdownError`.

**Known round-trip limits** (what an export and re-import changes):
- Two adjacent bullet lists of the same kind read back as one list.
- A table cell holding a list or several paragraphs comes back as one paragraph with `<br>` line breaks.
- Merged cells (`colspan`, `rowspan`) and column widths are lost; a table without a header row gains an empty
  one.
- Image width is lost (`![alt](arxtic-file:<id>)` has no place for it).
- An empty heading comes back as an empty paragraph.
- Whitespace in a code block's language is dropped.
- Spaces next to a line break are dropped, and table padding and the alignment row's width are rewritten.
- A space at the edge of an inline code span moves just outside it (`` `foo ` bar `` comes back as
  `` `foo`  bar ``). Code that runs into linked code is written as separate spans, each inside its link.

### Text, hashes and the accepted view

- **`normalizeText(s)`**: C2 normalization: NFKC, curly quotes to straight, en and em dashes to `-`,
  non-breaking spaces to spaces, runs of C2's whitespace class (never `\s`) to one space, trimmed. The .NET side
  has the same function.
- **`blockHash(block)`**: lowercase hex sha256 of `${type}\n${normalizeText(accepted Markdown)}`, synchronous
  (`@noble/hashes`) and identical in browsers and Node. Pending suggestions and table padding don't change it.
  For code blocks and diagrams, whitespace inside the code counts: only line endings and trailing newlines are
  normalized.
- **`acceptedView(doc)`**: the document with every pending suggestion rejected: text inside `suggestionInsert`,
  inline atoms and blocks with `suggestion.op = "insert"`, and list items and table rows that are wholly a
  pending insertion, dropped; text inside `suggestionDelete` kept without the mark, and `op = "delete"` blocks
  and atoms kept with `suggestion: null`. Returns the same node when nothing is pending.
  **`acceptedFragment(fragment, schema)`** does the same for a fragment (the web app copies a Viewer's selection
  this way).
- **`isAllowedHref(href)`**, **`sha256Hex(s)`**, **`hasSuggestions(node)`**, **`blockText(block)`**: helpers.

### The reader view and public pages

What View access and public pages receive (C18, C21). The collab service writes `readerView` into the `view:<id>`
reader document; the public render is `publicView`, and its ETag is `renderHash`.

- **`readerView(doc)`**: `acceptedView(doc)`, then every `comment` mark removed. Block IDs, live sections and mentions
  are kept. It holds no suggestion mark, no `suggestion` attribute (not even a malformed one that `acceptedView`
  leaves because it isn't a valid suggestion) and no comment mark. It is idempotent, its projection's blocks are the
  accepted projection's (with no `pendingSuggestionIds`), and it returns `doc` itself when there is nothing to hide.
- **`publicView(doc)`**: `readerView`, plus mentions become their `@label` text (no ID), `arxtic-*` links become their
  text, and no link survives but `http:`, `https:`, `mailto:` and same-document `#fragment` ones (`isPublicHref`).
  Image `fileId`s are kept for the API to map to the page's file route.
- **`renderHash(doc)`**: lowercase hex sha256 of `publicView`'s canonical JSON (sorted keys). Pending suggestions and
  comments don't change it; anything a reader can see does.
- Both views keep a `sectionEmbed` as it is (its attributes are only IDs), without a `suggestion`; one pending
  insertion is left out.
- **`documentRender(doc, view)`** (C42.2): `{content, renderHash}`, the whole document's `readerView` (`view:
  'reader'`) or `publicView` (`'public'`) as JSON, and the lowercase hex sha256 of that JSON's canonical form. For
  `public` it is `renderHash(doc)`.
- **`sectionRender(doc, sectionId, view)`** (C42.2): what an embed of the section shows. `{content, renderHash}`: the
  children of that `liveSection` node in the reader or public view, as a JSON array, and the sha256 of their canonical
  JSON, so an edit elsewhere in the document, or a pending suggestion or a comment anywhere, leaves the hash as it is.
  Never a suggestion, a comment or their IDs, and never an embed or a section (a section can't hold one). `null` when
  the view has no attached node for the section: unknown, detached (unwrapped), or itself a pending insertion. With
  the ID twice, the first.
- **`substituteEmbeds(doc, embeds)`** (C42.3): what an export writes. `doc`'s reader view with each `sectionEmbed`
  replaced by the blocks `embeds[sectionId].content` gives (no `liveSection` wrapper), or by one paragraph,
  "Embedded section not available." (`EMBED_UNAVAILABLE_TEXT`), when the entry is `{unavailable: true}`, missing
  (only own properties count), or names one of `doc`'s own sections (a document never embeds itself). The given
  blocks go through `readerView` again, so an export holds no pending suggestion or comment even if a caller passed
  more than the reader view. Each must be a `block`-group node that fits the schema; a `liveSection`, a
  `sectionEmbed`, a `doc`, a nested node or anything malformed throws `InvalidEmbedError`. The result holds no
  `sectionEmbed`; a document without one gives `readerView(doc)` itself.

These are pinned over every corpus document (the Markdown corpus, suggest-mode patches of every kind and their
partial resolves, hand-built block and inline-atom suggestions, and all of them with comment threads over them):
no leak, idempotent, the accepted projection, a stable Yjs round trip, and the same `renderHash` as the document
before its suggestions. The corpus holds embeds too (beside sections with suggestions, pending insertion and pending
deletion), and `sectionRender` is pinned to the views over all of it.

### Comments

Comment threads are anchored by `comment {threadId}` marks (C19), which only the collab service writes. A range is
exchanged as two points, so the web app and the collab service compute it alike on their own copies:

```ts
interface TextPoint { block: string; offset: number }
```

- A **point** is inside a patchable block (a direct child of `doc` or of a `liveSection`). `offset` counts inline
  units in document order: UTF-16 code units of text, 1 per inline leaf (mention, line break), 0 for block
  boundaries (between the items of a list, the cells of a table).
- **`pointsFromSelection(doc, from, to)`** returns `{ start, end, quote }`, or null when the selection is empty,
  outside every patchable block, or holds no text a comment can cover (only code-block text, only a mention). A
  position between two blocks belongs to the block the range covers. `quote` is `textOfRange` of the points
  resolved again, so both sides agree.
- **`resolveTextPoint(doc, point, 'start' | 'end')`** and **`resolveTextRange(doc, start, end)`**: the document
  positions, or null when a block isn't a patchable block of the document, an offset isn't an integer from 0 to the
  block's units, or the range is empty or runs backwards. A position never splits a surrogate pair (a start moves
  back over it, an end forward).
- **`textOfRange(doc, from, to)`**: mentions as `@label`, line breaks and block boundaries as `\n`. Lone surrogates
  become U+FFFD (PostgreSQL's `jsonb` refuses them).
- **`rangeExtent(doc, from, to)`**: `{ blocks, units }`, for the caps `MAX_COMMENT_BLOCKS` (50) and
  `MAX_COMMENT_UNITS` (10,000); the collab service answers 413 past them.
- **`addCommentMark(state, threadId, from, to)`**: the thread's mark on the text in the range, never on inline atoms
  (Yjs drops marks on inline elements) or in code blocks (their text takes no marks). Nothing changes when the range
  has no such text or already has the mark (check `tr.docChanged`). A `threadId` that isn't a lower-case UUID throws
  a `TypeError`. **`removeCommentMarks(state, threadId)`** removes every mark of the thread, idempotently. Both
  transactions have `addToHistory: false`.
- **`listCommentThreads(doc)`**: `{ threadId, blocks, quote }` for every thread with marks, in document order, over
  the full document (suggestions included). `quote` is the text its marks cover (inline atoms between two of its
  marked pieces included, pieces in different textblocks joined by `\n`, other gaps by a space), cut to 1,000 code
  units (`COMMENT_QUOTE_LIMIT`).

How anchors survive (pinned with two Y.Docs and concurrent edits): the marks are Yjs formatting attributes
(`comment--<hash>`, since comments may overlap), so they stay on their characters. Text typed inside a thread takes
its mark (`inclusive: false` only stops it growing at the edges), a concurrent deletion inside leaves the rest
marked, and text typed before or after stays outside. A paste never copies them (see the paste rule).

### Projection

**`buildProjection(doc)`** returns C5:

```json
{
  "v": 1,
  "stateHash": "<hex sha256 of the canonical full JSON>",
  "outline": [{ "block": "<id>", "level": 2, "text": "Pricing" }],
  "sections": [{ "sectionId": "<uuid>", "block": "<liveSection id>", "blocks": ["<child id>"] }],
  "blocks": [{ "id": "<id>", "type": "paragraph", "sectionId": "<uuid>|null", "text": "…", "markdown": "…",
               "hash": "<blockHash>", "pendingSuggestionIds": ["<uuid>"] }],
  "suggestions": [{ "id": "<uuid>", "blocks": ["<id>"] }],
  "duplicateSectionIds": [],
  "duplicateBlockIds": [],
  "wordCount": 1234,
  "threads": [{ "threadId": "<uuid>", "blocks": ["<id>"], "quote": "…" }],
  "mentions": [{ "id": "<user uuid>", "block": "<id>" }],
  "files": ["<file uuid>"],
  "embeds": [{ "block": "<sectionEmbed id>", "sectionId": "<uuid>" }]
}
```

- `blocks` are the direct children of `doc` and of each `liveSection`; a `liveSection` itself appears only in
  `sections`. Everything describes the accepted view: a block with a pending `op = insert` suggestion is only in
  `suggestions[].blocks`.
- Blocks without an ID (the filler paragraph of a section whose content is all pending) are left out.
  `duplicateBlockIds` reports IDs used more than once; the collab service repairs them, and blocks without an ID,
  with `assignBlockIds` on its next server transaction.
- `stateHash` covers the full document, suggestions and comments included, as canonical JSON (sorted keys).
- **Additions in 0.4.0** (`v` stays 1; readers must tolerate their absence in projections stored earlier):
  - `threads`: `listCommentThreads` over the full document. The API tells Anchored threads from Detached ones by it.
  - `mentions`: user mentions in the accepted view, once per user and block, with a UUID `id` (for the mention
    sweep, C19.6). A mention in a pending insertion isn't listed until it is accepted.
  - `files`: the file IDs of the accepted view's images, lower-cased UUIDs, once each, in document order (C22's
    guest file access, C24's DOCX export).
- **Additions in 0.6.0** (C42.1, `v` still 1):
  - `embeds`: the accepted view's `sectionEmbed` nodes in document order, `{block, sectionId}`. One section may be
    embedded twice. An embed pending insertion is only in `suggestions[].blocks`; one pending deletion is listed.
  - An embed's entry in `blocks` is `{id, type: "sectionEmbed", sectionId: null, text: "", markdown: "<!-- arxtic:embed
    <uuid> -->", hash, pendingSuggestionIds, embedSectionId: "<uuid>"}`. No other block has `embedSectionId`. Its
    text is empty, so search, word counts and the outline hold nothing of the other document.
- `buildProjection` never throws on a document `yDocToNode` or `repairDoc` returned, and never emits a section or
  suggestion ID that isn't a lower-case UUID, even for a document that skipped `repairDoc`: `acceptedView`
  treats such a section as plain blocks, and `listSuggestions` and `pendingSuggestionIds` ignore such
  suggestions (`isUuid` is exported).
- The document's plain text for search is the blocks' `text` joined by newlines; its Markdown is
  `docToMarkdown(doc)`.
- `listSuggestions(doc)` gives `suggestions` on its own.

### Block patches

**`applyBlockPatch(state, { sectionId, suggestionId, mode, edits })`** returns `{ tr, applied, conflicts }`.
The model returns whole replacement blocks; this works out what changed.

- Edits apply in order. Each one targets a **patchable block**: a direct child of the section's `liveSection`.
- **Document scope** (`sectionId: null`, C30, for the assistant and agents): the patchable blocks are the direct
  children of the document outside every live section. A block inside a section is `outside-section`; a
  `liveSection` or `sectionEmbed` node can have blocks inserted before or after it (they go next to it, never inside),
  but replacing or deleting one is `section-node`; people remove an embed in the editor. Every other rule is the same.
- **Conflicts** (the edit changes nothing; the others still apply):

  | Reason | When |
  |---|---|
  | `hash-mismatch` | `replace` or `delete` without a `baseHash`, with one that isn't the block's current `blockHash`, or on a block an earlier edit of the patch already replaced or deleted. Inserts ignore `baseHash` |
  | `missing-block` | No such section, no such block, a block nested inside the section (a list item, a cell), or a block another suggestion inserts (it isn't part of the accepted section) |
  | `outside-section` | The block exists elsewhere in the document (in document scope: inside a live section) |
  | `invalid-markdown` | Empty Markdown, a live-section or embed marker, or an empty list item or table row to insert (it couldn't be a suggestion) |
  | `pending-suggestion` | `replace` or `delete` on a block that holds another pending suggestion's marks or attributes: suggestions never overlap |
  | `section-node` | Document scope: `replace` or `delete` of a `liveSection` or `sectionEmbed` node |

- **`replace`** shows only what changed:
  - **text blocks:** word tokens (words, whitespace runs, single punctuation characters; text and marks compare,
    so a change of marks alone is a deletion plus an insertion)
  - **lists:** items aligned by longest common subsequence on item text, the rest paired by similarity (shared
    words), then diffed word by word; unpaired items are added or removed whole. A task's checkbox change is
    the item removed and re-added
  - **tables:** rows are aligned like list items (cell by cell only when rows pair one to one); a change of
    columns or of column alignment is a structural replace
  - **other containers** (quotes, callouts, details) with the same structure: child by child
  - **anything else** (a type or attribute change, a diagram, an image, code in `suggest` mode, several
    blocks): a structural replace. In `suggest` mode the old block keeps its ID with
    `suggestion: {op: "delete"}` and the new blocks follow with fresh IDs and `op: "insert"`; in `direct` mode
    the first new block takes the old ID.
  - A replacement whose Markdown is the same changes nothing.
- **Suggestions never overlap.** A block that holds another pending suggestion can't be replaced or deleted
  (`pending-suggestion`). Before applying a section run's patch, the collab service rejects the section's own older
  pending suggestions (they are superseded), so runs don't hit this; the assistant, agents and people must wait for,
  or resolve, the pending suggestion first. The diff's base is still the accepted view.
- **What marks can't show** becomes a structural replace of the block: a cell whose structure or attributes
  differ (a column alignment change included), an item or row that gets filled or emptied, an item added or
  removed that has no text or holds code. A cell, row or item whose content reads the same is left alone (a
  cell of two paragraphs and its `<br>` Markdown, say).
- **Huge rewrites:** past 1,000 word changes (jsdiff `maxEditLength`), a block's text is replaced as a whole.
- **`insert_before` / `insert_after`** add pending blocks. List items inserted next to a list of the same kind
  join that list (at its top or bottom), and table rows next to a table join it below its header: a whole table
  only when its header is the table's (the header is dropped), bare `| a | b |` rows only when their cell count
  matches. This is how Add new items adds entries. Nothing merges into a block that holds a pending
  suggestion (a block pending deletion would lose them on accept), or that the same patch replaced; an
  `insert_after` on a block the patch replaced goes after its replacement, so accepting gives what direct
  mode gives.
- **`delete`** marks the block `op: "delete"`, or removes it directly (a section's last block becomes an empty
  paragraph, which an insert next to the deleted block in the same patch replaces, as accepting would).
- `suggest` mode turns every change into suggestion marks and attributes carrying `suggestionId`; `direct` mode
  applies the same changes without marks. Inline atoms (mentions, line breaks) are suggested by their
  `suggestion` attribute, never by marks (Yjs drops marks on them). Nested items and rows, which carry no
  `suggestion` attribute, are added or removed through the marks on all of their text. The transaction has `addToHistory: false`, and
  `writeTransactionToYDoc` writes it with only the changed characters created.
- An unknown `op` or `mode`, or a `suggestionId` that isn't a lower-case UUID, throws a `TypeError`; the caller
  validates its input first.
- **`sectionDeletion(before, after, sectionId)`** (or `sectionId: null` for document scope: the top-level blocks
  outside live sections) returns `{ removed, total }`: how many of the words a live section
  showed before (`total`) it no longer shows after a change. Both sides are the section's accepted view with
  placeholder paragraphs (`isPlaceholderBlock`: empty, or exactly `_Arxtic fills this in._`) left out; a block's
  words (`visibleWords`) are its text, mention labels and line breaks, C2-normalized, lowercased and split into
  runs of letters and digits. Link destinations and titles, image alt text, diagram sources and reference
  definitions aren't text, nor are cells past a table's header columns (the parse drops them), and struck-through
  text counts as removed. Words compare as a
  multiset over the section. The collab service refuses a `direct` patch whose `removed / total` is over the
  threshold the API sends (C7 `large-deletion`).

### Suggestions

- **`resolveSuggestion(state, suggestionId, action, blocks?)`** returns `{ tr, remainingBlocks }`. Accept keeps
  inserted text and blocks and drops deleted ones; reject does the reverse. `blocks` limits it to some
  patchable blocks (partial acceptance; a whole-section suggestion is addressed by the `liveSection`'s ID), and
  `remainingBlocks` lists the blocks that still hold the suggestion. A list item or table row whose whole text
  goes is removed with it (its list or table keeps one), and a section never ends up empty. Text people typed
  inside a pending suggestion is ordinary text and stays either way (the editor has to keep typed text free of
  suggestion marks).
- **`resolvedBlocks(before, after, blocks)`** keeps what **`undoResolve(state, blocks)`** needs to take a resolve back.
  It answers `null` when one of the blocks isn't as the resolve left it.
- **`listSuggestions(doc)`**: every pending suggestion with the patchable blocks it touches.
- **`suggestionChanges(doc)`**: the same with the words that go and come in, for lists outside the document.

**Known limits:**
- Some changes show as a whole-block replace rather than word by word (see above).
- Alignment pairs items and rows by shared words, so among several similar items it can pair the wrong ones;
  the result after accepting is still the model's Markdown.
- Typing inside a pending insertion takes its mark (ProseMirror's default); the editor has to keep typed text plain.

### Suggesting mode

**`suggestTransaction(state, tr, { suggestionId })`** returns `{ tr }`, the person's local transaction rewritten
so that its changes become their suggestion's marks and attributes (C20.2), or `{ refused }` with why it can't be one
(the editor then refuses the keystroke and says so). It's built on C2's own marks, reusing the block patches'
structural replace. The editor calls it on its own transactions only.

| Change in suggesting mode | Becomes |
|---|---|
| Text typed (pasted text, a line break, a mention) | Kept, with `suggestionInsert`; inline atoms get `suggestion {id, op: insert}`. Typing at the edge of the person's own insertion extends it (the mark is added explicitly: `inclusive` is false) |
| Accepted text deleted | Kept, with `suggestionDelete`. Backspace leaves the cursor before it and Delete after it, so the next keystroke goes on |
| This suggestion's own pending insertion deleted | Really deleted |
| Text this suggestion already deletes, deleted again | Nothing changes; the cursor moves over it |
| Anything inside a block, or section, this suggestion inserts | Ordinary editing: it is all pending already |
| Text inside **another** suggestion's pending insertion or deletion, or in a block another suggestion adds or removes | Refused: `inside-other-suggestion`. At the edge of another suggestion's text is outside it |
| A new block: Enter at the end (or the start) of a block, pasted blocks between blocks | Block `suggestion {id, op: insert}`, with a fresh ID; the block next to it is left alone |
| A whole block deleted (a selected image) | Block `suggestion {id, op: delete}` |
| A split or join mid-text, a formatting change, a node-attribute change (heading level, task checked, callout tone), table structure, typing in a code block | C3's structural replace of the patchable blocks it changed: the old ones keep their IDs with `op: delete` (or really go, if this suggestion inserted them), the new ones get fresh IDs (their nested blocks too) with `op: insert`. Refused (`inside-other-suggestion`) when an old one holds another suggestion |
| Splitting, joining or reformatting a block this suggestion already deletes (Enter inside struck text included) | Refused: `unsupported`. Deleting it again changes nothing |
| Creating, unwrapping or moving a `liveSection`, or a change across a section's edge | Refused: `live-section-structure` |
| A change that can't be lined up with the document's blocks | Refused: `unsupported` |

- Text changes inside one textblock (typing, Backspace, Delete, pasting text, a mention replacing its query) are
  rewritten step by step, so a keystroke marks just its characters. A transaction with any other step is compared
  block by block (`findDiffStart` and `findDiffEnd`, then the changed patchable blocks of one container lined up by
  content), so the work is bounded to the blocks it changed.
- Three invariants are pinned for every case, and for seeded sequences of 15 random keystrokes (typing, Backspace,
  Delete, Enter, bold, deleting ranges) on every document of the suggestion corpus: the accepted view is unchanged (a
  suggestion changes nothing until it is accepted), accepting the suggestion gives what the person typed, and
  rejecting it gives what rejecting gave before. (Accepting removes a list item or row whose whole text the
  suggestion deletes, C3, where the editor's own deletion leaves it empty.)
- Typed text that took a suggestion mark from where it was typed (ProseMirror's default inside a marked range) gets
  this suggestion's insertion mark instead.
- Remote (`y-sync$`) and server (`addToHistory: false`) transactions, and ones that change nothing, come back as they
  are. The rewrite keeps the original's metadata, stored marks and scrolling, and puts the selection where the
  person's would be.
- Undo through y-undo works on the suggestion marks themselves: the rewrite is an ordinary local Yjs change.
- A `suggestionId` that isn't a lower-case UUID, or a transaction not built on `state`, throws a `TypeError`.
- Known limits: transactions plugins append after it (Tiptap's autolink, UniqueID) aren't rewritten; a formatting
  change replaces the whole block rather than marking the text; a concurrent split moves the second half of a
  paragraph into new Yjs items, so a comment anchor on it doesn't follow (as for any split).

### Performance budgets

Measured by `test/budgets.test.ts` on generated documents of about 21,000 words (50 "pages" of a heading, eight
paragraphs, a list and a table, with a ten-page live section) and 80,000 words (190 pages), each with
a pending suggestion and three comment threads. Milliseconds per call, the best of 7 runs, on the shared development
machine (an Intel MacBook, load average 20 to 50), the highest of three measurements. The collab-side cases start
from a document built afresh for each run, as one read from Yjs is, so per-node caches start cold.

| Operation | 21k words | 80k words |
|---|---|---|
| `readerView` | 1.8 | |
| `readerView` then `buildProjection` | 75 | 240 |
| `suggestTransaction`: a keystroke | 0.12 | 0.12 |
| `suggestTransaction`: Enter mid-paragraph (a structural replace) | 0.7 | 1.2 |
| `applyBlockPatch`: one `replace` in a live section | 1.0 | 0.9 |
| `applyBlockPatch`: one `replace` in document scope | 0.4 | 1.0 |

The test fails when one takes more than twice its recorded time. The machine is shared and vitest runs other test
files beside this one, so the bound grows with a yardstick (importing ordinary Markdown, recorded at 3 ms) measured
right before each sample, when the machine is slower than when the times were recorded; on an idle machine the bound
is exactly twice. `ARXTIC_BUDGETS=print npx vitest run test/budgets.test.ts --reporter=verbose` prints the times and
the slowdown, to record new ones.

### Version diffs

**`diffDocs(a, b)`** compares two versions (ProseMirror JSON, repaired with `repairDoc` like any untrusted input,
so it never throws) on their accepted views, aligned by block ID. Past 1,000 changes, a block's words are one
deletion and one insertion, and a wholesale reordering marks nothing as moved:

```ts
interface DocDiff {
  blocks: DocDiffBlock[]; // b's order; a removed block follows the unmoved block it followed in a
  added: number; removed: number; edited: number; moved: number;
}
interface DocDiffBlock {
  id: string; type: string; sectionId: string | null;
  status: 'unchanged' | 'added' | 'removed' | 'edited';
  moved: boolean;           // out of its relative order, or into or out of a live section
  before?: string;          // accepted Markdown in a
  after?: string;           // accepted Markdown in b
  words?: WordChange[];     // edited blocks: {op: 'equal' | 'insert' | 'delete', text}[]
}
```

`diffWords(before, after)`, `wordTokens(text)`, `alignItems(old, new)` and `similarity(a, b)` are exported too.

### Block IDs

- **`assignBlockIds(node, generate?, { limit }?)`**: fills missing IDs and replaces duplicate and malformed ones
  (anything but 1–64 of `A-Z a-z 0-9 _ -`); the first occurrence keeps its ID. Returns the same node when nothing
  changes. One pass over the document, however many blocks it repairs; with `limit`, at most that many get a new ID
  and the rest keep theirs until a later call (the collab service caps each repair of what a client wrote).
  UniqueID does this inside an editor and ignores remote (`y-sync$`) transactions, so the server calls this for
  every document or block it creates. `markdownToDoc` and `markdownToBlocks` already do.
- **`assignYBlockIds(ydoc, { limit, generate }?)`**: the same repair in the Y.Doc itself: it sets the `id`
  attribute on every block element whose ID is missing, malformed or a duplicate, and changes nothing else, so it is
  safe on anything a client wrote, however deep (writing a repaired document back would also write `yDocToNode`'s
  structural repairs). One pass without recursion; returns how many it set. Blocks that exist only in the repaired
  document (stray text wrapped in a paragraph) have no element to carry an ID. `isValidBlockId(value)` is the check
  both use.
- **`newId()`**: a UUID v4, with a `getRandomValues` fallback where `crypto.randomUUID` is missing (browsers on
  non-secure origins).

### Paste rule

A pasted live section is unwrapped into its content, so a section ID never appears twice, and pasted content
is its accepted view (it can't carry or forge another suggestion's marks or attributes) without comment marks (a
pasted copy never duplicates a thread's anchor). A pasted `sectionEmbed` stays at the top level, with a new block ID;
pasted where the selection starts inside a live section, it is dropped (the rest of the paste stays), since a section
can't hold one and ProseMirror would otherwise split the section around it. It is part of `arxticExtensions()`, after
UniqueID; `arxticPastePlugin()` and `sanitizePastedSlice(slice, schema, { inSection })` are exported for tests and
other editors.

- **A drag that moves** content within the document keeps everything, **block IDs and comment marks included**. (ProseMirror
  marks every drag `copyMove`, so UniqueID strips the IDs of every dropped slice; the paste rule puts the
  dragged slice back, so a moved block keeps its ID and partial accepts and patches by block ID still find it.)
- **A drag that copies** gets the paste treatment: in `transformPasted` when the drag began as a copy, and after
  the drop when a modifier key turned a move into a copy, in which case the copied blocks also get new IDs.

### Yjs bridge

The document lives in the Y.Doc's `"default"` XML fragment, as Tiptap's Collaboration extension uses.

- **`yDocToNode(ydoc)`**: the document. It never throws and never changes the Y.Doc. Any client can write
  anything into it, so it reads the Y types defensively and repairs what it finds (`repairDoc`): unknown nodes
  are unwrapped and unknown marks dropped, text at the top goes into a paragraph, a nested section is unwrapped,
  attributes are checked by type (an object, a wrong type or a `__proto__` key takes the default), content is
  fitted to the schema, and nesting deeper than 64 levels (`MAX_DEPTH`) is flattened. The collab service refuses
  updates that nest deeper, so it never has to write that flattening back.
  - **IDs must be UUIDs** (C2): the API parses section, suggestion and comment-thread IDs as Guids, so one bad ID
    would break every read of the document. A `liveSection` whose `sectionId` isn't a lower-case UUID is
    unwrapped (its content stays), and a `sectionEmbed` whose `sectionId` isn't one is dropped; a suggestion mark, a block or inline `suggestion` attribute, or a comment
    mark whose ID isn't one is removed (the text stays as it is). An upper-case UUID is lower-cased rather than
    dropped. An empty Y.Doc reads as one empty
  paragraph. A server transaction built on the result writes the repairs back with its own changes.
- **`repairDoc(json, schema)`**: the same repair for untrusted ProseMirror JSON (for example a document created
  from JSON). `readYFragment(fragment, schema)` is the reader behind `yDocToNode`.
- **`writeNodeToYDoc(ydoc, node)`**: writes a whole document. Only for creating a document and restoring a
  version.
- **`writeTransactionToYDoc(ydoc, tr)`**: the server's write path. It replays `tr` step by step, so only the
  changed characters are created: untouched words keep their Yjs items, and a person typing in them at the same
  time isn't disturbed. (A single pass re-creates everything between a paragraph's first and last change.) A run of
  steps that change only marks or attributes is written in one pass: they create no text, and a pass costs the
  whole document, so one per step made thousands of them quadratic. To change the attributes of many blocks, prefer
  one step that replaces the content (a `ReplaceStep` from 0 to the end with the changed content): a transaction
  keeps a copy of the document per step.

A server change runs inside one Hocuspocus `DirectConnection.transact`, so it's one Yjs transaction, one
broadcast, and no client update lands between the read and the write:

```ts
await connection.transact((ydoc) => {
  const state = EditorState.create({ schema: getArxticSchema(), doc: yDocToNode(ydoc) });
  const { tr, applied, conflicts } = applyBlockPatch(state, { sectionId, suggestionId, mode: 'suggest', edits });
  if (tr.docChanged) writeTransactionToYDoc(ydoc, tr);
  result = { applied, conflicts, projection: buildProjection(tr.doc) };
});
```

## Development

```bash
npm ci
npm run lint
npm run typecheck   # strict, with the SPA's noPropertyAccessFromIndexSignature and noImplicitReturns
npm test            # vitest
npm run build       # dist/ (ESM and .d.ts)
```
