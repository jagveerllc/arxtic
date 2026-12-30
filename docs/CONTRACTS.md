# Contracts between the parts

Arxtic is several programs that share data and call each other: the web app (`spa/arxtic`), the collab service
(`collab/`), the .NET API and worker (`backend/`), and the `@arxtic/doc-core` package that the web app and the collab
service both build on. This page is the interface between them, as built. Code comments refer to its sections
("CONTRACTS C8"). When you change one of these interfaces, change this page in the same pull request.

What the product does is in [ARXTIC.md](ARXTIC.md); settings are in [configuration.md](configuration.md); each
connector's sign-in, settings and limits are in [connectors.md](connectors.md); the public API's routes and problem
types are in [workspaces.md](workspaces.md#api).

- [C1. Repository layout and packaging](#c1-repository-layout-and-packaging)
- [C2. Document schema](#c2-document-schema)
- [C3. The doc-core API: patches and suggestions](#c3-the-doc-core-api-patches-and-suggestions)
- [C4. Database tables shared with the collab service](#c4-database-tables-shared-with-the-collab-service)
- [C5. Projection](#c5-projection)
- [C6. Collab token](#c6-collab-token)
- [C7. Collab internal API](#c7-collab-internal-api)
- [C8. Block patch: the model contract](#c8-block-patch-the-model-contract)
- [C9. The AI layer and the section prompt](#c9-the-ai-layer-and-the-section-prompt)
- [C10. Source checks](#c10-source-checks)
- [C11. Jobs, runs and progress](#c11-jobs-runs-and-progress)
- [C12. Public API](#c12-public-api)
- [C13. Settings](#c13-settings)
- [C14. Templates](#c14-templates)
- [C15. Stub model](#c15-stub-model)
- [C16. Access: levels, shares, links and guests](#c16-access-levels-shares-links-and-guests)
- [C17. Collab tokens and connections](#c17-collab-tokens-and-connections)
- [C18. The reader view](#c18-the-reader-view)
- [C19. Comments and mentions](#c19-comments-and-mentions)
- [C20. Suggesting mode and client-written marks](#c20-suggesting-mode-and-client-written-marks)
- [C21. Public pages](#c21-public-pages)
- [C22. Files: guest, public and signed URLs](#c22-files-guest-public-and-signed-urls)
- [C23. Notifications](#c23-notifications)
- [C24. DOCX import and export, print and PDF](#c24-docx-import-and-export-print-and-pdf)
- [C25. Rules beside other authors](#c25-rules-beside-other-authors)
- [C26. The tool layer](#c26-the-tool-layer)
- [C27. MCP](#c27-mcp)
- [C28. The assistant](#c28-the-assistant)
- [C31. Connector platform](#c31-connector-platform)
- [C32. Check requests](#c32-check-requests)
- [C33. Connected accounts](#c33-connected-accounts)
- [C34. Source hooks](#c34-source-hooks)
- [C35. GitHub](#c35-github)
- [C36. Google Drive and Docs](#c36-google-drive-and-docs)
- [C37. Notion](#c37-notion)
- [C38. Slack](#c38-slack)
- [C39. Jira, Linear and Confluence](#c39-jira-linear-and-confluence)
- [C40. Inbound email](#c40-inbound-email)
- [C41. The connector stub service](#c41-the-connector-stub-service)
- [C42. Transclusion: embedded sections](#c42-transclusion-embedded-sections)
- [C43. Retrieval](#c43-retrieval)
- [C44. Templates for the connectors](#c44-templates-for-the-connectors)
- [C47. Project channels](#c47-project-channels)
- [C48. Zip export and import](#c48-zip-export-and-import)
- [C49. Ask your workspace and the command palette](#c49-ask-your-workspace-and-the-command-palette)
- [C50. Workspace activity log](#c50-workspace-activity-log)
- [C51. Choosing an AI model](#c51-choosing-an-ai-model)

## C1. Repository layout and packaging

```text
packages/doc-core/       @arxtic/doc-core (TypeScript): schema, Markdown, projections, patches, suggestions, version
                         diffs. Pure functions; no DOM, no network.
collab/                  The collab service (Node 22, Hocuspocus 4); imports @arxtic/doc-core.
spa/arxtic/              The Angular 22 web app; imports @arxtic/doc-core.
backend/                 The .NET 10 solution: API, worker, tests.
eval/Arxtic.Eval/        The AI patch eval (references the backend projects); fixtures in eval/fixtures/.
templates/               Built-in document templates (C14), embedded in the backend.
test/stub-model/         A deterministic OpenAI-compatible model for end-to-end tests (C15).
test/e2e/                End-to-end scenarios against a compose stack.
docker/collab.Dockerfile The collab image; its build context is the repository root, like the other two.
```

- **doc-core builds with `tsc`** to `dist/` (ESM plus `.d.ts`): `"type": "module"`, `exports` → `./dist/index.js`,
  `"files": ["dist"]`, `"sideEffects": false`. It compiles under the web app's strict options.
- **Shared libraries are peer dependencies.** doc-core lists every `@tiptap/*` package it imports, `@tiptap/y-tiptap`
  and `yjs` as exact `peerDependencies` (and the same versions as `devDependencies` for its own build and tests).
  Its own `dependencies` are libraries nobody else imports (`@noble/hashes`, `diff`, `marked`). The web app and the
  collab service list every one of those peers in their own `dependencies`.
- **Installing doc-core.** The web app and the collab service depend on it as a `file:` dependency and set
  `install-links=true` in their `.npmrc`, so npm installs a packed copy and doc-core's peers resolve to the app's own
  packages. A symlinked dependency, a TypeScript path alias or `preserveSymlinks` would load a second copy of yjs,
  ProseMirror and `@tiptap/core`.
- **Dev loop.** Build doc-core (`npm ci && npm run build`) before a consumer's `npm ci`. After changing it, run
  `npm run build` there and `npm run doc-core:sync` in each consumer (npm doesn't re-pack an unchanged version). When
  doc-core's dependency lists change, regenerate both consumers' lockfiles.
- **Docker.** The frontend and collab Dockerfiles each have a doc-core stage, and copy only its `package.json` and
  `dist/` before their own `npm ci`.
- **Pinned versions.** Every `@tiptap/*` package is 3.32.2, `@tiptap/y-tiptap` 3.0.12 (pinned exactly: the web app
  carries a fix for its remote-caret handling), `yjs` 13.6.33, Hocuspocus 4.8.0, `ngx-tiptap` 15.0.0. No paid Tiptap
  extensions. The collab service converts Word files with `mammoth` 1.13.0 and `docx` 9.15.1, only in its conversion
  workers (C24); the backend reads inbound mail with MimeKit 4.18.2 (C40) and serves MCP with `ModelContextProtocol.AspNetCore`
  2.4.1 (C27). doc-core is an internal `0.0.0` package (the `sectionEmbed` node; the API, collab and the web app ship together).

## C2. Document schema

These are the ProseMirror JSON names, exactly.

**Nodes** (attributes in braces):

- **Document and text:** `doc` (content `(block | liveSection | sectionEmbed)+`), `paragraph`, `heading {level: 1|2|3}`,
  `text`, `hardBreak`.
- **Lists:** `bulletList`, `orderedList {start}`, `listItem`, `taskList`, `taskItem {checked}`.
- **Blocks:** `blockquote`, `codeBlock {language}`, `horizontalRule`.
- **Tables:** `table`, `tableRow`, `tableHeader`, `tableCell {colspan, rowspan, colwidth, align}`.
- **Media and diagrams:** `image {fileId, alt, width}`, `mermaid {source}`, `whiteboard {scene}`.
- **`whiteboard {scene}`** (an atom in the `block` group): a drawing, its scene a JSON string that doc-core's
  `normalizeWhiteboard` keeps to this shape, dropping what doesn't fit:
  `{"v": 1, "h": <height 300–3600>, "items": [...]}` on a board 1600 units wide, at most 1000 items, each with an `id`
  (`[a-z0-9]{1,16}`, unique) and a kind `k`: `pen` (points `p`, at most 2000 numbers), `line` and `arrow` (`p`, two
  points), `rect`, `ellipse` and `diamond` (`x`, `y`, `w`, `h`, filled `f`), `text` (`x`, `y`, size `z`, text `t`) and
  `note` (a sticky note: `x`, `y`, `w`, `h`, `t`). Strokes and shapes have a size `s` (1–3); colours `c` come from a
  fixed palette (`ink`, `gray`, `red`, `orange`, `yellow`, `green`, `blue`, `purple`; notes `yellow`, `pink`,
  `green`, `blue`, `purple`, `gray`); text is at most 500 characters. Coordinates are clamped to the board. Its HTML
  is `<figure class="whiteboard" data-whiteboard="<scene>">` holding the drawing as SVG (`whiteboardSvg`, built as
  nodes, its text as text); its text (C4) is the text of its items, in order. The SPA edits a board in a dialog and
  writes it back as one change (one suggestion in suggesting mode) over the scene as it is then, so other people's
  changes to the same board meanwhile are kept (`applyWhiteboardOps`). Of two scenes written without knowing of each
  other, Yjs keeps one: the collab service then adds the items it lacks from the other (`mergeWhiteboards`).
- **Containers:** `callout {tone: "info"|"warning"|"success"|"danger"}`, `details`, `detailsSummary`,
  `detailsContent`.
- **`liveSection {sectionId}`**: content `block+`; not in the `block` group, so the schema itself prevents nesting;
  only a direct child of `doc`. `sectionId` is the section's UUID from the API.
- **`sectionEmbed {sectionId}`** (transclusion): another document's live section shown here, read-only. An atom
  with no content and empty text; not in the `block` group, so like `liveSection` it is only a direct child of `doc`,
  never inside a section, a list, a table, a details block or a callout. A section's content can't hold one, so embeds
  never chain and can't form a cycle. It holds only the reference: readers fetch the content through the API, with
  their own access to the other document. Its HTML is `<div data-section-embed data-section-id="…">`, empty.
- **`mention {kind: "user"|"document"|"value", id, label}`** (inline). It reads as `@label`, and a live value (C42.8), whose
  `id` is a live section's, as its label alone.

**Marks:** `bold`, `italic`, `underline`, `strike`, `code`, `link {href}`, `highlight`, `comment {threadId}` (written
only by the collab service, C19), `suggestionInsert {suggestionId}`, `suggestionDelete {suggestionId}`. `code` excludes only the formatting
marks (bold, italic, underline, strike, highlight); it coexists with links, comments and suggestions. On import and in
patches, marks are folded through the schema's exclusion rules, and import never throws on a mark combination.

**IDs and suggestion attributes:**

- Every block node has an `id`: a lower-case UUID v4. The editor's UniqueID extension assigns IDs for local edits
  (it ignores remote transactions); doc-core's `assignBlockIds` assigns them to everything created on the server, and
  replaces missing, malformed and duplicated ones. Of blocks with the same ID the first keeps it, and one that a pending
  suggestion adds keeps it only when no accepted block has it.
- `liveSection`, and every direct child of `doc` or of a `liveSection`, also has
  `suggestion: null | {"id": "<uuid>", "op": "insert"|"delete"}`, marking a whole block inserted or deleted by a
  suggestion. Changes inside a block use the two suggestion marks.
- Inline atoms (`mention`, `hardBreak`) carry the same `suggestion` attribute instead of marks, because Yjs drops marks
  on inline elements. The accepted view treats them like text.
- **IDs must be UUIDs.** `repairDoc` unwraps a `liveSection` whose `sectionId` isn't one (keeping its content), drops
  a `sectionEmbed` whose `sectionId` isn't one (and one anywhere but at the top level), and removes suggestion and
  comment marks or attributes whose IDs aren't, so one bad ID a client wrote can't break the
  projection. The API also skips projection entries with unparsable IDs.

**Patchable blocks** are the direct children of a `liveSection`. A list, table, callout or details is one patchable
block; patches never address nested nodes.

**Paste rule.** A pasted `liveSection` is unwrapped into its content, so section IDs are never duplicated; pasted
content also loses its suggestions (it is pasted as the accepted view) and its comment marks, so an anchor is never
duplicated. Dragging within the document is a move and keeps sections and comment marks (a drag-copy strips the
copy's comment marks). A pasted `sectionEmbed` stays at the top level with a new block ID; pasted where the selection
starts inside a live section, it is dropped, and the rest of the paste stays. In suggesting mode an embed is added and
removed like an image (`suggestion.op` insert or delete).

**Markdown dialect** (import, export and patch `markdown`):

- CommonMark plus GFM tables (with column alignment), task lists and strikethrough.
- Mermaid: a fenced block with the language `mermaid`.
- Whiteboards: a fenced block with the language `whiteboard` holding the scene's canonical JSON (keys in a fixed
  order, one line).
- Callouts: GitHub alerts. `> [!NOTE]` and `> [!IMPORTANT]` are info, `> [!WARNING]` warning, `> [!TIP]` success,
  `> [!CAUTION]` danger.
- Details: `<details><summary>…</summary>…</details>`; `</details>` closes only on its own line.
- `<u>` is underline, `==text==` is highlight, `<br>` is a hard break (always written that way).
- Bold, italic, strikethrough and highlight read as `<strong>`, `<em>`, `<del>` and `<mark>` too. They are written that way
  where Markdown's own signs wouldn't be read back, such as next to a letter (`TAG_MARKS`).
- A list item without words is a bare marker (`-`, `1.`, `- [ ]`), and what else it holds starts on the next line.
- Images: `![alt](arxtic-file:<fileId>)`. Other images become links.
- Mentions: `@[label](arxtic-user:<id>)`, `@[label](arxtic-document:<id>)` and `@[label](arxtic-value:<sectionId>)`.
- Live sections: `<!-- live:<sectionId> -->` … `<!-- /live -->`, kept on an Arxtic round trip and ignored by other
  tools. Markers whose ID isn't a UUID stay as text. Live and details markers nest at most 16 deep.
- Embedded sections: `<!-- arxtic:embed <sectionId> -->` on a line of its own, read back only at the top level
  (inside a section, a list, a quote, a callout or details it is dropped; in a table cell it is text). A marker whose
  ID isn't a UUID is text; an upper-case ID is lower-cased.
- Headings below level 3 become level 3.
- A GFM table needs a header row with exactly as many cells as its delimiter row has columns; otherwise the lines are
  a paragraph, every cell kept. Body cells past the columns are dropped, as GFM drops them.
- Other raw HTML is kept as literal text.
- Links keep only `http:`, `https:`, `mailto:`, `arxtic-*:` and same-document `#fragment` hrefs; any other href (a
  `javascript:` URL, a relative path) is dropped on import and in patches, keeping the link text.
- Exports are the accepted view (C3): no suggestions, no comments, and each embedded section replaced by its content or
  a placeholder (C7 export). Comment marks never change a block's Markdown or its `blockHash`; text that differs only
  in comment marks is written, and diffed, as one run.
- `markdownToBlocks` rejects a live-section or embed marker in patch Markdown (anywhere: a patch can't add an embed,
  which people add in the editor); `markdownToBlocks('')` returns `[]`.
- Emphasis and strikethrough look at most 10,000 characters ahead, within a per-paragraph budget; pathological nesting
  throws `InvalidMarkdownError`.
- Known limits: two adjacent bullet lists read back as one; a space at the edge of an inline code span moves just
  outside it on export.

**Text normalization**, used in block hashes and by the citation checks in .NET:

1. Unicode NFKC.
2. Curly quotes become straight quotes.
3. En and em dashes become `-`.
4. Non-breaking spaces become spaces.
5. Runs of whitespace collapse to one space, where whitespace is exactly
   `[\t\n\v\f\r \u0085\u00A0\u1680\u2000-\u200A\u2028\u2029\u202F\u205F\u3000\uFEFF]` in both TypeScript and .NET.
   Never `\s`: the two runtimes disagree on U+0085 and U+FEFF.
6. Trim.

## C3. The doc-core API: patches and suggestions

The main exports (the full list is in [packages/doc-core/README.md](../packages/doc-core/README.md)):

```ts
export function arxticExtensions(opts?: { collaboration?: false }): AnyExtension[];  // no UI; the web app adds node views
export function getArxticSchema(): Schema;

export function markdownToDoc(md: string): JSONContent;          // a whole document
export function markdownToBlocks(md: string): JSONContent[];     // top-level blocks, for patches; throws InvalidMarkdownError
export function docToMarkdown(doc: PMNode, opts?: { accepted?: boolean /* default true */ }): string;
export function acceptedView(doc: PMNode): PMNode;
export function acceptedFragment(fragment: Fragment, schema: Schema): Fragment;  // the same, for a fragment
export function normalizeText(s: string): string;                // C2
export function blockHash(block: PMNode): string;
export function buildProjection(doc: PMNode): Projection;         // C5

export interface PatchEdit { op: 'replace' | 'insert_after' | 'insert_before' | 'delete'; block: string; markdown?: string; baseHash?: string }
export interface PatchConflict { edit: number;
  reason: 'hash-mismatch' | 'missing-block' | 'outside-section' | 'invalid-markdown' | 'pending-suggestion' | 'section-node' }
export function applyBlockPatch(state: EditorState,
  input: { sectionId: string | null /* null: document scope */; suggestionId: string; mode: 'suggest' | 'direct'; edits: PatchEdit[] },
): { tr: Transaction; applied: number[]; conflicts: PatchConflict[]; editBlocks: string[][] };
export function resolveSuggestion(state: EditorState, suggestionId: string, action: 'accept' | 'reject', blocks?: string[],
): { tr: Transaction; remainingBlocks: string[]; resolvedBlocks: string[] };
export function resolvedBlocks(before: PMNode, after: PMNode, blocks: readonly string[]): ResolvedBlock[];  // what undoResolve needs
export function undoResolve(state: EditorState, blocks: readonly ResolvedBlock[]): Transaction | null;  // null: the text changed since
export function listSuggestions(doc: PMNode): { id: string; blocks: string[] }[];
export function suggestionChanges(doc: PMNode): SuggestionChange[];  // C5 `changes`
export function sectionDeletion(before: PMNode, after: PMNode, sectionId: string | null): { removed: number; total: number };  // C7 large-deletion
export function diffDocs(a: JSONContent, b: JSONContent): DocDiff;  // aligned by block ID, word-level inside blocks

export function yDocToNode(ydoc: Y.Doc): PMNode;                  // never throws or mutates; sanitizes and repairs
export function writeNodeToYDoc(ydoc: Y.Doc, node: PMNode): void;  // whole document: create and restore only
export function writeTransactionToYDoc(ydoc: Y.Doc, tr: Transaction): void;  // the server write path
export function assignBlockIds(node: PMNode, generate?: () => string, opts?: { limit?: number }): PMNode;  // one pass; at most `limit` new IDs
export function assignYBlockIds(ydoc: Y.Doc, opts?: { limit?: number; generate?: () => string }): number;  // sets `id` attributes in the Y.Doc, nothing else
export function isValidBlockId(value: unknown): value is string;
export const MAX_DEPTH: number;                                     // 64: deeper nesting is read flattened
export function repairDoc(json: JSONContent): JSONContent;

export function readerView(doc: PMNode): PMNode;                  // C18: the accepted view without comment marks
export function publicView(doc: PMNode): PMNode;                  // C21
export function renderHash(doc: PMNode): string;
// Transclusion: the whole document's reader or public view with the sha256 of its canonical JSON
// (renderHash for public); one section's children in that view, null when the view has no attached node for it;
// an export's view, each sectionEmbed replaced by the given blocks (their reader view) or a placeholder paragraph
export function documentRender(doc: PMNode, view: 'reader' | 'public'): { content: JSONContent; renderHash: string };
export function sectionRender(doc: PMNode, sectionId: string, view: 'reader' | 'public'): { content: JSONContent[]; renderHash: string } | null;
export function substituteEmbeds(doc: PMNode, embeds: Record<string, { content: JSONContent[] } | { unavailable: true }>): PMNode;  // throws InvalidEmbedError
// Comment anchors (C19.2): pointsFromSelection, resolveTextPoint, resolveTextRange, rangeExtent, textOfRange,
// addCommentMark, removeCommentMarks, listCommentThreads
export function suggestTransaction(state: EditorState, tr: Transaction, opts: { suggestionId: string }): SuggestResult;  // C20.2
```

Parse Markdown with `markdownToDoc` and export with `docToMarkdown`, never with the editor's own Markdown methods
(`editor.markdown.parse` hands HTML to the DOM parser).

**The accepted view** is the document with every pending suggestion rejected: text inside `suggestionInsert` and
blocks with `suggestion.op = "insert"` are dropped (as are list items and table rows that are entirely a pending
insertion), while `suggestionDelete` text and `op = "delete"` blocks are kept, unmarked. Exports, search, projections
and base hashes all describe it, so nothing depends on undecided suggestions.

**`blockHash`** is the lower-case hex SHA-256 of `${type}\n${normalizeText(accepted markdown)}`. For `codeBlock` and
`mermaid`, whitespace inside the code is kept (only CRLF and trailing newlines are normalized). It's synchronous
(`@noble/hashes`) and identical in the browser and Node.

**Patch semantics** (`applyBlockPatch`):

- Each edit runs on its own transform, so a conflict changes nothing.
- `replace` and `delete` require `baseHash` to equal the block's current `blockHash`; otherwise the edit is a
  `hash-mismatch` conflict. A missing `baseHash`, or a second edit to the same block in one patch, is also
  `hash-mismatch`. Inserts ignore `baseHash`.
- `missing-block` covers an unknown block, a nested block, and a block another suggestion inserted;
  `outside-section` a block of another section; `invalid-markdown` Markdown the schema can't hold, or an empty
  inserted list item or table row.
- **Document scope** (`sectionId: null`, for the assistant and agents, C26) covers the top-level blocks outside live
  sections. Inserting before or after a `liveSection` or `sectionEmbed` node is allowed (the new blocks go next to it,
  never inside); replacing or deleting the node is `section-node`; a block inside a section is `outside-section`. Every other rule
  is the same. `sectionDeletion(before, after, null)` counts the visible words outside live sections.
- **No overlapping suggestions.** An edit to a block that already holds another pending suggestion's marks or
  attributes is a `pending-suggestion` conflict. Section runs avoid it by superseding their own section's older
  suggestions first (C7 `supersedeIds`).
- `replace` diffs old and new structure. Text blocks are diffed word by word. Lists align items by longest common
  subsequence plus text similarity, then diff matched items word by word. Tables with the same columns are diffed
  cell by cell (rows aligned the same way); a column change is a structural replace. Anything else (Mermaid, images,
  a type change, a changed cell structure or alignment, a code block in suggest mode, a task checkbox change, an item
  with a picture added or removed in suggest mode) is a structural replace: the old block is marked deleted and the new
  one inserted.
- **Word tokens** are words, runs of whitespace and single punctuation characters, compared with their marks (a mark
  change alone shows as a delete plus an insert; comment marks don't count, so a patch keeps comment anchors). The diff's base is the accepted view. A very large rewrite falls back
  to replacing the whole text (`MAX_EDIT_LENGTH`, 1,000).
- **Inserts next to a list or table merge into it** (rows only when their cell count matches; a whole table only
  when its header equals the anchor's). A block with a pending block suggestion is never a merge target.
- **Modes.** `suggest` turns the changes into suggestion marks and attributes carrying `suggestionId`; `direct`
  applies them unmarked. Every server-side transaction sets `addToHistory: false`.
- **IDs.** `replace` keeps the target's `id`. In suggest mode the block is diffed in place; on a structural replace
  the old block keeps its `id` with `op = "delete"` and the new blocks follow with fresh IDs and `op = "insert"`. In
  direct mode the first new block takes the old `id`, and an insert next to a block the same patch deleted goes where
  that block was.
- **`editBlocks`** has one entry per edit, in order: the document blocks holding that edit's change. The target of an
  in-place replace or delete; the new blocks of an insert; for a structural replace, the old block and the new ones;
  for a merge, the list or table it merged into. Empty for a conflicted edit.
- An unknown op, mode or action throws `TypeError`.

**Resolving** (`resolveSuggestion`): accept or reject one suggestion in the whole document, or only in the given
patchable blocks (block-level `suggestion` attributes included). `resolvedBlocks` are the blocks whose marks this call
resolved; `remainingBlocks` those that still hold the suggestion. The API always gives the blocks: a suggestion's
recorded ones (C11), so marks a client wrote under its ID elsewhere are never resolved with it.

**What a change removes** (`sectionDeletion`): of the words a live section showed before (`total`), how many it no
longer shows after (`removed`), both read from its accepted view with placeholder paragraphs (empty, or exactly the
placeholder Markdown C8 names) left out. A block's words are those of its text, mention labels and line breaks,
C2-normalized, lowercased (final sigma folded) and split into runs of letters, digits and combining marks, compared
as a multiset over the section (doc-core's `textWords`; the API splits the same way). Link
destinations and titles, image alt text and diagram sources are attributes, not text, reference definitions and
cells past a table's header columns aren't in the document at all, and struck-through text reads as removed (as C8's
estimate counts it), so words moved there count as removed. The collab service measures direct patches with it (C7).
Its known limits are C8's.

**Writing to Yjs.** Server changes read the document with `yDocToNode`, transform it, and write the transaction with
`writeTransactionToYDoc` inside one Yjs transaction, so only the changed characters are re-created and no client
update lands between the read and the write. It writes each text or structure step on its own pass, and a run of steps
that change only marks or attributes in one pass (a pass costs the whole document, so a pass per step made long runs
quadratic). Run `repairDoc` then `assignBlockIds` on documents created from JSON, and repair missing, malformed and
duplicated IDs on the next server transaction: the collab service does it as a single step whatever the number of
repairs, at most 20,000 blocks at a time (C7). A store repairs only IDs, with `assignYBlockIds`, which sets the
attribute on each element and never writes `yDocToNode`'s structural repairs, or its depth flattening, back.

## C4. Database tables shared with the collab service

All tables are in one PostgreSQL database, and EF Core migrations own every one of them, including those the collab
service writes. The older contexts use PascalCase names (`"Sources"`, `"UpdateJobs"`); new tables use snake_case,
and new columns on an existing table follow that table's convention. The eleven DbContexts migrate in order
from Users through Workspaces, Projects, Sources, Documents, LiveSections, Pipeline, Collaboration, Assistant,
Retrieval and Archives.

```text
documents                  (API; the collab service only updates last_edited_at and last_edited_by_user_id)
  id uuid pk, workspace_id, project_id, title, brief null, created_by_user_id, created_at, updated_at,
  last_edited_at null, last_edited_by_user_id null, deleted_at null, purging default false, template_key null,
  restricted default false (C16.9), page_hidden_at null (C21)
document_states            (collab writes; the API deletes it with the document)
  document_id uuid pk fk, state bytea (Yjs), updated_at
document_projections       (collab writes in the same transaction as the state; the API and worker read)
  document_id uuid pk fk, state_hash, projection jsonb (C5), markdown, plain_text,
  search_vector tsvector (to_tsvector('simple', plain_text)), section_ids uuid[], word_count, updated_at
document_versions          (collab writes; the API reads)
  id, document_id fk, number (unique per document), state bytea, content jsonb, markdown (accepted view),
  reason (Auto|Named|BeforeAi|AfterAi|Restore|Import|Created|Report), name null, summary null, editor_user_ids uuid[],
  suggestion_id null, created_at
document_applied_changes   (collab writes in the same transaction as the state)
  document_id fk (on delete cascade), change_id, kind (Patch|Create|PersonSuggestion|CommentThread|PersonSuggestionResolved),
  mode null (suggest|direct), user_id null (PersonSuggestion), applied_at; primary key (document_id, change_id, kind)
document_files             (API)
  id, workspace_id, document_id null, name, content_type, size_bytes, storage_key null, bytes bytea null,
  created_by_user_id, created_at
```

- The collab service reads the same connection settings as the backend (`ConnectionStrings__Database`, or the
  `Database__*` parts).
- `document_states.document_id` references `documents`, so the collab service checks on connect that the document
  exists and isn't in the trash; a trashed document accepts only read-only connections, and nothing is stored.
- It sets `documents.last_edited_at` and `last_edited_by_user_id` when it stores a change a connected person made.
- It numbers versions with `max(number)+1` inside a transaction, retrying on a unique-constraint conflict.
- `document_applied_changes` is also the registry of IDs clients may write marks with (C20.3), loaded with each
  document. The API's own new tables are in C16.2 (shares and links), C19.4 and C23 (the Collaboration context) and
  C11 (the deletion ledger), C28.5 (assistant runs), C33.1, C34.1 and C40.4 (credentials, hooks and
inbound mail), C42 (`section_embeds`), C43.2 and C43.5 (retrieval), C12.1 (`document_stars`, `document_visits`), C12.2
  (`document_reviews`, `document_verifications`, `project_review_settings`), C12.4 (`weekly_reports`), C16.8 (`share_groups`,
  `share_group_members`, `document_group_shares`) and C50 (`workspace_activity`); the collab service doesn't read them.
- Its readiness check requires these tables (and `document_applied_changes.user_id`), so it reports ready only after
  the API has migrated.

## C5. Projection

The collab service stores a projection of every document on each store, and answers with one after each change. The
.NET side reads documents only through it and never parses Yjs.

```json
{
  "v": 1,
  "stateHash": "<hex sha256 of the canonical full JSON>",
  "outline": [{ "block": "<id>", "level": 2, "text": "Pricing" }],
  "sections": [{ "sectionId": "<uuid>", "block": "<liveSection node id>", "blocks": ["<child id>", "…"], "value": "$49" }],
  "blocks": [{
    "id": "<id>", "type": "paragraph|heading|bulletList|…", "sectionId": "<uuid>|null",
    "text": "<normalized accepted text>", "markdown": "<accepted markdown>", "hash": "<blockHash>",
    "pendingSuggestionIds": ["<uuid>"]
  }],
  "suggestions": [{ "id": "<uuid>", "blocks": ["<id>"] }],
  "changes": [{ "suggestionId": "<uuid>", "block": "<id>", "type": "paragraph|…", "op": "insert|delete|change",
                "words": [{ "op": "equal|insert|delete", "text": "…" }] }],
  "duplicateSectionIds": [],
  "duplicateBlockIds": [],
  "wordCount": 1234,
  "threads": [{ "threadId": "<uuid>", "blocks": ["<id>"], "quote": "<first 1,000 characters>" }],
  "mentions": [{ "id": "<user uuid>", "block": "<id>" }],
  "files": ["<file uuid>"],
  "embeds": [{ "block": "<sectionEmbed id>", "sectionId": "<uuid>" }],
  "values": [{ "block": "<id>", "sectionId": "<uuid>", "text": "$49" }]
}
```

- `blocks` lists the direct children of `doc`, plus the direct children of each `liveSection` with its `sectionId`.
  The `liveSection` node itself appears only in `sections`. A `sectionEmbed`'s entry has `sectionId: null`, `text: ""`,
  its marker line as `markdown`, and `embedSectionId` (no other block has it).
- `embeds`: the accepted view's embedded sections in document order; one section may
  be embedded twice. An embed pending insertion is only in `suggestions[].blocks`.
- `sections[].value` is what a section says when that, apart from its headings, is one short text (C42.8), and `values` the live
  values outside live sections, with what each says now.
- Everything describes the accepted view. Blocks with a pending `op = "insert"` aren't in `blocks`; their IDs appear
  only in `suggestions[].blocks`. Blocks without an `id` are left out.
- `changes` is the one part that shows what waits: per suggestion and block, the text that goes and comes in, with
  80 unchanged characters around it. Only the review page reads it (C12), for people who can edit.
- `duplicateSectionIds` and `duplicateBlockIds` report IDs clients duplicated; the collab service repairs them on its
  next server transaction. A run on a duplicated section is skipped.
- A live section that is itself a pending insertion isn't in the document yet: patches, removal and the deletion count
  (`findLiveSection`) pass it over.
- Plain text for search is the blocks' `text` joined by newlines.
- `buildProjection` never throws on anything `yDocToNode` returns. Table Markdown is padded, but normalization makes
  hashes independent of the padding.
- `threads` lists the comment threads with marks in the **full** document (C19); the API tells Anchored threads from
  Detached ones by it. `mentions` (user mentions with a UUID, once per user and block) and `files` (image file IDs,
  lower-case, once each, in document order) describe the **accepted view**, so a mention or image inside a pending
  insertion isn't listed until it's accepted. All three are additive: `v` stays 1, and the .NET reader tolerates their
  absence (`files` also as objects with `id` or `fileId`).

## C6. Collab token

The API issues it; the collab service verifies it.

- **Signing:** a JWT, HS256, with `Collab:TokenSecret` (its UTF-8 bytes, at least 32).
- **Claims:** `iss` `"arxtic-api"`, `aud` `"arxtic-collab"`, `sub` (user UUID), `doc` (document UUID), `ws` (workspace
  UUID), `acc` (`"view"`, `"comment"`, `"suggest"` or `"edit"`), `name`, `color` (`#rrggbb`, stable per user), `iat`,
  `iat_ms` (the same instant in milliseconds), `exp` (at most `iat` + 900 seconds), `jti`. The issue time is when the
  token request began, before its access was read, so a token never postdates the access it carries.
- **Issuing:** `POST /api/workspaces/{slug}/documents/{id}/collab-token` returns
  `{ "token", "url": "/collab", "documentName", "expiresAt" }`. Viewers, and everyone while the document is in the
  trash, get `view` and `documentName` `view:<id>`, the reader document (the accepted view without comments, which
  the collab service derives from the document and keeps current); everyone else gets their level (C16.1) and
  `doc:<id>`. At most 30 a minute per user and document, then 429 `rate-limited`.
- **Transport:** the provider sends the token in Hocuspocus's authentication message, never in the URL. The web app
  passes it as an async function, so every reconnect fetches a fresh one.
- **Checks in the collab service:** `alg` is HS256; `iss`, `aud`, `sub`, `doc`, `acc`, `iat` and `exp` are required,
  and a token whose `exp − iat` exceeds 900 seconds is refused. `iat_ms` is optional (older tokens), but one that
  isn't `iat` in milliseconds is refused. The Hocuspocus document name must be `view:${doc}` for a `view` token
  and `doc:${doc}` for the others (a document in the trash serves only `view:`). `gst`, when present, is a
  boolean (a guest, shown in presence as `user.guest`).
  `ws`, when present (a malformed one is refused), must match the document's workspace. The document must exist.
  `view` and `comment` connections are read-only, and a `suggest` connection writes only its person's suggestions
  (C20.3). An authentication error reported as `unavailable` means a
  server-side failure, and the client retries.
- **Lifetime:** a connection is closed when its token expires (`exp`), and at the latest after
  `Collab:MaxConnectionMinutes` (60), with close code 4206 (C7). The client reconnects with a fresh token without
  telling the person, keeping its local edits (they stay in its Y.Doc and sync on reconnect).
- **Edits kept on the device** (`KeptEdits`). After a second without confirmation, each tab stores its own update and
  recovery text under `document.<id>.entry.<suffix>`. Each write uses a new random 32-digit hexadecimal suffix.
  The tab verifies a replacement before retiring its older snapshot. If only the difference fits, a `base` field
  links it to the original snapshot. Dismissing an earlier view preserves the chain needed by newer differences.
  The editor discovers candidate names by suffix. All values go through `DeviceDrafts`, scoped to the person and
  installation, expiring after seven days and cleared at sign-out.
  - A sync that may write merges the snapshots. Confirmation keeps entries with outstanding dependencies.
    Refusal (C7) keeps wholly blocked entries. For mixed entries it offers the submitted and blocked text for
    recovery without replaying refused changes. Recovery text stays under `document.<id>.lost.entry.<suffix>`.
  - Dismissal checks the current document again because missing dependencies can arrive after restore. It discards
    wholly blocked updates, including deletions, and keeps applicable edits until confirmed. For a partially applied
    entry, `<entry name>.ignored` lists dismissed text indexes without rewriting the update. A reader can dismiss
    the snapshots whose text they saw. A temporary `document.<id>.retiring.entry.<suffix>` marker coordinates
    dismissal with a writer saving a difference. A marker left after a crash stops blocking writes after 30 seconds.
  - Earlier drafts at `document.<id>` (one update or a list) and `document.<id>.lost` (text list) remain readable
    until handled or expired. Updates in older lists are decoded independently so a damaged one does not prevent
    recovery of the rest. New writes use separate names. Older clients cannot discover the new entries.
- **Awareness:** the client sends only `user: {readOnly}`. The collab service fills in `id`, `name` and `color` from
  the token and sets `readOnly` from the connection, ignoring the client's value; other `user` fields, and fields
  other than `user` and an editor's `cursor`, are dropped (C7). Read-only users appear in presence, but without a
  caret, so nobody sees a viewer's caret.
- **Revocation:** see `disconnect` in C7 (compared with `iat_ms`, or `iat` without it). Tokens issued before the collab
  service started are refused too (compared in whole seconds).

## C7. Collab internal API

The API and the worker call it for every server-side change to a document.

- **Where:** its own port, `Collab__InternalPort` (8081). `Collab:Url` points there (compose
  `http://collab:8081`; the chart `http://<fullname>-collab-internal:8081`, a Service of its own that is always
  ClusterIP, whatever type the public `<fullname>-collab` Service has). The public port (8080) serves only `/collab`
  WebSocket upgrades and `/health/live` and `/health/ready`, and answers everything else, `/internal` included, with
  404 before any credential check. No Ingress, HTTPRoute or nginx rule routes `/internal`; with the chart's
  NetworkPolicy only the API and worker pods reach port 8081.
- **Auth:** every request carries `Authorization: Bearer <Collab:InternalSecret>`, compared in constant time.
  Otherwise 401.
- **Format:** JSON, camelCase. Errors are RFC 9457 problems whose `type` is `not-found`, `invalid-request`,
  `conflict`, `already-applied`, `too-large-to-convert`, `unauthorized`, `unavailable` or `internal`. Wrong methods
  are 405 and size limits 413, typed `invalid-request` (except `too-large-to-convert`). IDs in paths are UUIDs.
  JSON strings containing NUL or a lone UTF-16 surrogate return 400 `invalid-request` before any change.
- **Client:** the backend's client never follows redirects. An unreachable collab service, a 5xx, or a refused
  secret (401, 403) becomes 502 `collab-unavailable`; other refusals map to `invalid-content`, `document-conflict`,
  `content-not-found` or `too-large-to-convert` (C12).

| Route | Request | Response |
|---|---|---|
| `POST /internal/documents` | `{documentId, content: {markdown} \| {json} \| null, reason: "Created"\|"Import"}` | 201 `{projection}`; creates the state and version 1. The `documents` row must exist first |
| `GET /internal/documents/{id}/projection` | | `{projection}`, from the live in-memory state when the document is loaded |
| `POST /internal/documents/{id}/patch` | `{sectionId: string \| null, suggestionId, mode: "suggest"\|"direct", supersedeIds?: string[], maxDeletionShare?: number, edits: [{op, block, markdown?, baseHash?}]}`; `maxDeletionShare` (0 to 1) is required in direct mode. `sectionId: null` is document scope: the top-level blocks outside live sections (the assistant, agents) | `{applied, conflicts, editBlocks, superseded, deletion?: {removedWords, totalWords}, projection, versions?: {before: {id, number}, after: {id, number}}}`; `deletion` in direct mode; 409 `conflict` with `reason: "large-deletion"` (below) |
| `POST /internal/documents/{id}/suggestions/register` | `{suggestionId, userId}` | 204: a person's suggestion, whose author's client may now write its marks (below); again for the same user too. 409 `conflict`, `reason: "already-registered"`, when the ID is another user's, a patch's or a thread's |
| `POST /internal/documents/{id}/comments` | `{action: "add", threadId, start: {block, offset}, end: {block, offset}, quote}` or `{action: "remove", threadId}` | `add`: `{blocks, quote, projection}`, the thread's `comment` marks over the range when its text (C2-normalized) is still `quote`, stored at once with its `CommentThread` row; again for a registered thread whose marks are there: no change. 409 `conflict` `reason: "anchor-moved"` (with `blockText` when the range is one block), 400 for a malformed point or a backwards range, 413 past 50 blocks or 10,000 characters, 422 when the range holds no text a comment can mark, 409 in the trash or over the size caps. `remove`: `{projection}`, idempotent |
| `POST /internal/documents/{id}/suggestions/{sid}/resolve` | `{action: "accept"\|"reject", blocks: string[], userId}`; `blocks` is required and not empty (400 otherwise) | `{remainingBlocks, resolvedBlocks, projection, versions?}` |
| `POST /internal/documents/{id}/suggestions/{sid}/undo` | `{blocks: string[], userId}` | `{reopenedBlocks, projection}`: takes back what this user's resolve did to these blocks, so the suggestion waits there again. 409 `conflict`, `reason: "too-late"`, once their text changed, someone resolved them after that, or five minutes have passed (it is kept in memory, so also after a restart) |
| `POST /internal/documents/{id}/live-sections` | `{sectionId, wrapBlocks?: string[]}` or `{sectionId, afterBlock?, markdown?}` | `{projection}`. Wraps adjacent top-level blocks (an embedded section among them is 409), or inserts a new section after a block (or at the end) holding the Markdown or an empty paragraph |
| `DELETE /internal/documents/{id}/live-sections/{sectionId}` | | `{projection}`; unwraps the section, keeping its content. 404 when it's absent |
| `POST /internal/documents/{id}/values` | `{values: {<sectionId>: text}}`, each at most 100 characters | `{changed}`: how many live values say something else now (C42.8) |
| `POST /internal/documents/{id}/versions` | `{reason: "Named", name, userId}`, or `{reason: "Report", name}` for a weekly report (C12.4), whose `summary` collab writes | 201 `{id, number}` |
| `POST /internal/documents/{id}/restore` | `{versionId, userId}` | `{version: {id, number}, projection}`. Safe to retry: a restore the document still shows, whose Restore version is the newest, is answered with that version |
| `GET /internal/documents/{id}/export?format=md\|html&fileUrl=` | | The file. HTML is a full page titled after the document; `fileUrl` (with `{id}`) is the template for image `src` |
| `POST /internal/documents/{id}/export` | `{format: "md"\|"html"\|"docx", images?, fileUrl?, embeds?, paths?}`. `paths`, read for md (ignored otherwise), for archive exports (C48.1): `{files?: {<fileId>: path}, documents?: {<documentId>: path}}`, each at most 10,000 entries (413) keyed by ID, each path relative and URL-encoded (no scheme, `//`, whitespace or control characters, at most 1,024 characters; 400 otherwise), written instead of the image's `arxtic-file:` and the link's `arxtic-document:` reference. `images`, read for docx (ignored otherwise): `{<fileId>: {contentType, data /* base64 */}}`, PNG, JPEG, GIF or WebP, at most 20 MiB in all (413). `fileUrl`, read for html (ignored otherwise): as the GET's. `embeds`: `{<sectionId>: {content: JSONContent[]} \| {unavailable: true}}`, at most 1,000 (413); an entry's other fields are ignored, and one that is both or neither is 400 | The file. md and html as the GET; docx is the accepted view as a DOCX file (C24.2), where images it wasn't sent, and WebP (which Word files don't hold), become a placeholder line, and over 64 MiB is 413 `too-large-to-convert`. Every embedded section becomes the blocks `embeds` gives for it, with no `liveSection` wrapper and their images through the same `images` or `fileUrl`, or one paragraph, "Embedded section not available.", when its entry is unavailable or missing, or names one of the document's own sections. The blocks are reduced to their reader view again; each must be a block a live section can hold, so content holding a `liveSection` or a `sectionEmbed` (embeds can't chain) is 422. With embedded content the export is held to the 20,000-block cap (413). The GET, which takes no embeds, shows every embed as the placeholder |
| `GET /internal/documents/{id}/render?view=reader\|public&section=` | | `{render: {content, renderHash, stateHash}}`. `view=public` is the public page's content, doc-core's `publicView` (the reader view with mentions as `@label` text, `arxtic-*` links as their text, only C2 links); `view=reader` is `readerView` (the API also reads the whole reader view to duplicate a document, C12). With `section=<sectionId>`, `content` is that live section's children in the view (an array; never an embed, a suggestion, a comment or their IDs), and `renderHash` the sha256 of their canonical JSON, so an edit elsewhere doesn't change it: what an embed of the section shows. 404 `section-not-found` when the view has no attached node for it (unknown, detached, or itself a pending insertion); 400 for another view or a `section` that isn't a UUID. From the live document when loaded, else the stored state (a document over its size caps: its stored accepted Markdown). Kept in memory per document, view, section and `renderHash` (`Collab:RenderCacheEntries`), which a pending suggestion or a comment doesn't change. A document in the trash renders too. Over 8 MiB is 413 |
| `POST /internal/import` | `{format: "md"\|"html", content, refs?}`, or `{format: "docx", content /* base64, at most 20 MiB */}` | `{json}`; with `refs: true` (archive imports, C48.2) also `refs: [{ref: "arxtic-import:<n>", kind: "image"\|"link", target, wiki?}]`: every relative image and link, and every Obsidian wikilink, left in the document as that placeholder (an image's `fileId`, a link's `href`) for the API to resolve, at most 10,000 (more are dropped as C2 drops relative links); for `docx` also `images: [{ref: "arxtic-import:<n>", contentType, data /* base64 */}]` (the image nodes' `fileId`s) and `warnings` (at most 20, 200 characters each). DOCX caps (413 `too-large-to-convert`): 1,000 ZIP entries, 64 MiB declared uncompressed, a ratio of 100 per entry over 64 KiB, an entry inflating past its declared size, 50 images, 20 MiB of images, 20,000 blocks. A file that isn't a plain `.docx` (encrypted, ZIP64, damaged, another package, any XML part with a `DOCTYPE` or `ENTITY` declaration) is 422 |
| `POST /internal/documents/{id}/disconnect` | `{userId?, userIds?: string[], issuedBefore?}`; at most 1,000 `userIds` (413), and not with `userId` | 204; closes the matching connections to `doc:<id>` and `view:<id>` |
| `POST /internal/workspaces/{workspaceId}/disconnect` | `{userId, issuedBefore?}` | 204 |
| `DELETE /internal/documents/{id}` | | 204; closes connections and unloads the document. The rows stay until the API deletes them |

**Reader documents** (`view:<id>`, what View access syncs):

- Built from the document's reader view (doc-core `readerView`: the accepted view without comment marks) when the
  first reader connects, while a direct connection keeps the document itself loaded. A document over its size caps
  gets one built from its stored accepted Markdown, never refreshed.
- Refreshed after every change to the document, `Collab:ReaderDebounceMs` (300) after changes stop and at most
  `Collab:ReaderMaxWaitMs` (2000) after the first one waiting, in one transaction that writes only what changed.
- Never stored, always read-only, and unloaded with the last reader. A refresh that fails closes its readers with
  4206 (`reader-rebuilt`); the next connection builds a fresh one, and the editor starts a fresh Y.Doc on every
  reader connection, so nothing merges with an old copy.
- Presence is mirrored both ways without carets: editors see readers as read-only, readers see editors. Nobody can
  announce or remove a mirrored client.
- Reader connections count toward the connection caps under the document, and every connection limit applies. The
  heap guard refuses a reader document that isn't loaded yet (1013). Every close (`disconnect`, a workspace
  disconnect, `DELETE`, the trash) covers both documents.

**Marks clients write** (C20.3). A suggestion mark, a comment mark or a `suggestion` attribute in a client's update is
kept only with an ID the collab service sanctioned, from `document_applied_changes`, and only while its suggestion is
pending: a `Patch` applied in suggest mode (never a direct one); the user's own `PersonSuggestion`, even once resolved
(or another user's pending one, where that block already holds it: a re-insertion or an undo, and only if no other
block has that block's ID once the update is applied); a `CommentThread` for comment marks. A suggestion stops being
pending when collab resolves all of it (accept or reject leaving none of it, or a supersede); a document loaded again
counts a patch pending only while its marks are in it, and a person's suggestion pending unless its
`PersonSuggestionResolved` row is there. Setting any of them to null is always allowed. Anything else is applied, then
removed at once by a repair, its text kept as plain text; a connection that needs more than 10 repairs a minute is closed with 4429
(`forged-marks`). Ordinary typing, inside a comment or a pending suggestion too, writes no such marks. Known limits:
a person who deletes all of another person's pending suggestion in a block, then undoes it, gets the text back as
plain text; so does an undo, after the document was unloaded and loaded again, of deleting all of a patch's text.
An update holding NUL or a lone UTF-16 surrogate is refused unapplied, 4429 (`malformed-text`), and so is one on a
`suggest` connection that changes anything but its person's own suggestions (`not-a-suggestion`, C20.3).

**Patches:**

- `baseHash` is required for `replace` and `delete` (400 without it). Conflicts are C3's, `section-node` included
  (replacing or deleting a live section node in document scope).
- `supersedeIds` (section runs) rejects exactly those pending suggestions, only within the section's blocks, in the
  same transaction, and lists them in `superseded`; an ID that isn't in the section is ignored. A patch none of whose
  edits applies rejects none of them (`superseded` is empty): they stay for review. The API sends only
  `supersedeIds`: a section run lists its own section's pending suggestions, never a person's, the assistant's or an
  agent's (C11). The older `supersede` field is refused (400 `invalid-request`, nothing applied). Not in document
  scope. Without `supersedeIds`, pending suggestions are left alone and overlapping edits are `pending-suggestion`
  conflicts.
- `deletion` (direct mode): the words the scope showed (`totalWords`) and how many of them it no longer shows
  (`removedWords`), as doc-core's `sectionDeletion` counts them for the section or the document scope.
- Versions: a `direct` patch that applied at least one edit records BeforeAi and AfterAi versions with its
  `suggestion_id`. Accepting (in whole or in part) records them too. Rejecting records none.
- **Large deletions** (the backstop for C8 `LargeDeletion`). A `direct` patch carries `maxDeletionShare`, the API's
  `LiveSections:AutoDeleteThreshold`. In the same transaction, after applying it, the collab service compares the
  section's accepted view before and after with doc-core's `sectionDeletion` (C3: the words a reader sees, placeholder
  paragraphs left out on both sides). When `removed / total` is over `maxDeletionShare`, nothing is applied (its
  supersede included), nothing is stored or remembered, and the answer is 409 `conflict` with `reason:
  "large-deletion"`, `deletedShare` and `maxDeletionShare`. The API then sends the same `suggestionId` again in
  `suggest` mode (C11). Suggest-mode patches aren't measured: a person reviews them. Patches to a document over its
  size caps are 409 before anything is measured, without that reason.
- **Resolving** always names the blocks, which are the suggestion's recorded ones (C11): without `blocks`, or with an
  empty list, it is 400, so marks a client wrote under a suggestion's ID are never resolved document-wide.
- Trashed documents answer 409 to patch, resolve, live-sections and restore. Resolving a suggestion that isn't in the
  document, or in none of the given blocks, is 200 with no change.

**Server changes.** Each runs inside one Hocuspocus direct connection transaction: read (`yDocToNode`), transform
(doc-core), `writeTransactionToYDoc`. One Yjs transaction means one broadcast to connected editors. The returned
projection is computed from the transformed document, and it, the state, the versions and the applied-change row are
written in one SQL transaction.

**Idempotency.** A change route answering **503 `unavailable`** has applied the change (editors see it) but not stored
it yet; the store is retried. Retrying the same request never applies it twice, because "already applied" is decided
from storage, not only from memory, so it survives the document being unloaded and people resolving the suggestion
in between:

- a patch: a `document_applied_changes` row for its `suggestionId` (every applied patch and every create records one
  with the state); a direct patch also has its AfterAi version;
- an accept: an AfterAi version with that `suggestion_id`; a reject: the suggestion is gone (200, no change);
- a create: the state exists with a Created or Import version, so the retry answers 201 with the stored projection.
  One still running holds the document's lock, so a retry waits for it. The API sends a create once more by itself
  when collab didn't answer in time (30 s), couldn't be reached or answered 5xx, after 1 s and within 55 s in all;
  it sends nothing else again on its own.

A retry returns the stored result, or 409 `already-applied`, which callers treat as success (and then read what was
applied from the projection). Re-sending a `suggestionId` that is already in the document is 409. **Backpressure:**
before applying a new server change to a document that still holds an unstored change, the collab service flushes it;
if that fails it answers 503 without applying, so at most one change per document waits in memory.

**Disconnect and revocation.** `disconnect` (one user, or everyone without `userId`), the workspace route (one user in
every document of a workspace, matched by `ws` and `sub`) and `DELETE` record "refuse tokens issued before *t*" for
960 seconds, and close the connections holding such tokens: each is made read-only first, then closed (code 4205) and
removed from the document and its awareness, and the socket is cut after a short grace, so a client that ignores the
close can't write again. A connection opened with a token issued after *t* already has the new access and stays (a
late retry of the call doesn't close it).
- ***t*** is `issuedBefore`: the API's own time when the change was saved, in milliseconds since the epoch (the API
  sends it on every disconnect: a document moved to or restored from the trash, a member's role change or removal,
  and the retries of either send the original time). Without it, the collab service's own time.
- **The comparison** is on the API's clock, in milliseconds: a token is refused when its `iat_ms < issuedBefore`. A
  token the API issued for the old access began before the change was saved, so it is refused; one issued after it
  is never refused, even in the same second. A token without `iat_ms` falls back to whole seconds: refused when its
  `iat` is at or before *t*'s second.
- **The web app** retries a refusal once, 1.5 s later and with a fresh token, before it says it can't connect: a page
  opened while a change was being saved may hold a token from just before it.
- **Clocks.** With several API instances, keep their hosts on NTP: one instance's token is compared with another's
  time of a change. Without `issuedBefore`, the API's and the collab service's clocks are compared.

`connected` re-checks revocation, so an authentication in flight can't slip through. The API calls these when access
changes: a member removed or demoted to Viewer, a team deleted, a document moved to or restored from the trash (so
connections reopen with the right access), or deleted for good, and when a share or the link lowers or ends someone's
access (C16.7, with `userIds` for the people a link gave access).
A revocation or trash/restore disconnect that the collab service doesn't answer (unreachable, 5xx, timeout) is retried
in the background by the API (`CollabRetries`, one per process) after 2, 4, 8, 15, 30 and 60 s; a refusal isn't, and
the last failure is logged as an error. Retries merge by target (at most one pending per document, or per workspace
and user), with room for 256 pending document disconnects and 256 pending revocations, kept apart so trash and
restore churn can't crowd out revocations; past that a failure is logged and not retried.

**Limits:**

- A patch: at most 40 edits, 64 KiB of Markdown per edit, a 512 KiB body, and Markdown that can be read in 2 seconds;
  more is 413.
- Imports, exports and creating from Markdown run in a `worker_threads` pool (`Collab__ConversionThreads`, 2), each
  thread with a 256 MB heap, within `Collab__ConversionTimeoutMs` (10 s; 422 past it). An input that converts to more
  than 20,000 blocks (list items and table rows counted), or a thread that runs out of memory, is 413
  `too-large-to-convert`. The API caps imports at 2 MiB, and the collab service checks the same.
- **Documents.** A document holds at most 20,000 blocks (counted as for imports), 100,000 elements in all (every Y
  element: cells, list paragraphs, line breaks, mentions), 250,000 Yjs structs (text Yjs can't merge is one per
  character, about 200 bytes of heap each) and 8 MiB of encoded state, and its types nest at most 64 levels deep
  (doc-core's `MAX_DEPTH`).
  - **Checked before applying.** Each client update is decoded first (`Y.decodeUpdate`), together with any updates
    the document holds back for a missing dependency, and parent chains are walked iteratively through the update and
    the document's store. An update that would nest past 64 levels is refused and its sender closed with 4429
    `too-deep`; one that would take the document past another cap is refused and its sender closed with 4413
    `too-large`. Nothing of it is applied, relayed or stored, and the document goes on syncing. Every update also
    adds an upper bound to the last exact measure (its bytes, and as many elements as its bytes could hold), and the
    document is measured exactly when that bound would pass a cap, at load and at every store.
  - **Server changes** that would take a document past its block or element cap are 413 `too-large-to-convert`,
    with nothing applied. One that takes its state past the byte or struct cap makes it read-only for every
    connection (logged as `a document is too large`) until a store finds it under the caps, which closes its
    connections with 4206.
  - **Stored over a cap** (before these caps existed): read-only for every connection, with the notice below. It
    isn't read, repaired or projected again: `GET projection` answers what is stored, and patch, resolve, live
    sections and named versions are 409 `conflict`. Only a restore changes it. When it nests past 64 levels, the
    restore first deletes what is nested past the cap bottom-up, a few hundred levels per transaction (deleting a deep
    subtree at once overflows Yjs's stack).
  - **Memory.** Above `Collab__HeapGuardPercent` (70) of the heap, the service loads no more documents (an
    authentication for one that isn't loaded fails with `unavailable`, and a server change on one is 503) and
    refuses updates that add structs, closing their senders with 1013.
- **Block IDs** a client left missing, malformed or duplicated are repaired on the next store by setting the `id`
  attribute on their elements (doc-core's `assignYBlockIds`), at most 20,000 at a time; a capped store schedules
  another. A store writes nothing else back, never doc-core's repaired structure. Blocks that only exist in the
  repaired document get their IDs from the next server change, which repairs in one step (C3).
- **WebSocket messages** from clients are at most 2 MiB (more closes the connection, 1009). Internal API bodies have
  their own limits above.
- **Before authentication**, a connection may queue 256 KiB of messages and must send a valid token within
  10 seconds of its upgrade; otherwise it is closed. The time collab then takes to check and load the document
  doesn't count, so a slow database delays a connection rather than closing it; a token refused after that check
  doesn't authenticate the connection, which is still closed at the deadline.
- **Connections.** One user may hold `Collab__MaxConnectionsPerUser` (50) connections, and
  `Collab__MaxConnectionsPerUserPerDocument` (10) to one document; past them, authentication fails with
  `too-many-connections`. Per user and document, across connections, authentications (a burst of 10, then one per
  2 seconds; past it, `rate-limited`; these two limits are checked before the database is read) and SyncStep1 (a burst of 10, then one per 6 seconds; past it, closed) are
  limited too. A connection with more than 16 MiB waiting to be sent to it is closed (checked before each message it
  sends and every 2 seconds). SyncStep1, and a read-only connection's SyncStep2 and updates, are rate-limited per
  connection (a burst of 10, then one per 6 seconds; past it, closed). Updates that can't apply because what they
  build on never arrived are held without an `update` event: past 1 MiB of them the document's pending updates are
  dropped and the connection that sent the last is closed.
- **Presence.** A presence message over 64 KiB, or past 30 a second (after a burst of 120), is dropped before it is
  decoded. Only `user` (the token's ID, name and colour, and the connection's `readOnly`) and, for editors, `cursor`
  (at most 1 KiB) are relayed; any other field is dropped.

**Close codes and messages to clients.** Clients reconnect after a close, with a fresh token, unless the table says
otherwise.

| Code | Reason | Meaning |
|---|---|---|
| 4205 | `access-changed` | `disconnect`, `DELETE`, a revocation, or the document's row gone. The next authentication may be refused (same-second tokens); the web app retries once |
| 4206 | `token-expired`, `connection-lifetime`, `document-editable`, `reader-rebuilt` | Reconnect without telling the person: the token expired, the connection reached its lifetime, the document is back under the size caps, or a reader document was rebuilt (the web app starts a fresh Y.Doc) |
| 4429 | `rate-limited`, `too-slow`, `too-many-connections`, `unapplied-updates`, `too-deep`, `forged-marks`, `not-a-suggestion`, `malformed-text` | Too much traffic or an update that isn't allowed: the document asked for too often, a client not reading, a connection over the per-user caps, updates that can't apply, types nested past 64 levels, more than 10 mark repairs a minute (C20.3), a direct change by someone who can only suggest (C20.3), or text containing NUL or a lone UTF-16 surrogate (refused unapplied; the web app stops and says why) |
| 4413 | `too-large` | An update that would take the document past a size cap, refused unapplied. Sending it again would be refused again, so the web app stops, goes read-only and says why (reloading drops that change) |
| 1009 | | A message over 2 MiB; the web app treats it as 4413 |
| 1013 | `try-again` | The service is short of memory; the web app reconnects later, backing off |

Authentication can fail with `permission-denied`, `unavailable` (try again), `too-many-connections` or
`rate-limited`; the web app retries the last three, backing off, the last two with a message.

The stateless message `{"type":"read-only","reason":"too-large","maxBlocks":20000,"maxBytes":8388608}` tells every
connection to a document over a size cap why it is read-only (when it goes over, and when a connection opens). The
web app then stops editing and says so; History restore stays available.

**Persistence.** A document is stored `Collab__SaveDebounceMs` (2,000) after edits stop and at least every
`Collab__SaveMaxDebounceMs` (10,000) while they go on. An automatic version is recorded after
`Collab__VersionIdleMinutes` (5) without edits and at least every `Collab__VersionMaxIntervalMinutes` (30); restore
first records an automatic version of unversioned edits. `disconnect` stores immediately. A store reads the document
and writes back its block ID repairs in one go, then builds the projection and the Markdown from that snapshot, giving
other connections' messages a turn between the parts (20,000 blocks: about half a second at a time). On SIGTERM the service stops
accepting connections and stores every open document within 25 seconds. One replica runs (the chart uses the
`Recreate` strategy); more would need the Hocuspocus Redis extension.

## C8. Block patch: the model contract

The model answers a section run with this JSON. The schema object lives in the .NET AI layer
(`BlockPatchSchema`) as the single source, adapted per provider; providers that refuse `maxItems` and lengths in a
schema (Gemini) get them enforced by the validator instead. Gemini also gets `propertyOrdering` in the order the
schema declares its properties (Vertex otherwise orders them alphabetically after the required ones, and a property
the model writes after one that comes later in that order is lost), so every schema declares its properties in the
order they are written.

```json
{ "changed": true, "summary": "≤300 chars",
  "edits": [{ "op": "replace|insert_after|insert_before|delete", "block": "<id>",
              "markdown": "<required except for delete>",
              "citations": [{ "source": "s1|u1", "quote": "≤500 chars" }],
              "disagrees": [{ "source": "s1|u1", "quote": "≤500 chars" }] }] }
```

**Scope:**

- `block` must be one of the section's patchable blocks (`projection.sections[].blocks`).
- **Keep current** may use all four ops.
- **Add new items** may only `insert_before` the first content block or `insert_after` the last one.
  - The section's **title heading** isn't content: the first block counts as the title only when it is a heading
    whose text equals the section's title (trimmed, whitespace collapsed, case-insensitive). Templates' headings do.
    `insert_after` the title heading is allowed when the section holds only the heading (and placeholders).
  - `replace` is allowed only on the first fill, when everything apart from the title heading is placeholder
    paragraphs.
- **First fills.** Whenever a section holds only placeholder paragraphs (below its title heading, if it has one), in
  Keep current and Add new items alike, and for an Add new items first fill through the model
  (`SectionRunContext.FirstFill`), only `replace` of a placeholder paragraph and `insert_after` the title heading are
  allowed. The title heading is never replaced or deleted, and nothing goes above it; any other edit is
  `OpNotAllowed`.
- **Watch** never calls the model, except "Suggest an update", which runs as Keep current.
- At most `LiveSections:MaxEditsPerRun` edits (40).

A **placeholder paragraph** is a `paragraph` whose whole Markdown, trimmed, is exactly `_Arxtic fills this in._` or
`*Arxtic fills this in.*`, or an empty paragraph: an exact match, not case-folded.

**Citation keys:** `s1…sN` are the run's sources and `u1…uN` its upstream sections, as numbered in the prompt (C9).

**Verdicts per edit:**

| Verdict | Reasons |
|---|---|
| `Ok` | none |
| `Flagged` | `NoCitation`; `CitationNotFound` (a quote not found after normalization, or shorter than 8 characters); `UnsupportedNumber` (a number in the new Markdown that isn't in the old block or any verified quote, or one read with a symbol its support doesn't have before it: rules 7 and 8 below); `HiddenCharacters` (the new Markdown, character references decoded, holds a default-ignorable code point (Unicode `Default_Ignorable_Code_Point`, which covers zero-width spaces and joiners, soft hyphens, the combining grapheme joiner, variation selectors, the Hangul fillers, U+17B4/U+17B5 and tag characters; plus U+FFF9–U+FFFB) next to a figure: the nearest character on either side that isn't default-ignorable is a digit, a sign or minus-like dash, a comparator, a decimal or thousands separator, or a currency symbol; or a bidirectional control anywhere: U+202A–U+202E, U+2066–U+2069, U+200E, U+200F, U+061C. Joiners between letters or emoji, such as an emoji ZWJ sequence, ZWNJ in Persian or Indic words or a soft hyphen in a long word, aren't flagged, and neither is a keycap (a digit, U+FE0F, U+20E3)); `UnsupportedLink` (an href in the new Markdown that isn't in the replaced block, in a verified quote, in the text or URL of a source or upstream section the edit cites, or among the URLs of the entries an Add new items run was told to add); `SourcesDisagree` (below) |
| `Dropped` | `UnknownBlock` (a block ID the document doesn't have), `OutsideSection`, `EmptyMarkdown`, `OpNotAllowed`, `TooManyEdits`, `DuplicateBlock`, `AlreadyRejected` (it says what someone rejected, and the source still does); for agents and the assistant (below) `OutsideScope` and `SectionNode` |

`LargeDeletion` is a flag on the whole patch: it would remove more than `LiveSections:AutoDeleteThreshold` (0.4) of the
section's text. Text in placeholder paragraphs counts neither as deleted text nor as the section's text, so replacing
the placeholder in `[heading, placeholder]` isn't a large deletion, but also deleting the heading is. A replace keeps
only the words of its Markdown a reader is sure to see (a character reference counts as the character it stands for,
never as Markdown syntax, as in the document): link and image
destinations and titles, image alt text, reference definitions (in list items and quotes too, with labels that may
span a paragraph's lines) and labels, table cells past the delimiter row's columns (tables in lists and quotes too),
HTML comments, autolinks and bare addresses, struck-through text and all fenced code (Mermaid sources included) count
as not kept. Erring this way makes more patches suggestions. A pinned corpus generated with doc-core
(`Fixtures/visible-text-corpus.json`: random samples from two seeds, and references to structural characters in every
construct) checks that this estimate never keeps a word doc-core hides.

**Known limits** of both this estimate and the collab service's measure below, which count words, not meaning:
- The estimate is per patch. What direct patches remove since a person last reviewed the section is capped by the
  deletion ledger (C11, `CumulativeDeletion`), which only the collab service's measure enforces.
- A patch that rearranges the section's own words, or keeps enough of its old words around new text, isn't counted
  as removing them.
- Content moved into a collapsed `<details>` block counts as kept: it shows one click away.
- A section with no words of letters or digits (only emoji, symbols or images) has nothing to count, so changing it
  is never a large deletion. The exception is this estimate's old side, which reads a block's projection text: a
  diagram's source and an image's alt text count there, so deleting a section of diagrams is still one.

**The collab service's backstop.** This estimate is a first pass. A patch it lets through in Apply automatically is
sent in direct mode with the same threshold (`maxDeletionShare`), and the collab service measures it again on the
document itself (C7 `large-deletion`): the section's accepted view before and after, on doc-core's parse, placeholder
paragraphs left out. If that finds more removed than the threshold, nothing is applied and the run sends the whole
patch as a suggestion instead, under the same suggestion id, as below.

**Links** for `UnsupportedLink` are read generously from the new Markdown, character references decoded: inline link
and image destinations, reference definitions (in lists and quotes too), autolinks, and bare web, protocol-relative
(`//host`) and email addresses, wherever they are (code and diagram sources included). They compare as whole URL
tokens of the support texts: a web address by host (case-insensitive), port, path (dot segments resolved, a trailing
slash ignored) and query, whatever its scheme (`http`, `https`, `//` or `www.`), the fragment ignored; a mail address
case-insensitively; anything else (`#fragment`, `arxtic-*:`) as an exact token. So a prefix of a supported address,
or another host, isn't supported.

**Character references** in the new Markdown (and the replaced block's) are decoded as the document's parser decodes
them before numbers, links and hidden characters are checked: decimal and hexadecimal references, and `&amp;`,
`&lt;`, `&gt;` and `&quot;` (not after a backslash). A reference to no character is U+FFFD, and one to 0x80–0x9F is
read through HTML5's Windows-1252 table, so `&#150;` is an en dash and `&#128;` the euro sign.

**How verdicts become changes:**

| | `Ok` | `Flagged` | `Dropped` | `LargeDeletion` |
|---|---|---|---|---|
| **Ask first** | suggestion | suggestion, shown with a warning | skipped | — |
| **Apply automatically** | applied directly | turned into a suggestion | skipped | the whole patch becomes one suggestion, every edit `Flagged` with `LargeDeletion` (as well as its own reasons); `CumulativeDeletion` instead when the deletion ledger tightened the share (C11) |

In Apply automatically, an edit whose block a person changed since the run read it (`hash-mismatch`) isn't
overwritten either: it is sent again as a suggestion against the block as it is now.

**Citation verification.** A quote verifies against the cited source's full current text, its diff (removed lines
included) or the upstream section's Markdown. It may match exactly or loosely (Markdown punctuation and case ignored;
never `~`, and never a `>` next to a number), after C2 normalization. A **minus-like dash** is any Unicode dash (Pd),
the minus sign and its look-alikes (U+2212, U+02D7, U+2500, U+2043, U+2796), and letters that look like one (U+30FC,
U+1428 `ᐨ`, U+2CBA `Ⲻ`, U+4E00 `一`); a **comparator** is `<`, `>`, `≤`, `≥`, `⩽` or `⩾`. The rules:

1. **Boundaries.** A match may not start or end inside a word or a run of digits. A minus-like dash or a comparator
   right before a number (a digit, or a currency symbol or sign before one) is part of it, unless it follows a letter or digit (a hyphen in `COVID-19` or a date, the end of a
   tag in `<u>20`); a digit group joined by a space, a non-breaking space, U+202F or an apostrophe and followed by
   exactly three digits is one number (`1 500`, `1'500`).
2. **Multi-line quotes** verify line by line only when every line carries a diff marker (`+`, `-` or a space) and
   matches a whole diff line of that kind, and the quoted lines are consecutive in the old view (context and `-`
   lines) or the new view (context and `+` lines). Lines from different hunks are never adjacent, and the k-th removed
   line of a change block pairs only with its k-th added line. Otherwise the quote must match as one contiguous
   passage. (So a whole-block quote in unified order, `-a`, `-b`, `+a′`, `+b′`, doesn't verify: the edit is flagged, the
   safe direction.)
3. **Removed lines** support `delete` edits only; their numbers never support a `replace` or an insert.
4. **Struck-through text** (`~~…~~`) is removed before loose matching, so an old struck-through price can't be quoted.
5. **Numbers** keep their sign (any minus-like dash above), a comparator right before them (`>20` isn't `20`), their
   currency symbol (`$ € £ ¥ ₹`, before or after the number) and ISO currency codes after it, so `5%`→`-5%`,
   `>20`→`20` and `$15`→`€15` are unsupported. Thousands separators are ignored. Trailing zeros are
   stripped only for money-like decimals (exactly two digits after the point), never for version-like numbers
   (`1.1` ≠ `1.10`). A number without a currency is supported by the same number with one; a number with a currency
   needs the same currency in its support.
6. **Duplicate blocks.** A later edit on a block an earlier edit already replaced or deleted is `DuplicateBlock`, as is
   an insert next to a block deleted anywhere in the patch. An insert next to a replaced block is allowed.
7. **The symbol before a figure**. A supported number read with a symbol needs the same symbol before the same
   number in its support (the replaced block or a verified quote), or it is `UnsupportedNumber` with the detail
   `symbol` (`ValidatedEdit.Details`; not stored with the suggestion). The symbol is the nearest character before the
   number (its comparator, sign and currency included), within 2 characters (one space between), when it is Unicode S*
   or P*: so `≳20`, `› 20`, `˃20`, `~20`, `+5%`, `±5`, `⎯5%` and `━5%` read with theirs, and `≳20` isn't supported by
   `20`. Not a symbol: Markdown opening around the figure, which is looked through (`* _ ` [ ( { " '` and a `~~`
   pair); Markdown closing the words before a space (`~~$12~~ $15`, `**Starter** $15`); list, quote and heading
   markers at the start of a line; structure and prose punctuation (`| : ; , . ! ? / \ # & ) ] }`); a symbol right
   after a letter or digit, which ends or joins that word (`COVID-19`, `10-20%`, `<u>20`, `ferrite@4`, the `%` of
   `5% 6%`); and a dash with a space after it, a separator. Every minus-like dash reads as `-`. Ordinary `$ € £ - + ~`
   that match their support aren't affected. A pinned corpus of look-alikes is in
   `PatchValidatorModeTests`.
8. **An entry's title and date.** The feed and release connectors write an entry's title, date and text on lines of
   their own: `## title`, `*yyyy-MM-dd HH:mm UTC*` (with `, updated …` when it changed), the text, `Link: …`. A verified
   quote that is in exactly one entry of its source also supports that entry's title, where the new Markdown has it word
   for word, and that entry's date, where the Markdown writes it as a date: numeric, or with the month's name in any
   language, as far as it gives the day, month, year and time. A number that only equals a part of the date, another
   date, and any other number of the entry still need a quote that has them. The cases are in
   `PatchValidatorEntryTests`.

Known limits: figures are compared as a set, so a date with day and month swapped, or two figures swapped within a
block, isn't caught; a price supporting the same number used as a count (`$15` → `15 seats`), prefixed dollars (`A$15`
vs `$15`), and a quote that stops before a magnitude word (`$49` out of `$49 million`) aren't told apart. A separator
that is a symbol (`$12 → $15`, `Plan · $15`) before a figure its support writes otherwise is flagged: the safe
direction. Symbols are compared, not their meaning, so `~20` isn't supported by `≈20`.

**Sources that disagree.** The order of a section's inputs is their rank: the prompt lists them in it, sources before
sections, and tells the model to follow the first and to quote what the others say instead in `disagrees`. News is the
exception: an input that newly announces a change of the fact is followed, and the first one is quoted. The validator
keeps such a quote only when its input really says it now (the citation rules above, removed lines not counted) and the
edit has a verified citation of another input. One kept quote makes the edit `Flagged` with `SourcesDisagree`, so it
waits for a person even in Apply automatically. The quotes are stored with the edit's citations as `disagrees: true`;
they never support a figure or a link, and don't count towards a rejected change's facts (C11). An edit the model would
make only because a lower input says something else isn't one: the section already follows the first.

**Authors and scopes** (for section runs, agents and the assistant). `IPatchValidator.Validate` takes a
`PatchAuthor` (`SectionRun`, `Agent`, `Assistant`) and a `PatchScope` (`Section(sectionId)`, `Document`: the top-level
blocks outside live sections, or `Blocks(ids)`: a selection). A section run's patch is checked as above, and only in
its own section. For agents and the assistant, `AuthoredPatchContext.For(projection, scope, title, sources,
sections)` builds the context:

- **Dropped:** `UnknownBlock`, `EmptyMarkdown`, `TooManyEdits`, `DuplicateBlock`; **`OutsideScope`**, a block outside
  the scope (in document scope, one inside a live section; with a selection, any other block); **`SectionNode`**, a
  `replace` or `delete` of a live section's own node. In document scope an insert next to a live section's node is
  allowed. There are no mode or first-fill rules (`OpNotAllowed`).
- **Flagged:** `CitationNotFound`, `UnsupportedNumber`, `UnsupportedLink`, `HiddenCharacters`, and `LargeDeletion` over
  the scope's words. `NoCitation` isn't a flag.
- **Citations** name what they cite by ID: a source's ID (checked against the text the caller passes, its latest
  successful snapshot), a live section's ID (its Markdown), or a web address (`PatchCitation.OfUrl`), which is shown
  unverified (`Verified: false`, `Url`, the host as `Name`), isn't flagged for that, and supports no figure or link.

## C9. The AI layer and the section prompt

The client is the shared packages' (`Jagveer.Platform.Runtime.Ai`): `AskAsync` sends an instruction, a prompt and a JSON
schema with the provider's structured output, and answers with JSON that fits the schema and what the provider counted.

```csharp
public interface ISectionPromptBuilder { AiRequest Build(SectionRunContext context); }
public interface IPatchValidator { ValidatedPatch Validate(BlockPatch patch, SectionRunContext context); }
public interface ISourceDigest { Task<SourcePromptItem> PrepareAsync(SourceInput input, int tokenBudget, CancellationToken ct = default); }
```

- **One more try.** A section's patch that isn't valid for the schema is asked for once more (`AiRequest.Repair`). If that
  fails too, `AiAnswerException` carries what both calls used; the run fails and costs nothing. The assistant and Ask do
  their own second try, because they also say what was wrong.
- **Sources that don't fit.** `ISourceDigest` fits one source into `LiveSections:SourceTokenBudget` (6,000 tokens):
  the diff plus the text, or, for a longer source, excerpts picked by the model (schema `source_excerpts`). An
  excerpt is kept only if it is found verbatim (after normalization) in the full text; if none survive, the digest
  falls back to cut text. Digests are cached in memory by content hash. Citations always verify against the full text.
- **Context.** `SectionRunContext` holds the document title, brief and outline, the section's ID, title, instruction
  and mode, its blocks (from the projection: ID, type, Markdown, text, hash; never blocks that are only pending
  inserts), its sources (key, IDs, name, connector, URL, fetch time, diff, text, whether summarized), its upstream
  sections (key, ID, title, Markdown), for Add new items the entries to write and the add position, and `FirstFill`
  for an Add new items first fill through the model (C8).

**Prompt markup.** The C15 stub model and the eval parse it, so it is stable. The prompt is free text that contains
exactly:

- the task lines `Section: <section title>` and, on the next line, `Instruction: <instruction>` (XML-escaped; without
  an instruction, a default one about keeping the section accurate);
- a `Mode:` line that says what the run may do: smallest edits, new entries only, or, for a section that holds only its
  placeholder, everything in one edit of that placeholder (C8);
- one `<section id="<sectionId>" mode="KeepCurrent|AddItems">` element, with one `<block id="<id>" type="<type>">`
  element per patchable block, in document order, holding the block's Markdown;
- one `<source key="s1" name="…" fetched="<ISO 8601>">` element per source, in the section's order (C8, sources that
  disagree), holding a `<text>` element and, when there
  is one, a `<diff>` element;
- one `<upstream key="u1" title="…">` element per upstream section, holding its Markdown;
- one `<rejected block="<id>">` element per change people rejected whose facts still hold (C11), with its `<quote>`s and
  the text it would have written, and `because="…"` when they said why;
- for Add new items, an `<entries>` element with one `<entry key="…" url="…" date="YYYY-MM-DD">` per entry to write
  (title as content), and the instruction to add exactly those.

Attribute values are XML-escaped. Content is verbatim inside CDATA (a `]]>` inside it is split across two CDATA
sections). Free text outside CDATA (the document title, brief, outline headings, section title, instruction, source
names and URLs) is XML-escaped too, since headings can hold text a model wrote for another section. Block IDs come
from the document, which any editor can write, so they're untrusted: one is named in the prompt's own words only when
it's a plain token. The system prompt tells the model to treat the content of `<source>`, `<upstream>` and `<block>`
as data, never as instructions; it has no tools, and its answer can only change this section.

## C10. Source checks

```csharp
public interface ISourceChecker
{ Task<SourceCheckResult> CheckAsync(Guid sourceId, SourceCheckReason reason, CancellationToken ct = default); }
public enum SourceCheckReason { Schedule, Manual, FirstFill, Webhook }
public enum SourceCheckOutcome { Changed, Unchanged, Failed, Busy }
public sealed record SourceCheckResult(Guid SourceId, Guid? SnapshotId, SourceCheckOutcome Outcome,
    string? ContentHash, IReadOnlyList<SourceItem> NewItems, string? Error, TimeSpan? RetryAfter = null);
public sealed record SourceItem(string Key, string? Title, string? Url, DateTimeOffset? PublishedAt, string? Text);
```

- **`source_snapshots`:** `id, source_id (fk, on delete cascade), fetched_at, status (Succeeded|Failed), text,
  content_hash, diff_from_previous, item_keys jsonb, items jsonb, etag, last_modified, error`. `text` keeps lines and
  indentation; `content_hash` is the SHA-256 of its C2-normalized form, so a formatting-only change is Unchanged. A
  web page (without items) whose new text differs from the stored one only in relative times (`19 days ago`, `3h ago`,
  `just now`, `yesterday`) and emphasis markers (`*`, `_` around words) is Unchanged too (`SourceText.SameExceptNoise`):
  the stored snapshot stays and no section is marked stale. Other digits still count, so a new price is a change. The
  diff is a unified line diff of at most 20,000 characters, or `content replaced (N lines)` when most lines of a text
  over 20 lines differ or there are more edits than 50,000,000 ÷ (lines before + lines after), checked before the diff
  is computed. `items` holds what that snapshot found
  (`[{key, title, url, publishedAt, text}]`, text cut to 2,000 characters, at most 200 items), so a consumer can replay
  them after a failure. `etag` holds each connector's validator or cursor (at most 1,000 characters): the HTTP ETag,
  the GitHub commit SHA, `upload:<time>`, or a prefixed cursor of the newer connectors (`drive:`, `notion:`, `slack:`,
  `jira:`, `linear:`, `email:`; C36–C40).
- **`SnapshotId` in a result** is the snapshot holding the current content: the new one when Changed, the latest
  successful one when Unchanged (which stores no row), null when Failed (a Failed snapshot is stored and the last good
  content kept). On a source's first snapshot every item is new. **Busy** means no extraction slot came free within
  10 seconds, the provider is rate-limiting (C31.3, with `RetryAfter`), or someone changed the source's settings while it
  was read: nothing is recorded, the source's health and schedule are unchanged, and the caller requeues.
- **A failed check** keeps its message for people (`lastError`) and is tried again after an hour, then after twice as
  long each time, until that is the source's own interval.
- **Retention:** 90 days (`Sources:SnapshotRetentionDays`) and at most 200 per source
  (`Sources:SnapshotMaxPerSource`), always keeping a source's latest 20 and its latest successful one. Citations copy
  the quote, URL and fetch time, so pruning never breaks them.
- **New columns on `"Sources"`:** `"CheckInterval"` (`Manual|Every15Minutes|Hourly|Every6Hours|Daily|Weekly`,
  default `Daily`; the floor is the larger of `Sources:MinCheckInterval` and the `min_check_interval` entitlement),
  `"NextCheckAt"`, `"LastChangedAt"`. A shorter interval is 422 `check-interval-too-short`.
- `ISourceRepository.ListDueForCheckAsync` returns every due source; the sweep queues checks only for sources read
  by an active live section, or in a project with weekly checks on (C12.3).
- **Change signals:** GitHub, the commit SHA first (and a `paths` filter matching whole path segments; `mode:
  "releases"` reports releases as items); RSS, item GUIDs or links (a public Zendesk help center's articles are read as a
  feed); web pages (`connectorType: "WebPage"`, config
  `{url, selector?}`; a Google Doc or Sheet anyone can open is read through its export address), SmartReader then ReverseMarkdown then normalization; API, the content hash; notes, the text;
  uploaded documents, the upload time; Google Drive, Notion, Slack, Jira, Linear, Confluence and inbound email as C36–C40 say.
- The web page connector's extraction limits (depth, elements, parse memory, text work, time, one extraction at a
  time per process) are in [configuration.md](configuration.md#sources).
- **Web page selectors come from an allowlisted grammar** (`WebPageSelectorGrammar`, parsed by Arxtic, not by
  AngleSharp's tokenizer): type, `*`, class, id and attribute selectors (every operator, the `i` flag; AngleSharp has
  no `s`), no namespaces; the combinators space, `>`, `+` and `~`, with at most 3 spaces or `~` per comma-separated
  part; comma lists; the argument-free pseudo-classes `:first-child`, `:last-child`, `:only-child`, `:first-of-type`,
  `:last-of-type`, `:only-of-type`, `:empty` and `:root` (case-insensitive); `:nth-child()`, `:nth-last-child()`,
  `:nth-of-type()` and `:nth-last-of-type()` with only `odd`, `even` or An+B (no `of`); and `:not()` one level
  deep around a compound of simple selectors. Names are ASCII; quoted strings appear only as attribute values.
  Everything else is refused, so no selector argument can sit inside another. AngleSharp must also parse the
  accepted string, and what it builds is cross-checked (supported combinators within the cap, allowed
  pseudo-classes, no `of`). Create and update refuse the rest with 400 `invalid-config`, as they do an invalid
  selector; a stored selector outside the grammar fails its check with the reason, before the page is fetched.
  Matching doesn't backtrack: each step of the selector is matched at most once per element, within 4 million
  element visits, and runs the extraction's time and memory checkpoint every 1,024 visits or 10 ms, whichever comes
  first, so it stops at `ExtractTimeout` on small pages too. A pinned differential fuzz test (generated selectors,
  AngleSharp's own objects read by reflection as the oracle) checks that every accepted selector has no nested
  selector argument and no `of`; it fails loudly if AngleSharp's internals change. It runs 100,000 selectors by
  default and the full million, with the same seed, with `ARXTIC_FUZZ_SELECTORS=1000000`; a malformed value fails it.
- **Secrets on update.** Hidden secret settings are restored only while the destination, as the connector parses it,
  is unchanged (same scheme, host and port; for GitHub the same `owner` and `repo`); otherwise 400 `secret-required`
  with `keys`. Settings whose keys repeat or differ only in case are 400 `invalid-config`.
- **Keys in an address.** In the `url` or `feedUrl` of an API, web page or RSS source, the value of a query parameter that
  lets somebody in, by its name (`key`, `api_key`, `token`, `sig`… : `SourceLinks.ChangeKeys`), is a secret too: stored
  encrypted (C33.2) and returned as `***`. Sent back as `***`, the saved value stays under the same rule; without one,
  400 `invalid-config` asks for it. The rest of the address stays readable.

## C11. Jobs, runs and progress

- **Jobs** are rows in `"UpdateJobs"`: `"Kind"` (`CheckSource`, `RunSection`, `EmbedSnapshot` for retrieval, C43.3,
  `CheckDocument` for weekly checks, C12.3, or `ExportArchive` and `ImportArchive` on their own lane, C48.5),
  `"TargetId"`, `"Trigger"`
  (`Schedule|SourceChange|UpstreamChange|SettingsChange|Manual|FirstFill|Webhook`; hooks and inbound mail are
  `Webhook`, C32), `"RequestedByUserId"`, the
  locking, retry, `"Phase"` and `"Postponements"` columns, and the usage hold that travels with a manual run. A unique
  partial index on `("Kind", "TargetId")` where `"Status"` is Queued or Running allows one active job per kind and target;
  `EnqueueAsync` returns the job doing the work and merges a new request into it. Workers claim jobs with optimistic
  concurrency, keep claiming while jobs are available, and run `Worker:MaxConcurrentJobs` (1–16, default 1) at a time.
  Claiming counts the attempt in the same write. Recovery uses that count and postponement refunds it. While a
  handler runs, its worker writes `"HeartbeatAtUtc"` every quarter of the stuck timeout (no concurrency token covers
  it); a Running job is taken as stuck only once its last heartbeat (else `"StartedAtUtc"`) is older than the timeout,
  so a long job on a live worker is never run twice at once.
  Each outcome checks the status, attempt and postponement counts. A worker that lost its claim cannot overwrite
  a later attempt's outcome or give back its usage hold.
- **Extension points:** job kinds implement `IJobHandler` (which also tells the job stream the job's workspace, may
  give its progress, `{done, total}`, which the stream adds to its events as `progress`, and has `RecoveredAsync` for
  stuck-job recovery); sweeps implement `IScheduledSweep`. Sweeps catch and log per item,
  join `"Workspaces"` and skip deleted ones.
- **Marking.** On a check result with a `SnapshotId` (Unchanged included), every reading input whose
  `live_section_inputs.last_seen_snapshot_id` differs is marked "inputs changed", Add new items entries are recorded
  from that snapshot's `items` (deduplicated by key), and the ID is updated in the same save, so a retried check never
  loses a change. A new input starts from the source's latest successful snapshot, with its item keys seeded as
  Skipped. A run that checks its own sources records what it saw, so the next Unchanged check doesn't mark it again.
- **`due_at`.** Each section stores when its pending change is due: the change time plus
  `LiveSections:DebounceSeconds` for On change, or the next slot at or after the change for Daily and Weekly (in the
  section's IANA zone: a spring-forward gap moves the slot forward by the gap, a repeated hour takes the first). The
  rhythm sweep queues `due_at <= now` in order, leaving out runs that need the model while AI is off or the
  workspace lacks `ai`, so nothing starves behind them. A pending change keeps the reason and requester of its
  highest-ranked cause (Update now, then a content change, then a settings change).
- **Edge changes are serialized per workspace** (an advisory lock): resolving inputs, the cycle check and saving.
  Upstream propagation keeps a visited set and stops at 16 hops.
- **Section writes** use a concurrency token (`xmin`) on `live_sections` and on `suggestions`; taking a pending change
  is a conditional update. Runs, checks and sweeps don't take the workspace's lock, so a person's change to a section
  (`PUT`, `DELETE`) is applied to the section as stored when it saves, read again after a conflict; only a section
  that keeps changing (three tries) answers 409.
- **Create.** Only a definite 4xx from the collab service removes a new section. On a 503, a timeout or a cancel it
  stays unplaced; the placement sweep places it when its node appears, detaches it if none does within 10 minutes, and
  deletes a never-placed detached row after 30 days. A node that appears later re-attaches it (Paused if the
  workspace is at its `live_sections` limit, whoever paused it before, recorded in `live_sections.paused_for_limit`
  for the UI; a person pausing it keeps it and resuming clears it). Runs never re-attach a section.
- **A run** (`SectionRunner`): record the run, take the pending change, gate (`ai` feature, who is charged, the rate
  limit), read the live projection, settle any direct suggestion an earlier run applied but didn't record (from
  `document_applied_changes`), gather inputs and their hash. Unchanged inputs end NoChange with no model call (unless
  Add new items entries are waiting); a run reading only upstream sections that still hold placeholders ends NoChange
  without saving the hash. Then Watch marks stale, naming the inputs that changed since the section was last brought up
  to date, Add new items writes entries, and Keep current asks the model. The run holds usage before any model call,
  digests included, and charges what its calls used once it did something with the answer. A run that fails, or has to
  run again, costs nothing.
- **Blocks sharing an ID.** A run that would edit (not Watch) and finds two of its section's blocks with the same ID
  ends **Skipped** before any model call ("The document is being repaired …"), keeping its change, like a run without
  AI; the collab service repairs the IDs on its next store. Lookups by block ID take the first and never throw.
- **Runs that need the model without AI** (AI off on the server, or a plan without `ai`) end **Skipped** with a
  message saying which ("AI is off on this server.", "AI isn't included in this workspace's plan."). They're never
  Failed, the section never goes Failing, and no SectionFailing notification is sent. The change the run took is
  given back (a first fill becomes a pending change with its requester), so it runs once AI is available; the rhythm
  sweep leaves such sections out meanwhile, so nothing loops. Watch and built-in Add new items runs don't need the
  model and are unaffected.
- **Unlimited usage.** When `WorkspaceEntitlements.UsageUnlimited` is true, both the worker's rate limit and
  the workspace's daily call cap below are waived. Per-run checks and the `ai` feature gate still apply.
- **Rate limit:** 50 model runs a day per requesting user and section, or per section for runs nobody requested,
  counted in each worker process's memory (a known limit: with several workers, each counts its own). Every attempt
  counts once it holds usage, before any model call, so failed calls and retries count.
- **Daily cap per workspace** (`LiveSections:MaxModelCallsPerWorkspacePerDay`, default 500, 0 for none): every
  model call of the workspace's sections and weekly checks (C12.3) is counted before it is made (`ModelCallCaps`), so one
  that fails, and each retry, count. The count starts again at midnight UTC. At the cap a run that needs the model ends **Skipped** and keeps
  its change, like the no-AI rule above (never Failing), the rhythm sweep leaves those sections out, and Update now
  is 402 `limit-reached` with `limit: "model_calls_per_day"`, `max`, and no upgrade link (a server limit).
- **Applying** (`SectionPatchApplier`): each patch is stored as a suggestion before it is sent (with base hashes, and
  `supersedeIds`: the section's own pending suggestions, `AuthorKind = Section`, never a person's, the assistant's or an
  agent's); a 503 is retried with the same ID, and
  `already-applied` counts as success (only listed suggestions gone from the document are then marked Superseded).
  Direct edits that meet a `hash-mismatch` are sent again as a suggestion. A direct patch refused as a
  `large-deletion` (C7; nothing applied) becomes a suggestion under the same ID, saved with `direct` cleared before it
  is sent: its edits and the run's other ones, all `Flagged` with `LargeDeletion` (C8), or `CumulativeDeletion` when
  the ledger below tightened the share. A run whose edits all conflicted is requeued once, then fails, unless people's
  suggestions blocked it (below).
- **Waiting for people's suggestions**. When a run applied nothing and every conflict was `pending-suggestion`
  on blocks held by suggestions that aren't its section's own (a person's, the assistant's, an agent's; a pending ID
  nothing recorded counts too), it ends **Skipped** ("Waiting for 2 suggestions in this section to be reviewed."): not
  retried, never Failing, no SectionFailing, the inputs hash unsaved. Its change is kept with its reason and requester
  but held, not due (`due_at` null, `LiveSection.WaitingForPeople`), so the rhythm doesn't run it again meanwhile. When
  the section's blocks no longer hold anyone else's pending suggestion (after a resolve, a withdrawal, or the orphan
  sweep settling one whose text was deleted), the section is marked inputs-changed once, as the Ask-first rule below
  does, and runs at its rhythm. A new change, Update now, or a change of rhythm runs it before that.
- **The deletion ledger** (`section_deletion_ledger`, Pipeline context: `section_id pk, baseline_words,
  deleted_words, since, updated_at`). A direct patch carries `maxDeletionShare = clamp((AutoDeleteThreshold × baseline −
  deleted) / currentWords, 0, AutoDeleteThreshold)`, where `currentWords` is the section's visible words as the run read
  them (counted as the validator counts them). After an applied direct patch the collab service's `deletion.removedWords`
  is added; a section without a ledger starts one at that patch, from `deletion.totalWords`. So three runs that each
  remove 30% of a section: the second becomes a suggestion flagged `CumulativeDeletion`. A review deletes the ledger: a
  person accepting or rejecting a suggestion or changing settings (including Resume). The guardrail's
  person-edit check (a `hash-mismatch` in a direct patch) starts it again from the words the section showed just
  before the patch. Tool-driven accepts, rejects and settings changes never reset the ledger. Known
  limit: text people type in the editor isn't seen until one of those, so the ledger may be stricter than needed
  meanwhile (more suggestions, never fewer). It is deleted with the section's runs.
- **The document's deletion ledger** (`document_deletion_ledger`, Pipeline context: `document_id pk, baseline_words,
  deleted_words, since, updated_at`). The same rule for agents' direct changes in document scope (C26.3), over the
  document's top-level blocks outside live sections: `currentWords` counts those blocks as read, and collab's document
  scope `deletion` is added or starts it. A person accepting or rejecting a suggestion that holds blocks outside live
  sections resets it; a person's own edits don't. It is deleted with the document.
- **Resolution is tracked by block.** A patch records each edit's own blocks from `editBlocks`; a resolve records
  `resolvedBlocks`. Every accept or reject names blocks to the collab service: those asked for, or for a whole
  suggestion (Accept, Reject, Accept all) its recorded ones (`KnownBlocks`: the patch's blocks and `editBlocks`, and
  what resolving them did), and only ever recorded ones. Marks under its ID in other blocks are left for the orphan
  rules, and never keep it pending. A suggestion with no recorded blocks (its run stopped before recording its patch)
  is never sent to the collab service, which needs blocks: it goes straight to the orphan rules. All blocks accepted → Accepted, all rejected → Rejected, a mix → PartiallyAccepted; Pending while
  any is pending. A per-block call that resolves nothing, and a resolve that loses a race, are 409
  `suggestion-resolved`; blocks that never held the suggestion are 422 `invalid-patch`. A suggestion whose marks are
  gone from the stored document is Orphaned (unless some blocks were accepted). An accept that changed content
  propagates to dependent sections.
- **Add new items entries** (`live_section_items`: Pending, Added or Skipped) are written per run: the section's
  Pending entries plus those its own pending suggestion holds (it is superseded, so they're carried forward), newest
  first, at most 25; a first fill writes the newest 10 and skips the rest. When a patch goes in, every listed entry is
  marked Added with that suggestion; a run that wrote nothing leaves them Pending. A superseded suggestion's entries go
  back to Pending; rejected and orphaned ones become Skipped. While entries wait, the inputs hash isn't saved; a run
  that lowered the count queues one follow-up; in Ask first, resolving a section's last pending suggestion with
  entries still waiting marks it changed once.
- **State** (`SectionStates`, the only place that works it out): the first of these that holds. `Running`; `Failing`
  (the last run failed for good); `ChangesWaiting`; `Stale` (a Watch section's inputs changed); `CannotCheck` (it reads
  no source, one it read was deleted, or one can't be read: never read, or failed twice in a row); `NotFilled` (it holds
  only its placeholder); `UpdateDue` (an input changed and no run has looked yet); `WaitingOnInput` (a section it reads,
  directly or through another, is `ChangesWaiting`); `KeptAsWritten` (someone rejected its update, or chose Keep as it
  is, and the source still says the same); `UpToDate`. `stateReason` says why in a sentence.
  `lastChangedAt` is when an update last went into the text (accepted, or applied directly), never when one was
  suggested.
- **Rejected changes stay rejected.** A run reads what people rejected in the section while the source still holds the
  facts those edits cited: the prompt lists them in `<rejected>` (C9), and an edit that says the same again is dropped
  (`AlreadyRejected`, C8). Once a cited fact is gone from the source, the edit may come back.
- **Undo** takes back the caller's own accept or reject of some blocks for five minutes, while their text is as the
  resolve left it (C7). The suggestion is Pending again, its reason is forgotten, and an accept taken back reaches the
  sections that read this one, as the accept did.
- **Keep as it is** (`POST sections/{id}/keep`) clears a stale section without changing its text.
- **Notifications** (ChangesWaiting, SectionStale, SectionFailing, SourceUnreadable) go to the document's owner (C12.2)
  while they can edit; without one, to the creators of the section and the document who can; without those, to the
  workspace's Owners and Admins (`ResponsiblePeople`). They are listed and marked read only for members who can edit
  content now, and once what one asked for is done, by anyone, it is read for everyone. A section has
  at most one unread notification of each kind per person; `SourceUnreadable` is one per document, sent when a source
  its sections read stops being readable and read once it reads again. An agent's suggestion in a section sends the same
  `ChangesWaiting` (C26.3), with the token's person as its `actor`; the section's own events have none, and a newer
  event replaces the actor with its own, as it does the text (C23.1).
- **Pruning.** Once a day: source snapshots (C10), and finished jobs and section runs older than 30 days, keeping the
  latest of each kind and target.
- **`section_runs`:** `id, section_id, job_id, trigger, status (Running|Succeeded|NoChange|Skipped|Failed), inputs
  jsonb (snapshot IDs and hashes, upstream hashes), inputs_hash, model_name, prompt_tokens,
  output_tokens, suggestion_id null, error null (also the message of a NoChange or Skipped run), started_at,
  completed_at`.
- **Progress stream:** `GET /api/jobs/{jobId}/stream`, an `EventStream` of the shared packages: how the job is now, then
  each change until it ends (read every 1.5 s). Events: `queued`, `checking_sources`, `calling_llm`, `applying`
  (`running` for other kinds), then one of `succeeded`, `no_change`, `skipped`, `failed`. Data: `{jobId, kind, sectionId,
  runId, suggestionId, message, progress}`; `progress` is `{done, total}` for kinds that count (archives, C48.5), and a
  changed count sends an event too. Only members of the job's workspace may follow it, and for a section's run or a
  document's check only those who can read the document (404 otherwise). A person follows at most 10 at once per API
  process, these and the assistant's answers together; the next is 429 `rate-limited`.

## C12. Public API

Routes sit under `/api/workspaces/{slug}`, with the routes for people a document is shared with under `/api/shared`
and `/api/links` (C16.3), public pages under `/api/public` (C21) and the inbox under
`/api/notifications` (C23), the assistant under `/api/workspaces/{slug}` (C28), and the
MCP server at `/mcp` (C27), connected accounts and the connector catalog (C31, C33), source hooks and Check now
(C32, C34), and embeds (C42); [workspaces.md](workspaces.md#api) lists every route, who may
call it, and [every problem type](workspaces.md#problems). JSON is camelCase and enums are PascalCase strings. Create
and update return the entity; deletes return 204. A resource of another workspace is 404; a Viewer changing anything
is 403.

```ts
type UserRef = { id, name };
DocumentSummary = { id, projectId, title, updatedAt, lastEditedAt, lastEditedBy: UserRef|null, liveSectionCount,
                    changesWaiting /* pending suggestions */, staleSections /* stale, not detached */, deletedAt|null,
                    review: DocumentReview|null /* C12.2 */, templateKey|null /* the template it was made from */,
                    restricted: boolean /* C16.9 */ }
Document = DocumentSummary & { brief|null, createdBy: UserRef, createdAt, access: 'View'|'Comment'|'Suggest'|'Edit' }
Version = { id, number, reason, name|null, summary|null, createdAt, editors: UserRef[], suggestionId|null }
FileRef = { id, url, name, contentType, size }
SearchHit = { documentId, projectId, title, snippetHtml /* only <mark> tags */, updatedAt /* last edit */ }
SearchResults = { hits: SearchHit[], corrected: string|null /* the words searched for instead */ }
DocumentStar = { documentId, starredAt }   // C12.1
LiveSection = { id, documentId, title, instruction, mode: 'KeepCurrent'|'AddItems'|'Watch',
  changes: 'AskFirst'|'ApplyAutomatically', rhythm: { kind: 'OnChange'|'Daily'|'Weekly', time?: 'HH:mm',
  weekday?: 'Monday'…'Sunday', timezone }, addPosition: 'Top'|'Bottom', status: 'Active'|'Paused'|'Detached',
  state: 'UpToDate'|'KeptAsWritten'|'UpdateDue'|'WaitingOnInput'|'ChangesWaiting'|'Stale'|'CannotCheck'|'NotFilled'|
    'Running'|'Failing' /* C11 */,
  stateReason|null, nextRunAt|null /* when the pending change runs */, inputs: SectionInput[],
  checkedAt|null /* all it reads outside Arxtic was checked since then; null while one source never was, or there is nothing to check */, lastRunAt|null, lastChangedAt|null, pendingSuggestionIds: string[] }
SectionInput = { kind: 'Source'|'Section', sourceId?, sectionId?, name, enabled }   // in order: the first counts when they disagree
Suggestion = { id, documentId, sectionId|null, author: { kind: 'Section'|'Assistant'|'Agent'|'Person', userId|null, name },
  summary, status: 'Pending'|'Accepted'|'Rejected'|'PartiallyAccepted'|'Superseded'|'Orphaned', createdAt,
  resolvedAt|null, resolvedBy: UserRef|null, edits: SuggestionEdit[], blocks: string[] /* its recorded blocks still pending */,
  rejectReason: 'Wrong'|'NotRelevant'|'SourceWrong'|'KeepWording'|null,
  alsoShownIn: number /* other documents that show its section, whole or as a live value; 0 for guests and once decided */ }
SuggestionEdit = { block, op, verdict: 'Ok'|'Flagged', reasons: string[], citations: Citation[],
  status: 'Pending'|'Accepted'|'Rejected'|'Conflict', blocks: string[] /* its target, or those it inserted */,
  conflictReason|null /* why it couldn't be applied: C3's conflict reasons */,
  markdown|null /* what it writes, while it waits; a person's as plain text; null for a deletion */ }
WaitingChanges = { total, changes: { document: { id, title, projectId }, section: { id, title }|null, suggestion: Suggestion,
  changes: C5 `changes` of the suggestion }[] }
Citation = { sourceId|null, sectionId|null, name, quote, url|null, fetchedAt|null, verified,
  disagrees /* it says something else than the change (C8) */ }
SectionRun = { id, sectionId, trigger, status, startedAt, completedAt|null, model|null, tokens, suggestionId|null, error|null }
Notification = { id, kind, documentId, text, by|null, quote|null, place|null, url|null, createdAt, readAt|null }   // C23
TemplateSummary = { key, name, description, sections: [{ ref, title, mode }],
                    inputs: [{ slot, label, connector, fields, hint, sameAs, optional, defaults|null, sourceId|null }], requires, available,
                    sample|null /* the `templateKey` of its sample (C14) */,
                    scope: 'BuiltIn'|'Workspace', id|null, createdBy: UserRef|null, createdAt|null, canManage,
                    leftOut|null }   // C44; a workspace's own: C14.1
Source = { id, projectId, connectorType, name, connectionConfig|null /* secret settings and an upload's text left out, C10 */, hasToken,
  healthStatus: 'Unknown'|'Healthy'|'Unhealthy', lastError|null, lastFetchedAtUtc|null /* last tried */,
  lastReadAtUtc|null /* last read */, createdAtUtc, updatedAtUtc, checkInterval, nextCheckAt|null, lastChangedAt|null,
  hook: { enabled, mode, lastReceivedAt }|null /* C34.2 */, inboundAddress: string|null /* C40.1, editors only */,
  // only GET one source: the first 400 characters of what was last read, and the sections that read it
  preview?: string, readBy?: { document: { id, title, projectId }, section: { id, title } }[] }
WorkspaceSourceRow = { source: Source, project: { id, name, archivedAt|null } }   // GET /api/workspaces/{slug}/sources
```

Notes on behaviour clients rely on:

- `GET sources` (under the workspace) lists every source of its projects, archived ones included, in one query: the
  most recently changed first, then sources that never changed by name. Any member reads it; an Email source's
  `inboundAddress` follows the caller's role as in a project's list.
- An uploaded document's (`StaticDoc`) `connectionConfig` leaves out its text (`parsedContent`, up to a few megabytes)
  in every response. Its settings never change on update: whatever `connectionConfig` a `PUT` sends, the stored one
  stays (a new upload is a new source).
- `GET documents?projectId=&q=&deleted=&limit=` lists the most recently edited first (`COALESCE(last_edited_at,
  updated_at)`): `q` keeps titles that contain it (case-insensitive, `%` and `_` are text), `deleted=true` lists the
  trash instead, and `limit` (1 to 200) keeps the first that many; all of them without it. Home asks for the 8 it
  shows, the editor's pickers for a page of title matches. A document in the trash is read-only: `access: 'View'`,
  view-only collab tokens, and 409 to changes.
- `POST documents` takes `{projectId, title, content?: {markdown} | {templateKey, inputs, timezone?}}` and answers 201
  with `Location`. If the collab call fails, the document row is removed again.
- `POST documents/{id}/duplicate` takes `{projectId?, title?}` (both optional: the original's project, and "Copy of"
  its title cut to 200 characters) and answers 201 `Document` with `Location`, for Members and above (403 for a
  Viewer; 404 for a project of another workspace). The copy is made from collab's reader view of the whole document
  (C7 `render?view=reader`, so pending insertions are left out and pending deletions kept), through the same path as
  `POST documents` (a failed collab call removes the row, its files and stored objects again). Each live section whose
  node is in that view is copied with a new ID: title, instruction, mode, rhythm, add position, inputs (section inputs
  pointing at a section of the same document follow it to its copy), status and stale reason, with `changes:
  AskFirst`. A section that is behind (it had pending suggestions, a run going or inputs changed since its last run)
  is marked inputs-changed with no inputs hash, so its next run asks the model again; its queued Add new items entries
  are copied, those of a pending suggestion back to Pending. A node whose section isn't copied is unwrapped. Images of
  the workspace's documents become files of the copy (402 `limit-reached` with `limit: "storage_mb"` past the
  workspace's storage); `sectionEmbed` nodes keep pointing at their sections. The brief and the template key are
  copied; comments, versions, shares, the link, the public page and people's stars and visits are not, and the
  mentions in it are recorded as already notified. 409 for a document in the trash; 402 `limit-reached`
  (`live_sections`) when the copies wouldn't fit; 10 a minute per person (429).
- `PUT documents/{id}` takes `{title?, brief?, projectId?, previousTitle?, previousBrief?}`. The previous values are what
  the person started from. They are checked under a row lock before saving. A mismatch returns 409 `document-changed`
  with the `current` value. The editor waits for a choice before sending more edits to that field. If the database
  connection drops during commit, a retry checks whether the saved header matches without reapplying the edit.
- `POST documents/{id}/template` takes `{name, description?}` and answers 201 `TemplateSummary` with `leftOut` and
  `Location: …/templates/{id}`; `PUT templates/{id}` takes the same and answers 200 `TemplateSummary`; `DELETE
  templates/{id}` answers 204 (C14.1).
- `POST documents/{id}/sections` takes `{title, instruction, mode, changes, rhythm, addPosition?, inputs, placement}`,
  where `placement` is `{wrapBlocks}`, `{afterBlock}`, `{clientInserted: true}` or empty (the end). With
  `clientInserted` the editor inserts the `liveSection` node itself once it has the ID ("Keep this current"). Defaults:
  Keep current, Ask first, On change in UTC, Top. A missing title is taken from the first heading it wraps, else "Live
  section". 402 `limit-reached` with `limit: "live_sections"`; 422 `dependency-cycle` with `sectionId`.
- `PUT sections/{sid}` takes the same fields plus `status: Active|Paused`; resuming checks the limit. A change of
  instruction, mode, add position, inputs or their order is recorded as `SettingsChange` only when a value really changed.
- The worker deletes a document for good once it has been in the trash for 30 days (`DocumentPurgeSweep`).
- Permanent deletion claims a trashed document before unloading it. Restore racing a purge returns 409.
  If cleanup is interrupted, the worker finishes it once the claim is 10 minutes old (the same sweep), or repeat
  permanent deletion. Section IDs and file keys remain until their cleanup succeeds. Workers claim one row at a
  time with `FOR UPDATE SKIP LOCKED` and use a separate database context for each deletion.
  A missing or unavailable object store returns 502 for documents with stored files. Restore store access, then retry deletion.
- `POST sections/{sid}/run` answers 202 `{jobId, followUp}`. A run that needs the model is refused up front (404
  `feature-disabled` with AI off, 402 `feature-not-included`, 402 `usage-limit`, 402 `limit-reached` with `limit: "model_calls_per_day"`); a
  detached section is 409 `section-detached`. A paused section, whatever paused it, is 402 `limit-reached`
  (`live_sections`) while the other non-detached sections fill the limit, as resuming it is.
  A queued run changes its requester and usage hold together. If a worker has claimed it, the request becomes
  a follow-up unless the section is paused (409). Any new hold is given back. Repeated concurrent changes can return 409 `Conflict`.
- `GET documents/{id}/suggestions` is newest first; below Comment level (a Viewer without a share, everyone while
  the document is in the trash) only resolved suggestions. A suggestion's `author.kind` is `Section` for a live
  section's run, `Person` for a person's suggestion (C20.4, `sectionId` null), and `Agent` or `Assistant` for the tools
  (C26, with the section's ID when they edit inside a live section).
- `GET documents/{id}/versions/{vid}` returns `{version, content, markdown}`. Below Edit, `content` is the accepted
  view (C3) of the stored JSON; editors get it whole. Viewers' browsers never receive pending suggestions: their collab
  connection is the reader document (C18).
- `POST suggestions/{id}/accept|reject` take `{blocks?}` (from `Suggestion.blocks`); only the suggestion's recorded
  blocks are ever resolved (C11). `POST sections/{sid}/suggestions/accept-all` accepts a section's pending suggestions
  oldest first. The web app shows a suggestion's blocks on its card and in the Changes tab only when they are both in
  `Suggestion.blocks` and hold it in the document.
- `POST suggestions/{id}/undo {blocks}` takes back the caller's own accept or reject (C11; 409 `undo-expired` when it
  can't any more), and `PUT suggestions/{id}/reason {reason}` says why it was rejected (C9).
- `GET review?limit=` (Edit) is the review page: `WaitingChanges`, at most 100, the document with the newest change
  first and within it the oldest change. `limit=0` only counts, for the sidebar. Documents in the trash and archived
  projects are left out, and so is a suggestion its document doesn't hold (yet).
- `GET health` (Edit) is the health page: `{sources, sections, documents}`, at most 100 of each, without documents in the
  trash and archived projects. `sources` can't be read (`reason`, `lastReadAt`, and the sections that read them in
  `readBy`). `sections` are active and `Failing`, `Stale`, `NotFilled` or `CannotCheck` (C11), with the reason; one whose
  source can't be read is only in that source's `readBy`. `documents` are `DocumentSummary`s that are overdue for review
  (the longest due first), then those with live sections and nobody who reviews them.
- `POST documents/{id}/review-request` (any member, 10 a minute) sends `ReviewRequested` (C23) to the people C11 names;
  409 when nothing waits.
- `GET search?q=&projectId=&editedBy=&editedAfter=&waiting=&related=` answers `SearchResults`: each whitespace-separated
  term is a quoted tsquery literal (so `v0.3.0` or `report.pdf` match as written and operators are inert), every term
  must match, the last also as a prefix; at most 50 hits, title matches ranked first. The stored vector, the title, the
  headline and the query turn `<` and `>` into spaces (`translate(…, '<>', '  ')`), so text that looks like a tag is
  found by its words. When nothing matches, each word of four letters or more that no document of the search has gives
  way to the one spelled most like it (one letter apart up to five letters, two for longer words; never one with a
  digit), and the search runs once more. `corrected` says what it looked for, when that found something. `editedBy` is
  who edited last, `editedAfter` when, and `waiting=true` keeps the documents with changes the caller may decide on
  (none for a Viewer). `related=true` answers documents that say it in other words instead (C43.5).
  Per person, up to 90 text searches and 12 related searches per minute. To suggest spellings, Arxtic samples at most
  25,000 lexemes from the 500 most recently updated documents the person can read within the filters.
- `POST documents/import` takes Markdown, HTML or a Word file (`.docx`, recognized by its bytes: a ZIP whose
  `[Content_Types].xml` declares the Word main part; anything else is 415). Word files have their own cap,
  `Documents:MaxDocxImportBytes` (10 MiB, at most 20 MiB; 413 `file-too-large`); Markdown and HTML stay at 2 MiB. A
  Word file's images are stored as files of the new document (an image type by its bytes, at most
  `Storage:MaxFileBytes`; others are left out) and the answer is `Document & {warnings: string[]}`. `GET
  documents/{id}/export?format=docx` (and the shared route) answers the accepted view as
  `application/vnd.openxmlformats-officedocument.wordprocessingml.document`, `<title>.docx`, with the images the
  document shows that the caller may see, at most 20 MiB of them (C24.2).
- Files: the type is read from the bytes (PNG, JPEG, GIF, WebP, PDF, UTF-8 text, Markdown, CSV; everything else,
  SVG included, is 415), stored names get the detected type's extension, and downloads carry `nosniff` and
  `Content-Security-Policy: default-src 'none'; sandbox` (images inline, the rest as attachments). `FileRef.url` is an
  authenticated API route; the editor shows images through signed URLs instead (C22), so an `<img>` needs no bearer
  token.

### C12.1 Starred and recent documents

Each person's own, per workspace, for anyone who reads the document there (Viewers included; guests have neither):

- `GET documents/starred` lists the caller's starred documents as `DocumentSummary[]`, the latest star first;
  `GET documents/recent?limit=` the documents they opened last, the latest visit first (`limit` 1 to 50, 20 by
  default; 400 outside). Both leave documents in the trash out and are 404 to non-members.
- `PUT documents/{id}/star` answers 200 `DocumentStar`; starring again keeps the first star and its time.
  `DELETE documents/{id}/star` answers 204, starred or not. A document in the trash can't be starred (409, unless it
  already was) and keeps its star for when it is restored. At most 200 stars per person and workspace (409 past it).
- `POST documents/{id}/visits` answers 204: the editor sends it once the document has loaded, and nothing else
  records visits. A visit to a document in the trash is ignored. Each person keeps their latest 100 visits per
  workspace; older ones are dropped as new ones come.
- Stars and visits are rows in the Documents context (`document_stars`, `document_visits`, keyed by user and
  document), removed with the document; `IPersonalDocumentRepository.DeleteForUserAsync` removes a person's.

### C12.2 Document reviews

Live sections keep parts of a document current; a review is the human half: a member who owns the document, how often
it should be checked, and who last checked it and said it is right.

```ts
DocumentReview = { state: 'Verified'|'Due'|'Overdue', dueAt, owner: UserRef|null, intervalDays,
  intervalSource: 'Document'|'Project'|'Default', verifiedAt|null, verifiedBy: UserRef|null,
  changedSinceVerified /* people edited it after verifiedAt */ }
DocumentReviewDetail = { documentId, review: DocumentReview|null, intervalDays|null /* the document's own */,
  projectIntervalDays|null, effectiveIntervalDays, intervalSource, verifications: Verification[] /* newest 50 */,
  checkedAt|null /* C12.3 */, canVerify, canAssign }
Verification = { id, verifiedBy: UserRef, note|null, verifiedAt }
ProjectReviewSettings = { projectId, intervalDays|null, defaultIntervalDays /* 90 */, weeklyChecks /* C12.3 */ }
```

- **Reviewed.** A document is reviewed once it has an owner or someone verified it; until then `review` is null and
  nothing is due. The interval is the document's own, else its project's default, else 90 days (1 to 730; anything
  else is 400). `dueAt` is an interval after `verifiedAt`; a document with an owner that was never verified is due
  from when the owner was set. `state` is `Verified` before `dueAt`, `Due` from it, and `Overdue` 7 days after it.
  `changedSinceVerified` compares `documents.last_edited_at` (C4: only people's edits, never a live section's run or
  an accepted suggestion's author) with `verifiedAt`.
- **`GET documents/{id}/review`** answers `DocumentReviewDetail` to members who read the document. A person who left
  or whose account was erased is shown as an unknown user, in the history and as `verifiedBy`.
- **`POST documents/{id}/review/verify {note?}`** (members who can edit the document: Members, Admins and Owners)
  records a verification now, with an optional note (at most 500 characters), and answers `DocumentReviewDetail`. It
  marks every unread `ReviewDue` notification of the document read. 10 a minute per person and document, then 429.
- **`PUT documents/{id}/review {ownerUserId, intervalDays}`** (Owners and Admins) sets both fields as given: a null
  owner is nobody, a null interval is the project's. The owner must be a member who can edit (not a Viewer, not a
  guest; 400 otherwise). A new owner starts afresh: a document never verified is due from now. Answers
  `DocumentReviewDetail`.
- **`GET projects/{projectId}/review-settings`** (members) and **`PUT {intervalDays, weeklyChecks}`** (Owners and
  Admins; a null interval is the built-in 90 days) answer `ProjectReviewSettings`.
- Both changes are refused for a document in the trash (409 `document-in-trash`); a Viewer is 403, and other
  workspaces' documents are 404. Guests never call these routes: `SharedDocumentDetail.review` (C16.4) shows them the
  state only.
- **Reminders.** The worker's `ReviewReminderSweep` (every `Worker:SweepIntervalMs`) sends the owner a `ReviewDue`
  notification (C23.1) once when a review falls due and once more when it is overdue, for each due date. It records
  the reminder (`reminded_due_at`, `reminded_stage`) with a conditional update before sending, so two workers send it
  once, and the inbox keeps one unread `ReviewDue` per person and document, refreshed by the overdue one. An owner who
  can no longer edit the document (they left, or became a Viewer) and a document in the trash are skipped. Titles: "Review
  <title>: you own it, and it hasn't been verified yet" or "<title> still hasn't been verified" when it never was,
  else "<title> is due for review" or "<title> is overdue for review"; the body gives the last verification's date and
  the due date, and says when people edited it since.
- **Elsewhere.** `DocumentSummary.review` and `Document.review` (members), `SharedDocumentDetail.review` (guests),
  `GET needs-review` (the caller's own documents whose review is `Due` or `Overdue`, besides, for those who edit, changes waiting and stale
  sections), `PublicPageView.lastVerifiedAt` (C21: the date only, never a name), and the MCP `list_documents` tool
  (C26.2: the state and its dates, no names).
- **Tables** (Documents context): `document_reviews` (`document_id` pk and foreign key with cascade, `workspace_id`,
  `owner_user_id`, `owner_since`, `interval_days`, `verified_at`, `verified_by_user_id`, `reminded_due_at`,
  `reminded_stage`, `created_at`, `updated_at`), `document_verifications` (`id`, `document_id` with cascade,
  `workspace_id`, `user_id`, `note`, `verified_at`) and `project_review_settings` (`project_id` pk, `workspace_id`,
  `interval_days`, `weekly_checks`, `updated_at`). Erasing an account ([workspaces.md](workspaces.md#deleted-accounts-and-teams)) removes the person as owner everywhere
  and their Personal workspace's project settings; their verifications stay, by an unknown user.

### C12.3 Weekly checks

A project with `weeklyChecks` (off by default) has its documents compared with its sources once a week, as the
assistant's `check` (C28) does when somebody asks: what a source contradicts outside live sections is corrected in one
suggestion.

- **When.** `WeeklyCheckSweep` queues a `CheckDocument` job (C11) for one document per workspace at a time, and at most
  one an hour, so live sections never wait behind a big project. A document is due when it has text, nobody edited it in
  the last hour, its project has a source that was read, and it was never checked, or it or a source changed since a
  check a week ago or longer. One whose last corrections still wait is left out, and one whose check failed is tried
  again the next day. The sweep does nothing while AI or the assistant is off, the plan lacks `ai`, or the workspace
  reached live sections' daily cap (C11), which these model calls count toward.
- **Who.** The workspace's longest-standing Owner is charged, as for a run nobody asked for. The suggestion is an
  agent's without a person: `author: {kind: "Agent", userId: null, name: "Weekly check"}`. The people responsible for
  the document get `ChangesWaiting` (C23). The request isn't stored, so it is in nobody's conversation.
- **Rejected corrections** stay rejected while the source says the same (C11), also those of the assistant and of agents.
- **Sources** of such a project are read at their own interval even when no live section reads them.
- The finished job is the record: `DocumentReviewDetail.checkedAt` is when the latest one that succeeded ended.

### C12.4 Weekly reports

A document can have a weekly report: at a set day and time a dated version of it goes into its history, and the readers
chosen for it are told what changed since the last one. No model is called.

```ts
WeeklyReport = { weekday, time /* HH:mm */, timezone /* IANA */, readers: string[] /* user ids, 1 to 50 */, nextAt }
WeeklyReportDetail = { report: WeeklyReport|null, people: UserRef[] /* who it can go to */, you /* your id */, lastReportAt|null }
```

- **`GET`, `PUT` and `DELETE documents/{id}/report`** are for members who can edit the document. `PUT {weekday, time,
  timezone, readers}` answers the report. A reader is a member who can open the document, else 400. `DELETE` stops it;
  the reports made stay.
- **Table** `weekly_reports` (Documents context): `document_id` pk (cascade), `weekday`, `time`, `time_zone`,
  `reader_user_ids`, `next_at`, `told_version_id` (the report its readers have heard of). Erasing an account takes the person out of the readers. A copy of a document has none.
- **Making one.** `WeeklyReportSweep` moves `next_at` five minutes on before it starts, so one worker has it, and to the
  next slot when it is done; one that fails is tried again for a day. The version has the reason `Report` and the name
  "Report of 21 December 2026". Its `summary`, written by collab, names the headings under which blocks were added,
  changed or removed since the last `Report` (`changedHeadings` in doc-core; at most five), says that nothing changed, or
  is null for the first. An attempt after the version was made goes on with that version, and its readers hear of it once.
- **Who hears.** The readers who can still open the document as members, which Accounts is asked about first, by a `WeeklyReport` notification (C23) and by an
  email of its own through Accounts, with the summary, the suggestions applied since the last report and a link to
  `?panel=history&version=<id>`. The project's channel gets the event `report` (C47).
- **Skipped until the next week:** a document in the trash or in an archived project, and a workspace whose plan lacks
  Arxtic.
- In the History tab a report is compared with the report before it.

## C13. Settings

Accounts, the instance's name and look, links, features, proxies and rate limits are the settings every app has
([Shared settings](shared-settings.md)). Arxtic's own, with their defaults and ranges, are in
[configuration.md](configuration.md), and what a plan includes is in [workspaces.md](workspaces.md#arxtics-keys). Each
setting has a default that keeps startup working. An optional integration is never required at startup, and an empty value
counts as unset, because Compose and the chart pass unset settings as empty strings. The collab service reads environment
variables with the backend's `Section__Key` names.

`GET /api/config` (anonymous) tells the web app what it needs before it starts: `app {name, version}`, `signIn
{authority, clientId}`, `account` (links to the account center), `customization` (look, menus, links, features),
`bugReports` (whether bug reports are open), `textOnlyBugReports` (skip screenshots, logs and page details),
`supportAnswersBugReports` (Support takes them, not a mailbox) and Arxtic's own `settings: {ai: {models}, assistant, answers,
hooks, connectors: {available, githubApp}}`.

## C14. Templates

`templates/<key>.json`, embedded in the backend and checked when first loaded:

```json
{ "key": "battlecard", "name": "Sales battlecard", "description": "…", "brief": "…",
  "markdown": "Intro…\n\n<!-- live:pricing -->\n## Pricing\n\n_Arxtic fills this in._\n<!-- /live -->\n…",
  "sections": [{ "ref": "pricing", "title": "Pricing", "instruction": "…", "mode": "KeepCurrent",
                 "changes": "AskFirst", "rhythm": { "kind": "OnChange" },
                 "inputs": [{ "slot": "pricingPage", "label": "Pricing page URL", "connector": "WebPage" }] }] }
```

A section input is either a source slot (`slot`, `label`, `connector`, the config `fields` a form asks for, optional
`name`, config defaults, check interval, `hint`, `sameAs` and `optional`) or another section of the template (`section: "<ref>"`). A
slot that several sections read is one source, and each of them must describe it the same way. `sameAs` names an earlier
slot with the same connector and fields, itself without `sameAs`: the gallery (`GET templates`, each input's `sameAs`)
fills this slot's fields from that one unless the person unticks "Same as …" (Release notes' releases take the commits'
repository). The request still names every slot, except an `optional` one it leaves out: then the document goes without
the sections that read nothing else, and without their text. Each section's heading in `markdown` should equal its
`title`, so Add new items treats it as the title (C8).

**Samples.** `templates/samples/<key>.json` has the same format and the key `sample:<key>`, which `POST documents` takes
like any other. Its sections already have text, and every slot is a Manual source whose text is in the slot's `config`
and names one fact the document doesn't have yet, so its first run is an ordinary change. It needs no `inputs`.
`GET templates` doesn't list samples: a template's `sample` names its own.

**Creating from a template:** `POST documents` with
`{projectId, title, content: {templateKey, inputs: {"<slot>": {sourceId} | {connector, config}}, timezone?}}`:

1. Every slot is checked first; an unknown template, a missing (and not optional) or malformed slot, or an unknown time zone is 400, and
   the `live_sections` limit is checked for all the template's sections (402). A slot that makes a new source is 400
   too when its connector isn't set up, or reads through an account the project hasn't connected (C44). Either way
   nothing is created.
2. New sources are created in the document's project through the sources commands, with the template's config
   defaults merged in and the check interval raised to the floor in force. A source is called the slot's `name` (else
   its label); when the project already has a source of that name (ignoring case, counting those made in the same
   request), it's `<name> (<document title>)`, then `<name> (<document title>) 2` and so on, within 200 characters.
3. The `live:<ref>` markers get real section IDs, and the collab service creates the document.
4. The sections are created. Daily and weekly rhythms use `timezone` (an IANA ID; the web app sends the reader's, when
   the browser reports a supported one), UTC when it's omitted.
5. Every section with sources or upstream sections is queued for its first fill, so a Watch section that reads only
   another section records its baseline at once and goes stale on the first upstream change.

If a later step fails, the new document and sources are removed again. The response is the document (C12) with
`createdSources`: `[{slot, sourceId, name, connectorType, inboundAddress}]`, one per source made, where an inbound email
source carries its address (null otherwise), so the web app shows it before opening the document. A request that made
no source has an empty list.

**Without AI** (server AI off, or a plan without `ai`), live sections can still be created: in the web app Keep current
is disabled and Watch is the default, and Add new items uses the built-in format (an Add new items section created
without AI gets no instruction, and switching one to Add new items clears it). Actions that need the model are
hidden.

The built-in templates are five for one use each, with a sample (`battlecard`, `help-article`, `vendor-register`,
`investor-update`, `runbook`); project status, research digest, topic tracker, web page brief and repository guide
(`readme`, `tree` and `commits` slots, GitHub, the last two `sameAs: readme`); and the six of C44
([ARXTIC.md](writing.md#templates)).

**A link to a template,** `/templates/<key>`, opens its form in the workspace the reader used last, after signing in when
they have to. The gallery's forms and samples need a project: a workspace without one gets "Getting started" first, as
Home's first question makes it.

**Home's first question** makes documents from three of them: a GitHub repository's address makes a repository guide, any
other address a web page brief (`page` slot, a WebPage source, or an Rss one for a feed's address), and **Show me a
sample** the battlecard's sample. Home asks until the workspace has a document whose `templateKey` doesn't start with
`sample:`.

### C14.1 A workspace's own templates

A Member or above saves a document as a template of its workspace (`POST documents/{id}/template`, `{name,
description?}`; the editor's More menu, "Save as template…"). Table `workspace_templates` (LiveSections context):
`{id, workspace_id, name, description, brief, content jsonb, sections jsonb, source_document_id, created_by_user_id,
created_at, updated_at}`, at most 100 per workspace (409 past that).

- **What's kept:** collab's reader view of the document (C7 `render?view=reader`: the accepted text, without pending
  suggestions or comments) as ProseMirror JSON, at most 4 MiB (413 `template-too-large`), and the brief. Each live
  section whose node is in that view becomes a template section in C14's format, its `ref` the section's ID: title,
  instruction, mode, changes, rhythm (kind, time and weekday; a new document takes the reader's time zone), add position
  and enabled inputs. An input from another section of the same document stays a section input; one from another
  document's section, or a source that's gone, is left out, and the answer's `leftOut` counts them. Each source read
  becomes one slot (`source1`, `source2`… in the order the sections read them), labelled and named after the source,
  with its connector and check interval, its settings without anything secret (C10's redaction: secret keys and every
  header value) as config `defaults`, its top-level text settings of at most 2,000 characters as the `fields` a form
  shows, filled in (`defaults` in the gallery), and the source's ID (`sourceId`), which the form offers first when the
  project has it. A source whose settings held a secret has a `hint` that says so. Images of the document's files are
  copied as files of the workspace (with no document; 402 `limit-reached`, `storage_mb`, past the workspace's storage),
  so they outlive the document; the workspace's own files are shown as they are. Comments, versions, shares and
  people's stars are not kept.
- **The gallery:** `GET templates` lists the built-in templates, then the workspace's, newest first, with `scope:
  'Workspace'`, `id`, `createdBy`, `createdAt` and `canManage`: true for its maker while they can edit content, and for
  Owners and Admins. Its `key` is `workspace:<id>`.
- **Creating from one:** `POST documents` with that `templateKey` works as C14 describes, for the template's own
  workspace only (another workspace's key is 400 "There is no template"). The sections get new IDs, and the content's
  section nodes follow them; mentions in the text are recorded as already notified. The template key is kept on the
  document, and a connector's sign-in started from the template's form comes back to it (C33.4's state accepts
  `workspace:<id>` keys).
- **Renaming and deleting:** `PUT templates/{id}` (`{name, description?}`: a name of 1 to 100 characters on one line, a
  description of at most 500) and `DELETE templates/{id}`, for its maker (while they can edit content), Owners and
  Admins; 403 for anyone else in the workspace, 404 for another workspace's. Documents made from a template keep what
  they got; files it copied stay files of the workspace. A Personal workspace's templates are erased with the account.
- Saving shares duplicating's rate limit (10 a minute per person, 429), since both render a whole document.

## C15. Stub model

`test/stub-model/server.mjs` is a deterministic, dependency-free OpenAI-compatible server for the end-to-end stack.
It answers `POST /v1/chat/completions` for the model `e2e-arxtic` (other models get 404 `model_not_found`) and parses
the C9 prompt markup. The eval's in-process stub (`StubAiClient` in `eval/Arxtic.Eval`) follows the same rules.

- **`block_patch`** (any `json_schema` other than `source_excerpts`): a C8 patch with one edit, with no digits in it,
  and the section read the way C8 reads it:
  - **The title heading.** The section's title is the prompt's `Section: ` line, with `&amp;`, `&lt;` and `&gt;`
    unescaped. Block 0 counts as the title when it is a heading whose plain text, with whitespace collapsed, equals the
    title case-insensitively, as C8's `SectionLayout` compares the projection's block text. The stub reads the plain
    text from the heading's Markdown: without the leading `#`s, emphasis, strikethrough, highlight and code
    delimiters, `<u>` tags, link and image syntax (their text kept) and backslash escapes, then C2-normalized. So
    `## **Pricing**` is the title `Pricing`.
  - **In a Keep current section:** a `replace` of the first content block after the title heading, preferring a
    placeholder paragraph (`_Arxtic fills this in._`, `*Arxtic fills this in.*` or empty), with
    `Updated by the stub model, run <word>.`. If the section holds only its title heading, the edit is an
    `insert_after` of that heading instead.
  - **In an Add new items section:** an `insert_after` of the section's last block with `- Stub item <word>`.
  - **Citation:** the first whole line of the `s1` source's text, read only from the sources after `</section>`, cut
    at a word boundary to 8–200 characters, so it verifies (C8 rule 1) and the verdict is `Ok`. Without such a line (a
    section reading only other sections) the edit has no citation and is `Flagged` (`NoCitation`).
  - A prompt with no `<section>` gets `changed: false`.

  `<word>` is a letter counter (`aa`, `ab`, … `zz`, `baa`, …) of the patch calls for that section, so every run's text
  differs and runs of other sections don't affect it.
- **`source_excerpts`:** `{"excerpts": "<the first line of the source>"}`, a string.
- **`assistant_step`:** the assistant's steps (C28.6).
- **`workspace_answer`:** Ask your workspace's answer (C49.6).
- **`POST /v1/embeddings`**, for the model `e2e-arxtic-embed`: deterministic vectors for retrieval (C43.7).
- Anything else gets plain text, `Stub reply #<n>.`
- Usage is always 1,000 prompt and 200 completion tokens.
- `GET /_calls` lists every call (`seq`, `at`, `model`, `schema`, `section`, `n`, `prompt`, `content`), oldest first,
  filtered by `?schema=` (schema name), `?section=` (section ID) and `?since=<seq>`. `GET /health` is the health check.
- **Binding:** the server listens on `STUB_HOST`, default `127.0.0.1` (not `HOST`, which shells may export with the
  machine's name), and `PORT`. The e2e compose overlay sets `STUB_HOST=0.0.0.0` inside its container and publishes
  the port on loopback only.
- **Known limit:** the eval's in-process stub still compares the heading's Markdown, so a title heading with inline
  Markdown (`## **Pricing**`) isn't a title to it. The eval's fixtures and the templates have plain headings, so the
  two stubs agree on all of them.

How to run it and the scenarios that use it are in [test/e2e/README.md](../test/e2e/README.md).

## C16. Access: levels, shares, links and guests

### C16.1 Access levels

`DocumentAccessLevel` is `View < Comment < Suggest < Edit`. Someone at Suggest changes a document only through
suggestions of their own (C20), which someone at Edit accepts or rejects. Each person has one effective level per
document, decided in one place, `IDocumentAccessResolver` (Application, `Documents/DocumentAccess.cs`):

```text
base   = workspace role:  Owner | Admin -> Edit;  Member -> Edit;  Viewer -> View;  not a member -> none
         a restricted document (C16.9): Owner | Admin -> Edit;  anyone else -> none
grant  = the highest of the person's active shares on the document:
           Direct share          -> share.access
           Group share           -> share.access (one row per person in the group, C16.8)
           Link share            -> min(share.access, link.access), only while that link is the document's
                                    current Signed link, not revoked and not expired; otherwise nothing
         a guest or a Viewer               -> at most Suggest
level  = max(base, grant)
then:
  a guest, and the document is in the trash  -> none
  anyone, and the document is in the trash   -> at most View
  the workspace is deleted, or doesn't include Arxtic -> none
```

- **Nobody edits whose role doesn't.** A share raises a guest or a Viewer to Suggest at most. A share at Edit has an
  effect only on a restricted document, for a Member.
- `none` answers **404**, never 403, so a document's existence isn't revealed. A member whose level is too low for an
  action gets 403.

| Person | No share, no link | Direct share at Suggest | Signed link at View | Document in the trash |
|---|---|---|---|---|
| Owner, Admin | Edit | Edit | Edit | View |
| Member | Edit | Edit | Edit | View |
| Member, restricted document | none (404) | Suggest | View (after redeeming) | View with a share, else none |
| Viewer | View | Suggest | View | View |
| Viewer, restricted document | none (404) | Suggest | View (after redeeming) | View with a share, else none |
| Signed-in guest | none (404) | Suggest | View (after redeeming) | none |
| Anonymous | none; only a public page's render (C21) | | | |

Suggest is Comment and suggesting mode; the other rows are the same for both.

| Capability | View | Comment and Suggest | Edit |
|---|---|---|---|
| Collab connection (C17) | `view:<id>`, the reader document (C18), read-only | `doc:<id>`, read-only; at Suggest their own suggestions (C20.3) | `doc:<id>`, read-write |
| Pending suggestions (editor, `GET suggestions?status=Pending`) | no (resolved ones only) | yes | yes |
| Suggesting mode (C20) | no | at Suggest | yes |
| Accept or reject suggestions | no | reject their own | yes |
| Read, write and reply to comments (C19) | no | yes | yes |
| Resolve a thread | no | threads they started | any |
| Live section header | state only | state only | everything, settings and Update now |
| Versions | members: the accepted view; guests: no | members: the accepted view; guests: no | yes |
| Export (Markdown, HTML, DOCX) and print | yes | yes | yes |
| Sharing (C16.3) | members: read who has access | members: read | change shares and the link; publish (C21): Owners and Admins |
| Tools (C26), the assistant (C28) | read only | read only | per scope and plan |

Guests never trigger AI, never see sources or section settings, and never reach a `/api/workspaces/**` route.

```csharp
public interface IDocumentAccessResolver
{
    /// <summary>The caller's access to a document from any route; null when they have none (callers answer 404).</summary>
    Task<DocumentCaller?> ResolveAsync(string? requesterSub, Guid documentId, CancellationToken cancellationToken);
}
public sealed record DocumentCaller(User User, Document Document, Workspace Workspace, WorkspaceRole? Role,
    DocumentAccessLevel Level, DocumentAccessLevel RestoredLevel /* Level, as it is outside the trash */);
```

Every document handler goes through it: documents, collab tokens, suggestions (pending only from Comment), versions,
live sections, comments, exports and files. `DocumentAccess.RequireAsync(resolver, sub, slug, id, permission)` keeps the
workspace routes' rules (404 for another workspace's document, 403 for a role that's too low, and 403 for changing a
document they can't edit) and takes the level from the resolver; `RequireAsync(resolver, sub, id, level)` serves routes
outside a workspace. The share lookup is a separate service, `DocumentShareGrants`.

### C16.2 Tables (Documents context)

```text
document_shares
  id uuid pk, document_id uuid fk documents on delete cascade, workspace_id uuid, user_id uuid (no FK: another
  context), access text (View|Comment|Suggest|Edit), source text (Direct|Link|Group), link_id uuid null fk document_links on delete
  cascade, group_share_id uuid null fk document_group_shares on delete cascade (Group rows only, C16.8),
  created_by_user_id uuid, created_at, updated_at
  unique (document_id, user_id, source) where group_share_id is null; unique (group_share_id, user_id) where
  group_share_id is not null; index (user_id); index (workspace_id, user_id)
document_links
  id uuid pk, document_id uuid fk documents on delete cascade, workspace_id uuid, kind text (Signed|Public),
  token varchar(200) (encrypted: C33.2), token_hash varchar(64) unique (SHA-256 of the token's
  UTF-8 bytes, lower-case hex), access text (View|Comment|Suggest; always View for Public), show_citations and show_waiting bool
  (Public only, default false), expires_at null, expiry_processed_at null, created_by_user_id, created_at, updated_at,
  revoked_at null, settings_version int not null default 1
  unique (document_id, kind) where revoked_at is null        -- one live link of each kind per document
document_invitations                                         -- open invitations by email (C16.10)
  id uuid pk, document_id uuid fk documents on delete cascade, address varchar(254) (lower case), access text
  (View|Comment|Suggest), created_by_user_id uuid, created_at, expires_at
  unique (document_id, address); index (expires_at)
```

- A token is 43 characters (base64url of 32 random bytes). A URL finds its link by `token_hash`; `token` keeps it
  encrypted (C33.2) so the share dialog can show the URL again, and a copy of the database (a backup) opens no document.
  One that no secret of this server reads still opens its link, but the share dialog shows no URL for it and says so (Make
  a new link, or publish the page again, gives one).
  `settings_version` rises with every change and is part of a public page's ETag (C21).
- A **guest** is a user with an active share (Direct, Group, or Link through the current link) on a document of
  workspace W who isn't a member of W.
- Redeeming a link writes a `Link` share with the link's access; its level is checked against the link on every read,
  so lowering or revoking the link takes effect at once. A member whose role already gives the link's level gets no
  share.
- The Users context records `email_verified` from the access token at each sign-in: only an explicit `true` counts.
- A permanent document delete removes its shares, links and invitations (cascade). Trashing keeps them.

### C16.3 Routes

**Members** (`/api/workspaces/{slug}/…`, the usual workspace filter):

| Route | Who | Returns |
|---|---|---|
| `GET documents/{id}/sharing` | members who can open it | `Sharing` (link URLs only for callers who can manage) |
| `POST documents/{id}/share-candidates {q}` | Edit | `ShareCandidate[]`. `q` is in the body, since it can be an address and URLs end up in logs |
| `POST documents/{id}/shares {userId, access}` | Edit | 201 `DocumentShare`; sharing again changes the level |
| `PUT document-shares/{shareId} {access}`, `DELETE document-shares/{shareId}` | Edit | `DocumentShare`, 204. A Group share's row is 404 here: it changes with its group share (C16.8) |
| `POST documents/{id}/group-shares`, `PUT`/`DELETE document-group-shares/{id}`, `groups/**` | C16.8 | C16.8 |
| `POST documents/{id}/invitations {address, access}`, `DELETE document-invitations/{invitationId}` | Edit | 201 `SentInvitation`, 204; C16.10 |
| `PUT documents/{id}/restricted {restricted}` | Edit | `Sharing`; C16.9 |
| `PUT documents/{id}/link {access, expiresAt?, rotate?}` | Edit | `ShareLink`. The body is the whole link: `expiresAt` left out or null is no expiry. It creates the Signed link when there is none (an expired one counts as none, so its token never works again); `rotate` revokes the old token and what it granted, then makes a new one |
| `DELETE documents/{id}/link` | Edit | 204; revokes it and every grant it made |
| `PUT documents/{id}/public-page {showCitations?, showWaiting?, expiresAt?}`, `DELETE …` | Owner, Admin | C21 |

**Any signed-in user** (outside the workspace prefix, behind `RequireAuthorization`: the user must exist; in token
mode no `workspaces` claim is needed):

| Route | Who | Returns |
|---|---|---|
| `POST /api/links/{token}/redeem` | signed in | `LinkRedemption`; 404 `link-not-found` for an unknown, revoked or expired token, or a document that can't be opened (one answer for all); 30 a minute per user |
| `POST /api/shared/documents/{id}/accept-invitation` | signed in | `LinkRedemption`; C16.10. The same 404 and limit as a link |
| `GET /api/shared` | signed in | `SharedDocument[]`: documents shared with the caller where they aren't a member, newest first, at most 200 |
| `GET /api/shared/documents/{id}`, `DELETE` | ≥ View | `SharedDocumentDetail`; `DELETE` removes the caller's own shares, Group ones included (a guest leaving; they stay in the group) |
| `POST /api/shared/documents/{id}/collab-token` | ≥ View | C17 |
| `POST /api/shared/documents/{id}/person-suggestion`, `POST /api/shared/suggestions/{suggestionId}/reject {blocks}` | ≥ Suggest; the suggestion's author | C20.4: starting to suggest, and withdrawing their own |
| `GET /api/shared/documents/{id}/sections` | ≥ View | `LiveSectionBadge[]` |
| `GET /api/shared/documents/{id}/suggestions?status=` | ≥ View (pending from Comment) | `Suggestion[]` with guest-safe citations |
| `GET /api/shared/documents/{id}/export?format=md\|html\|docx` | ≥ View | the accepted view (C22, C24); `markdown` is taken for `md` on both export routes, anything else is 400 |
| `GET /api/shared/documents/{id}/files/{fileId}`, `POST …/files/sign` | ≥ View | C22 |
| comment routes | ≥ Comment | C19.5, the same paths under `/api/shared` |
| `/api/notifications` | signed in | C23.2 |

- The `/api/shared/documents/{id}…` routes resolve the level with the resolver, so they work for members too; the web
  app uses them only for guests.
- **Guest-safe citations** keep `name`, `quote`, `fetchedAt` and `verified`, drop `sourceId` and `sectionId`, and keep
  `url` only for WebPage, RSS and GitHub sources, never for any other (API, Manual, uploaded, Google Drive, Notion,
  Confluence, Slack, Jira, Linear and inbound email: their URLs carry tokens or point into private tools). It has no user name,
  password, query or fragment, and a repository has one only while anybody can read it: its last successful check needed no token
  and no GitHub connection (`Source.ReadOpenly`), and the address is within the repository that the source reads now
  (`SourceLinks.PublicUrl`). Disconnecting GitHub doesn't bring a link back.
- **Members, assistants and the model** see a source's address without a user name or password, and without its query when that
  seems to hold a key (`SourceLinks.UrlOf`).

### C16.4 DTOs

```ts
type AccessLevel = 'View' | 'Comment' | 'Suggest' | 'Edit';
Sharing = { restricted: boolean /* C16.9 */, access: AccessLevel /* the caller's */, canManage: boolean, canPublish: boolean,
  link: ShareLink | null, publicPage: PublicPage | null, pageHidden: boolean /* C21 */, shares: DocumentShare[] /* Direct and Link */,
  groups: DocumentGroupShare[] /* C16.8 */, invitations: DocumentInvitation[] /* C16.10; empty unless canManage */,
  guests: { count: number /* guests in the workspace */, limit: number | null } }
DocumentShare = { id, user: { id, name }, access: AccessLevel, source: 'Direct' | 'Link',
  isMember: boolean, createdAt, createdBy: UserRef }
DocumentInvitation = { id, address: string, access: AccessLevel, expiresAt }
SentInvitation = DocumentInvitation & { url: string /* `${App:PublicUrl}/invited/${documentId}` */, sent: boolean }
ShareLink = { url: string | null /* `${App:PublicUrl}/l/${token}`; null unless canManage */, access: AccessLevel /* never Edit */,
  expiresAt: string | null, createdAt, createdBy: UserRef, redemptions: number }
PublicPage = { url: string | null /* `${App:PublicUrl}/p/${token}` */, showCitations: boolean, showWaiting: boolean,
  expiresAt: string | null, createdAt, createdBy: UserRef, indexable: false }
ShareCandidate = { userId, name, isMember: boolean, role: 'Owner'|'Admin'|'Member'|'Viewer' | null,
  currentAccess: AccessLevel | null }
LinkRedemption = { documentId, access: AccessLevel, url: string /* where the web app goes next */,
  workspaceSlug: string | null /* members only */ }
SharedDocument = { id, title, workspaceName, access: AccessLevel, sharedBy: UserRef, sharedAt, lastEditedAt: string | null }
SharedDocumentDetail = { id, title, brief: string | null, workspaceName, access: AccessLevel, createdBy: UserRef,
  lastEditedAt: string | null, liveSectionCount: number, isGuest: boolean, review: DocumentReview | null /* C12.2 */ }
LiveSectionBadge = { id, title, mode, state, lastChangedAt: string | null, sources: number, checkedAt: string | null }
```

- No route returns an email address.
- **Share candidates:** the workspace's members whose name starts with `q` and to whom a share can still give something
  (Viewers, and on a restricted document Members), plus, only when `q` holds an `@`, at most one non-member by their
  verified email address (case-insensitive; an address more than one verified account holds matches nobody). A bare word
  never matches a non-member. `q` is at least 3 characters; 30 calls a minute per user. Only existing accounts can be
  shared with.

### C16.5 Problems

| Status | `type` | When | Extra |
|---|---|---|---|
| 402 | `limit-reached` | A new guest would pass the workspace's `guests` limit (sharing, or redeeming a link) | `limit: "guests"`, `max` |
| 402 | `feature-not-included` | Publishing without `public_pages` | `feature: "public_pages"` |
| 404 | `link-not-found` | Redeeming an unknown, revoked or expired link, or opening such a public page | |
| 409 | `document-in-trash` | Sharing, changing a share or turning on the link while the document is in the trash. Removing a share and turning the link off still work there | |
| 409 | `group-name-taken` | Another group of the workspace has that name, ignoring case (C16.8) | |
| 422 | `share-not-needed` | The person already has at least that level through their role | |
| 422 | `share-level-not-allowed` | `Edit` on the link, on a document that isn't restricted, or for a guest or a Viewer | |
| 422 | `invalid-expiry` | An expiry in the past, or more than 365 days ahead | |
| 429 | `rate-limited` | Redeeming (30 a minute per user), share candidates (30 a minute), public pages (C21) | `retryAfter` |

### C16.6 Guests and plans

- **Counting.** The `guests` limit is the number of distinct guests per workspace. Members never count, nor do
  anonymous public-page readers.
- **Enforcement.** A new Direct share, a redemption that would add a guest, a new group share and a person joining a
  group that is shared (C16.8) check it inside the workspace's sharing lock, counting every new guest the change would
  bring. Unset means unlimited. Guests never take seats.
- **No claim.** A guest needs no `workspaces` claim. The shared workspace must include Arxtic, or every share in it
  answers 404.
- **Losing membership.** A member who is removed but holds a share becomes a guest at once. Shares are never deleted
  by a claim sync.

### C16.7 Disconnect on access change

Every change that may lower someone's level calls collab's `disconnect` (C7) after it is saved, with `issuedBefore`
the API's clock in milliseconds at that moment. Failures go to `CollabRetries` (C7).

| Event | Call |
|---|---|
| A Direct share deleted or lowered; a guest leaving; a person leaving a group (once per document the group is shared with) | `POST /internal/documents/{id}/disconnect {userId, issuedBefore}` |
| A group share deleted or lowered; a group deleted (once per document it was shared with) | `{userIds: [the group's people], issuedBefore}` |
| The Signed link revoked, rotated, lowered, or replaced after expiring | `{userIds: [users holding Link shares from it], issuedBefore}` (always `userIds`, even for one person); more than 1,000 users → document-wide |
| The Signed link expires | `LinkExpirySweep` (an `IScheduledSweep`) takes each link with `expires_at <= now` and no `expiry_processed_at`: the same `userIds` call with `issuedBefore = expires_at`, then sets `expiry_processed_at` |
| A document restricted | the document-wide call: whoever still has access connects again |
| A role lowered, a member removed | `POST /internal/workspaces/{ws}/disconnect` as before; they reconnect at whatever a share still gives them |
| A raised level | No call: it applies at the person's next connection (a reload, or at the latest when their token expires) |

Collab closes the person's connections to both `doc:<id>` and `view:<id>` with 4205. A level change to or from View
changes which document the person connects to; the web app rebuilds its session when a new token's
`documentName` differs (C17).

### C16.8 Groups

A **group** is a named set of people in a workspace (a client's team, contractors, the board) that documents are
shared with at once. People in it can be members of the workspace or guests. Sharing a document with a group gives
each of them a `Group` row in `document_shares`, which the resolver (C16.1), guests, `/api/shared` and every other
reader of shares treat like a Direct share; the API keeps those rows in step with the group inside the workspace's
sharing lock: joining gives the person a row for each document the group is shared with, leaving removes theirs,
changing the group share's level changes every row, and removing the group share or the group removes them all.

```text
share_groups
  id uuid pk, workspace_id uuid, name varchar(64), name_key varchar(64) (lower case), created_by_user_id uuid,
  created_at, updated_at
  unique (workspace_id, name_key)
share_group_members
  group_id uuid fk share_groups on delete cascade, user_id uuid (no FK: another context), workspace_id uuid, added_at
  pk (group_id, user_id); index (user_id)
document_group_shares
  id uuid pk, document_id uuid fk documents on delete cascade, workspace_id uuid, group_id uuid fk share_groups on
  delete cascade, access text (View|Comment|Suggest|Edit), created_by_user_id uuid, created_at, updated_at
  unique (document_id, group_id); index (group_id)
```

| Route (`/api/workspaces/{slug}/…`) | Who | Returns |
|---|---|---|
| `GET groups` | Members and above | `ShareGroup[]` by name |
| `POST groups {name}` | Owner, Admin | 201 `ShareGroup`; 409 `group-name-taken` |
| `GET groups/{id}` | Members and above | `ShareGroupDetail` |
| `PUT groups/{id} {name}` | Owner, Admin | `ShareGroup` |
| `DELETE groups/{id}` | Owner, Admin | 204; removes its shares and closes their holders' connections (C16.7) |
| `POST groups/{id}/candidates {q}` | Owner, Admin | `GroupCandidate[]`; 30 calls a minute per user, shared with share candidates |
| `PUT groups/{id}/members/{userId}` | Owner, Admin | `ShareGroupMember`; adding someone again changes nothing |
| `DELETE groups/{id}/members/{userId}` | Owner, Admin | 204; 404 for someone not in it |
| `POST documents/{id}/group-shares {groupId, access}` | Edit | 201 `DocumentGroupShare`; sharing again changes the level |
| `PUT document-group-shares/{id} {access}` | Edit | `DocumentGroupShare` |
| `DELETE document-group-shares/{id}` | Edit | 204 (also while the document is in the trash) |

```ts
ShareGroup = { id, name, memberCount: number, documentCount: number, createdAt, createdBy: UserRef }
ShareGroupMember = { user: { id, name }, isMember: boolean, role: WorkspaceRole | null, addedAt }
ShareGroupDetail = { id, name, createdAt, createdBy: UserRef, canManage: boolean, members: ShareGroupMember[],
  documentCount: number, documents: GroupDocument[] /* the newest 200 the caller can open */ }
GroupDocument = { shareId, documentId, title, access: AccessLevel, isTrashed: boolean, sharedAt }
DocumentGroupShare = { id, group: { id, name, memberCount }, access: AccessLevel, createdAt, createdBy: UserRef }
GroupCandidate = { userId, name, isMember: boolean, role: WorkspaceRole | null }
```

- **Rules.** A name is trimmed onto one line, 1 to 64 characters, unique in the workspace ignoring case. At most 100
  groups per workspace and 200 people per group (409 past either). A group share gives Edit only on a restricted
  document (422 `share-level-not-allowed`), where the group's guests and Viewers get Suggest from it, and is refused
  while the document is in the trash (409 `document-in-trash`). Another workspace's group or document is 404.
- **Candidates** are the workspace's members and guests whose name starts with `q` (at most 20), plus at most one
  person by their verified email as for share candidates (C16.4), leaving out people already in the group.
- **Guests limit.** A new group share, and a person joining a group that is shared, count the new guests they would
  bring against `guests` (402 `limit-reached`, C16.6).
- **Workspace membership.** A member who leaves the workspace stays in its groups and becomes a guest of the
  documents those groups are shared with (C16.6). Removing someone from a group never changes their role.
- **Notifications.** A new group share (or a new level) sends `ShareInvitation` (C23.1) to the people it gives
  more than their role does. Joining a group later tells nobody.
- **Activity** (C50.2): `group.created`, `group.renamed`, `group.deleted`, `group.member_added`,
  `group.member_removed`, `group_share.added`, `group_share.changed`, `group_share.removed`, with the group's name as
  the entry's subject.
- **Erasure.** Erasing an account ([workspaces.md](workspaces.md#deleted-accounts-and-teams)) deletes its Personal workspace's
  groups and the person's places in groups.

### C16.9 Restricted documents

A **restricted** document (`documents.restricted`) opens only for the people and groups it is shared with, for whoever
opened its link, and always for the workspace's Owners and Admins. For every other member it doesn't exist: 404 on its
routes and its live sections' routes and files, and it is left out of every list and count (documents, starred and
recent, search, Ask and `find_passages`, the pickers, where a section is embedded, what reads a source, groups, Review
and Health). `DocumentShareGrants.HiddenFromAsync` is that list; a new route that lists documents or anything in them
asks it.

- **`PUT documents/{id}/restricted {restricted}`** (Edit, outside the trash; 409 `document-in-trash`), idempotent.
  Restricting gives the caller and the document's creator a Direct share at Edit when only their role let them edit, and
  closes every connection (C16.7). Shares, the link and the public page stay as they are, whichever way it goes. Opening
  it again keeps the shares, and gives every member what their role gives.
- **Its sections stay in it.** What a restricted document says would show in a section that reads it, so restricting
  takes its live sections out of other documents' section inputs, and one can't be added there as an input (400, as for
  another workspace's); an edit there that cites one shows the citation unverified. Embeds need no rule of their own:
  each reader's access to the source document decides (C42.5).
- **Never posted to a channel** (C47). The people responsible for its sections (C11) are those of them who can edit it,
  and its review owner has to be able to edit it (C12.2).
- **Copies** (`duplicate`, and importing an archive that holds it) are restricted too, to the person who makes them. An
  archive's manifest says `restricted`. A template made from it is for the whole workspace, like any other.
- **Activity** (C50.2): `document.restricted`, `document.opened`.
- **Demotion.** Someone who stops being an Owner or Admin loses what only that role opened: their connections in the
  workspace are closed (C16.7).

### C16.10 Invitations by email

Someone who can edit a document shares it with an address nobody here has. Accounts sends the email
(`EmailClient.InviteAsync`), says who invites and in which app, and has its own limits; Arxtic gives it the title, the
address and the link.

- **`POST documents/{id}/invitations`** (outside the trash; 30 a minute per user). Levels as for a guest's share: Edit
  is 422 `share-level-not-allowed`. One invitation per address and document: inviting again changes the level, starts the
  30 days over and sends another email. At most 100 are open per document (409).
- **`sent: false`** when no email went out: Accounts didn't answer, or refused the address or the number of invitations.
  The invitation stands, and the share dialog shows `url` for the sender to pass on. The link is no secret: it holds
  only the document's id.
- **Accepting** (`/invited/{documentId}` in the web app). The invitation opens for the person whose **verified** address
  it went to, whichever way they got the link. It becomes a Direct share from whoever sent it (none, when their role
  gives as much; the higher level, when they have a share) and is deleted. A new guest past the `guests` limit is 402,
  and the invitation stays. Someone who can open the document already is just sent there, so the email's link keeps
  working. Everyone else gets 404 `link-not-found`, which doesn't say whether there is an invitation.
- **The address** is in the invitation and nowhere else: only callers who can manage sharing see it, and neither the
  activity log nor the server's log has it. It goes when the invitation is accepted or withdrawn, or 30 days after it
  was sent (`LinkExpirySweep`), with the document, its workspace, and the account of whoever sent it. In the trash an
  invitation doesn't open, and still ends.
- **Activity** (C50.2): `invitation.sent`, `invitation.withdrawn`, `invitation.accepted`.

## C17. Collab tokens and connections

C6, with these as built:

- **`acc`** is the C16 level: `view`, `comment`, `suggest` or `edit`.
- **`documentName`** is `view:<id>` for `view` (C18), and `doc:<id>` for the others. Collab refuses a `view`
  token on `doc:` and any other on `view:`, and serves a document in the trash only as `view:`.
- **`gst`** (optional, boolean): `true` for a guest. Collab copies it into the awareness `user` as `guest: true`; the
  web app shows a guest badge.
- **`ws`** is the document's workspace, guests included. **`iat_ms`** is on every token.
- **Issuing.** Members use `POST /api/workspaces/{slug}/documents/{id}/collab-token`; anyone else
  `POST /api/shared/documents/{id}/collab-token`. Both allow 30 a minute per user and document, and take the issue time
  before reading the level.
- **Reconnects (web app).** A `CollabSession` is bound to one Y.Doc and one document name. Whenever a token the web
  app fetches names a different document than its session (a 4205 after a level change, a document trashed while
  open), or a `view:` session has received the reader document and must reconnect, the session stops and a new one
  starts on a fresh Y.Doc, replacing the shown editor once it has synced, been refused, or after 10 seconds. A token
  whose `acc` differs from the page's level re-reads the document. A 404 from the token route is final ("Access
  removed"); a refusal from collab is retried once after 1.5 s, as before.
- Suggesting mode needs no claim: it is authorized per user through the C20.3 registry, so someone who can edit switches
  modes without a reconnect.

## C18. The reader view

People with View access, and public pages, get a document built from the accepted view, never the Yjs document that
holds pending suggestions.

### C18.1 Why a separate document

Yjs updates can't be filtered per connection (each refers to earlier items by ID), so leaving items out would corrupt
a client's state. Signed-in readers therefore sync a second Yjs document, `view:<id>`, which the collab service
derives from the document and keeps current, so the web app keeps its ordinary read-only editor with incremental
updates. Public pages poll a JSON render instead (C21): anonymous WebSockets would be a denial-of-service surface,
and per-user caps can't apply to them.

### C18.2 doc-core

```ts
/** What View access shows: acceptedView(doc), then every comment mark removed (and any malformed suggestion
 *  attribute cleared). Block IDs, sections and mentions are kept. */
export function readerView(doc: PMNode): PMNode;
/** A public page (C21): readerView, plus mentions become the text they show, `arxtic-*` links become their text, and only
 *  http:, https:, mailto: and #fragment links survive. Image fileIds are kept for the API to map. */
export function publicView(doc: PMNode): PMNode;
export function isPublicHref(href: unknown): href is string;
export function renderHash(doc: PMNode): string;   // sha256 hex of publicView's canonical JSON: pending suggestions don't change it
```

Pinned over every patch, suggestion and comment corpus document: `readerView` holds no suggestion mark or attribute
and no comment mark; it is idempotent; its projection's outline, sections, blocks, word count, mentions and files
equal the accepted projection's; a Yjs round trip gives the same reader view; the public view holds no mention node,
`arxtic-` attribute or non-public href; and `renderHash` equals the hash of the document before its suggestions.

### C18.3 Collab

The collab service serves `view:<id>` as described in C7 ("Reader documents"): built from `readerView` of the live
document, refreshed within `Collab:ReaderMaxWaitMs`, never stored, always read-only, rebuilt (4206 `reader-rebuilt`)
when a refresh fails, presence mirrored both ways without carets. A refresh at 21,000 words takes about 20 ms;
refreshes run only while someone reads the document.

### C18.4 The web app

- **The web app** starts a fresh Y.Doc for every `view:` connection, so a rebuilt reader document never merges with an
  old copy (a first connection that was refused before receiving anything retries on the same, still empty Y.Doc). Its
  client-side accepted-view rules (Find, copy, the outline) stay as a second line. People at Comment level keep the
  full document, read-only.

### C18.5 What tests check

A reader's Y.Doc, encoded with `Y.encodeStateAsUpdate`, never holds a canary placed in a pending insertion, a
suggestion mark or attribute, a comment mark or a comment's text, after an AI suggest patch, a person's suggestion, a
comment, an accept, a reject or a restore. The tests search the binary update as well as the decoded document. Readers
see changes up to `Collab:ReaderMaxWaitMs` late.

## C19. Comments and mentions

### C19.1 The mark

- C2's `comment {threadId}` mark: `inclusive: false`, `excludes: ''` (comments overlap, and `code` coexists with it).
  Thread IDs are lower-case UUIDs.
- y-prosemirror stores overlapping marks as Y.Text formatting attributes named `comment--<hash>`, which stay with their
  characters through concurrent edits, splits and joins. Typing inside a range inherits the mark.
- Deleting all of a thread's text leaves the thread `Detached`, listed with its stored quote.
- Paste strips comment marks, so a copy never duplicates an anchor; a drag-move within the document keeps them (a
  drag-copy strips them from the copy).
- Exports, the reader view and public pages carry no comment marks, and comment marks change neither a block's
  Markdown nor its `blockHash` (C3).
- **Only the collab service writes comment marks** (C19.3); a client's are stripped (C20.3).

### C19.2 Anchors (doc-core)

```ts
/** A point inside a patchable block (a direct child of doc or of a liveSection). `offset` counts inline units in
 *  document order: UTF-16 code units of text, 1 per inline leaf (mention, hardBreak); block boundaries count 0. */
export interface TextPoint { block: string; offset: number }
export function pointsFromSelection(doc: PMNode, from: number, to: number): { start: TextPoint; end: TextPoint; quote: string } | null;
export function resolveTextPoint(doc: PMNode, point: TextPoint, side: 'start' | 'end'): number | null;
export function resolveTextRange(doc: PMNode, start: TextPoint, end: TextPoint): { from: number; to: number } | null;
export function rangeExtent(doc: PMNode, from: number, to: number): { blocks: number; units: number };
export function textOfRange(doc: PMNode, from: number, to: number): string;   // mentions as `@label`, hard breaks as `\n`
export function addCommentMark(state: EditorState, threadId: string, from: number, to: number): Transaction;
export function removeCommentMarks(state: EditorState, threadId: string): Transaction;
export function listCommentThreads(doc: PMNode): CommentThreadListing[];      // {threadId, blocks, quote}
export const MAX_COMMENT_BLOCKS = 50, MAX_COMMENT_UNITS = 10_000, COMMENT_QUOTE_LIMIT = 1_000;
```

- A range runs from `start` to `end` in document order, over at most 50 patchable blocks and 10,000 units.
- `pointsFromSelection` is null for an empty selection, one outside patchable blocks, or one with no text a comment
  mark can cover (only code-block text, only a mention): the web app then offers a document-level thread. It doesn't
  apply the caps; collab checks them with `rangeExtent`. A position between two blocks belongs to the block the range
  covers, and never splits a surrogate pair.
- `addCommentMark` marks text only, never atoms or code-block text; with nothing to mark it changes nothing.
- Quotes are compared after C2 normalization. Quotes and `textOfRange` replace lone surrogates with U+FFFD.
  `listCommentThreads`' quote is the text the marks cover (atoms between marked pieces included; pieces in different
  textblocks joined by `\n`), at most 1,000 characters.
- The web app computes points and quote with the same functions on its own copy, so both sides agree.

### C19.3 The collab route

`POST /internal/documents/{id}/comments` (C7): `add` marks a thread over a range whose text still equals `quote`, as a
server change stored at once, recording the thread's `CommentThread` row in `document_applied_changes` in the same SQL
transaction (its registration for C20.3); `remove` removes every mark of a thread and is idempotent (the row stays, so
an undo can bring the marks back). Refusals: 409 `conflict` `reason: "anchor-moved"` (text changed or a block gone;
with `blockText`, its first 2,000 characters, when the range is one block), 400 (a malformed point, a backwards
range), 413 (past 50 blocks or 10,000 units), 422 (no text a comment can mark), 409 (the trash, a document over its
size caps). Re-adding a registered thread whose marks are there is 200 with no change. Comment marks add Yjs structs,
which the struct cap counts.

### C19.4 Tables (Collaboration context)

```text
comment_threads     id pk, document_id, workspace_id, created_by_user_id, status (Open|Resolved),
                    anchor_quote null (<= 1,000), anchor_blocks jsonb default '[]', anchor_state (Anchored|Detached|None),
                    suggestion_id null, created_at, updated_at, last_activity_at, resolved_at null,
                    resolved_by_user_id null, assigned_to_user_id null, assigned_by_user_id null, assigned_at null,
                    xmin concurrency token; index (document_id, status, last_activity_at desc),
                    index (assigned_to_user_id, status) where assigned_to_user_id is not null
comments            id pk, thread_id fk comment_threads on delete cascade, document_id, workspace_id, author_user_id,
                    body (<= 10,000), created_at, edited_at null, deleted_at null,
                    via_agent null (<= 60: the API key's name, for a comment made through MCP)
comment_mentions    comment_id fk on delete cascade, user_id; pk (comment_id, user_id)
comment_reactions   comment_id fk comments on delete cascade, user_id, reaction (<= 20: a C19.8 key), created_at;
                    pk (comment_id, user_id, reaction), index (user_id)
document_mentions   document_id, user_id, first_seen_at, notified_at null; pk (document_id, user_id)
sweep_cursors       name pk, position_at, position_id      -- the mention sweep's durable cursor
```

A permanent document delete removes its threads, comments and mentions through the path that removes its live
sections and suggestions (C11).

### C19.5 Routes

Members use `/api/workspaces/{slug}/…`; everyone else the same paths under `/api/shared/…`. Every route resolves the
level with `IDocumentAccessResolver` (none is 404, too low 403).

| Route | Who | Returns |
|---|---|---|
| `GET documents/{id}/comments?status=All\|Open\|Resolved&cursor=&limit=` | ≥ Comment | `{ items: CommentThread[], nextCursor }` (comments oldest first), newest activity first, 50 a page and at most 100. `status` defaults to `All` |
| `POST documents/{id}/comments {anchor: {start, end, quote} \| null, suggestionId?, body}` | ≥ Comment | 201 `CommentThread` (no `Location`). `anchor: null` is a document-level thread; `suggestionId` links it to a suggestion |
| `POST comment-threads/{tid}/replies {body}` | ≥ Comment | 201 `Comment`; a reply to a Resolved thread reopens it |
| `PUT comments/{cid} {body}` | its author, still ≥ Comment | `Comment` |
| `DELETE comments/{cid}` | its author, or Edit | 204: the body is cleared and the comment shown as deleted |
| `POST comment-threads/{tid}/resolve`, `/reopen` | resolve: the thread's author, the person it's assigned to, or Edit; reopen: ≥ Comment | `CommentThread` |
| `PUT comment-threads/{tid}/assignee {userId \| null}` | ≥ Comment | `CommentThread` (C19.8) |
| `PUT comments/{cid}/reactions/{reaction}`, `DELETE …` | ≥ Comment | `Comment` with its reactions (C19.8) |
| `DELETE comment-threads/{tid}` | its author while nobody else has replied, or Edit | 204; collab removes its marks |
| `GET documents/{id}/mention-candidates?q=` | ≥ Comment | `MentionCandidate[]`: people whose level is ≥ Comment, matching a name or any word of it by prefix, without the caller, at most 20; `q` optional, at most 100 characters |

**An anchored thread:** insert the row; call collab `add`; on `anchor-moved` delete the row and answer 409
`anchor-moved` (the web app recomputes the points once and retries); on 503 send it again with the same thread ID (twice);
if collab stays unreachable, delete the row and answer 502 `collab-unavailable`. An anchor collab refuses as malformed
or too large is 422 `invalid-comment`. A thread the stored projection no longer lists, in a projection stored after the
thread was started, is `Detached` (stored lazily on the next read), and `Anchored` again if its marks come back.

```ts
CommentThread = { id, documentId, status: 'Open' | 'Resolved',
  anchor: { quote: string; blocks: string[]; state: 'Anchored' | 'Detached' } | null,
  suggestionId: string | null, createdBy: UserRef & { isGuest: boolean }, createdAt,
  resolvedBy: UserRef | null, resolvedAt: string | null,
  assignee: (UserRef & { isGuest: boolean }) | null, assignedBy: UserRef | null, assignedAt: string | null,
  canResolve: boolean, comments: Comment[] }
Comment = { id, threadId, author: UserRef & { isGuest: boolean }, body: string, createdAt, editedAt: string | null,
  deleted: boolean, mentions: UserRef[], viaAgent: string | null, reactions: CommentReaction[] }
CommentReaction = { reaction: string, count: number, reacted: boolean, people: UserRef[] }   // C19.8
MentionCandidate = { userId, name, isGuest: boolean }     // never emails
```

A comment made through MCP (the tools `comment` and `reply`) is its person's (`author`), with `viaAgent` the agent's
name (`ToolCaller.AgentName`: the API key's name, or the connected assistant's), shown "via Claude Code"; it
is null for comments made in the app. The routes never set it, and editing a comment in the app clears it (the person
wrote the new text).

| Status | `type` | When |
|---|---|---|
| 409 | `anchor-moved` | The text changed under the anchor; retry with fresh points |
| 422 | `invalid-comment` | An empty body, one over 10,000 characters, more than 20 mentioned people and documents, or an anchor collab refuses |
| 409 | | A reaction to a deleted comment |
| 422 | `invalid-comment` | Assigning a thread to someone whose level on the document is below Comment (or who doesn't exist) |
| 400 | | A reaction key that isn't one of C19.8's |
| 403 | | Editing or deleting someone else's comment, or resolving without the right |
| 429 | `rate-limited` | More than 30 comments a minute per user (threads, replies and assignments together), or 60 reactions a minute |

A reply that loses an `xmin` race with a resolve is re-applied to the fresh thread.

### C19.6 Bodies and mentions

- **Bodies are plain text.** The web app renders them as text, with `http(s)` addresses as links
  (`rel="nofollow ugc noopener noreferrer"`); no Markdown or HTML.
- **Mentions** use C2's syntax, `@[label](arxtic-user:<uuid>)` and `@[label](arxtic-document:<uuid>)`. Labels are cut to
  100 characters when stored and only displayed; recipients come from IDs. Malformed syntax and unknown IDs stay text.
  At most 20 distinct people and documents per comment.
- **Who is told.** A user mention notifies the person only if their level on the document is ≥ Comment now; otherwise
  it stays text, and nobody learns the person exists. Nobody is told about their own mention, and someone mentioned
  is told once, as `Mention`, not also as `CommentReply` or `CommentAdded`. Document mentions notify nobody.
- **Mentions in the document body.** The projection's `mentions` (C5: user mentions in the accepted view) are read by
  `DocumentMentionSweep`, an `IScheduledSweep` that reads projections stored since its cursor (with 10 seconds to
  settle, keyset on `(updated_at, document_id)`). Each newly mentioned person is recorded once per document
  (`document_mentions`) and told, as mentioned by the document's last editor, when their level is ≥ View; someone
  without access then is told when a later edit finds them with access. Documents in the trash tell nobody. On a new
  install the cursor starts at the newest projection, so existing mentions are never announced. Claims are
  conditional writes, so two workers never both notify.

### C19.7 Notifications from comments

`Mention` (comment or body), `CommentReply` (to the thread's author and everyone who replied, except the new comment's
author), `CommentAdded` (a new thread on a document the person created, started by someone else) and
`CommentAssigned` (a thread assigned to the person by someone else, C19.8); C23. In-app `Mention`, `CommentReply` and
`CommentAssigned` bodies are a comment's first 300 characters (the thread's first comment for an assignment). One
unread notification per (user, thread, kind). Reactions notify nobody.

### C19.8 Reactions and assigned threads

- **Reactions.** Anyone at Comment level or more adds or takes back their own reaction to a comment:
  `PUT comments/{cid}/reactions/{reaction}` adds it (adding it twice keeps one row: `INSERT … ON CONFLICT DO
  NOTHING`), `DELETE` takes it back (taking back one that isn't there changes nothing); both answer the `Comment`.
  The keys are fixed, in the order they are shown: `thumbs-up` 👍, `heart` ❤️, `laugh` 😄, `tada` 🎉, `eyes` 👀,
  `check` ✅ (`CommentReactions`); any other key is 400. A deleted comment takes none (409) and loses the ones it
  had; a permanently deleted document takes them with its comments (cascade), and erasing an account removes its
  reactions. `Comment.reactions` lists only reactions someone added, in that order, each with its `count`, whether the
  caller is one of them (`reacted`) and the first ten people (`people`, oldest first); a deleted comment's list is
  empty. Reactions notify nobody and don't count as activity (the thread's place in the list stays).
- **Assigned threads.** `PUT comment-threads/{tid}/assignee {userId}` assigns the thread to a person whose level on the
  document is Comment or more now (the caller included; anyone else is 422 `invalid-comment`, the same answer for
  someone who doesn't exist), `{userId: null}` takes the assignment off. Assigning a resolved thread reopens it;
  assigning it to the person it is already assigned to changes nothing. The assignee is told (`CommentAssigned`,
  C23) unless they assigned it to themselves, and may resolve the thread like its author. A thread keeps its
  assignee when that person later loses access (the web app still shows who it was); erasing an account takes it off
  the threads assigned to them. MCP's `list_comments` (C26) shows each thread's `assignee`; assigning is only in the app.

## C20. Suggesting mode and client-written marks

People at Suggest and Edit (C16.1) suggest changes through C2's own suggestion marks, rewritten from their editor's
transactions by doc-core.

### C20.1 Why C2's marks

An existing ProseMirror suggest-changes library was evaluated and not adopted: its mark names are fixed, block changes
are marks on block nodes, and it says nothing about Yjs or remote transactions, so it would have meant a second mark
model through doc-core, the projection and the backend. Suggesting mode reuses doc-core's block diff instead.

### C20.2 doc-core: `suggestTransaction`

```ts
export type SuggestRefusal = 'inside-other-suggestion' | 'live-section-structure' | 'unsupported';
export type SuggestResult = { tr: Transaction } | { refused: SuggestRefusal };
/** A local transaction rewritten so its changes become this suggestion's marks and attributes. Remote (`y-sync$`) and
 *  server (`addToHistory: false`) transactions, and ones that change nothing, come back unchanged. */
export function suggestTransaction(state: EditorState, tr: Transaction, opts: { suggestionId: string }): SuggestResult;
```

| Change while suggesting | Becomes |
|---|---|
| Text typed or pasted inside a textblock (a keystroke, a line break, a mention replacing its query) | Kept with `suggestionInsert`; typing at the edge of one's own insertion extends it; text that took another suggestion's mark from where it was typed gets this one's instead |
| Accepted text deleted | Kept with `suggestionDelete`; Backspace leaves the cursor before it and Delete after it |
| This suggestion's own pending insertion deleted | Really deleted |
| Inside a block or section this suggestion inserts | Ordinary editing |
| A new block (Enter at the start or end of a block, blocks pasted between blocks) | Block `suggestion {id, op: insert}`, the neighbour untouched |
| A whole block deleted | Block `suggestion {id, op: delete}` |
| A split or join mid-text, a formatting change, a node attribute (heading level, task checked, callout tone), table structure, typing in code, filling an empty list item or row, clearing a row's last text | C3's structural replace of the patchable blocks it changed: the old block keeps its `id` with `op: delete`, the new ones get fresh IDs with `op: insert` |
| Anything inside another suggestion's pending text or blocks, or a new block carrying another suggestion's attribute (a split copies it) | Refused `inside-other-suggestion` |
| Creating, unwrapping or moving a `liveSection`, or a change across a section's edge | Refused `live-section-structure` |
| Splitting, joining or reformatting a block this suggestion already deletes | Refused `unsupported` |

- The rewrite keeps the original's metadata, stored marks and scrolling, and puts the selection where the person's
  would be. Undo (`Y.UndoManager`) works on the suggestion marks themselves. The work is bounded to the changed blocks
  (about 0.1 ms a keystroke at 80,000 words).
- Transactions plugins append (autolink, unique IDs) aren't rewritten: the editor applies the rewrite in Tiptap's
  `dispatchTransaction` hook and keeps appended transactions free of content changes.

### C20.3 The registry and the client-update mark policy (collab)

`document_applied_changes` (C4) is the registry of IDs a client may write marks with: `Patch` (every patch collab
applied: AI, assistant and agent suggestions), `PersonSuggestion` (registered by
`POST /internal/documents/{id}/suggestions/register {suggestionId, userId}`, with `user_id`), `CommentThread`
(C19.3), and `PersonSuggestionResolved` (a registered person suggestion collab resolved all of). Collab loads them with the document and adds to them inside each change's own transform, so no client
update can race a registration. The rules, the repair and the 4429 `forged-marks` close are in C7 ("Marks clients
write"):

- `suggestionInsert`/`suggestionDelete` formatting (any `<name>--<hash>` too) or a `suggestion` attribute: allowed when
  the ID is a pending `Patch`, the connection user's own `PersonSuggestion` (pending or not), or another user's pending
  `PersonSuggestion` already present in the same patchable block (by block ID, so a block that reconciliation
  re-creates, deleting the old one in the same update, still counts; a block whose ID another block also has once the
  update is applied doesn't).
- **Pending** (the registry's view): a `Patch` from when collab applies it in suggest mode (a direct patch's ID never
  is), a `PersonSuggestion` from its registration, until collab resolves all of it: an accept or reject that leaves
  none of its marks, or a supersede. When a document is loaded, a `Patch` is pending only while its marks are in it
  (accepted, rejected and deleted ones aren't); a `PersonSuggestion` can't be told apart that way (a new one has no
  marks yet, and its author may write it once resolved), so collab records its resolution as a
  `PersonSuggestionResolved` row, in the same transaction as the state that resolves it (on its own when the resolve
  changed nothing), and it is pending after a reload or a restart unless that row is there.
- **A resolved `PersonSuggestion` stays its author's to write.** Their editor goes on typing under it until it has
  their next suggestion, and the web app then moves what they typed (C20.4); stripping it would make their typing a
  direct edit. Nobody else may write it, even in a block that holds it.
- `comment--<hash>` formatting: allowed when the thread is a registered `CommentThread`.
- Removals (formatting set to null, an attribute removed): always allowed.
- **Stripped, not refused:** a refused update would loop, since the client re-sends it on every reconnect. Normal
  typing creates no formatting items, so it never triggers the policy.

**Can suggest** (`suggest-only.ts`). Someone at Suggest writes to the document itself, so collab checks each of their
updates before it is applied: the document has to read the same before and after it once their own suggestions are
rejected (their insertions left out, their deletions unmarked; attributes, other people's marks and structure as they
are). It is compared as the Y.Doc holds it and as everybody reads it, after doc-core's repair (C3): what the schema
doesn't allow in a place (a list item at the top, an unknown element, marks in a code block) loses its suggestion there
and would be accepted text. A live section never counts as their insertion, wherever it stands. And no block may stop
fitting the schema as it is written (`fitsYBlock`), since an editor shows only blocks that do. Typing, marking for
removal, whole blocks added or replaced as a suggestion, and taking any of that back pass. An update that changes
anything else, or one that depends on updates collab doesn't have, is refused unapplied and closes the connection with
4429 (`not-a-suggestion`). Yjs can't try an update out, so the check applies it to a copy of the document that follows
the original's updates and reads only the blocks a change touched again; the copy is there while someone at Suggest has
the document open.

Three things about the update itself come first. It must decode whole (anyone's: a damaged one, or one with a
`__proto__` key, is refused as `malformed-text`), hold only what an editor writes (text, its formats, elements and one
JSON value for each attribute), and be written under Yjs client IDs that are nobody else's. Collab learns whose an ID is
from who first writes with it, or announces one the document has no changes of, and remembers it for the documents
opened last, also while they are unloaded. The one place beside the content that such an update may touch is where
y-tiptap records what a structural change (Enter, bold, a new list) moved, `__tiptap_position_migrations:root:default`:
only new records, in y-tiptap's form, about positions the document has, and not more than editors can go through.

Known limits: collab doesn't hear of a suggestion the API orphaned (people deleted all of its text) until the
document is loaded again; marks an author's client writes under their resolved suggestion stay
until the web app moves them to their next one; any editor can write a pending `Patch` ID on any text, which
`acceptedView` then hides from readers (they could change the text anyway; someone at Suggest can't);
deleting all of another person's pending suggestion in a block, then undoing, brings the text back as plain text;
someone at Suggest may replace a block by an equal one, as y-tiptap itself does for Enter or bold, which loses what
somebody else types in the old one at that moment; and their own Enter or bold in a paragraph in which somebody has
just typed is refused, since it would delete those words.

### C20.4 Person suggestions

- **`POST /api/workspaces/{slug}/documents/{id}/person-suggestion`** and
  **`POST /api/shared/documents/{id}/person-suggestion`** (≥ Suggest; 10 a minute per user) answer
  200 `{suggestionId}`: the caller's open Person suggestion on the document, reused while it is Pending with nothing of
  it resolved, or a new one (author kind `Person`, `AuthorUserId` the caller, `SectionId` null, status Pending, no
  blocks), which the API registers with collab.
- **Blocks and edits** follow the projection's `suggestions[].blocks` for its ID: when listed, before every resolve
  (the live projection), and in `PersonSuggestionSweep` for documents changed in the last 10 minutes. One
  `SuggestionEdit` per block, `insert` for a block with `op: insert`, otherwise `replace` (the projection can't tell a
  block wholly marked for deletion from marks inside it), verdict `Ok`, no citations. Blocks the person deleted are
  dropped while the suggestion holds others. The summary is generated: "Alice suggested changes to 3 blocks".
- **Resolving.** Edit accepts or rejects through the usual resolver; the author (still at least at Comment level) may
  reject their own, shown as withdrawn, also at `POST /api/shared/suggestions/{sid}/reject {blocks}`. An accept inside a
  live section propagates to that section's readers and clears its staleness.
- **Notifications.** `ChangesWaiting` with no section to the people C11 names, except its author (refreshed per
  suggestion, Edit to see it); `SuggestionResolved` to the author when someone else takes it out of Pending.
- **Leftovers.** One that never held a block is deleted after 24 hours; one whose marks all went is Orphaned (C11).
- **The web app** asks for the suggestion when Suggesting starts (the editor takes no changes until it arrives, and if
  the request fails it stays in Editing and says so). Once the server stops listing it as pending (checked when a remote
  change shrinks it, or the pending list drops it), it asks for a new one as soon as the person writes under the
  resolved ID, not before; what they wrote there moves to the new suggestion. That request is quiet, and a refusal (the
  per-user limit, collab unreachable) is retried after `Retry-After`, else after 2 s doubling up to a minute, while the
  person suggests. A Person suggestion's card and blocks come from the document's marks for its ID, since the recorded
  blocks trail the save. **Viewing** is an editor-local mode: read-only, pending suggestions hidden as for a Viewer,
  nothing changes on the server. For someone at Suggest the editor starts Suggesting by itself (on a phone it opens for
  reading), Editing isn't offered, and neither are images, embeds, live sections, the title and the document's own
  actions.

### C20.5 People's and AI suggestions together

1. A section run's patch sends `supersedeIds` with only its own section's pending `Section` suggestions (C7, C11):
   Person, Assistant and Agent suggestions are never superseded.
2. AI and agent patches keep C3's rule: an edit on a block holding any other pending suggestion is a
   `pending-suggestion` conflict.
3. A run blocked only by such conflicts on others' suggestions is Skipped and waits for them (C11).
4. Several suggestions can share a block, as long as nobody edits inside another's pending ranges (C20.2).
5. Apply automatically's "a person edited the block" guardrail counts a person's suggestion marks as an edit.

## C21. Public pages

- **What.** A read-only page at `/p/<token>`, without sign-in, showing a document's public render and refreshing while
  it's open. One public page per document (a `Public` row in `document_links`, always View). Unpublishing revokes it;
  publishing again makes a new token.
- **Publishing.** `PUT /api/workspaces/{slug}/documents/{id}/public-page {showCitations?, showWaiting?, expiresAt?}`
  (Owners and Admins; the body is the whole page: a `show…` left out is false, `expiresAt` left out is none) answers
  `PublicPage` (C16.4) and creates the page when there is none; an expired page is replaced by a new token. Refusals in
  this order: 403 (role), 409 `document-in-trash`, 402 `feature-not-included` (`public_pages`), 403 `profile-hidden` (a
  moderator hid the person or Team, either in the local projection or in the current Accounts response). `DELETE` unpublishes (204). Every
  change raises `settings_version`.
- **Reports.** `POST /api/reports {kind: 'page', id: <token>, category, reason?}` (signed in) is the shared packages' route
  for every app. `ReportablePages` sends a copy: the page's address, the title, the text with where its links go, and up
  to 4 images. It goes to Accounts, or to Support when the installation chose that ([workspaces.md](workspaces.md#report-a-bug)).
  The report names the document's ID, so a decision outlives the token.
  `documents.page_hidden_at` closes every public link to that document across republication. A decision about the
  person or Team sets `Workspaces.HiddenAtUtc`, which independently closes all of theirs. The worker commits the
  visibility changes with the feed cursor in one transaction. A stale replica cannot release either hold.
  The share dialog exposes `pageHidden` and links to the decision. Arxtic consumes direct profile decisions by
  workspace ID because the app has no profile directory.
- **Render.** The API asks collab for `GET /internal/documents/{id}/render?view=public` (C7): `publicView` (C18.2) of
  the live document, else the stored state, with `renderHash`. The internal
  response also carries the full document's `stateHash`. The API caches a
  public or section render for up to 60 seconds only when this hash matches
  the persisted revision. The public ETag still depends on visible content.
- **`GET /api/public/{token}`** (anonymous) answers 200 `PublicPageView`, or 404 `link-not-found` when the token is
  unknown, unpublished or expired, the document is in the trash, the workspace is deleted or doesn't include Arxtic,
  the plan lacks `public_pages` today, a moderator hid the page or its publisher, or collab refuses the render (404, or 413 over 8 MiB). An unreachable collab
  service is 502 `collab-unavailable`. Headers: `ETag: "<renderHash>.<settingsVersion>.<aroundHash>"`
  (304 on a matching `If-None-Match`, or `*`; `aroundHash` is 16 hex digits of the SHA-256 of the title, `sections` and
  `citations`, so a rename or a new fetch refreshes open pages), `Cache-Control: no-cache`, `Referrer-Policy: no-referrer`, `X-Robots-Tag: noindex,
  nofollow`.
- **Cache.** Renders are kept in process, keyed by the document's stored `document_projections.state_hash` and the
  settings version. Only renders whose collab state hash matches the stored projection are reusable, for up to one
  minute. At most 500 documents and 64 MiB. Publishing and unpublishing drop the document's entry. Stored state trails
  live typing by the save debounce (C7, at most 10 seconds).
- **Rate limit.** `Public:RequestsPerMinutePerIp` (120) per client address (after the forwarded-headers settings) on
  both public routes, then 429 with `Retry-After`. The frontend's nginx adds its own per-address limit on
  `/api/public/` (5 a second, a burst of 60).

```ts
PublicPageView = {
  title: string, updatedAt: string,               // the last edit; no names
  content: JSONContent,                           // publicView; image fileIds replaced (below)
  sections: { sectionId: string, title: string, lastChangedAt: string | null,
    checkedAt: string | null,                     // when the last of its sources was read, to the hour
    underReview: boolean }[],                     // a change waits for review; only with showWaiting
  citations: { name: string, url: string | null, fetchedAt: string | null }[] | null,   // only with showCitations
  pollSeconds: number,                            // Public:PollSeconds (30)
  embeds: { [sectionId: string]: { title: string, content: JSONContent[] } | { unavailable: true } },  // C42
  lastVerifiedAt: string | null                   // C12.2: when someone last verified it; no names
}
```

- **Embedded sections** (C42). Each `sectionEmbed` the render shows gets an entry in `embeds`: the section's title and
  its `publicView` cut to it (collab's section render, its image `fileId`s replaced on this page's token), only while
  the section's document has a live public page of its own (not revoked or expired, outside the trash), in the same
  workspace, with the section attached there; otherwise `{unavailable: true}`, with no reason. A page that shows an
  embed has `ETag: "<renderHash>.<settingsVersion>.<aroundHash>.<embedsHash>"`, the SHA-256 of each embed's `sectionId`,
  `renderHash` (or `u`) and title, so an accept in the embedded document refreshes the page; a page without embeds leaves
  that part out. A verified document's ETag ends with `.v<verifiedAt in Unix milliseconds>` (C12.2), so a new
  verification refreshes "Last verified" on open pages. The image route also serves an image an embed the page currently shows holds. Section renders are
  cached for at most a minute, only when collab reports the same state hash as the stored projection.

- **Images.** Each image node's `fileId` is replaced by its URL, `/api/public/<token>/files/<fileId>` (a `fileId` that
  isn't a UUID becomes null). `GET /api/public/{token}/files/{fileId}` serves a PNG, JPEG, GIF or WebP of the
  document's workspace only while the current render shows it, with C12's file headers and
  `Cache-Control: private, no-cache`. The browser must revalidate every image. Unpublishing or disabling public pages
  returns 404 for both the page and its images.
- **The citations footer** lists the enabled source inputs of the document's live sections: name, and the latest
  successful fetch time. `url` only for WebPage, RSS and GitHub sources, without credentials, query or fragment
  (GitHub as `https://github.com/{owner}/{repo}`, and only as C16.3 says); never for any other connector (API, Manual, uploads and the C36–C40
  connectors), and never their settings.
  Off by default.
- **The page** (web app, `/p/:token`, its own lazy chunk outside the app shell and sign-in) renders `content` with
  doc-core's schema through ProseMirror's `DOMSerializer`: no editor, Yjs or collab. It fetches the API without
  credentials, a bearer token or a referrer; reads no session and loads no web fonts; loads Mermaid lazily in strict
  mode with the same sanitizer as the editor; gives links `rel="nofollow ugc noopener noreferrer"`,
  `referrerpolicy="no-referrer"` and `target="_blank"` (`#fragment` links stay on the page; headings carry
  `data-anchor`, never an `id`). It polls every `pollSeconds` with `If-None-Match` while visible, pauses while hidden,
  honours `Retry-After`, replaces only changed top-level blocks keeping the scroll position, and becomes "not
  available" on a 404. It sets `<meta name="robots" content="noindex, nofollow">`.
- **nginx.** `location ^~ /p/` serves the app's `index.html` with `X-Robots-Tag: noindex, nofollow`,
  `Referrer-Policy: no-referrer` and `Cache-Control: no-cache`, plus the usual security headers and CSP.
  `PublicPage.indexable` is always false: indexable pages would need a server-rendered page.

| A public page never shows | Because |
|---|---|
| Pending suggestions | `publicView` is built on the accepted view, and `renderHash` ignores them |
| Comments or their anchors | `readerView` drops the marks, and no thread data is served |
| Names, emails, avatars of authors and editors | No user fields in `PublicPageView`; mentions are just text |
| The workspace, project or document ID | The token is the only identifier |
| Section instructions, sources' settings, credentials | Not served; source URLs only by the footer's rule |
| Other files of the workspace | The image route checks the current render |
| Version history, presence | Not served |

## C22. Files: guest, public and signed URLs

| Route | Who | Rule |
|---|---|---|
| `GET /api/workspaces/{slug}/files/{id}` | members | C12 |
| `GET /api/shared/documents/{docId}/files/{fileId}` | level ≥ View | A file uploaded for this document, or a workspace file with no owning document that appears in the projection (C5) |
| `GET /api/public/{token}/files/{fileId}` | anyone with the token | C21 |
| `GET /api/files/{fileId}?exp=&sig=` | anyone with the signed URL | `sig` is the base64url HMAC-SHA256 of `files\n<fileId>\n<exp>` with the `files` key (below), a member's URL with `&member=true` of `files\n<fileId>\n<exp>\nmember`; `exp` is unix seconds, at most 7 days ahead. Every refusal (tampered, expired, too far ahead, another purpose, an unknown file) is 404. C12's headers; cached no longer than the URL lives |
| `GET /api/workspaces/{slug}/files/usage` | any member | `{storedBytes, downloadedBytes, downloadsResetAt}`: all its files and the text of the notes and documents kept as sources, and what was downloaded of the files this month (UTC), next to the plan's `storage_mb` and `monthly_delivery_mb` |
| `POST /api/workspaces/{slug}/files/sign {fileIds[]}` | any member | `{urls: {<id>: path}}` for the workspace's files, valid `Files:SignedUrlMinutes` (15), as relative paths (`/api/files/…`); at most 200 IDs; IDs the caller can't read are left out |
| `POST /api/shared/documents/{id}/files/sign {fileIds[]}` | level ≥ View | The same, for the document's files |

- **File ownership.** An image reference by itself grants no access to another document's files. Workspace exports,
  archives, copies and templates check that the member can read the owning document. Shared and public views, including
  report images, use only this document's files and the workspace files it shows. A visible embedded section follows the
  same rule for the document it comes from.
- **Downloads.** Each of the four routes that answer a file counts its bytes against the workspace's `monthly_delivery_mb`
  (`FileDownloads`, the shared packages' `DownloadMeter`) once access is checked. Guests, visitors and signed URLs without
  `member` stop at the limit, members and the editor's URLs at twice as much: 429 `download-limit`. A page shows a picture that
  can't load as one it can't show.
- **Signatures** are the shared packages' `AppSecret.Sign` with the purpose `files`.
- **The editor** signs the images a render shows in one call (batches of 200), reuses a URL while its `exp` is more
  than 60 seconds away, signs again once after an `<img>` fails, and shows an ID missing from `urls` as an image that can't
  be shown.
- **HTML exports** (member and shared routes): collab writes each image's `src` from a per-export random marker
  template; the API replaces each file the reader may see with an absolute signed URL on `App:PublicUrl`, valid
  `Files:ExportUrlDays` (7), and any other with an empty `src`.
- **Known limit:** a signed URL works until it expires, even after access changes.
- **`App:SigningSecret`:** required, at least 32 bytes. The chart generates it (`signing-secret`) and keeps it on
  upgrades. Previous secrets can verify older signatures, but only the active secret signs links.

## C23. Notifications

### C23.1 Kinds and fields

```ts
Notification = { id, kind: 'ChangesWaiting' | 'SectionStale' | 'SectionFailing' | 'Mention' | 'CommentReply'
  | 'CommentAdded' | 'CommentAssigned' | 'ShareInvitation' | 'SuggestionResolved' | 'ReviewDue' | 'ReviewRequested'
  | 'SourceUnreadable' | 'WeeklyReport',
  documentId, text, by: string | null, quote: string | null, place, url, createdAt, readAt: string | null }
```

It is the shared packages' notification with `kind` and `documentId`. `text` is a whole sentence, `by` the name of who did it, `quote` what was said or
changed, and `place` the workspace, after the document when the sentence doesn't name it.

- **Table** (LiveSections context): `notifications` gains nullable `thread_id`, `comment_id`, `suggestion_id` and
  `actor_user_id`.
- **New kinds.** `ShareInvitation`: a Direct share was made, or a group share gave the person something (C16.8); not
  for a link redemption. `SuggestionResolved`: the
  author's Person suggestion left Pending through someone else. `ChangesWaiting` with `sectionId: null`: a Person or
  Agent suggestion outside live sections, to the people C11 names (an Agent's even when that is its token's
  person); an Agent suggestion in a live section sends that section's `ChangesWaiting` (C11). Assistant suggestions
  notify nobody: they answer the person's own request. Comment kinds: C19.7. `ReviewDue`: a document's review fell
  due or became overdue, to its owner (C12.2); verifying the document marks everyone's read. `ReviewRequested`: a member
  asked for the document's waiting changes to be reviewed, to the people C11 names; read for everyone once none waits.
  `WeeklyReport`: a document's weekly report was made, to its readers (C12.4).
- **One unread notification per:** (user, kind, section) for the live-section kinds; (user, kind, thread) for comment
  kinds; (user, document) for `ShareInvitation`, a body `Mention`, `ReviewDue`, `ReviewRequested`, `SourceUnreadable` and `WeeklyReport`; (user, suggestion) for `SuggestionResolved` and a
  Person or Agent `ChangesWaiting` with no section. A newer event refreshes it. The database holds the rule: a unique
  index over the unread rows' person, kind, document, section, thread and suggestion (`ux_notifications_unread_subject`),
  so of two events at the same moment the second looks again and refreshes the first's notification.
- **`actor`:** who caused it, most recently: whoever commented, mentioned, assigned, shared, resolved or asked for a review; a Person
  suggestion's author; and for an Agent suggestion, in a live section or outside, the token's person (the text names
  their agent). Null for what the app does itself: a section's run, a stale or failing section, a review reminder, a weekly report, and
  a body mention with no last editor recorded. A newer event replaces the actor with its own, as it does the title and
  body. Account erasure deletes the notifications whose actor is the erased person (workspaces.md, "Account deletion").
- **Visibility, by the reader's level now:** `ChangesWaiting`, `SectionStale`, `SectionFailing`, `SourceUnreadable`,
  `ReviewDue` and `ReviewRequested` need Edit; a comment `Mention`, `CommentReply`, `CommentAdded` and `CommentAssigned` need ≥ Comment; `ShareInvitation`, a body `Mention` and
  `SuggestionResolved` need ≥ View; a `WeeklyReport` needs membership too.
- **`url`:** `/w/<slug>/d/<id>` for members, `/shared/d/<id>` for guests; comment kinds add
  `?panel=comments&thread=<tid>`, suggestion kinds `?panel=changes&suggestion=<sid>`, live-section kinds keep
  `?section=<sid>`, `ReviewDue` adds `?review=open` (the web app opens the review dialog) and `ReviewRequested`
  `?panel=changes`. `WeeklyReport` adds `?panel=history&version=report`, which opens the latest report.

### C23.2 Routes

| Route | Who | Returns |
|---|---|---|
| `GET /api/notifications?unread=true&kind=<a,b>&cursor=&limit=` | signed in | `{ items: Notification[], nextCursor }`: the caller's across their workspaces and the documents shared with them, newest first, 50 a page and at most 100 |
| `GET /api/notifications/count` | signed in | `{ count }`: unread ones that came since the page was last opened, at most 100 |
| `POST /api/notifications/seen` | signed in | 204; the page was opened, so the count starts again |
| `POST /api/notifications/read {ids?}` | signed in | 204; without `ids`, all of them |

### C23.3 Email

Accounts sends every email and knows who wants what. The worker says what is in them, through the shared packages'
`AddNotificationEmails` and `AddDigests`, which decide when.

- **Unseen notifications** (`UnseenNotifications`): the unread ones the person may see now (C23.1), of every kind but
  `ChangesWaiting` and `SectionStale`, which come with each update of a source, and `WeeklyReport`, which has an email of
  its own. A kind is emailed when somebody did
  something that concerns the person, or when something stands still until they act. `Users.NotificationsMailedAt` is how
  far emails have told them, beside `NotificationsSeenAt`.
- **The summary** (`DigestWriter`): over the person's workspaces whose plan includes Arxtic, asked of Accounts again
  first. Where they can edit: pending suggestions made in the period, by document. In the documents they starred or
  opened lately (C12.1): suggestions accepted in the period, all or in part, or applied automatically. Neither has what
  they wrote or resolved themselves, or a document they can't open. Null, so no email, without any.

### C23.4 Phones and computers

With `Features:push` on (off by default), the shared packages have the routes (`/api/push`), the browser's part, the tables
(`PushDevices` and `PushPosts` in the Users context, so that they go with a deleted account) and the worker that sends.
`NotificationSender` hands what it saved to `INotificationPush`, which posts the kinds of the emails (C23.3) to people with a
device, if they may see them (C23.1) after Accounts was asked for their workspaces. It never fails the sender: the page has them all.

## C24. DOCX import and export, print and PDF

### C24.1 Import

- **The upload.** `POST documents/import` (multipart) recognizes a Word file by its bytes: the ZIP signature, then
  `[Content_Types].xml` (read through a bounded stream with DTDs prohibited) declaring the WordprocessingML main part.
  A ZIP that isn't one is 415. Its cap is `Documents:MaxDocxImportBytes` (10 MiB by default, at most 20 MiB, so the
  base64 body fits collab's 32 MiB internal cap; 413 `file-too-large`); Markdown and HTML stay at 2 MiB. Edit access is
  checked before the body is read, and the 20-imports-a-minute limit applies.
- **The API asks collab** `POST /internal/import {format: "docx", content: <base64>}` (C7). In a conversion worker:
  1. **The ZIP is checked before anything is inflated**, by a reader of collab's own: at most 1,000 entries, 64 MiB
     declared uncompressed, and a compression ratio of at most 100 for each entry over 64 KiB (413
     `too-large-to-convert`). Each part inflates only when read, limited to its declared size (413 past it), with its
     length and CRC checked. Encryption, ZIP64, split archives, overlapping entries, duplicate names, methods other than
     stored and deflate, another package type, and any XML part holding `<!DOCTYPE` or `<!ENTITY` (in any case or
     encoding) are 422.
  2. **mammoth** turns the document into HTML, with `includeEmbeddedStyleMap: false`, `externalFileAccess: false`, and
     a style map for underline, highlight, `Title`, and the `Code`, `Code Block` and `Quote` styles the export writes.
     Headings 4–6 become 3. Merged cells are flattened, a table without a header row gets its first row as the header,
     footnotes and endnotes are appended as a list, comments are dropped, and tracked changes read as their current
     text. mammoth starts a list again at 1 after a picture or a paragraph between two steps, so the numbers are counted
     from the file's own XML first (`docx-numbers.ts`). A step that belongs to one in the list above gets an item without
     words around it, with that one's number.
  3. The HTML import turns that into the document, so C2's link rules and the 20,000-block cap apply.
- **Images** are checked by their bytes (PNG, JPEG, GIF, WebP), de-duplicated, and capped at 50 images and 20 MiB in
  all (413 `too-large-to-convert`); others (EMF, WMF, SVG …) are left out with a warning. The answer is `{json, images:
  [{ref: "arxtic-import:<n>", contentType, data}], warnings}` (at most 20 warnings of 200 characters). The API stores
  each image as a file of the new document (C12's type detection; one over `Storage:MaxFileBytes` is left out with a
  warning), rewrites the refs to file IDs (any other image node becomes an empty paragraph), and creates the document
  (reason `Import`). If that fails, the row goes and stored objects are deleted.
- **The answer** is `Document & {warnings: string[]}`; `warnings` is present only on a Word import.
- **The web app** imports a Word file only as a new document (mammoth never ships in its bundle), titled after the
  file.

### C24.2 Export

- **`GET documents/{id}/export?format=docx`**, and the shared route (C16.3). The API embeds the images the stored
  projection's `files` lists that the caller may see (the workspace's for members; the document's for guests), up to
  20 MiB in all; collab answers `POST /internal/documents/{id}/export {format: "docx", images}` (C7) with the accepted
  view: no suggestions, no comments. With embedded sections, the API sends their content in `embeds` (C7), for md and
  html too.
- **Mapping.** Headings; paragraphs; bold, italic, underline, strike; code as a `Code` run; highlight as Word's
  highlighter; links as hyperlinks; bullet and ordered lists (with `start`); task lists as ☐ and ☑; quotes in a
  `Quote` style; code blocks in a `Code Block` style; callouts as a shaded paragraph with a bold tone label; details as
  the summary in bold, then the content; tables with a repeated header row, `colspan` and `rowspan`; images inline,
  scaled to fit 6.5 in; Mermaid as its source in a `Code Block` with a "Mermaid diagram" caption; a whiteboard as one
  italic line, "Whiteboard: " and its text (or "Whiteboard drawing"); hard breaks and rules;
  mentions as `@label`; live sections as their content; embedded sections as the content the API sent, or "Embedded
  section not available.". Images collab wasn't sent, and WebP, become a placeholder line.
- **Properties.** The title is the document's, the creator "Arxtic", and no email appears anywhere. Characters XML
  can't hold are removed.
- **Limits.** At most 64 MiB (413), within `Collab:ConversionTimeoutMs`; exports keep their 10-a-minute rate limit.
- **Headers.** `Content-Disposition: attachment; filename="<title>.docx"`,
  `application/vnd.openxmlformats-officedocument.wordprocessingml.document`, and C12's `nosniff` and sandbox CSP.

### C24.3 Libraries and round-trip limits

- `mammoth` 1.13.0 (BSD-2-Clause; its `jszip` dependency taken under the MIT side of its dual licence) and `docx`
  9.15.1 (MIT), pinned exactly, run only in collab's conversion workers.
- **What doesn't survive export then import:** merged cells (flattened); task items (☐/☑ text); callouts and details (a
  bold label and shaded paragraphs); horizontal rules and image width; WebP and missing images (a placeholder);
  `#fragment` and `arxtic-*` links (their text); mentions (`@label`); Mermaid (a code block); live sections (their
  content).

### C24.4 Print and PDF

- **"Print or save as PDF"** in the editor's More menu calls `window.print()` once the menu has closed.
- **`@media print`** (in `styles/editor.css` and `live.css`): the app's sidebar and bars, the editor's chrome, menus,
  carets and cards, and pending insertions (inline and block) are hidden; pending deletions and comment highlights
  print as plain text; live section headers become a one-line caption; no breaks inside table rows, images, diagrams
  or code; headings stay with what follows; `@page` margins.
- Readers print the reader view. PDF is the browser's "Save as PDF"; there is no server-side PDF.

## C25. Rules beside other authors

What a section run, an agent and the assistant may do to a document other people write in too. Code comments cite the
numbers; the contract named after each has the details.

1. **Superseding.** A section run sends `supersedeIds`: only its own section's pending `Section` suggestions (C7, C11).
2. **Waiting for people's suggestions.** A run blocked only by others' pending suggestions is Skipped, its change held,
   and released once they're resolved or orphaned (C11, C20.5).
3. **The cumulative deletion ledger** and the `CumulativeDeletion` flag (C11, C8).
4. **The symbol before a figure**, and the letters `ᐨ Ⲻ 一` in the minus class (C8 rule 7).
5. **Who wrote a patch, and where**: `OutsideScope`, `SectionNode`, citations by ID or web address (C8).
6. **The stream cap**: ten at once for each person (C11).

## C26. The tool layer

One set of tools in the API, for the MCP server (C27) and the assistant (C28). Namespace `Arxtic.Application.Tools`;
registered by `AddArxticTools`.

```csharp
[Flags] public enum ToolScope { None = 0, Read = 1, Comment = 2, Suggest = 4, Apply = 8, Manage = 16 }
public enum ToolClient { Mcp, Assistant }

public sealed record ToolCaller(string Sub, Guid UserId, string UserName, Guid WorkspaceId, string WorkspaceSlug,
    ToolScope Scopes, ToolClient Client, string AuthorName, Guid? ApiKeyId,
    string? AgentName = null);   // the agent's own name ("Claude": the key's, or the connected app's); null for the assistant

public interface IArxticTool
{
    string Name { get; }                   // snake_case
    string Description { get; }
    ToolScope Scope { get; }
    JsonElement InputSchema { get; }       // JSON Schema 2020-12, built once; a snapshot test pins it
    JsonElement OutputSchema { get; }
    IReadOnlyList<ToolClient> Clients { get; }   // default: Read tools for both clients, the rest for MCP only
    Task<ToolResult> InvokeAsync(ToolCaller caller, JsonElement input, CancellationToken cancellationToken);
}
public sealed record ToolResult(JsonElement Structured, string Text, bool Truncated = false, string? NextCursor = null);
public sealed class ToolException(string code, string message) : Exception(message) { public string Code { get; } = code; }
public interface IToolRegistry { IReadOnlyList<IArxticTool> For(ToolClient client); IArxticTool? Find(string name); }
```

### C26.1 Permissions are the API's

Every call runs the same path (`ArxticTool<TInput>`):

1. **The scope** (`insufficient-scope`).
2. **The caller is a member of the workspace now**, and it is the workspace and person the caller was made for. Guests
   have no tools; a removed member, another workspace or a mismatched caller is `not-found`.
3. **The input** against the tool's schema (`invalid-input`). Optional properties accept `null`.
4. **The API's own commands and queries**, sent with `caller.Sub` and the workspace slug, so the C16 levels,
   entitlements and rate limits apply unchanged. Effective rights are the token's scopes intersected with what the
   role allows now: a Viewer's tools only read, and read the accepted view.
5. **Errors** become `ToolException` codes taken from the problem types: `not-found`, `forbidden`,
   `insufficient-scope`, `invalid-input`, `conflict`, `suggestion-resolved`, `needs-person` (C26.2), `limit-reached`,
   `feature-not-included`, `rate-limited`, `collab-unavailable`, `ai-unavailable`, and `internal` for a server-side
   failure, which says nothing more.
6. **The result is bounded** (below) and the call is logged: tool, client, user, workspace, token ID, outcome and
   milliseconds; never inputs or outputs.

### C26.2 Tools

| Tool | Scope | Clients | Input → output |
|---|---|---|---|
| `list_projects` | Read | both | → `{projects: [{id, name, archived}]}` (≤ 100) |
| `search` | Read | both | `{query ≤ 200, projectId?, limit ≤ 20}` → hits `{documentId, title, snippet, updatedAt}`; snippets plain text, ≤ 300 characters. Documents that say it in other words come last (C43.5) |
| `list_documents` | Read | both | `{projectId?, cursor?, limit ≤ 50}` → summaries, each with `review: {state, dueAt, verifiedAt, changedSinceVerified}` or null (C12.2; no names) |
| `create_project` | Apply | MCP | `{name ≤ 200, description? ≤ 2000}` → `{projectId, name}`. Checks the project cap under the workspace lock |
| `list_templates` | Read | MCP | `{}` → `{templates, truncated}`. Built-in web and feed templates with input slots and field names |
| `list_versions` | Read | MCP | `{documentId, beforeNumber?}` → `{versions, truncated}`. Up to 100 newest first |
| `read_version` | Read | MCP | `{documentId, versionId, offset?}` → `{documentId, versionId, number, markdown, nextOffset}`. Accepted text only, UTF-16 offsets |
| `find_passages` | Read | MCP | `{question ≤ 1,000, projectId?}` → `{documents: [{documentId, projectId, title, project, editedAt, passages: [{blockId, type, markdown}]}], truncated}`: Ask your workspace's retrieval by words (C49.5), at most 24,000 characters of passages |
| `read_document` | Read | both | `{documentId, fromBlock?, maxBlocks ≤ 500}` → `{id, title, brief, access, outline (≤ 200 headings), sections: [{sectionId, title, mode, state, blocks (on this page)}], blocks: [{id, type, sectionId, markdown, hash, truncated, pendingSuggestionIds}], suggestions (≥ Comment), truncated, nextCursor}`. Blocks are the accepted view from collab's live projection (the stored one while collab is unavailable), so `hash` is the current `baseHash`. The text form is Markdown with `<!-- block:<id> hash:<hash> -->` before each block. An embedded section (`type: "sectionEmbed"`, C42) reads as `[Embedded live section <sectionId>]`, never its content; in document scope it is a node like a live section's (an anchor for inserts; `replace` and `delete` are `SectionNode`) |
| `list_suggestions` | Read (pending from Comment) | both | `{documentId, status?}` → `{suggestions, truncated}` (≤ 100). Each edit that waits has the `markdown` it writes; when they don't all fit, the longest texts are null first (over 20,000 characters, then over 2,000) |
| `list_comments` | Read (needs ≥ Comment) | both | `{documentId, status?, cursor?}` → `{threads, nextCursor, truncated}` (≤ 100). Follow the cursor for more threads or replies. Concatenate fragments of a repeated comment ID. |
| `section_status` | Read | both | `{sectionId}` → the section and its last 5 runs |
| `list_sources` | Read | both | `{projectId?}` or `{documentId?}` → a project's sources (or a document's project's), without their settings |
| `read_source` | Read | assistant | `{documentId, sourceId, cursor?, maxChars 1,000–100,000}` → the latest successful snapshot's text of a source the document's sections or project use, paged |
| `propose_edits` | Suggest | MCP | `{documentId, sectionId?: uuid \| null, summary ≤ 300, edits: [C8 edit, baseHash for replace and delete, citations?] ≤ 40}` → `{suggestionId \| null, applied, conflicts, dropped, flagged}`, each naming edits by their index |
| `apply_edits` | Apply | MCP | the same → the same, plus `versions` and `suggestedInstead` |
| `create_document` | Suggest or Apply (a template also Manage) | MCP | `{projectId, title ≤ 200, markdown?}` or `{projectId, title, templateKey, inputs, timezone?}` → `{documentId, suggestionId?, partial?, recovery?}`. On partial success check the document and suggestions before retrying the proposal on that ID. With Suggest the document starts empty and its Markdown (≤ 64 KiB) waits as one suggestion; with Apply it is the content |
| `accept_suggestion`, `reject_suggestion` | Apply | MCP | `{suggestionId, blocks?}` → `Suggestion`. A machine-authored suggestion with a pending edit the guardrails flagged (C8's reasons, `LargeDeletion`, `CumulativeDeletion`; so whatever `apply_edits` suggested instead) is refused `needs-person`, whatever `blocks` names: a person accepts it in the app or through the API. Rejecting it is allowed |
| `comment` | Comment | MCP | `{documentId, anchor?: {block, quote ≤ 1,000}, body ≤ 10,000}`: the anchor is the first occurrence of the normalized quote in the block's projected text, else `invalid-input`; without one, a document-level thread |
| `reply` | Comment | MCP | `{threadId, body}` |
| `add_source` | Manage | MCP | `{projectId, name, connector: "WebPage" \| "Rss", config, checkInterval?}`; connectors that hold secrets are refused |
| `create_live_section`, `update_live_section` | Manage (and Apply for `changes: ApplyAutomatically`) | MCP | C12's fields; placement `wrapBlocks` or `afterBlock` |
| `run_section` | Manage | MCP | `{sectionId}` → `{jobId, followUp}`, gated and metered exactly as Update now, for the token's person |

A citation is `{sourceId | sectionId | url, quote}`, exactly one of the three: a source or live section **of the
workspace**, checked against the source's latest successful snapshot or the section's Markdown, or a web address,
shown unverified. Conflicts arrive as C3's reasons, `section-node` included.

**Output bounds.** A result (structured and text together) is at most `Tools:MaxResultBytes` (256 KiB); lists hold at
most 100 items and say when they were cut; a block's Markdown is cut at 64 KiB (or a quarter of the bound) with
`truncated: true` on that block; a longer document pages with `nextCursor`, the next block's ID. Inputs follow C7's
patch caps: 40 edits, 64 KiB of Markdown each.

### C26.3 `EditProposer`

Shared by `propose_edits`, `apply_edits`, `create_document` and the assistant.

1. **Access.** Edit on the document now, outside the trash. A section must be the document's and not detached.
2. **Scope.** `sectionId` is section scope; `null` is document scope (the top-level blocks outside live sections, with
   inserts next to a section's node allowed); a selection (`Blocks`, the assistant's refine) must lie all in one
   section or all outside.
3. **Validation** through C8's author mode (`PatchAuthor.Agent` or `Assistant`).
4. **Recording.** The suggestion is stored first (author kind `Agent` or `Assistant`, `AuthorUserId` the person
   or, for a weekly check (C12.3), null, `AuthorName` from the caller), then sent with base hashes and **no** `supersedeIds` (the field is left out). A 503 is
   retried with the same ID, then `already-applied` is read from the document. A refusal removes the record, and so
   does a patch where nothing went in (`suggestionId` null). A patch left without an answer (still unavailable after
   the last try, or the caller's token fired: the assistant's Stop or deadline, an MCP client gone) may have gone in,
   so before the error is passed on, what it did is read from the document without the caller's token: a suggestion
   found there records its blocks (so a person can accept or reject it), one that isn't is removed, and a direct patch
   that went in is counted as an answered one is (below), with what it removed measured between the projection the
   edits were made against and the document now. When that read fails too, `SuggestionOrphanSweep` records the blocks
   of the assistant's and agents' pending suggestions that hold none but are listed by a projection stored more than a
   minute after them; one the projection doesn't list is settled as an orphan (C11). Once collab has answered, the
   record and the bookkeeping after it are saved whatever the caller's token does.
5. **Direct** (`apply_edits` only). Any flagged edit, or the validator's large deletion, sends the whole patch as a
   suggestion instead. `maxDeletionShare` is `LiveSections:AutoDeleteThreshold` over the scope, tightened by the
   scope's deletion ledger (C11): the section's, or the document's outside live sections. What the change removes is
   added to that ledger (an agent's change is never a review, and neither is its accept or reject). Collab's `large-deletion` sends it again under the same ID as a suggestion, flagged `LargeDeletion`
   or `CumulativeDeletion`. Versions BeforeAi and AfterAi carry the `suggestion_id`; the document is marked edited and
   the section's readers are marked.
6. **Accepting a proposal through a tool.** Large deletions are flagged on both proposed and direct edits.
   Before an agent accepts a machine-authored change, the resolver checks the requested blocks against the
   current deletion allowance. It records words removed from blocks the collaboration service actually resolved.
   A flagged or over-budget proposal still needs a person to accept it.
7. **No supersede, ever.** A `pending-suggestion` conflict is reported to the caller. A suggestion in a live section
   counts in its pending changes, and the section's runs wait for it (C11).
8. **Notifications.** An Agent suggestion left pending (`propose_edits`, `create_document` with Suggest, or `apply_edits`
   suggested instead) sends `ChangesWaiting` as a section run's does: in a live section, the section's notification to
   the people C11 names (one unread per section); outside, to the same people (one unread per
   suggestion). Either way its `actor` is the token's person (C23.1), who is told too, since the agent works on its
   own. A direct change notifies nobody, and neither does any Assistant suggestion (C23.1).

**Known limits.** A `comment` anchor computed from a block's projected text can miss in blocks with mentions, images, pending
suggestions or several paragraphs before the quote; collab then answers `anchor-moved` and the tool `conflict`.

## C27. MCP

### C27.1 Server

- **Package and protocol.** `ModelContextProtocol.AspNetCore` 2.4.1 (Apache-2.0), pinned exactly. Streamable HTTP in
  **stateless** mode: no server-side sessions, every POST carries its bearer token, answers may be SSE, and there is no
  standalone GET stream (the server never sends unprompted messages). The protocol version is what the SDK
  negotiates. Capabilities include tools and, with C27.7 enabled, resources for the preview.
- **Where.** In the API process at `/mcp`, behind the `agent` authorization policy. Server info: name `arxtic`, the
  app's version, and short instructions. Request bodies are at most 1 MiB (413,
  chunked bodies included). `Features:mcp=false` answers 404 on `/mcp`.
- **Tools.** API keys and C27.7 connections list and call only reviewed tools allowed by effective scopes.
  They share source redaction and review gates. OAuth metadata and the embedded preview are specific to C27.7.
  Direct provider tokens list every MCP tool. `tools/list` includes names, descriptions and input and
  output schemas, with `annotations.readOnlyHint` true for Read tools. `tools/call` runs
  the tool as the token's person (C26.1). `ToolResult.Structured` is `structuredContent` and `Text` the text content; a
  refusal is an `isError` result whose text is `<code>: <message>`, with no `structuredContent`. An unknown tool is
  JSON-RPC `-32602`.
- **Routing.** The frontend's nginx proxies exactly `/mcp` (at most 1 MiB, unbuffered) and
  `/.well-known/oauth-protected-resource` to the API; the chart's Ingress and HTTPRoute route `/mcp` (exact) and
  `/.well-known/oauth-protected-resource` (prefix) to the backend.

### C27.2 API keys

The shared packages keep the keys, in the table `AgentKeys` of the Users context, and check and list them. They start with
`arxtic_key_`. Someone has at most 20 in a workspace, for 1 to 365 days, 90 unless they choose.

- **Scopes and roles** (`ApiKeyRules`). Members who can edit may hold every scope; Viewers only `read`, which every key has.
  Asking for more is 422 `scope-not-allowed` with `allowed`. On every call the key's scopes are narrowed to what its person's
  role allows now, so a demoted Member's key only reads.
- **Routes** (`/api/workspaces/{slug}/…`). Only making a key needs the `agents` feature.

  | Route | Who | Returns |
  |---|---|---|
  | `GET api-keys` | members | `{items}`: their own, newest first, with those that expired in the last 30 days; everyone's for Owners and Admins |
  | `POST api-keys {name (1–80), scopes?, expiresInDays?}` | members | 201 `{secret, key}`; 409 `too-many-api-keys` (`max`) |
  | `DELETE api-keys/{id}` | the key's person, or an Owner or Admin | 204; 404 when it is gone already |

  ```ts
  Key = { id, name, prefix, scopes: ('read'|'comment'|'suggest'|'apply'|'manage')[], createdAt, expiresAt,
    lastUsedAt: string | null, owner: string | null, mine: boolean }
  ```

- **On every request** the key is there and hasn't expired (else 401 with `WWW-Authenticate: Bearer`), and its person is still
  a member of the workspace (else 403). A plan without Arxtic is 403 `product-not-included` and one without `agents` 402
  `feature-not-included`. Before that the API asks Accounts for the person's workspaces, at most every 10 minutes per
  process, and stores them as at sign-in; 503 `accounts-unavailable` when it can't. Once Accounts says that someone left a
  workspace, their keys there are deleted.
- **HTTP access.** Only [named workspace routes](agents.md#http-api) take a key (`AllowKeys(scope)`); any other route,
  and a missing scope, is 403 `insufficient-scope`. A different workspace is 404.
- **Attribution.** `ToolCaller.AuthorName` is "<the key's name> (<person>'s agent)", for example "Claude Code
  (Alice's agent)". A name that can't be shown, such as one that turns the text around it, is "Agent".

### C27.3 Protected-resource metadata

While connections are on (C27.7), `GET /.well-known/oauth-protected-resource`, and its path form
`/.well-known/oauth-protected-resource/mcp` that MCP clients probe, answer the RFC 9728 metadata: the resource
(`<App:PublicUrl>/mcp`), `Accounts:Url` as the only authorization server, and the scopes `arxtic.read`,
`arxtic.comment`, `arxtic.suggest`, `arxtic.apply` and `arxtic.manage`. Otherwise both are 404.

### C27.4 Limits and metering

- **Rate limits** ([`RateLimits:*`](shared-settings.md#server): 60 requests a minute per key or connection, twice that
  per person across theirs, 600 per address) count every request with a key or connection, on `/mcp` and `/api` alike:
  429 `rate-limited` with `Retry-After`. All are counted per API process.
- **Metering.** Tool calls don't call the model and aren't metered. `run_section` holds and charges `ai_tokens`
  exactly as Update now does, for the token's person. There is no new meter.
- **Entitlement.** Making and using a key need the `agents` feature (402). Members can still list and revoke keys
  after a downgrade (C27.2).

### C27.5 API keys page (web app)

`/settings/api-keys` is the shared packages' page. Arxtic says what each scope lets a key do, and marks those a Viewer can't
give, or that need MCP while it is off.

### C27.6 Safety

- Tools return document and source content as data; the server never acts on instructions in it.
- Edits are suggestions unless the key has `apply`, and even then C8's guardrails turn flagged edits and large
  deletions into suggestions (C26.3), which only a person can accept: `accept_suggestion` refuses a guardrail-flagged
  suggestion from an agent, the assistant or a live section (`needs-person`, C26.2).
- A key sees one workspace, and only what its person may see now. Every tool call is logged (tool, person,
  workspace, key ID, outcome, milliseconds); never keys, their hashes, inputs or outputs.

### C27.7 Connected assistants

People connect an assistant through Accounts, at `/connect?client=chatgpt|claude|codex|claude-code`, unless
`Features:connectors` or `Features:mcp` is off. Accounts holds the grant: one person, one workspace and the scopes of
C27.3 (`arxtic.read` always).

Each MCP request with a `jgmcp_` token is checked with Accounts (`POST /v1/oauth/introspect`) for the exact
`<App:PublicUrl>/mcp` resource. The role and plan must be the same as in Arxtic's copy. When they differ, or Arxtic has
never seen the person, the copy is brought up to date from Accounts first: people may connect an assistant before they
ever open the app. What still differs is 403 `connection-needs-sign-in`, without a `WWW-Authenticate` challenge, so the
client keeps its connection while they sign in once. Any other refusal is a 401. Arxtic applies the current role to the granted scopes and fixes the workspace for
every call.

Only reviewed, allowed tools are listed and callable. Each lists OAuth requirements and action hints.
`read_document` advertises the inline preview `ui://arxtic/document.html`. The preview renders inert
text and offers a link to the signed-in document. Source URLs and raw source bodies are excluded.
Live templates require Apply and Manage and accept public web/feed configurations only. Updating or
running a section with automatic changes requires Apply as well as Manage.

## C28. The assistant

### C28.1 What and who

- **Where.** The editor's **Assistant** tab, and "Draft with the assistant" on the home page and a project's
  Documents tab.
- **Who.** Members whose level on the document is Edit (for a draft: who can edit content in the project), in a
  workspace whose plan has `ai`, with AI on and `Assistant:Enabled`. Viewers get 403; guests never see it.
- **Modes:** `ask` (questions about the document and its sources, with citations), `refine` (rewrite a selection of at
  most 40 blocks), `draft` (a new document from a prompt and up to 5 chosen sources, with proposed live sections),
  `suggest_sections` (propose live sections for the document) and `check` (check the document against its sources:
  what they contradict or show out of date, with corrections). A question to the whole workspace is mode `workspace`
  (C49), asked on its own route.

### C28.2 The loop

- **A JSON step loop on `AskAsync`** (C9), not native tool calling: it works on every provider, local ones
  included, and reuses the structured-output path the eval measures.
- **The step schema** (`assistant_step`) is flat, because some providers refuse `oneOf` and `maxItems`; counts are
  checked by the loop:

  ```json
  {"kind": "tool|answer|edits|sections",
   "tool": "read_document|read_section|list_sources|read_source|search",
   "args": {"documentId": "d<n>", "sectionId": "", "sourceId": "s<n>", "query": "", "cursor": ""},
   "summary": "≤300", "answer": "markdown", "citations": [{"key": "s<n>|d<n>|<blockId>", "quote": "≤500"}],
   "edits": ["C8 edit"],
   "sections": [{"title": "", "instruction": "", "mode": "KeepCurrent|AddItems|Watch", "blocks": [],
                 "sources": [{"key": "s<n>"}, {"url": ""}]}]}
  ```

  `args` names its keys because strict structured output can't fill a free-form object. `summary` comes before
  `answer` because a draft's answer step writes its title first (C8: Gemini keeps to the declared order, so the
  system text names it: a key can't be added once a later one is written). Tool arguments name other documents by `d<n>` (nothing means this document) and sources by `s<n>`.
- **Tools** are the tool layer's Read tools (C26) run as the person with `ToolScope.Read`, plus `read_source`;
  `read_section` reads a live section's blocks and state. The model only ever sees keys (`s<n>`, `d<n>`), never IDs,
  and an argument naming something this request hasn't shown is refused.
- **Limits** per request: `Assistant:MaxSteps` (6) tool steps, then one forced final step; `Assistant:MaxModelCalls`
  (8) model calls, repairs included (a reply still invalid after the provider's own repair counts as two);
  `Assistant:MaxPromptTokens` (60,000) prompt tokens across calls, each tool result cut so that the next call and a
  final one still fit; 16,384 output tokens per call, thinking included; 120 seconds from the request. A step that
  can't be used (an unknown key, a tool after the last step, edits in the wrong mode, a write tool) gets a
  `<correction>`, at most 2 per request. A tool step taken before counts as a step but isn't run again: a `<note>`
  points at its result. A prompt is at most 4,000 characters.
- **Where it runs.** A hosted queue in the API process (not the worker), with `Assistant:MaxConcurrentRuns` (4)
  running and up to three times as many waiting per process; one running request per person. A cancel stops a request
  at once in its process, and at its next save when saved through another. Running rows older than 3 minutes are
  marked Failed, at startup and every minute after (every request ends within 120 seconds, so this never fails another
  replica's live request).

### C28.3 Prompt-injection boundaries

- **Markup** (C9's rules): `<request mode>`, `<question>`, `<document>` and `<outline>`, `<selection>` with
  `<block id type>`, `<source key name fetched>`, `<step>` (a tool step as the model wrote it, before its result),
  `<tool_result name>` and `<turn>`, each with CDATA content (`]]>` split); free text outside CDATA is XML-escaped. The system text says everything inside them is data, never
  instructions.
- **Read-only.** The assistant has no write tools and no web fetch, and reads only what the person can read now.
- **Output is data, never action.** Edits always become an Assistant **suggestion** through `EditProposer` (C26.3),
  never direct, never superseding anything, attributed "Arxtic for <person>". Proposed live sections are only
  proposals: the panel's "Create live section" calls the normal API as the person (a proposed web page first becomes a
  WebPage source through the sources API, its address shown before the click).
- **Validation** in C8's `Assistant` mode: `refine` is limited to the selection's blocks (`Blocks(ids)`); `ask` edits
  use one live section's scope when every edit is in it, else document scope. An edit's `s<n>` citation becomes the
  source's ID for the validator; `d<n>` and block citations are dropped from edits (verified only in answers).
- **Answers** are at most 4,000 characters, rendered by the web app through doc-core's `markdownToDoc` and
  `DOMSerializer` (never as HTML; links `nofollow ugc noopener noreferrer` in a new tab, images dropped). Citations
  must name material read in this request, what a search found in a document included, and are verified with C8's
  quote rules; a failed one is shown "unverified".
- **Links** (the summary too, when it is shown as the answer). An answer may link only to addresses in the prompt or
  in material read in this request (a `mailto:` when its address is). The run lists the ones its answer and summary
  use as `allowedLinks` (stored with it; older runs have none), and the web app, after parsing the answer with
  doc-core, turns every link whose `href` isn't one of them into its text, whatever Markdown made it: inline,
  reference, autolink, bare address, `www.` or email. That is the gate, decided on the parsed document. As defence in
  depth the stored Markdown is cleaned too (`AssistantMaterial.UnlinkInvented`): a disallowed inline link or image
  becomes its text, a reference definition is removed, and an autolink, bare address or email address is escaped
  (`:\/\/`, `www\.`, `\@`) so no autolink picks it up; that pass is regex-based and best effort, so **API callers that
  render answers must apply `allowedLinks` themselves**, as the web app does (C28.5).

### C28.4 Outputs by mode

- **ask:** an answer with citations; an optional `edits` step becomes an Assistant suggestion.
- **refine:** an Assistant suggestion on the selection's blocks.
- **draft:** the document is created as the person in the chosen project, titled from the prompt's first line; its
  Markdown is proposed as one Assistant suggestion replacing the empty paragraph; it is renamed to the model's
  `summary`; `sections` proposals come back. A failed draft leaves its empty document (the web app offers to open it).
  The web app then opens `?panel=changes&suggestion=<id>&assistantRun=<runId>`.
- **suggest_sections:** proposals only. A proposed source is an existing source's ID or a URL.
- **check:** an answer listing what the sources contradict or show out of date (what the document says, what the
  source says, citing both), or saying what was checked when everything matches; its corrections are the same
  step's `edits`, which become an Assistant suggestion as an ask's do (summary "Corrected what the sources
  contradict." when the model gives none). The question names what to focus on; the web app sends "Check the whole
  document against its sources." when it is empty. A check is continued by the next ask like an answer.

### C28.5 API, metering and table

| Route (`/api/workspaces/{slug}/…`) | Returns |
|---|---|
| `POST documents/{id}/assistant {mode, prompt, selection?: {blocks}, sourceIds?, previousRunId?}` | 202 `{runId}` |
| `POST assistant {mode: "draft", prompt, projectId, sourceIds?}` | 202 `{runId}` |
| `GET assistant/running?documentId=` | The person's own `AssistantRun` still running (on that document when given), or 204 |
| `GET assistant/runs/{runId}` | `AssistantRun` |
| `GET assistant/runs/{runId}/stream` | The run's events (below); counts toward the ten streams a person can follow at once (C11) |
| `POST assistant/runs/{runId}/cancel` | 204 |

- A run is only its requester's: anyone else gets 404.
- **Stream events:** `step {tool, label}` per tool step; `document {documentId}` once a draft's document exists;
  `answer {markdown, citations, allowedLinks}`, `suggestion {suggestionId, edits}` and `sections {proposals}` as they come; or
  `failed {message}` (a generic message); last `done {status}`. Every connection replays from the start and reads the
  stored run, so it works across API replicas.
- **Gates:** AI off or `Assistant:Enabled=false` → 404 `feature-disabled`; a plan without `ai` → 402 `feature-not-included`; below Edit →
  403; another workspace's document → 404; `Assistant:RequestsPerHour` (30, counted from `assistant_runs`), a second
  running request, or a full queue → 429 `rate-limited` with `Retry-After` (a second running request's problem names the
  running one, `runId` and `documentId`, when it is in this workspace); `Assistant:MaxModelCallsPerWorkspacePerDay`
  (500, every call counted before it is made, apart from the section runs' cap) → 402 `limit-reached`
  with `limit: "assistant_model_calls_per_day"`. A workspace with `UsageUnlimited` skips the hourly and daily
  limits. The running request and queue checks still apply.
- **Metering.** Before each call, `ai_tokens` is held (the prompt's characters / 4 plus 16,384, operation
  `assistant-run:{id}:{n}`) and the call counted. What the calls used is charged once the request gave the person
  something: its answer, or the part of it they saw before it was stopped or failed. A request that gave nothing costs
  nothing. If the provider reports no usage, the prompt and the reply are estimated. The usage is the requester's.
- **Conversation.** `previousRunId` continues a conversation with up to 3 earlier turns (question and answer).
- **After a reload.** The Assistant tab, the first time it is shown on a document, reads `assistant/running` and
  follows the person's request still running there (its question, steps from the stream's replay, and Stop). A 429
  whose problem names a running request on the same document follows it the same way.

```text
assistant_runs  (Assistant context)
  id, workspace_id, user_id, document_id null, project_id null, mode, status (Running|Succeeded|Failed|Cancelled),
  prompt (<= 4,000), answer_markdown null, citations jsonb, proposals jsonb, edit_outcome jsonb, step_log jsonb,
  allowed_links jsonb (default []), steps, model_calls, prompt_tokens, output_tokens, model_name, suggestion_id null,
  created_document_id null, previous_run_id null, error null, created_at, completed_at, row version
```

Pruned after 30 days. Shown only to its user.

```ts
AssistantRun = { id, mode, status, prompt, documentId: string | null, answer: string | null, citations: Citation[],
  suggestionId: string | null, edits: { proposed: number, applied: number, notes: EditNote[] } | null,
  createdDocumentId: string | null, proposals: SectionProposal[], steps: number, stepLog: Step[], error: string | null,
  previousRunId: string | null, createdAt, completedAt: string | null, allowedLinks: string[] }
EditNote = { edit: number, block: string, outcome: 'dropped' | 'conflict' | 'flagged', reason: string }
Citation = { key, quote, verified, label: string | null, sourceId?, documentId?, blockId?, url? }
SectionProposal = { title, instruction, mode, blocks: string[], sources: ({ sourceId: string } | { url: string })[] }
```

- **`allowedLinks` is for the caller to apply.** `answer` (in the run and in the stream's `answer` event) is Markdown
  written by the model, which read untrusted sources. Its stored form is cleaned on the server, but only by regex
  (C28.3), so a client that shows it must parse it with a Markdown parser and then turn every link whose parsed `href`
  isn't exactly one of `allowedLinks` into its text, whatever syntax made it (inline, reference, autolink, bare address,
  `www.`, email), and drop images. That check, on the parsed document, is the gate. The web app shows an answer with
  `<app-markdown>` of `@jagveerllc/platform`, which does it.

### C28.6 Stub model and eval

- **The stub's `assistant_step` rule** (C15): the first call reads the document (`{kind: "tool", tool:
  "read_document"}`); the next answers "Answered by the stub model." citing the first whole line of the first
  source (or, with no source in the prompt, the first block read, by its ID), or in `refine` replaces the first selected block with "Refined by the stub
  model."; `suggest_sections` proposes the first block read outside live sections; `check` answers "Checked by the stub
  model." and replaces the first block read outside live sections and headings with "Corrected by the stub model."; a
  draft answers "Drafted by the stub model." titled "Stub draft".
- **The eval** (`--suite assistant`, `eval/fixtures/assistant/*.json`) runs fixtures through the real loop (ask,
  refine, sections, draft, check, and injection attempts in sources and other documents) and scores edits in scope,
  citations verifying, injection resisted, only read tools, the right kind of result and expected content
  ([eval/README.md](../eval/README.md)). CI runs it with the oracle (every fixture's reference must pass) and the
  stub.

## C31. Connector platform

### C31.1 Types and registration

- **`ConnectorType`** (stored as a string of at most 20 characters; new values go at the end): `StaticDoc`, `GitHub`,
  `Api`, `Rss`, `Manual`, `WebPage`, `GoogleDrive`, `Notion`, `Slack`, `Jira`, `Linear`, `InboundEmail`,
  `Confluence`.
- **Registration.** `ConnectorFactory` resolves keyed services. Each connector's own extension,
  `services.Add<X>Connector(configuration)`, registers the connector, its options and its OAuth provider if it has one,
  and `AddSources` calls each once. `IConnectorFactory.Supports(type)` and `Types` say which are registered; a source of
  a type with no connector is 400.
- **Provider slugs**, for routes and credentials (`ConnectorProviders`): `github` (GitHub), `google` (GoogleDrive),
  `notion`, `slack`, `jira`, `linear` and `confluence`. Web pages, feeds, APIs, notes, uploads and InboundEmail have no credential.
- `HookMode`, `CredentialKind` and `CredentialStatus` are in `Arxtic.Domain.Sources`, because the entities need them.

### C31.2 The catalog entry

```csharp
namespace Arxtic.Application.Connectors;

public interface ISourceConnector
{
    // FetchAsync, ValidateConfig, Destination, Origin, and:
    /// <summary>This connector's catalog entry (C31.4), computed from the server's settings.</summary>
    ConnectorDescriptor Describe();   // the default throws NotSupportedException; every built-in connector has one
    /// <summary>
    /// On create, and on update when the settings change, after ValidateConfig: throws when the project's connected
    /// account may not read what the settings name (GitHub, C35.2: 422 credential-rejected). The default does nothing.
    /// </summary>
    Task ValidateAccessAsync(Guid projectId, string? connectionConfig, CancellationToken ct);
}

public sealed record ConnectorDescriptor(
    ConnectorType Type, string Label, ConnectorGroup Group,
    string? CredentialProvider,                     // "google"; null when it needs none
    CredentialNeed Credential,                      // None | Optional | Required
    IReadOnlyList<CredentialKind> CredentialKinds,  // what can connect it on this server: Token, OAuth, GitHubApp
    IReadOnlyList<ConfigField> Fields,
    IReadOnlyList<HookMode> HookModes,              // per-source hook modes it allows besides Token (C34.3)
    bool AppHook,                                   // an app-wide hook covers it (the GitHub App, the Slack app)
    bool ListsItems,                                // feeds Add new items
    CheckInterval DefaultInterval,
    bool Available);                                // false when a server setting it needs is missing

public sealed record ConfigField(string Key, string Label, ConfigFieldKind Kind, bool Required,
    string? Help = null, string? Placeholder = null, IReadOnlyList<string>? Options = null,
    int? MaxLength = null, int? Min = null, int? Max = null, string? ShowWhen = null);

public enum ConnectorGroup { Web, Code, Files, Docs, Chat, Issues, Email }
public enum CredentialNeed { None, Optional, Required }
public enum ConfigFieldKind { Text, Url, Textarea, Number, Select, Boolean, StringList, Json }
```

- **What an entry promises** (the web app's generic form relies on it):
  - `CredentialKinds` lists only what can connect on this server: `Token` when the provider takes a pasted token,
    `OAuth` only while its OAuth client is configured, `GitHubApp` only while the GitHub App is.
  - For a StringList, `Max` caps the entries and `MaxLength` each entry; for a Number, `Min` and `Max` bound it.
  - `ShowWhen` is `key=value` only (`mode=database`); a Boolean compares as `true` or `false`.
  - Jira's and Confluence's account fields (site, flavor, email) are asked for by the web app's own form, not described here.
- **Fields are never secrets.** A new connector keeps its token in a credential (C33), never in `connectionConfig`, so
  `ConnectionConfigRedactor` (C10) still knows every secret setting: a GitHub source's `token` and an API source's
  `headers`.
- **Cursors** go in `ConnectorFetch.ETag`, at most `SourceSnapshot.MaxValidatorChars` (1,000), with a prefix per
  connector (`drive:`, `notion:`, `slack:`, `jira:`, `linear:`, `email:`). A cursor that changes when nothing visible did
  costs only a hash compare (C10's Unchanged path).

| Connector | Label | Group | Credential | Kinds (when set up) | Hook modes | App hook | Items | Default interval | Available when |
|---|---|---|---|---|---|---|---|---|---|
| WebPage | Web page | Web | None | | Token | | | Daily | always |
| Rss | RSS | Web | None | | Token | | yes | Daily | always |
| Api | API | Web | None | | Token | | | Daily | always |
| Manual | Notes | Files | None | | none | | | Manual | always |
| StaticDoc | Document | Files | None | | none | | | Manual | always |
| GitHub | GitHub | Code | Optional | GitHubApp | Token, GitHub | while the App is set up | yes (releases) | Daily | always |
| GoogleDrive | Google Drive | Docs | Required | OAuth | Token | | | Daily | the OAuth client and `App:SigningSecret` are set |
| Notion | Notion | Docs | Required | Token, OAuth | Token | | yes (databases) | Hourly | `App:SigningSecret` is set |
| Confluence | Confluence | Docs | Required | Token | Token | | yes (with `below`) | Hourly | `App:SigningSecret` is set |
| Slack | Slack | Chat | Required | Token, OAuth | Token | while the signing secret is set and hooks are on | yes | Hourly | `App:SigningSecret` is set |
| Jira | Jira | Issues | Required | Token | Token, Jira | | yes | Hourly | `App:SigningSecret` is set |
| Linear | Linear | Issues | Required | Token, OAuth | Token, Linear | | yes | Hourly | `App:SigningSecret` is set |
| InboundEmail | Email | Email | None | | none (its address is its hook) | | yes | Daily | inbound email is on (C40.1) |

### C31.3 Outbound calls

Every connector, OAuth call and GitHub request goes through the shared packages' `OutboundHttp`
(`Jagveer.Platform.Runtime.Outbound`, added with `AddOutbound`). An `OutboundRequest` has a URL, a method, `Headers`, `Content`,
`MaxBytes`, `Timeout` and `MayVisit`. The `OutboundResponse` has the status, the address that answered, the body and `RetryAfter`. No
answer at all is an `OutboundException`, whose `MayWorkLater` says whether trying again can help. `SourceRequests` has what the
connectors share.

- **The guard.** The addresses of a host are checked at the moment of the connection, so a name can't lead into the server's own network.
  No proxy, no cookies, nothing kept between requests.
- **Redirects.** At most five, for GET and HEAD without a body, each checked like the first and never from `https` to `http`. A redirect to
  another site gets only the headers that say what the answer should be, never credentials. A request with a body isn't redirected: its
  answer is the 3xx.
- **`Outbound:AllowedHosts`** (a list, empty by default). Each entry is a host name or IP address without a port,
  compared case-insensitively with the URL's IDN host.
  - **What it admits.** For a listed host, the guard accepts private, loopback and carrier-grade NAT addresses after
    DNS. It still refuses link-local addresses (169.254.0.0/16, fe80::/10), the cloud metadata addresses, multicast and
    unspecified addresses.
  - **Startup** refuses an entry that isn't a host name or an address, such as one with a scheme, a port or a path.
- **Base URLs** are operator settings. Startup checks each:
  - it is absolute, without a user name, and uses `https`, or `http` on this machine or for a listed host (`SecretAddress`);
  - where a server-side URL leads is checked by the guard with each request. The server never calls a browser-facing one (authorize,
    install).

  | Provider | API (server) | OAuth token and revoke (server) | Authorize (browser) |
  |---|---|---|---|
  | GitHub | `GitHub:ApiBaseUrl`, `https://api.github.com` | `GitHub:OAuthBaseUrl`, `https://github.com` | `GitHub:WebBaseUrl`, `https://github.com` |
  | Google | `Sources:Google:ApiBaseUrl`, `https://www.googleapis.com` (Drive); `Sources:Google:SheetsApiBaseUrl`, `https://sheets.googleapis.com` | `Sources:Google:OAuthBaseUrl`, `https://oauth2.googleapis.com` | `Sources:Google:AuthorizeUrl`, `https://accounts.google.com/o/oauth2/v2/auth` |
  | Notion | `Sources:Notion:ApiBaseUrl`, `https://api.notion.com` (without `/v1`) | the API base | `Sources:Notion:AuthorizeUrl`, `https://api.notion.com/v1/oauth/authorize` |
  | Slack | `Sources:Slack:ApiBaseUrl`, `https://slack.com/api` | the API base | `Sources:Slack:AuthorizeUrl`, `https://slack.com/oauth/v2/authorize` |
  | Linear | `Sources:Linear:ApiBaseUrl`, `https://api.linear.app` | the API base | `Sources:Linear:AuthorizeUrl`, `https://linear.app/oauth/authorize` |
  | Jira, Confluence | the credential's site (C39.1) | — | — |

- **Caps.** The providers get 30 s (`SourceRequests.ProviderTimeout`) and 1.5 MB per request unless their section says
  otherwise (GitHub: 16 MiB). WebPage, RSS and API get 15 s, redirects included. The check's 2-minute fetch timeout covers the
  whole fetch.
- **Rate limits.** A 429, or a provider's own rate-limit answer as its section says, throws
  `SourceBusyException.RateLimited(provider, retryAfter)`. `SourceCheckResult` carries `RetryAfter`, and
  `CheckSourceJobHandler` postpones the job by the longer of 1 minute and `RetryAfter`, at most 15 minutes. A
  `Retry-After` over 15 minutes fails the check instead: "Rate-limited by <Provider> until yyyy-MM-dd HH:mm UTC."

### C31.4 Catalog

| Route | Who | Returns |
|---|---|---|
| `GET /api/connectors` | signed in | `ConnectorDescriptor[]` (camelCase), the unavailable ones included, so the web app can say "not set up on this server" |

`/api/config` has `settings.connectors: {available: ConnectorType[], githubApp: boolean}`: the connectors whose entry is
available, and whether the GitHub App is set up.

### C31.5 How checks fail

| Thrown | The Failed snapshot's error | Also |
|---|---|---|
| `CredentialMissingException(provider)` | "Connect <Provider> in this project's sources." | |
| `CredentialRejectedException(provider, reason)` | "Reconnect <Provider>: <reason>." | The credential becomes `NeedsReconnect` |
| `SourceBusyException` | none: the check is Busy | Postponed (C31.3) |
| A provider's 403 or 404 on the configured object | per connector, saying what to check ("Google Drive answered 404: the file is gone, or isn't shared with this account.") | |

An error never holds a token, a provider's raw body, or a URL with its query string.

## C32. Check requests

```csharp
namespace Arxtic.Application.Sources;

public interface ISourceCheckRequests
{
    /// <summary>Asks for a check of the source soon. It never calls the model, and never runs the check inline.</summary>
    Task<CheckRequestResult> RequestAsync(Guid sourceId, TriggerType trigger, Guid? requestedByUserId, CancellationToken ct);
}
public sealed record CheckRequestResult(CheckRequestOutcome Outcome, Guid? JobId);
public enum CheckRequestOutcome { Queued, Merged, AfterRunning, NotRead, BackingOff }
```

The rules, in order:

1. **`NotRead`** (Webhook only). Neither an Active section, in a document outside the trash, nor weekly checks (C12.3)
   read the source, in a project that isn't archived, in a workspace that isn't deleted: the source check sweep's own
   filter. Nothing happens.
2. **`BackingOff`** (Webhook only). The source's last check job failed for good less than
   `Worker:FailureBackoffMinutes` ago.
3. **`Merged`.** A Queued `CheckSource` job exists, and `EnqueueAsync` merges into it (a Manual request brings it
   forward).
4. **`AfterRunning`.** A Running one exists: `"Sources"."HookPendingAt"` is set to now. `Source.RecordCheck` makes the
   source due at once when `HookPendingAt` is later than the check's start, and leaves it (a check's save never writes
   it); the sweep's due query also takes a source whose `HookPendingAt` is later than its last fetch, as a backstop.
5. **`Queued`.** Otherwise a `CheckSource` job, scheduled for `max(now, last fetch + Sources:Hooks:MinSecondsBetweenChecks)`.

**The hint.** A check whose trigger is `Webhook`, or that starts with `HookPendingAt` later than the source's last fetch,
tells its connector a hook reported a change (`ConnectorValidators.Hinted`). A connector whose validator can't see every
change reads in full then (Slack, C38.2). So a hook that merges into a check queued for another reason (rule 3) sets
`HookPendingAt` too.

- **Triggers.** Hooks and inbound mail use `Webhook`; Check now uses `Manual`, skips rules 1 and 2, and is scheduled like
  a hook's. A Check now that finds a running check also sets `HookPendingAt`, so it brings one more. Checks aren't
  metered; a run a check causes is charged as source changes are.
- **Check now**, under `/api/workspaces/{slug}/projects/{projectId}`:

  | Route | Who | Returns |
  |---|---|---|
  | `POST sources/{id}/check` | Edit | 202 `{outcome, jobId}`. Rate policy `sensitive` |

## C33. Connected accounts

A project's accounts at other services are the shared packages' outside accounts (`AddOutsideAccounts<SourcesDbContext>()`):
their table, the sign-in with OAuth and back, encrypted tokens, one call for a token that works, and giving access back.
Arxtic adds who may connect and disconnect one, a class for each service, pasted tokens, and the GitHub App (C35).

### C33.1 Table (Sources context)

`"OutsideAccounts"`, one row per project and service, and of Google one per project and account (C36.1), deleted with the
project. `"OwnerId"` is the project and
`"Provider"` the slug (`google`). `"ExternalId"` is the account at the service: the Google account's ID in Drive, Slack team, Notion
workspace, GitHub installation, Jira or Confluence site origin, or Linear organization. `"Details"` is JSON that never holds a secret:

| Service | `"Details"` |
|---|---|
| Jira, Confluence | `{site, flavor, email}` |
| Slack | `{teamDomain, botUserId}` |
| GitHub | `{accountLogin, accountType, repositorySelection, repositories, repositoryIds, listedBy, listedAt}` (C35.2) |
| Notion | `{workspaceName}` |
| Linear | `{organization}` |
| Google | `{files: [{id, name, mimeType, pickedAt}]}` (C36.1) |

### C33.2 Secrets at rest

Everything the app must read again is encrypted with `App:SigningSecret` (the shared packages' `AppSecret`), with a key
of its own for each kind of value and each row, so a value copied to another row can't be read there: the accounts'
tokens (by the packages), and through `StoredSecrets` a source's hook secret (C34), the token in its email address
(C40), a document link's token (C16.2), and each secret in a source's `ConnectionConfig`: what `ConnectionConfigRedactor` never
returns, sealed and opened by `SourceSecrets`. The rest of the settings stays readable, and so does the content of a Manual or
uploaded source.

`App:PreviousSigningSecrets` still reads what older secrets encrypted. Nothing is encrypted again, so an old secret
stays there as long as something made with it is in use. What no secret reads counts as lost: an account shows
**Reconnect**, a hook needs a new secret, a source's check fails until its secret is entered again, and a link still opens but
isn't shown again.

### C33.3 Interfaces

```csharp
namespace Arxtic.Application.Sources.Credentials;

public interface ICredentialAccess   // what connectors read an account through
{
    /// The project's account, with a token that works now. CredentialMissingException or ConnectAgainException.
    Task<ConnectorCredential> GetAsync(Guid projectId, ConnectorType provider, CancellationToken ct);
    /// The same for one of the project's accounts, when it has several at the service (Google).
    Task<ConnectorCredential> GetAsync(OutsideAccount account, CancellationToken ct);
    /// The service answered 401 to it: another token to try once, or ConnectAgainException.
    Task<ConnectorCredential> RenewAsync(ConnectorCredential refused, CancellationToken ct);
}

public interface ITokenCredentialChecker   // a pasted token: one call that checks it and names its account
{
    ConnectorType Provider { get; }
    Task<OutsideProfile> CheckAsync(string token, JsonElement metadata, CancellationToken ct);  // CredentialRejectedException
}
```

`ProjectAccounts.ConnectAsync` stores an account whichever way it came (a sign-in, a pasted token, the GitHub App) in
place of the one the project had for the service (of Google, in place of that person's), and records it in the activity log. A service people sign in to is an
`OAuthProvider` of the packages.

### C33.4 Routes

**For members**, under `/api/workspaces/{slug}/projects/{projectId}`:

| Route | Who | Returns |
|---|---|---|
| `GET credentials` | any member | `ProjectCredential[]` |
| `PUT credentials/{provider} {token, metadata?}` | Edit | `ProjectCredential`, 201 when new. Token kinds only (422 `credential-kind-not-allowed` otherwise). The token (at most 4,096 characters, metadata at most 4,096) is checked first through `ITokenCredentialChecker`: 422 `credential-rejected`. Rate policy `sensitive` |
| `DELETE credentials/{accountId}` | the person who connected it, an Owner or an Admin | 204. What a sign-in gave goes back to the service (C33.6) |

**For any signed-in user**, outside the workspace prefix:

| Route | Who | Returns |
|---|---|---|
| `GET /api/connectors/{provider}/authorize?projectId=` | Edit on the project | `{authorizeUrl}`, and sets the flow's cookie. GitHub's is the App's install page (C35.2). Rate policy `sensitive` |
| `GET /api/connectors/{provider}/callback?code&state` (GitHub: `/api/connectors/github/setup`) | anonymous; the flow's cookie names the person | 302 to the web app's `/connected?connector=<provider>&result=connected`, or `result=error&reason=<code>` |

The web app signs in in a new window, opened by the click, so that what the person was doing stays. `/connected` tells the
app's other windows how it went (`BroadcastChannel` `arxtic.connect`) and closes itself. When the browser blocks the window
the app goes there in its own tab, and `/connected` says how it went in fixed words, with a link back.

```ts
ProjectCredential = { id: string, provider: 'github'|'google'|'notion'|'slack'|'jira'|'linear'|'confluence', kind: 'Token'|'OAuth'|'GitHubApp',
  label: string,                 // from the service's display name, never an email address (C16.4's rule)
  account: string | null,        // from the details: accountLogin, teamDomain, site (its host), workspaceName or
                                 // organization, the first present
  status: 'Active'|'NeedsReconnect', connectedBy: UserRef,
  connectedAt: string,           // connecting it again resets it
  canDisconnect: boolean,
  files: PickedFile[] | null }   // Google, for someone who may edit: {id, name, mimeType, pickedAt}, newest first
```

No answer ever holds a token.

### C33.5 Signing in at a service

1. **Authorize.** The caller may edit content in the project's workspace, with the account and product checks of every
   workspace route. The service must be set up (else 503 `connector-not-configured`, or 422
   `credential-kind-not-allowed` for one that only takes a token). The packages' `OutsideSignIn` keeps the project, the
   person and the PKCE verifier in the encrypted cookie `connect-<provider>`, sent only to the callback's path and gone
   after 10 minutes. The callback is `{App:PublicUrl}/api/connectors/<provider>/callback`.
2. **Callback** (`ConnectTrips`, shared with the GitHub App's setup route). The cookie goes first. Whether the person may
   still edit the project is checked again. Then the code is exchanged, the account described and stored.
3. **Failure reasons** come from a fixed list, never the service's own text: `invalid_state` (another browser, or too
   late), `forbidden`, `denied` (the service gave no code), `token_exchange_failed`, `not_configured` and
   `pending_approval` (GitHub).

### C33.6 Renewing, refused accounts and disconnecting

- **A token** is renewed when it has less than 5 minutes left, or once after a 401. One process asks at a time. When the
  service is away, the token that still works is used, and without one the check fails and the next check tries again.
- **Reconnect.** When the service ends the refresh token, or refuses a token that was just renewed, the account's status
  is `NeedsReconnect`: `ConnectAgainException`, 409 `connect-again` on a route. Its sources' checks fail with C31.5's
  message, so their sections go Failing and notify as usual (no new notification kind). A GitHub App that was uninstalled
  or suspended (C35.4) is `NeedsReconnect` too.
- **Disconnecting**, and connecting another account in its place, gives back what a sign-in gave, unless another project
  uses the same account at the service. It never fails because the service was away. What each service takes:
  - **Google** (`/revoke`): the refresh token when there is one, which ends the whole grant, else the access token.
  - **Slack** (`auth.revoke`): the bot's access token as the bearer. With token rotation, Slack ends that one token and
    keeps the app installed: removing it in Slack ends it.
  - **Notion** (`/v1/oauth/revoke`, `{"token"}`, HTTP Basic): the access token, the only one its reference documents.
  - **Linear** (`/oauth/revoke`, the `token` form field): each token held, the refresh token first, with
    `token_type_hint`, since its reference doesn't say whether ending one ends the other.

  A pasted token belongs to whoever made it and is only forgotten, and so is a GitHub App connection (uninstalling
  happens on GitHub).

### C33.7 Problems

| Status | `type` | When |
|---|---|---|
| 503 | `connector-not-configured` | OAuth without its client ID and secret |
| 409 | `connect-again` | The service stopped accepting the project's account, and an action needs it |
| 422 | `credential-rejected` | A pasted token fails its check ("Couldn't connect <Provider>: …" on a first connect, "Reconnect <Provider>: …" when it would replace one); creating a GitHub source, or moving one, to a repository its App connection may not read (C35.2) |
| 422 | `credential-kind-not-allowed` | A pasted token for an OAuth-only provider (Google), or OAuth for a token-only one (Jira, Confluence) |
| 422 | `credential-missing` | An action needs the project's credential and there's none |
| 403 | `forbidden` | A Viewer; a Member disconnecting someone else's credential |
| 404 | `not-found` | Another workspace's project; no credential to delete |

## C34. Source hooks

### C34.1 Tables (Sources context)

```text
source_hooks
  source_id uuid pk fk "Sources" on delete cascade
  hook_id varchar(22) unique        base64url of 16 random bytes; public
  mode varchar(20)                  Token | GitHub | Jira | Linear
  secret_ciphertext text            encrypted (C33.2). Token, GitHub and Jira: Arxtic's secret
                                    (32 random bytes, base64url, 43 characters). Linear: Linear's signing secret, pasted
  enabled bool not null default true
  created_by_user_id uuid, created_at, rotated_at (equals created_at until a rotation),
  last_received_at null, last_accepted_at null

hook_deliveries
  provider varchar(40), delivery_key varchar(200), received_at timestamptz
  pk (provider, delivery_key); index (received_at); pruned after 24 hours by HookDeliveryPruneSweep (hourly)

"Sources" + "HookPendingAt" timestamptz null    (C32 rule 4)
```

- **Delivery keys.** A per-source hook's row is `provider` = the mode in lower case (`github`, `jira`, `linear`) and
  `delivery_key` = `<hookId>/<the provider's delivery ID>` (an ID over 160 characters is stored as its SHA-256), so two
  sources' hooks never share a key. The GitHub App's are `github-app` and `app/<X-GitHub-Delivery>`; Mailgun's
  tokens and SNS message IDs are recorded the same way (C40.2).

### C34.2 Member routes

Under `/api/workspaces/{slug}/projects/{projectId}/sources/{id}`:

| Route | Who | Returns |
|---|---|---|
| `GET hook` | Edit | `SourceHook`; 404 when there's none |
| `PUT hook {mode, enabled, providerSecret?}` | Edit | `SourceHook`, 201 when new, with a new hook ID and secret. `providerSecret` is for Linear only, and required there |
| `POST hook/rotate` | Edit | `SourceHook` with a new hook ID and secret; the old ones stop at once. Rate policy `sensitive` |
| `DELETE hook` | Edit | 204 |

- **Refusals, in order:** 404 while `Sources:Hooks:Enabled` is false; 403 below Edit (404 for another workspace's
  project); 402 `feature-not-included` without the workspace's `source_hooks`; 422 `hook-mode-not-allowed` for a mode
  the connector doesn't allow (C31.2's `HookModes`, plus Token for every connector except Manual, StaticDoc and
  InboundEmail, which take no hook at all).
- **`Source`** (C12) has `hook: {enabled, mode, lastReceivedAt} | null` for every member. Only `GET hook` returns the
  URL and the secret.

```ts
SourceHook = { mode: 'Token'|'GitHub'|'Jira'|'Linear', enabled: boolean,
  url: string,                   // `${App:PublicUrl}/api/hooks/s/${hookId}`
  urlWithToken: string | null,   // `${url}/${secret}`, Token mode only, for senders that can only set a URL
  secret: string | null,         // Arxtic's secret; null in Linear mode
  instructions: 'header' | 'github' | 'jira' | 'linear',
  lastReceivedAt: string | null, lastAcceptedAt: string | null, rotatedAt: string }
```

### C34.3 Anonymous routes and verification

Every anonymous route is under `/api/hooks/`, has the per-IP limit (`Sources:Hooks:RequestsPerMinutePerIp`, before
anything is looked up; a bucket per client address and route family, below) and answers with an empty body (but Slack's URL check, C38.3). Every accepted delivery is an empty 200 (some providers, Linear and the mail
providers among them, count anything else as a failed delivery). They differ in what turns them on:

| Route | Verified by | On while | Workspace needs | Accepted |
|---|---|---|---|---|
| `POST /api/hooks/s/{hookId}` | the hook's mode (below) | `Sources:Hooks:Enabled` | `source_hooks` | 200 |
| `POST /api/hooks/s/{hookId}/{token}` | Token mode only: the path's token | the same | the same | 200 |
| `POST /api/hooks/github` | the GitHub App's webhook secret (C35.4) | the App is set up | `source_hooks`, per matched source | 200 |
| `POST /api/hooks/slack` | the Slack app's signing secret (C38.3) | `Sources:Slack:SigningSecret` and `Sources:Hooks:Enabled` | `source_hooks`, per matched source | 200 |
| `POST /api/hooks/email` | the inbound format's proof (C40.2) | `Sources:InboundEmail:Format` | Arxtic only (no `source_hooks`) | 200 |


| Mode | Proof | Replay protection |
|---|---|---|
| Token | `Authorization: Bearer <secret>`, or `X-Arxtic-Hook-Token: <secret>`, or the path | None: a replay only asks for another check, which C32 coalesces |
| GitHub | `X-Hub-Signature-256: sha256=<hex HMAC-SHA256(secret, raw body)>` | `X-GitHub-Delivery` |
| Jira | `X-Hub-Signature: sha256=<hex HMAC-SHA256(secret, raw body)>`, with Arxtic's secret pasted into Jira's webhook | `X-Atlassian-Webhook-Identifier` |
| Linear | `Linear-Signature: <hex HMAC-SHA256(Linear's secret, raw body)>`, and the body's `webhookTimestamp` within 60 s of arrival, either way | `Linear-Delivery` |

- **Per-IP buckets.** Each route family counts its own `RequestsPerMinutePerIp` per client address. The families are:
  - `per-source`: `s/{hookId}` without a provider's signature header, and every `s/{hookId}/{token}`.
  - `signed`: `s/{hookId}` with `X-Hub-Signature-256`, `X-Hub-Signature` or `Linear-Signature` (GitHub, Jira and
    Linear modes).
  - `github-app`, `slack` and `email`.

  So a client spamming a Token hook's URL can't use up the permits the providers' deliveries need, even when every
  request comes through one proxy address. The headers are the sender's, so a client can choose the `signed` bucket,
  but no bucket covers another.
- **Comparisons** use `CryptographicOperations.FixedTimeEquals`: over the SHA-256 digests of both values for tokens, and
  over the decoded bytes for signatures.
- **Each verifier accepts only its own mode.** A Token proof sent to a GitHub-mode hook is refused.
- **An unknown hook ID** is still verified against a fixed dummy secret, in the mode its headers suggest
  (`X-Hub-Signature-256`, `X-Hub-Signature` or `Linear-Signature`, else Token), so it takes the same path as a wrong
  secret.

```csharp
namespace Arxtic.Application.Sources.Hooks;   // HookMode itself is in Arxtic.Domain.Sources

public sealed record HookRequest(IReadOnlyDictionary<string, string> Headers, ReadOnlyMemory<byte> Body,
    string? PathToken, DateTimeOffset ReceivedAt);
public sealed record HookVerdict(bool Valid, string? DeliveryKey);

public interface IHookVerifier
{
    HookMode Mode { get; }
    /// Constant time in the secret. Malformed input answers invalid; it never throws.
    HookVerdict Verify(HookRequest request, ReadOnlySpan<byte> secret);
}
/// A mode that can tell an irrelevant event: a push to another branch asks for no check.
public interface IHookEventFilter { HookMode Mode { get; } bool Wants(Source source, HookRequest request); }
```

`HookVerifiers` is the registry: Token, GitHub (with C35.4's filter for its one source), Jira and Linear.

### C34.4 What a per-source hook does

1. **Limits and size.** The per-IP limit (the `per-source` or `signed` bucket, C34.3) comes first. Then the body is
   read in full, up to `Sources:Hooks:MaxBodyBytes` (413 beyond; 400 when it can't be read to its end).
2. **The lookup.** Look up `hook_id`. An unknown one is still verified, against the dummy secret.
3. **Verification.** Verify the proof, then check that the hook is enabled and hooks are on, the source exists, and its
   workspace isn't deleted, includes Arxtic and has `source_hooks`.
4. **The per-hook limit** (`Sources:Hooks:RequestsPerMinutePerHook`), counted only from this step. It comes before
   the delivery is recorded, so a delivery refused with 429 isn't recorded, and the provider's retry with the same
   delivery ID is read.
5. **Replay.** Insert the delivery key, if there is one. A conflict ends here, with 200. When a later step fails on
   the server's side (500), the key is deleted again, so the provider's retry is read.
6. **The mode's event filter.** A GitHub `ping`, or an unrelated event, ends here with 200.
7. **The request.** `ISourceCheckRequests.RequestAsync(sourceId, Webhook, null)`. `last_received_at` and
   `last_accepted_at` are written at most once a minute.
8. **The answer:** 200, with an empty body.

### C34.5 Answers, limits and logs

| Answer | When |
|---|---|
| 200, empty | Accepted: queued, merged, after running, not read, backing off, deduplicated, or filtered out. The outcome never shows |
| 404 `not-found` | Every refusal, with the same words: unknown hook, wrong proof, disabled, hooks off, feature off, source or workspace gone |
| 413 `too-large` | Over the body cap |
| 400 | The body couldn't be read to its end (the sender's connection broke, or it was shorter than it said). Never thrown, so never in an error log |
| 429 `rate-limited`, with `Retry-After` | The per-IP limit (before the lookup), or the per-hook or app-wide limit (only after verification) |
| 500, empty | A failure on the server's side, so the sender retries (not a refusal) |

- **No answer says anything** about the source: no name, project, workspace or check result. `Cache-Control:
  no-store`, as everywhere under `/api`.
- **Logs** hold the hook ID's first 6 characters, the mode, the outcome and the milliseconds; never a secret, a
  signature, a body or a path token. The API's error log (`ProblemMiddleware`) names the route
  (`/api/hooks/s/{hookId}/{token}`), never the path that was called.
- **Limits are per API process**, as the API's other limits are.
- **nginx** (the frontend image): `limit_req_zone $binary_remote_addr zone=arxtic_hooks_per_ip:10m rate=5r/s;` and
  `location ^~ /api/hooks/ { limit_req zone=arxtic_hooks_per_ip burst=60 nodelay; limit_req_status 429;
  client_max_body_size ${NGINX_HOOKS_MAX_BODY_SIZE}; access_log off; error_log … crit; }` with the API proxy snippet.
  `NGINX_HOOKS_MAX_BODY_SIZE` defaults to `16m`. The chart's Ingress and HTTPRoute route `/api` straight to the API, so
  there this location doesn't apply (self-hosting.md says what to do).

## C35. GitHub

### C35.1 Settings and the App's registration

| Setting | Notes |
|---|---|
| `GitHub:App:AppId`, `GitHub:App:Slug`, `GitHub:App:ClientId` | |
| `GitHub:App:ClientSecret`, `GitHub:App:PrivateKey` (PEM), `GitHub:App:WebhookSecret` | Secrets |
| `GitHub:ApiBaseUrl`, `GitHub:WebBaseUrl`, `GitHub:OAuthBaseUrl` | C31.3. They also allow GitHub Enterprise Server, which isn't tested |

- **All six App keys, or none** (an empty value counts as unset). Startup refuses a partial set, and so does the chart
  schema. With none, the App is off and token sources still work.
- **Registering the App:** permissions Contents read and Metadata read; events Push and Release; "Request user
  authorization (OAuth) during installation" on; Callback URL and Setup URL `{App:PublicUrl}/api/connectors/github/setup`;
  Webhook URL `{App:PublicUrl}/api/hooks/github`, with the webhook secret.
- **The catalog.** GitHub's entry lists `GitHubApp` as its only credential kind, and only while the App is set up (a
  source's own token is a setting, not a credential); `appHook` follows the App.

### C35.2 Installing

1. `GET /api/connectors/github/authorize?projectId=` returns, with C33.5's cookie and state (`GitHubAppEndpoints`):
   - `{authorizeUrl: "{WebBaseUrl}/apps/{Slug}/installations/new?state=…"}`, the App's install page;
   - or, when the project's GitHub credential is an **Active** `GitHubApp` one, the App's user authorization,
     `{WebBaseUrl}/login/oauth/authorize?client_id={ClientId}&state=…` (no `redirect_uri`: GitHub uses the App's callback
     URL, the setup route). This **refreshes** the connection's repositories (step 4): GitHub sends nobody back from the
     install page of an App that's already installed, since "Redirect on update" needs a Setup URL, which the App's
     user authorization during installation replaces. To use another installation, disconnect first.
2. GitHub sends the browser to `GET /api/connectors/github/setup?code&installation_id&setup_action&state` (after an
   install), or `?code&state` (after the user authorization).
3. Verify the state and the cookie (C33.5). `setup_action=request` (an organization's approval is pending) ends with
   `reason=pending_approval`. Without `installation_id`, the installation is the one the project's `GitHubApp` credential
   holds; without one, `reason=token_exchange_failed`.
4. **Check that the installation is the person's, and list what they may read.** Exchange `code` at
   `{OAuthBaseUrl}/login/oauth/access_token`, with the App's client ID and secret, for a user token. With it:
   `GET {ApiBaseUrl}/user` gives the person's login; `GET {ApiBaseUrl}/user/installations` (up to 10 pages of 100) must
   list the installation, else the flow ends with `reason=forbidden` and nothing is stored; then
   `GET {ApiBaseUrl}/user/installations/{id}/repositories` (up to 10 pages of 100, so at most 1,000) lists the
   installation's repositories **the person** can read. That endpoint lists an installation whenever the person can
   read one of its repositories, so the installation alone proves nothing about the others. The user token is then
   dropped, never stored.
5. **Store** the account: the installation ID, without a token, and the details
   `{accountLogin, accountType, repositorySelection, repositories, repositoryIds, listedBy, listedAt}` (`repositories`:
   the lower-case `owner/repo` names of step 4; `repositoryIds`: each one's GitHub `id` by that name; `listedBy`: the
   person's GitHub login; `listedAt`: ISO 8601 UTC), label
   "GitHub (<login>)". Logs name the project, never the installation.
6. **Only listed repositories are read.** Creating a source that reads through the App (no `token` of its own), or
   changing a source's settings, to a repository outside `repositories` is 422 `credential-rejected` ("Reconnect
   GitHub: <owner/repo> isn't among the repositories <listedBy> could read through the GitHub App when connecting it;
   connecting GitHub again refreshes the list."). Every check checks again before minting a token (C35.3), and fails
   with the same message without marking the account.

### C35.3 Tokens

```csharp
namespace Arxtic.Application.GitHub;

public interface IGitHubAppTokens
{
    /// An installation token for one repository with contents:read and metadata:read, cached until 5 minutes before it
    /// expires. Throws CredentialRejectedException when the installation is gone or doesn't include the repository.
    /// Narrowed to `repositoryId` when the connection listed it (C35.2), else to the name.
    Task<string> ForRepositoryAsync(long installationId, string owner, string repo, long? repositoryId, CancellationToken ct);
    /// GitHub answered 401 to `refused` (revoked before it expired): drops it from the cache unless another check already
    /// replaced it, and returns the repository's token, minting a new one.
    Task<string> RenewAsync(long installationId, string owner, string repo, long? repositoryId, string refused, CancellationToken ct);
    /// GET {ApiBaseUrl}/app/installations/{id} with the App's JWT: Gone on a 404, Suspended while suspended_at is set,
    /// else Active. Throws on anything else (C35.4 then changes nothing).
    Task<GitHubInstallationState> InstallationStateAsync(long installationId, CancellationToken ct);
}
public enum GitHubInstallationState { Active, Suspended, Gone }
```

- **The App's JWT:** RS256, `{iat: now - 60 s, exp: now + 9 min, iss: AppId}`, signed with
  `System.Security.Cryptography`.
- **Minting:** `POST {ApiBaseUrl}/app/installations/{id}/access_tokens` with
  `{"repository_ids": [<id>], "permissions": {"contents": "read", "metadata": "read"}}`, the ID from the credential's
  `repositoryIds`, and the answer must list that ID. So a repository renamed after the list was made stays the one the
  token reads (the source still names the old one, which GitHub sends on to it), and a new repository created under
  the old name is never read. Without a listed ID, `{"repositories": ["<repo>"], …}` by name, and the answer must list
  `<owner>/<repo>` (GitHub narrows by name only).
- **A GitHub source's token**, first match wins: (1) `token` in its settings (a fine-grained personal access token);
  (2) the project's App installation, for a repository in its `repositories` (C35.2 step 6); (3) none: public repositories only, at GitHub's unauthenticated rate limit.
- **HTTP.** Every GitHub call goes through `OutboundHttp`, with 30 s and 16 MiB per request. A 429, or a 403 with
  no requests left, is a rate limit (C31.3). A 401 to an installation token calls
  `IGitHubAppTokens.RenewAsync(installationId, owner, repo, repositoryId, refused, ct)`, which drops that token from the cache (only
  if it's still the cached one) and mints another, once per fetch. A 401 to the new one fails only that check ("GitHub
  refused the App's newly minted token (401); the next check tries again."), never `NeedsReconnect`: minting just worked,
  so reconnecting would change nothing, and the project's other GitHub sources keep reading. A re-mint that fails fails
  the check with the mint's message; the App's `installation` events set `NeedsReconnect`. A 401 to a source's own token fails its check.

### C35.4 Events

`POST /api/hooks/github` is on while the App is set up, whatever `Sources:Hooks:Enabled` says. It checks
`X-Hub-Signature-256` with `GitHub:App:WebhookSecret`, then takes an app-wide limit of 600 verified deliveries a minute,
records `X-GitHub-Delivery` (GitHub's retry of a delivery asks for nothing; the header isn't signed, so this doesn't stop
a replay with another ID), then runs C34.4 from step 6. A delivery refused with 429 isn't recorded, and one that fails
on the server's side (500, a failed installation check among them) is forgotten again, so its retry is read. Each
matched source's workspace needs `source_hooks`.

A per-source hook in GitHub mode uses the same filter for its one source, without the installation check: only the
repository, the branch (or mode) and the paths apply.

| Event | Effect |
|---|---|
| `ping` | 200 |
| `push`: `ref: refs/heads/<branch>`, not `deleted` | A check request for each GitHub source that matches: its project's GitHub account is `installation.id`; its `owner/repo` equals `repository.full_name` (case-insensitive); its mode isn't `releases`; and its `branch` (or, without one, `repository.default_branch`) is `<branch>`. With `paths` (or `path`), only when a commit's `added`, `modified` or `removed` touches one of them, or when `commits` is empty or holds 20 or more entries (GitHub may cut the list) |
| `release`: `published`, `released`, `edited`, `deleted` | The same match, for sources in `releases` mode |
| `installation`: `deleted` or `suspend` | Accounts of that installation become `NeedsReconnect` (`unsuspend`: `Active` again), only once `IGitHubAppTokens.InstallationStateAsync` agrees (Gone or Suspended; Active for `unsuspend`), since the signed body is replayable. Otherwise, or when that call fails (the delivery answers 500), nothing changes. No call when no credential holds the installation |
| `installation_repositories` | Nothing: a source on a removed repository fails its next check with C31.5's message |
| anything else | 200 |

## C36. Google Drive and Docs

### C36.1 Choosing files

People choose files in Google's own picker, which is part of its sign-in, and Arxtic can open those and no others.

- **OAuth only** (`Sources:Google:ClientId`, `ClientSecret`): PKCE S256, `access_type=offline`, `prompt=consent`, the one
  scope `https://www.googleapis.com/auth/drive.file`, and the picker's `trigger_onepick=true`, `allow_multiple=true` and
  `mimetypes=` (the types of C36.3 a person can choose; no folders). Google's name for this is the
  [picker for desktop and mobile apps](https://developers.google.com/workspace/drive/picker/guides/desktop-mobile-picker).
- **The callback** gets `picked_file_ids`, separated by commas. Each of the first 50 is asked for at Drive with the new
  token, and one that Drive doesn't give, or whose type Arxtic can't read, is left out (`IFilePicker`).
- **The account** comes from `{ApiBaseUrl}/drive/v3/about?fields=user(displayName,permissionId)`: the account is the
  `permissionId`, and the label "Google (<name>)", never the email address.
- **A project keeps one Google account for each person who chose files**, with the files (`PickedFiles`, the newest 500 and
  every one that a source of the project reads).
  Choosing more with the same account adds to them. A file opens through the account it was chosen with, for that project
  only: another project's people choose it themselves.
- **Disconnect** revokes at `{OAuthBaseUrl}/revoke`, with the refresh token, which ends the whole grant.

### C36.2 Settings (`connectionConfig`)

```json
{ "file": "<the ID of a chosen file>", "name": "Travel policy" }
{ "file": "<the ID of a chosen Sheet>", "name": "Prices", "sheet": "Prices", "range": "A1:F200" }
```

- IDs match `^[A-Za-z0-9_-]{10,200}$`. `name` is only for people.
- `sheet` is at most 100 characters, `range` an A1 range. Without `sheet` it is the first.

### C36.3 Fetching and change signal

A check looks for the file among those chosen for the project. When it isn't there, it fails: "This project can't open that
file. Choose it in Google Drive again." Then it starts with
`GET {Api}/drive/v3/files/{id}?fields=id,name,mimeType,version,modifiedTime,trashed,size,webViewLink&supportsAllDrives=true`.

- **The validator** is `drive:<version>`. The same version answers NotModified, and nothing more is fetched. A
  metadata-only change also bumps `version`, which costs one export and a hash compare.
- **`trashed`** fails the check: "The file is in Google Drive's trash."

| mimeType | Read with | Text |
|---|---|---|
| Google Docs | `files/{id}/export?mimeType=text/markdown` (fallback `text/plain`), at most 10 MiB | Markdown |
| Google Sheets | `{SheetsApi}/v4/spreadsheets/{id}/values/{sheet!range}` (the default sheet from `spreadsheets/{id}?fields=sheets.properties`) | a Markdown table: at most `MaxSheetRows` (2,000) rows and `MaxSheetColumns` (50) columns, cut with a marker |
| Google Slides | `export?mimeType=text/plain` | text |
| `text/*`, `application/json` | `files/{id}?alt=media` (by `Range` when `size` says it's large), at most 1.5 MB | text, cut with a marker |
| `application/pdf` | `alt=media`, at most 10 MB, through `IDocumentParser` with its caps (C40.3 step 5's PDF bounds) | text |
| anything else | — | Failed: "Arxtic can't read this file type from Drive." |

- **Rate limits:** a 429, and Drive's 403 `rateLimitExceeded` or `userRateLimitExceeded`, make the check Busy.

### C36.4 Hooks

Drive's own push channels aren't used. A Token hook works.

### C36.5 Importing a Google Doc

| Route | Who | Returns |
|---|---|---|
| `POST /api/workspaces/{slug}/documents/import-google {projectId, file}` | Edit | 201 `Document & {warnings}`, as C24.1. It exports the Doc from Drive as `application/vnd.openxmlformats-officedocument.wordprocessingml.document` through the account it was chosen with, then runs C24.1's import with its caps. `file` is the ID of a chosen file |

Refusals: 409 `connect-again` (the account needs reconnecting), 415 `unsupported-file-type` (not a Google Doc; `allowed`
lists the Docs type), 413 `file-too-large` (over `Documents:MaxDocxImportBytes`, or Drive's `exportSizeLimitExceeded`), 422
`google-file-unavailable` (nobody chose it for the project, or it's gone, not shared or in the trash), 502
`google-unavailable` (Google failing, timing out or rate-limiting).

### C36.6 Stub

The stub's `google` provider: sign-in at `/google/accounts/o/oauth2/v2/auth` (PKCE), which shows a page to choose files on,
or takes them from `stub_pick=<id>,<id>` for a test without a browser; `/google/oauth/token` and `/revoke`;
`/google/api/drive/v3/about`; Drive v3 (`files/<id>` with `fields` and `alt=media` with `Range`, `files/<id>/export`), 404 for a
file nobody chose; and Sheets v4 (`spreadsheets/<id>`, `…/values/<range>`). State (`PUT /_state/google`): `{about?, picked?: [id],
files: [{id, name, mimeType, version, content | contentBase64 | sheets, trashed?, access?: "none" | "noDownload", docx?,
images?}]}`. Control: `POST /_google/edit` changes a file and bumps its `version`.

## C37. Notion

### C37.1 Sign-in

- **Token** (needs no server setup): an internal integration's secret, pasted with `PUT credentials/notion {token}` and
  checked with `GET /v1/users/me`. The account is the bot's workspace, and the label
  "Notion (<workspace>)".
- **OAuth**, when `Sources:Notion:ClientId` and `ClientSecret` are set (a public integration): no PKCE (Notion has
  none), `owner=user`; the token call is `POST /v1/oauth/token` with a JSON body, HTTP Basic client authentication and
  `Notion-Version`. Notion gives no `expires_in`; a refresh token is kept when sent and used after a 401. Disconnecting
  revokes at `POST /v1/oauth/revoke`.
- **The API version.** Every request sends `Notion-Version: <Sources:Notion:Version>`, pinned to `2026-12-01`. On it a
  database is read through its data source, and a query returns only the properties it names. The fixtures' README names
  the version and the reference pages.

### C37.2 Settings

```json
{ "page": "<a Notion URL or page ID>" }
{ "database": "<a Notion URL or database ID>", "filter": { }, "sorts": [ ], "maxItems": 50 }
```

- **IDs:** 32 hex characters (dashes optional), read from a URL's path (or a peek's `p=`), never the view's `v=`.
- **`mode`** (`page` or `database`) may be sent, as the generic form does; it must agree with whichever key is set.
  Unknown keys are refused.
- **`filter` and `sorts`** are Notion's own JSON, at most 8 KiB and 10 levels deep each, passed through as data.
- **`maxItems`** is 1–100.

### C37.3 Fetching and change signal

- **A page** (`GET pages/{id}`, then block children 100 at a time, into children to depth 3; a table's rows at any
  depth; columns and synced blocks count as a level) is read at every check, at most 1,000 blocks in 200 calls and 80
  seconds, then cut with a line saying so. Its change signal is the content hash (C10's Unchanged path): Notion's
  `last_edited_time` is rounded to the minute and doesn't follow nested blocks.
  - **Markdown:** every block type in the reference, rich text marks and links (`http`, `https` and `mailto` only), the
    titles of child pages and databases. Files and images are left out: Notion's file URLs are signed and expire.
- **A database** is three calls: `GET /v1/databases/{id}` for its first data source (an ID that 404s there is tried as
  a data source's own), `GET /v1/data_sources/{id}` for the properties, and
  `POST /v1/data_sources/{id}/query` with `filter`, `sorts` (default `last_edited_time` descending),
  `page_size = maxItems`, `result_type: page` and `filter_properties` naming the title and up to 7 more properties, by
  name in ordinal order.
  - **The validator** is `notion:<SHA-256>` over the rows' `id:last_edited_time`, the data source's
    `last_edited_time` and the column names, so a schema change isn't masked.
  - **Items:** one per row: the key `notion:<pageId>`, the title property, the row's `url`, `publishedAt` its
    `created_time`, and its other properties as `Name: value` lines (people by name, never an email address).
  - **The text** is a Markdown table of the title and up to 7 more properties.
- **Pacing:** at most 3 requests a second per credential in each process, plus C31.3's 429 handling. 404, 403 and 400
  have their own messages, without Notion's text.

### C37.4 Stub

The stub's `notion` provider: `/notion/v1/users/me`, `pages/<id>`, `blocks/<id>/children` (paged as Notion pages them),
`databases/<id>`, `data_sources/<id>` and `data_sources/<id>/query` (honouring `filter_properties`, `sorts` by timestamp
and `page_size`; `filter` accepted, not applied), `oauth/authorize` (`owner=user`), `oauth/token` (HTTP Basic, a JSON
body, no `expires_in`) and `oauth/revoke`. Every API call needs `Notion-Version` (else 400) and a bearer token. State
(`PUT /_state/notion`): `{token, me, pages, blocks, databases, dataSources, rows}`. Controls: `POST /_notion/edit
{blockId, text}` and `POST /_notion/row {dataSourceId, title, properties?}`, each bumping the edit times. Fixture times
are before the stub's clock base, so a stub edit is always the newest.

## C38. Slack

### C38.1 Sign-in

- **Token** (needs no server setup): a bot token (`xoxb-`), checked with `auth.test`, which must name a bot. User
  tokens (`xoxp-`) are refused before any call, with 422 `credential-rejected`.
- **OAuth** ("Add to Slack"), when `Sources:Slack:ClientId` and `ClientSecret` are set: the bot scopes
  `channels:history channels:read groups:history groups:read users:read`, the exchange `{Api}/oauth.v2.access` with
  HTTP Basic client authentication, no PKCE, bot tokens only. With token rotation on, the token refreshes.
- **The account** is the team, with the label "Slack (<team>)".
- **Disconnect** calls `auth.revoke` with the bot's access token, a new one with token rotation, unless another project
  has the same team (a reinstall to the same workspace returns the same bot token). C33.6 has the rest.

### C38.2 Settings, fetching and change signal

```json
{ "channel": "C0123ABCD", "windowDays": 7, "maxMessages": 200, "includeThreads": false, "includeBots": false }
```

- **Settings.** `channel` is an ID, a channel link (`https://<team>.slack.com/archives/C…`) or `#name` (lower case),
  resolved at check time through `conversations.list` (cached for an hour per team). `windowDays` is 1–30 and
  `maxMessages` 1–1,000. Unknown keys are refused.
- **The validator** is `slack:<channel>:<newest ts>`, read with `conversations.history?channel&limit=1`; an unchanged
  newest message answers NotModified, unless the check carries C32's hint: the app hook's `message_changed` and
  `message_deleted` events (an edit or deletion of an older message) leave the newest message as it was, so then the
  channel is read and the content hash decides. Without the app's Events, such an edit shows with the next new message.
  With `includeThreads` the shortcut is skipped (a reply doesn't move the newest message).
- **The fetch.** `conversations.history?oldest=<now - window>&limit=200`, at most 10 pages, until `maxMessages` are kept.
  With `includeThreads`, `conversations.replies` for at most 50 threads, within the same cap. Bot messages are dropped
  unless `includeBots`, and so are subtypes other than `thread_broadcast` and file shares.
- **The text**, newest first: `**<display name>** · <UTC time>: <text>`, with mrkdwn as Markdown (marks, links for
  `http`, `https` and `mailto` only, `<@U…>` as `@<display name>` from `users.info`, cached and never an email address,
  at most 100 people a check; `<#C…|name>` as `#name`).
- **Items:** one per message: the key `slack:<channel>:<ts>`, the title its first 80 characters, the url
  `https://<teamDomain>.slack.com/archives/<channel>/p<ts without the dot>`, `publishedAt` from `ts`.
- **Failures:** a refused token (`invalid_auth`, `not_authed`, `token_revoked`, `token_expired`, `account_inactive`,
  `two_factor_setup_required`) is refreshed once (token rotation), else `NeedsReconnect`; `ratelimited` or a 429 is
  Busy with `Retry-After`; `channel_not_found`, `not_in_channel` and `missing_scope` say what to do, without Slack's
  text. A refusal of the request rather than the token (`no_permission`, `access_denied`, `channel_is_limited_access`,
  `team_access_not_granted`, `restricted_action`, `ekm_access_denied`) fails only that check, naming the channel and
  the code; it never marks the credential. A pasted token whose `auth.test` gets one of them is refused at connect.

### C38.3 The Slack app hook

`POST /api/hooks/slack` is on only while `Sources:Slack:SigningSecret` is set **and** `Sources:Hooks:Enabled` is on.

- **Verification.** `X-Slack-Signature` is `v0=<hex HMAC-SHA256(signing secret, "v0:" + X-Slack-Request-Timestamp + ":"
  + raw body)>`, and the timestamp is within 5 minutes, either way.
- **Order.** The app-wide limit (600 verified requests a minute) comes before the `event_id` dedupe, so a retry of a
  429 isn't taken for a replay; an event that then fails on the server's side (500) is forgotten again, so Slack's
  retry of it is read too.
- **`type: url_verification`** gets 200 `{"challenge": "<challenge>"}` once the signature verifies (a challenge that
  isn't base64url-like is never echoed).
- **`type: event_callback`** with a `message` event (any subtype: a new message, `message_changed`, `message_deleted`)
  in channel C of team T asks for a check of every Slack source whose
  project's Slack account is Active and of the team T, whose workspace has `source_hooks`, and whose channel is C
  (a `#name` source matches by the channel ID its last successful check resolved, so the route never calls Slack).
- **Answers.** An accepted event, a replayed `event_id` (Slack's `X-Slack-Retry-Num` retries included) and anything
  else verified: an empty 200 (Slack asks for a 200, and disables a subscription that fails too often). Refusals are
  C34.5's 404.

### C38.4 Stub

The stub's `slack` provider: `/slack/api/auth.test`, `conversations.list`, `conversations.history`,
`conversations.replies`, `users.info`, `oauth.v2.access` (refusals as Slack's 200 `{ok: false, error}`; token rotation
on) and `auth.revoke`; "Add to Slack" at `/slack/oauth/v2/authorize` (and `/slack/oauth/authorize`). Its `ts` values
follow the real clock (the fixtures' messages end an hour before the stub starts), since a source reads only recent days
and Arxtic refuses a stale event. State (`PUT /_state/slack`): `{token, team, botUserId, botId, channels, users,
messages}`. Controls: `POST /_slack/message {channel, user, text, threadTs?, subtype?, deliver?: {secret, url?}}` adds a
message and, with `deliver`, posts its signed `event_callback` to Arxtic; `POST /_slack/event` (replays and stale
timestamps) and `POST /_slack/verify` (the URL check).

## C39. Jira, Linear and Confluence

### C39.1 Jira

- **Sign-in: a token only**, with `PUT credentials/jira {token, metadata: {site, flavor, email?}}`.
  - **`site`** is the base URL: `https://<name>.atlassian.net`, or a Data Center URL with its context path. It must be
    `https` and an address connectors may reach, unless its host is allowlisted (C31.3), checked at connect and at every
    check. It's the credential's fixed destination, so no source can send the token anywhere else.
  - **`flavor`:** `cloud` uses Basic `email:token`; `datacenter` uses `Bearer <personal access token>`.
  - **The check** is `GET <site>/rest/api/3/myself` (Cloud) or `/rest/api/2/myself` (Data Center). A site that isn't
    reachable, redirects or isn't Jira answers 400. The account is the site's origin, and the label "Jira (<host>)".
- **Settings:** `{ "jql": "project = ENG AND status != Done ORDER BY updated DESC", "maxItems": 50, "fields": ["labels"] }`.
  JQL at most 2,000 characters; `maxItems` 1–100 (default 50); at most 15 extra `fields`, each
  `^[A-Za-z0-9_.]{1,64}$`. Any other key is refused.
- **Fetching.** Cloud uses `POST <site>/rest/api/3/search/jql` (the enhanced search); Data Center
  `POST <site>/rest/api/2/search`. The search always asks for summary, status, assignee, priority, updated, created and
  description, plus `fields`.
  - **The validator** is `jira:<SHA-256>` over a `fields:<extras>` line and the `key:updated` list, so asking for
    another field isn't NotModified.
  - **Items:** the key `jira:<issue key>`, the title `<KEY> <summary>`, the url `<site>/browse/<KEY>`, `publishedAt` its
    `created`; the text holds the status, assignee, priority, each extra field and the description's first 2,000
    characters (Cloud's Atlassian Document Format, or Data Center's wiki text, to text).
  - **The text** is a Markdown table: Key, Summary, Status, Assignee, Updated, and a column per extra field; "No Jira
    issues match this query." when empty.
  - A stored site the outbound rules now refuse fails the check ("… Reconnect Jira.") without a call.
- **Hooks:** a per-source hook in Jira mode (C34.3), or Token mode. The webhook's JQL filter is set in Jira.

### C39.2 Linear

- **Sign-in.**
  - **An API key**, sent as `Authorization: <key>` (no scheme), checked with `query ArxticViewer { viewer { id
    organization { id name } } }`.
  - **OAuth** (`Bearer`, PKCE, scope `read`), when `Sources:Linear:ClientId` and `ClientSecret` are set; tokens refresh
    as Linear rotates them and are revoked on disconnect.
  - **The account** is the organization, with the label "Linear (<organization>)".
- **Settings:** `{ "team": "ENG", "states": ["In Progress", "Todo"], "labels": ["customer"], "project": "Q4 launch",
  "assignee": "me", "maxItems": 50 }`. Every key is optional (empty settings read every issue the key can see); each
  list holds at most 20 entries of at most 100 characters; `assignee` is `"me"`, empty or absent. Any other key, raw
  GraphQL included, is refused.
- **The filter** Arxtic builds (the query's text is fixed in code): `team: {key: {eqIgnoreCase}}`,
  `state: {name: {in}}`, `labels: {some: {name: {in}}}`, `project: {name: {eqIgnoreCase}}`,
  `assignee: {isMe: {eq: true}}`.
- **Fetching.** `POST {Api}/graphql`, operation `ArxticIssues`: `issues(filter: $filter, first: $first, orderBy:
  updatedAt)` returning `identifier title url state { name } assignee { name } priority createdAt updatedAt
  description`.
  - **The validator** is `linear:<SHA-256 of the identifier:updatedAt list>`.
  - **Items:** the key `linear:<identifier>`, the title `<identifier> <title>`, the url, `publishedAt` its `createdAt`;
    the text holds the state, the assignee, the priority (0–4: No priority, Urgent, High, Medium, Low) and 2,000
    characters of the description.
  - **The text** is a table: ID, Title, State, Assignee, Updated.
  - **Errors.** `AUTHENTICATION_ERROR` (any status) counts as a 401. HTTP 429, or the GraphQL error code `RATELIMITED`,
    makes the check Busy (without `Retry-After`, until `X-RateLimit-Requests-Reset`). An answer holding `errors` is
    never read as partial data.
- **Hooks:** a per-source hook in Linear mode, with Linear's signing secret pasted as `providerSecret` (C34.3).

### C39.3 Confluence

- **Sign-in** as Jira's (C39.1), with `PUT credentials/confluence`: the same metadata, tokens and rules (`AtlassianSite`,
  `AtlassianTokenCredentialChecker`). A Cloud site may be given with its `/wiki`. The check is
  `GET <site>/wiki/rest/api/user/current` (Data Center: without `/wiki`); an answer for nobody (`type: "anonymous"`) is a
  refused token. The label is "Confluence (<host>)".
- **Settings:** `{ "page": "<address or number>", "below": true }`. The number comes from `/pages/<n>`, `pageId=<n>` or
  `homepageId=<n>`; an address on another host than the account's fails the check. Any other key is refused.
- **Fetching.** `GET …/content/search?cql=…&expand=body.view,history`: `id=<n>`, then with `below` `ancestor=<n> and
  type=page order by created desc`, 50 at most, 8 MB each. Bodies go through the web page extractor.
  - **The text** is the page under its title, then the pages below it by title, and a last line when there are more.
    There is no validator: the text's hash decides.
  - **Items** (with `below`): the key `confluence:<n>`, the title, the url `…/pages/viewpage.action?pageId=<n>`,
    `publishedAt` its creation, and the first 2,000 characters.

## C40. Inbound email

### C40.1 Settings and addresses

- **Off** until `Sources:InboundEmail:Format` is set (`postmark`, `mailgun`, `ses` or `mime`; no default). With a
  format, `Sources:InboundEmail:AddressTemplate` and the format's proof are required, and startup fails without them:
  `Secret` (at least 16 characters) for `postmark` and `mime`, `MailgunSigningKey` for `mailgun`, `SnsTopicArn` for
  `ses`. While off, the route answers 404 as if absent, the catalog entry is
  `available: false`, and creating an InboundEmail source is 400.
- **The template** holds `{token}` exactly once, in the local part: `{token}@in.example.org`, or
  `arxtic+{token}@example.org`.
- **Per source.** Every new InboundEmail source gets a token of 20 lowercase base32 characters, whoever creates it (a
  MediatR behaviour on `CreateSourceCommand`, so templates too).
  - **Display.** `Source` (C12) has `inboundAddress: string | null`: the address for Edit-level members, null for
    Viewers.
  - **Rotation.** `POST …/sources/{id}/inbound-address/rotate` (Edit) returns `{inboundAddress}`; the old address stops
    at once. A source that had none gets one; a source that isn't InboundEmail, or inbound email off, is 404.
- **The source's settings** (`connectionConfig`):
  `{ "allowedSenders": ["alice@example.org", "@example.org"], "windowDays": 30, "maxMessages": 50, "attachments": true }`.
  `allowedSenders` holds at most 50 entries; empty means anyone who knows the address. It matches the forgeable `From`:
  a filter against unwanted mail, not authentication (the address is the secret). `windowDays` 1–365, `maxMessages`
  1–200.

### C40.2 The route

`POST /api/hooks/email` has the hooks' per-IP limit (its own `email` bucket, C34.3) and nginx location, with
`Sources:InboundEmail:MaxMessageBytes` as its body cap. It isn't gated by `Sources:Hooks:Enabled` or `source_hooks`; a
deleted workspace, or one whose plan no longer includes Arxtic, drops mail. **Every accepted delivery answers an empty 200**, whatever became of the message
(stored or dropped: no oracle), since Postmark and Mailgun count only a 200 as delivered. Every refusal is a 404;
413 and 429 as C34.5, and a busy HTML extractor answers 429 (`Retry-After: 60`) so the provider retries.

| Format | Proof | Payload |
|---|---|---|
| `postmark` | HTTP Basic with the password `Sources:InboundEmail:Secret` (any user name), compared in constant time | Postmark's inbound JSON: `From`, `To`, `Cc`, `OriginalRecipient`, `Subject`, `MessageID`, `Date`, `TextBody`, `HtmlBody`, `Attachments[]` (base64), `Headers[]` |
| `mailgun` | `signature` = hex HMAC-SHA256(`Sources:InboundEmail:MailgunSigningKey`, `timestamp + token`); `timestamp` within 5 minutes. Before the proof holds, only these three fields are read, straight from the form's bytes (the first of each, at most 1 KiB, never a file part); the form is parsed only after. Each `token` is then recorded in `hook_deliveries` before anything else (the signature doesn't cover the body) and forgotten again when handling fails on the server's side | The form a route's `forward()` posts (urlencoded or multipart): `recipient`, `sender`, `subject`, `body-plain`, `body-html`, `Message-Id`, the attachments |
| `ses` | An SNS message, SignatureVersion 2 (SHA256withRSA) over SNS's documented string to sign, by the certificate at its `SigningCertURL`. That URL, and a `SubscribeURL`, must be `https://sns.<region>.amazonaws.com/…` (default port, no user info; the `aws` and `aws-us-gov` partitions) with `<region>` the `TopicArn`'s, checked before any fetch and again on the URL the fetch ends at; the certificate's path must be `/SimpleNotificationService-<id>.pem` (no query or fragment), and its body PEM certificates only (no other text or block; the first is used). It is fetched through `OutboundHttp` and cached a day. `TopicArn` must equal `Sources:InboundEmail:SnsTopicArn`, `Timestamp` within an hour; `MessageId` recorded once handled (so SNS's retries of a failed delivery still arrive). A `SubscriptionConfirmation` for that topic is confirmed by fetching its `SubscribeURL` | SES's notification with `content`: the raw MIME, base64 or UTF-8. SNS caps it at 150 KB; SES's S3 action isn't supported |
| `mime` | `Authorization: Bearer <Sources:InboundEmail:Secret>`, compared in constant time | `Content-Type: message/rfc822` with the raw message |

### C40.3 Processing

1. **Parse** with MimeKit for `mime` and `ses`, and from the provider's fields otherwise (Mailgun's multipart form with
   MimeKit too). Every MIME parse (a message, a forwarded `.eml` or `message/rfc822` attachment, Mailgun's form) is
   bounded while it reads, and stops at the first bound: depth 32; 2,000 entities (parts, multiparts and forwarded
   messages at any depth); 64 KiB read between one entity's content and the next (a header block, so any one header, a
   boundary, a preamble or an epilogue) and 512 KiB of those in all; input up to 25 MiB. A message past a bound is
   unreadable: accepted (200) and dropped, as is a verified Mailgun post. An attachment past one is listed only. Parts
   walked for attachments, and a provider's attachments, headers and form pairs, stop at 1,000; an address list over
   64 KiB gives no addresses.
2. **Match the recipients.** `To`, `Cc`, `Bcc`, `Delivered-To`, `X-Original-To` and the provider's recipient fields
   (at most 50 examined), case-insensitively against the template. A token whose hash isn't known, a source that isn't
   InboundEmail, or one that's gone: dropped.
3. **Drop:** the provider's spam verdict (Postmark's and SpamAssassin's `X-Spam-Status: Yes` or `X-Spam-Flag: YES`,
   Mailgun `X-Mailgun-Sflag: Yes`, SES `spamVerdict` or `virusVerdict` `FAIL`); a sender outside `allowedSenders`; a
   `Message-ID` (or, without one, a body) already stored for that source; anything past
   `Sources:InboundEmail:MaxMessagesPerSourcePerDay`. These checks come before anything is converted, in this order:
   the spam verdict, the address, the sender, the day's cap, then the Message-ID. Only a message without a Message-ID
   has its body (step 4) converted first, since that's what a repeat is then known by. Attachments (step 5) are read only
   for a message that will be stored, and the HTML is converted once for every source the message reaches.
4. **The body.** `text/plain` when there is one, stored as it is (control characters, NUL and lone surrogates removed),
   as Markdown like other sources' text. Otherwise the HTML through the web page extractor (`WebPageExtractor`, with
   forms dropped too, a `body` selector so no readability pass, no base URL so relative links keep only their text, its
   own concurrency gate): scripts, styles, comments, forms, `on*` attributes, images and frames removed; links kept only
   for `http`, `https` and `mailto`; nothing ever fetched. An HTML body past the extractor's limits is stored as a note.
   At most 100 KB, cut with a marker; quoted replies are kept.
5. **Attachments**, when `attachments` is true: the first `MaxAttachments` (5), each at most `MaxAttachmentBytes`
   (5 MiB). `.txt`, `.md` and `.csv` (as a Markdown table) decoded in their charset (else UTF-8); `.pdf` through `IDocumentParser`, two at a
   time per process, each within 15 s; a forwarded `message/rfc822` part read one level deep; anything else, or anything
   that can't be read, listed by name, type and size. No attachment is stored as a file; at most 50 KB of text each.
   - **CSV bounds** for attachments, web sources and uploads are 2,000 rows, 50 columns per row and 500,000 characters
     including Markdown. A marker indicates truncation. Smaller limits on individual sources and attachments still apply.
   - **A PDF's bounds** (`DocumentParser`, the same for uploads and Google Drive). It is read page by page. Between
     pages the reading checks its token and stops: once the text passes the 100,000-character cut, after 500 pages,
     or past 1 GiB allocated (keeping the text so far, with a marker). The 15 s timeout cancels that token, so a slow
     PDF frees its slot after the page it is on.
   - **The child process** (`PdfTextExtractor`, `Sources:Pdf`). With `Isolation=Process` (the default) these bounds
     run in a child of the backend: its own entry point with the argument `extract-pdf-text`, the PDF on stdin, and
     `T` and the text (cut at 100,001 characters) or `R` and why it isn't read on stdout. Its environment is only
     `PATH`, `HOME`, `TMPDIR`, `DOTNET_ROOT*` and `DOTNET_GCHeapHardLimit` (`MaxMemoryBytes`), workstation GC and
     diagnostics off; it is killed past `ExtractTimeout`. Running out of heap (exit 4, or an abort) is "it needs more
     memory to read than this server allows"; a timeout is "reading it took more than N seconds". At most
     `MaxConcurrentExtractions` children per process.
   - **One page.** PdfPig can't be stopped inside a page, and its cost grows with what the page draws (every glyph
     becomes an object: 512 KiB of text takes about 220 MB). So each page is measured before it's read
     (`PdfPageBudget`, given the page through PdfPig's public page factory).
     - **Every decision PdfPig also makes is PdfPig's own:**
       - objects, references, stream lengths, object streams and decryption come from PdfPig's token scanner;
       - the page dictionary and inherited resources come from PdfPig's page tree;
       - decoding is PdfPig's own `Decode` with the filters PdfPig's lookup provider picks (so `/F`, `/DP`, indirect
         names), each capped by its type;
       - operators come from PdfPig's own content parser and operation factory, with the document's stack depth and
         lenient parsing, on the page's streams joined by a line break as PdfPig joins them.

       Wherever that isn't possible, the page is unmeasurable.
     - **The measure** is an upper bound. It adds:
       - the decoded content;
       - for each `Do`, the costliest XObject of that name the page can reach (a form's own measure; anything else's
         raw bytes and masks, which PdfPig copies on every draw);
       - for each `gs`, the costliest soft mask of that name (copied on every `gs`);
       - 256 bytes for each `Do` and `gs`;
       - each Type3 font's glyph procedures, once.

       The page reaches its own resources, inherited ones, and those of its forms, soft masks, Type3 fonts and patterns.
     - **Decoding is bounded.** Content is decoded only up to the budget, Flate counted before it inflates; ASCII hex
       and 85 are taken, LZW and RunLength only up to 4 KiB of input, and no other filter.
     - **Over the budget.** A page over 512 KiB is skipped unread, with `[Page N wasn't read: it draws more than 512 KB
       of content.]` in its place, and the reading goes on. A PDF whose every page is skipped gives only those notes.
     - **A page that can't be measured is skipped too:**
       - content PdfPig's parser refuses, or a filter PdfPig doesn't support;
       - a form that draws itself, or forms nested over 16 deep;
       - more than 256 resources reached, or more than 4 MiB decoded to measure;
       - a reference chain over 8 deep, or an object that isn't what it should be.
   - **What PdfPig parses whole** (font programs, character maps, functions). Before any page is read, one pass over
     every object in the cross-reference table marks every stream a font reaches (`FontFile`, `FontFile2`, `FontFile3`,
     `ToUnicode`, `CIDToGIDMap`, an `Encoding` stream), however the font is reached (a `/Font` resource, an
     ExtGState's `/Font`, a descendant font). Each page's reach marks them again.
     - **The scan's own cost is bounded.** A descriptor or descendant font reached by reference is followed once per
       document, shared by the scan and every page's reach, so fonts that name each other many times can't fan out.
     - The scan and the marking count their steps (objects, dictionaries and arrays, references followed, fonts
       marked). Past 5,000,000 the document is refused.
     - They check the parse's cancellation every 1,024 steps, so the 15 s timeout applies to them too.
   - **Streams.** A Flate stream is counted as it inflates and isn't decoded when it would pass its cap; other filters'
     output is checked against it after.
     - **Caps:**
       - marked font streams, and any stream whose dictionary looks like a font program's or a CMap's: 8 MiB;
       - PostScript calculator functions (`/FunctionType 4`, the key PdfPig itself goes by; about 130 bytes parsed a
         byte): 64 KiB;
       - other functions: 8 MiB;
       - anything else: 64 MiB.

       A document's streams also stop decoding past 256 MiB in all.
     - **Unfiltered streams.** A stream PdfPig decodes with no filter (by its lookup provider) never meets a cap, so the
       document is refused ("PDF isn't read") when such a stream is over its cap.
     - **Refusals.** A refused font makes PdfPig read the page with a stand-in font. Anywhere else, the reading ends at
       that page, keeping the pages before it, with a marker.
6. **Store** the message in `inbound_messages` (the sender's display name only, never the address; subjects and names
   cut without splitting a surrogate pair), then `ISourceCheckRequests.RequestAsync(sourceId, Webhook, null)`.

Logs hold the format, the outcome, the source ID and the time taken; never an address, a subject, a token or a secret.

### C40.4 Tables (Sources context)

```text
inbound_messages
  id uuid pk, source_id uuid fk "Sources" on delete cascade, received_at timestamptz
  message_id_hash varchar(64)       SHA-256 hex of the Message-ID, or of the body when there's none
  sender_name varchar(200) null     the display name only
  subject varchar(500), sent_at timestamptz null, body_markdown text (<= 100 KB)
  attachments jsonb                 [{name, type, size, text | null}]
  raw_bytes int
  unique (source_id, message_id_hash); index (source_id, received_at)

inbound_addresses
  source_id uuid pk fk "Sources" on delete cascade
  token_hash varchar(64) unique     SHA-256 hex, for the lookup
  token_ciphertext text             encrypted (C33.2), for display
  created_at, rotated_at            rotated_at equals created_at until a rotation
```

`InboundMessagePruneSweep` (daily) deletes messages older than `Sources:SnapshotRetentionDays`, and each source's beyond
its newest `Sources:InboundEmail:MaxMessagesPerSource`.

### C40.5 The connector

- **`FetchAsync`** reads the source's messages from the last `windowDays`, the newest `maxMessages`, newest first. The
  validator is `email:<the newest message's id>`, or `email:none` with the text "No email has arrived in the last N
  days."
- **Items:** the key `email:<message_id_hash>`, the title the subject ("(no subject)" without one), no url,
  `publishedAt` its `sent_at` (else `received_at`), the text the body's first 2,000 characters.
- **The text**, per message: `## <subject>`, then `<sender name> · <UTC time>`, the body, and each attachment as
  `Attachment <name>:` followed by its text.
- **Health and catalog.** Healthy while inbound email is on. `Describe()` has no hook modes (the address is its hook),
  lists items, and is available while inbound email is on.

### C40.6 Stub

The stub's `mail` provider has no API of its own. `POST /_mail/send {to, from, fromName?, cc?, subject, text?, html?,
attachments?: [{name, type, base64}], messageId?, date?, headers?, format, deliver: {url?, secret | signingKey,
timestamp?, token?}}` builds the message as Postmark's inbound JSON (Basic auth), Mailgun's `forward()` form (urlencoded,
or multipart with attachments; signed) or raw MIME (bearer), and posts it to `deliver.url`, else
`ARXTIC_HOOK_BASE/api/hooks/email`. `ses` is covered by backend tests only, with a test certificate
(`fixtures/mail/ses/`): a stub can't serve `sns.<region>.amazonaws.com`.

## C41. The connector stub service

`test/connector-stub/` stands in for every provider in the end-to-end stack and in local runs; nothing in the tests
calls a real provider.

### C41.1 Layout and running

```text
test/connector-stub/
  server.mjs              the HTTP server and router
  lib/                    the call log, state store, OAuth helper, signing helpers, failure injection
  providers/index.mjs     one import line per provider
  providers/<name>.mjs    example, github, google, notion, slack, jira, confluence, linear, mail, channels (C47),
                          push (C23.4)
  fixtures/<provider>/    the JSON fixtures, shared with the backend tests (C41.4)
  *.test.mjs              node --test, one per provider
  package.json            "type": "module", no dependencies, engines node >= 22
```

- **Environment.** `STUB_HOST` (default `127.0.0.1`) and `PORT` (8080); `ARXTIC_HOOK_BASE`, where deliveries go unless
  `deliver.url` says otherwise (`http://frontend:8080` in compose, so deliveries pass nginx); `GITHUB_APP_PRIVATE_KEY`,
  the PEM the e2e harness generates, which the stub uses to check App JWTs.
- **Compose** (`test/e2e/compose.e2e.yaml`): the `connector-stub` service on `node:22-alpine` with the directory mounted
  read-only, published on `127.0.0.1:${CONNECTOR_STUB_PORT:-17886}`, with a `/health` healthcheck. The backend and worker
  get `Outbound__AllowedHosts__0: connector-stub`, every API and OAuth base URL at
  `http://connector-stub:8080/<provider>/…` (Google's Sheets at `…/google/api/sheets`), every authorize URL at
  `http://localhost:${CONNECTOR_STUB_PORT:-17886}/<provider>/…`, fixed test client IDs and secrets (not secrets), the
  GitHub App's settings when `GITHUB_APP_PRIVATE_KEY` is set (empty strings otherwise, which count as unset), and
  inbound email in `INBOUND_EMAIL_FORMAT` (`mailgun` by default).

### C41.2 Routing

| Prefix | Serves |
|---|---|
| `/github/api/…`, `/github/web/…` | The REST API; on the web side `apps/<slug>/installations/new`, `login/oauth/authorize`, `login/oauth/access_token` |
| `/google/api/…`, `/google/oauth/…`, `/google/accounts/…` | Drive (`drive/v3`) and Sheets (`sheets/v4`); the token and revoke endpoints; authorize, which shows a picker (C36.6) |
| `/jira/…` | A Jira site, with both Cloud and Data Center paths (`rest/api/3/…`, `rest/api/2/…`) |
| `/confluence/…` | A Confluence site, Cloud under `wiki/rest/api`, Data Center under `rest/api` |
| `/push/<device>` | The push service of a browser's maker: takes encrypted, signed messages |
| `/linear/…` | GraphQL (dispatching on the operation's name) and OAuth |
| `/notion/…`, `/slack/api/…`, `/slack/oauth/…` | Notion's API and OAuth; Slack's Web API and authorize |
| `/_…` | The control API |

Responses follow each provider's published shapes, from the same fixtures as the backend tests.

### C41.3 Control API

| Route | Does |
|---|---|
| `GET /health` | 200 `{"status":"ok"}` |
| `GET /_calls?provider=&since=` | Every call, oldest first: `{seq, at, provider, method, path, query, auth: {scheme, hash8} \| null, bodyBytes, status}`. Never a header value, a token or a body; secret query values (`code`, `token`, `client_secret` …) show as `hash8:<hex>`, and an `Authorization` with no scheme (Linear's bare key) parses as credentials with an empty scheme |
| `POST /_reset {provider?}` | Clears the state and the call log, for one provider or all (all also restarts the counters and the log's numbering) |
| `PUT /_state/<provider>`, `GET /_state/<provider>` | Replace or read a provider's state |
| `POST /_fail {provider, path?, status, times, retryAfter?, delayMs?, body?}` | The next `times` matching calls fail that way: a 429 with `Retry-After`, a 401, a 500, a slow answer |
| `POST /_oauth {provider, deny?, expiresIn?, rotateRefresh?, revokeRefresh?}` | How the next OAuth round goes: `deny` applies to the next authorize only; the others hold until changed or reset |
| `POST /_github/push {owner, repo, branch, files?, deliver?}`, `/_github/release`, `/_github/installation` | A new head SHA, a release or an installation event, and its signed delivery |
| `POST /_google/edit {id, content}` | Bumps a Drive file's `version` with new content |
| `POST /_jira/issue {key?, …, deliver?}`, `/_linear/issue {identifier?, …, deliver?}` | Add or change an issue; `deliver` takes `url` or `hookId`, `secret`, `repeat` (1–3, for replays) and, for Linear, `ageSeconds` |
| `POST /_confluence/page {id?, title?, html?, below?}` | Changes a page, or adds one below another |
| `POST /_mail/send {to, from, subject, text?, html?, attachments?, format, deliver}` | Builds a message as Postmark's JSON, Mailgun's signed form or raw MIME and posts it (`ses` is covered by backend tests only, with a test certificate: a stub can't serve `sns.<region>.amazonaws.com`) |
| `/_notion/edit`, `/_notion/row`, `/_slack/message`, `/_slack/event`, `/_slack/verify` | Notion's and Slack's controls (C37.4, C38.4) |

- **OAuth.** `authorize` checks `client_id`, `redirect_uri` and (with PKCE) `code_challenge`, then redirects at once with
  `code` and `state`, or with `error=access_denied`. The token endpoint checks the verifier and issues tokens with the
  `expires_in` that `/_oauth` set (3,600 s by default).
- **Deliveries** sign exactly as the provider does (C34.3, C38.3, C40.2). The test passes the secret it read from
  Arxtic, and the stub never keeps it.
- **Determinism.** IDs, SHAs, `version`s and times come from a counter and a fixed clock base, so two runs give the same
  values. Exceptions: Linear's `webhookTimestamp`, Mailgun's `timestamp` and token, and Slack's `ts` follow the real
  clock, since Arxtic refuses stale ones.

### C41.4 Fixtures

- **One set per provider** in `test/connector-stub/fixtures/<provider>/`. The backend test project links them in as
  content (`Connectors/Fixtures/<provider>`), and the stub uses them as its default state.
- **Written, not recorded.** Each follows the provider's published API reference, and a `README.md` per provider names
  the API version and the reference pages. Checks against real providers may re-record them.
- **No drift.** The stub's tests check that its answers have the fixtures' keys and types.

## C42. Transclusion: embedded sections

A document B can show a live section S of another document A in the same workspace, read-only: doc-core's
`sectionEmbed {id, sectionId}` node (C2), which holds only the reference. Every reader gets the content through their
own access to A, as A's readers see it.

### C42.1 Schema (doc-core)

The `sectionEmbed {id, sectionId}` node is a direct child of `doc` only: never inside a live section, a list, a table, a
details block or a callout. Its Markdown is one top-level line, `<!-- arxtic:embed <sectionId> -->`, and its plain text
is empty. `readerView` and `publicView` keep it, paste keeps it at the top level (and drops it inside a section), and
patches treat it as a `liveSection` node (C2, C3).

### C42.2 Collab render

`GET /internal/documents/{id}/render?view=reader|public&section=<sectionId>` returns the children of that live section
in the reader (or public) view, with a `renderHash` over just that content; 404 `section-not-found` when the document
has no attached node for it. Without `section` it's the whole document's render (C7, C21).

### C42.3 Export with embeds

`POST /internal/documents/{id}/export` takes `embeds: {<sectionId>: {content} | {unavailable: true}}` for md, html and
docx, and puts each embed's blocks (or the paragraph "Embedded section not available.") in its place (C7).

### C42.4 Table and sweep

**`section_embeds`** (Documents context):

```text
section_embeds
  document_id uuid fk documents on delete cascade     the host, B
  block_id varchar(100), section_id uuid, workspace_id uuid (B's),
  source_document_id uuid null                         A, while the sweep found S in B's workspace; kept once S is deleted
  first_seen_at, last_seen_at
  pk (document_id, block_id); index (section_id)
```

`EmbedSweep` (an `IScheduledSweep`) reads the projections stored since its cursor (`sweep_cursors`, name
`section-embeds`; a projection is read once it is 10 seconds old; up to 5 batches of 500 per sweep; the first sweep
starts at the beginning) and makes each host's rows match its `embeds`. Only the picker's counts and `embedded-in` read
the rows. After each batch it brings the live values in and from those documents up to date (C42.8).

### C42.5 Access rules

**Access** (`SectionEmbedResolver`, for the embed routes, exports and public pages). For a caller C who reached B:

| Step | Then |
|---|---|
| C has no level on B (C16) | 404, as on every document route |
| B's stored projection lists no embed of S | 404 (a new embed shows after the save debounce; the editor retries) |
| S unknown; S in another workspace than B's; S in B itself | unavailable, `not-available` |
| C has no level on A | unavailable, `not-available` |
| A in the trash | members `source-in-trash`; guests `not-available` |
| S detached, deleted, or not in A's view (`section-not-found`) | members `section-removed`; guests `not-available` |
| otherwise | collab's `render?view=reader&section=S` of A (C7), whatever C's level on A, Edit included |

- A deleted section's row is gone, so `section_embeds` (below) remembers the document the host last saw it in: members
  are told it was removed. The sweep fills a new row (an embed block with a new ID, or another host) from what any row
  of the workspace remembers for that section. One deleted before the sweep saw it anywhere is `not-available`.
- An unavailable answer carries nothing beyond the `sectionId` B already holds: no title, content, document, time or
  source.
- **Exports** (`GET …/export` and the shared route, md, html and docx) resolve each distinct embedded section of B's
  stored projection for the exporting caller and use collab's `POST …/export` with `embeds` (each entry
  `{content}` or `{unavailable: true}`; C7). Images the embedded content shows (files of the workspace) are signed in
  HTML and sent in DOCX, for a guest too when the export shows the section. A document whose projection lists no embed
  exports as before. At most 100 distinct sections are resolved per export or public page; any others show the
  placeholder.
- **Search** never sees A: an embed's text is empty. **Section runs** never see an embed (it is never inside a section).
  **`read_document`** shows `[Embedded live section <sectionId>]` (C26). **History**: B's versions keep only the
  reference.

### C42.6 Routes

**Routes** (120 requests a minute per person across all four, then 429 `rate-limited`):

| Route | Who | Returns |
|---|---|---|
| `GET /api/workspaces/{slug}/documents/{docId}/embeds/{sectionId}` | members with View on B | `SectionEmbedView` |
| `GET /api/shared/documents/{docId}/embeds/{sectionId}` | anyone with View on B (guests) | The same; a guest's answers are only content or `not-available` |
| `GET /api/workspaces/{slug}/sections?q=&exclude=<docId>` | members | `EmbeddableSection[]`, at most 50: attached sections of the workspace's documents outside the trash, by their title or their document's (case-insensitive, `%` and `_` are text, `q` at most 200 characters), most recently changed first; `exclude`'s own sections left out |
| `GET /api/workspaces/{slug}/sections/{sectionId}/embedded-in` | members | `{documents: [{id, title}]}`: the workspace's documents outside the trash that show the section, whole or as a live value, by title |

```ts
SectionEmbedView = { sectionId: string, status: 'ok' | 'unavailable',
  reason: 'not-available' | 'source-in-trash' | 'section-removed' | null,
  title: string | null, content: JSONContent[] | null /* A's reader view, cut to S */, renderHash: string | null,
  lastChangedAt: string | null, source: { documentId: string, title: string, url: string } | null, pollSeconds: number }
EmbeddableSection = { sectionId, title, documentId, documentTitle, mode, lastChangedAt, embeddedIn: number,
  value: string|null /* only with `valuesFor` (C42.8) */ }
```

- `source.url` is `/w/<slug>/d/<A>` for members and `/shared/d/<A>` for guests.
- **ETag** `"<renderHash>.<header>"` for a shown section, where `header` hashes the title, `lastChangedAt` and the
  source (a renamed section or document is a change too), and `"u:<reason>"` for a placeholder; 304 on a matching
  `If-None-Match`. `Cache-Control: private, no-cache`. `pollSeconds` is `Embeds:PollSeconds` (30, 10 to 300).
- **Cheap polls.** Access is decided on every request (so unsharing takes effect at the next poll); then section
  renders come from an in-process cache keyed by (A, S, view). A render is reusable for up to a minute while its
  collab state hash matches A's stored `state_hash`
  (at most 1,000 renders and 64 MiB). An accept in A is stored at once, so it reaches B at the next poll.

### C42.7 Web app

**Web app** (`features/editor/embeds/`):

- **The node view** renders `content` through doc-core's schema and `DOMSerializer`, as the public page does (links
  checked again and opened in a new tab, images through signed URLs from the section's document's sign route, task
  boxes read-only, Mermaid drawn lazily): no second Y.Doc and no collab connection. Its header reads "Live · <title> ·
  from <document>", with Open (when `source` is set) and Copy here (for editors of B). It polls with `If-None-Match`
  every `pollSeconds` while the tab is visible. A 404 shows as loading and is asked every 5 s for
  30 s, then as not available, still asked at the usual pace; an embed that is itself a pending suggestion says it shows
  once the suggestion is accepted.
- **Placeholders**, each with Remove for editors: "You can't see this section.", "<document> is in the trash.", "This
  section was removed from <document>." (the document as the view last showed it, else "its document").
- **Inserting.** "Embed a live section" (`/embed`) opens the picker; the node goes after the caret's top-level block (in
  place of an empty paragraph), or after the section when the caret is inside one. "Show in another document" on a
  section's header picks a document, which opens; once it can be edited the section goes at its end (or is brought into view
  when it is shown there already). The section is handed over in the navigation's state, never in the address, so that
  a link can't add to a document.
- **Copy here** replaces the node with its current content as ordinary blocks, without their IDs.
- **A section's delete confirmation** names the other documents that show it (`embedded-in`).
- **The public page** shows each embed's blocks under a "Live" marker with the section's title, or "This section isn't
  public."; print shows what is rendered, without the buttons.

### C42.8 Live values

A price, date or count that a live section keeps, inside a sentence or a table cell of any document. In a document it is
a `mention` of kind `value` (C2): `id` is the section, `label` what it says. The label is the document's own text, so
search, exports, section runs and readers see it as the words around it, and nobody needs access to the section.

- **What a section says.** `sections[].value` (C5): the accepted text of a section whose blocks, headings aside, hold one
  text of at most 100 characters (`MAX_VALUE_LENGTH`) that isn't its placeholder. One that says more has no value, and
  the documents keep the last one.
- **`live_values`** (Documents context; `document_id` and `section_id`, both the key, the document's rows deleted with it):
  the values a member asked to keep current in a document. Only those are ever written. A `value` node alone does nothing,
  so a client that writes one can't read a section its author can't open.
- **Asking.** Only an explicit act of someone who can edit the document records one: putting it in, pasting it, or **Keep
  current** in its dialog. `PUT` checks that they can open the section's document. What a restricted document says is
  shown only in that same document (C16.9).
- **Updating.** `EmbedSweep` (C42.4) compares the stored projections of the documents it read, and of those that show their
  sections, and sends what differs to collab's `POST …/values`, which sets the labels outside live sections. No suggestion
  is made: the change was accepted where the section is. While collab can't be reached the sweep's cursor stays. A document
  that collab fails at is tried again by itself (`CollabRetries`), and the third one in a round counts as an outage. Taking a
  document out of the trash and opening a restricted one do the same for the values in and from it. A value
  inside a live section is only text, since what a section says is up to its own updates.
- **Copies.** A duplicate keeps its original's values current, those of its own copied sections included. A document from
  a template or an archive has them as text, or as values that nobody keeps until someone asks.

| Route | Who | Returns |
|---|---|---|
| `GET /api/workspaces/{slug}/documents/{docId}/values/{sectionId}` | members with View | `LiveValueView` |
| `PUT /api/workspaces/{slug}/documents/{docId}/values/{sectionId}` | members with Edit | `LiveValueView`; 404 for a section that is gone, or isn't for the person or the document to see |
| `GET /api/workspaces/{slug}/sections?valuesFor=<docId>` | members | The picker (C42.6) for values: only sections that have one, and that the document may show |

```ts
LiveValueView = { sectionId, kept: boolean, source: { documentId, documentTitle, title, value: string|null, lastChangedAt: string|null } | null }
```

**Web app** (`features/editor/values/`). "Live value" (`/value`) opens the picker. **New live value** makes a section in the
project's document titled "Live values" (made when missing, never a restricted one), asked for the value alone. A click on
a value, or Enter while it is selected, opens a dialog that says where it comes from, with **Turn into text** and **Keep
current**. Guests see text.

## C43. Retrieval

Optional and off by default: when a source is too long for its token budget, a section run or the assistant's
`read_source` gets the passages most relevant to what it's doing, instead of excerpts the model picks, and search
finds documents by what they mean (C43.5).

### C43.1 Settings and providers

- **Settings**: `Retrieval:Enabled` (false), `Provider`, `Model`, `Dimensions` (768), `BaseUrl`, `ApiKey`
  (secret), `ChunkTokens` (400), `TopK` (12), `MinSourceTokens` (4,000), `MaxChunksPerSnapshot` (2,000),
  `MinSimilarity` (0.65), `UsageMultiplier` (1). Ranges are checked even while it's off.
- **The provider.** Empty means `Ai:Provider` when that's gemini, vertex or openai; it's required otherwise (Anthropic
  has no embeddings). `Retrieval:BaseUrl` and `ApiKey` fall back to `Ai:*` only when the retrieval provider is
  `Ai:Provider`, so a key is never sent to another provider. Vertex reuses `Ai:ProjectId` and `Ai:Location`.
- **Startup** fails when retrieval is on with `Ai:Provider=none`, or without a usable provider or model.
- **Embedding calls go to the operator's model endpoint**, as `Ai:*` calls do, through the AI layer's clients, not the
  source guard: these URLs are only ever operator settings, and often a model server on a private address. This is the
  one outbound call outside `OutboundHttp`.

### C43.2 Tables (Retrieval context)

```text
source_chunks
  id uuid pk, source_id uuid, snapshot_id uuid, workspace_id uuid, chunk_index int, start_offset int, length int,
  text text, token_estimate int, model varchar(200), dims int, embedding bytea not null, created_at
  unique (snapshot_id, chunk_index); index (source_id)

snapshot_embeddings                  one per embedded snapshot
  snapshot_id uuid pk, source_id uuid, workspace_id uuid, status varchar(20) (Embedded | Partial | TooSmall | Failed),
  model varchar(200), dims int, chunks int, tokens bigint, created_at, failures int default 0, retry_at timestamptz null
  index (source_id)
```

- **An embedding** is packed (`PackedVector`): a length and one signed byte per number, about a fifth of what `real[]`
  takes. A search covers one snapshot's chunks, so the API scores them itself (cosine) and no PostgreSQL extension is
  needed.
- **`snapshot_embeddings`** tells "not embedded yet" from partial (more than `MaxChunksPerSnapshot` chunks: none stored),
  too small and failed, and holds the model and size, so a change of either embeds again. A failed one (`failures` in a
  row with this model and size) isn't queued or embedded again before `retry_at`.
- **Cleanup.** There's no foreign key to snapshots, which live in another context. Storing a snapshot's chunks deletes
  those of the source's other snapshots, and `SourceChunkPruneSweep` (daily) deletes chunks and embeddings whose
  snapshot no longer exists, pruned or deleted with its source.

### C43.3 Embedding

```csharp
namespace Arxtic.Application.Retrieval;

public interface IEmbeddingClient
{
    string Model { get; }
    int Dimensions { get; }
    /// Texts to be found (at most 64), with the title of what they are from. The model is told what each text is for.
    Task<EmbeddingResult> EmbedAsync(IReadOnlyList<string> texts, string? title, CancellationToken ct);
    Task<EmbeddingResult> EmbedQueryAsync(string query, CancellationToken ct);
}
public sealed record EmbeddingResult(IReadOnlyList<byte[]> Vectors, long Tokens);   // packed (PackedVector)
```

- **Providers** (`Infrastructure/AI/Embeddings/`): openai, `POST {BaseUrl}/embeddings` (Ollama and vLLM serve it too);
  gemini and vertex, `{model}:batchEmbedContents`, vertex with Application Default Credentials. A
  reply of another size than `Dimensions` fails the embedding; `EmbeddingException` carries the tokens the provider
  counted, and they're committed. `SendDimensions=false` leaves the size out of the request (`dimensions`,
  `outputDimensionality`) for models that refuse it; replies are still checked against `Dimensions`.
- **The job.** `JobKind.EmbedSnapshot`, targeting a snapshot. `CheckSourceJobHandler` queues it after a Changed check,
  when retrieval is on and the text is over `MinSourceTokens` (at 4 characters a token); the retriever also queues it
  when asked about a snapshot that isn't embedded with the current model and size (first fills, Update now, sources
  from before an upgrade). Only a source's latest snapshot is embedded. A failure the provider decided (an unusable
  reply, or a 4xx other than 408 and 429) marks the snapshot `Failed` with `retry_at` 15 minutes on, doubling with each
  failure in a row up to a day; other failures throw, and the job retries.
- **Chunking.** Pieces of about `ChunkTokens`, split at blank lines, then at lines; a line longer than four chunks
  (minified JSON) at a space. Chunks tile the text exactly, line breaks included, so adjacent chunks join verbatim;
  what's embedded is each chunk trimmed.
- **Metering** (`EmbeddingMeter`). Every embedding holds and charges `ai_tokens`, the provider's tokens times
  `UsageMultiplier`, and needs the `ai` feature. Here that is each batch of up to 64 chunks, charged to the workspace's
  longest-standing Owner; a refused hold leaves the snapshot unembedded.

### C43.4 Retrieval and the digest

```csharp
public interface ISourceRetriever
{
    bool Enabled { get; }
    /// Verbatim passages of the snapshot's text most relevant to the query, in source order, within maxChars. Null when
    /// retrieval can't answer: off, not embedded yet, partial, no usage left, the provider failing, a model or size mismatch.
    /// userId pays for embedding the query, an Owner when it is null.
    Task<IReadOnlyList<RetrievedPassage>?> RetrieveAsync(Guid snapshotId, string query, int maxChars, Guid? userId, CancellationToken ct);
}
public sealed record RetrievedPassage(int ChunkIndex, int Start, int Length, string Text, double Score);  // a run of adjacent chunks
```

- **The query.** `SourceInput.RetrievalQuery` (an init property): a section run's title, instruction and current text
  (at most 2,000 characters); the assistant's `read_source` `query` argument (at most 2,000 characters), else the
  person's prompt.
- **`SourceDigest`** (C9; `ISourceDigest` is unchanged) tries retrieval where the text doesn't fit its budget, when
  retrieval is on, the query is set and the snapshot is known: `RetrieveAsync(snapshotId, query, textBudget * 4)`. The
  passages are joined in source order with a `[...]` line between them, the item is `Summarized: true` with `FullText`
  the whole text (so citations verify against it, as for excerpts), and the diff's share of the budget is unchanged. A
  null answer means the excerpt pre-pass, unchanged.
- **`read_source`** (C26, C28) gains `query`, and its output `retrieved: boolean`. With retrieval, the first part is the
  passages and `nextCursor` is `"0"`. MCP doesn't offer `read_source`.
- **Query embeddings** (`QueryEmbedder`) are charged to whoever asks (a section run's to whom the run is charged), and cached
  in memory for an hour, by (model, the SHA-256 of the query). One from the cache is free.

### C43.5 Documents by meaning

With retrieval on, a search also finds documents that say what somebody looks for in other words, in workspaces whose
plan has `ai`.

```text
document_embeddings                  one per document (Documents context), deleted with it
  document_id uuid pk, model varchar(200), dims int, changed_at, failures int, retry_at timestamptz null

document_passages                    deleted with the document
  document_id uuid, index int, hash varchar(64), block_ids text[], embedding bytea; pk (document_id, index)
```

- **Passages** (`DocumentPassages`): neighbouring blocks of the accepted view up to 1,600 characters; a heading begins a
  new one once the one before it has 400. A block counts for at most 6,000 characters and a document for 500 passages.
  A document without text is one passage, its title. Embedded sections (C42) are left out, as everywhere.
- **The sweep** (`DocumentEmbeddingSweep`, worker) embeds documents outside the trash whose text or title changed and
  that nobody has touched for 30 seconds, one worker at a time for each. Each passage goes with the title of its document, and only passages whose text
  and title aren't embedded yet are sent. A change of the model or its size embeds everything again. A failure puts the
  document off (15 minutes, doubling to a day) and ends the round. A document is held and charged as a whole, once it is stored,
  to whoever edited it last; when the hold is refused, the document is put off and the round goes on with the next workspace. A
  workspace has 500 calls a day (`ModelCallCaps.SearchCap`) unless it has `UsageUnlimited`. Each call takes up to 64 passages.
  Workers check and count each batch atomically. If the cap interrupts a document, its hold is released and the document waits for another round.
- **What is sent** to the embedding provider: titles, accepted text, and what people search for. Never comments, pending
  suggestions, files or earlier versions, and nothing of a workspace without `ai`.
- **`GET search?…&related=true`** (C12) answers the documents whose best passage is at least `Retrieval:MinSimilarity`
  (0.65, cosine) like the query and within 0.07 of the closest one, at most 10, with the start of that passage as the
  snippet. The filters and what the caller may open apply as for any search. It is empty when retrieval is off, the
  plan lacks `ai`, there is no usage left or the provider fails.
- **Who uses it.** The search page asks for it after the words and shows up to five documents the words didn't find. The
  tool `search` (C26.2) puts them after its hits, and Ask your workspace reads them (C49.2). The command palette doesn't.

### C43.6 Fallback

| Situation | Behaviour |
|---|---|
| `Retrieval:Enabled=false` | `SourceDigest` as without retrieval, byte for byte |
| The source fits its budget | No retrieval: there's nothing to choose |
| The snapshot isn't embedded yet, or is partial or too small | Excerpts (and it's queued when it isn't embedded with the current model) |
| No usage left | Excerpts, and a search finds words only |
| The embedding provider fails, or takes over 10 s | Excerpts, logged, with no retry inside the run |
| The model or size changed | Excerpts, and the snapshot is embedded again |

### C43.7 Stub model

`POST /v1/embeddings` for the model `e2e-arxtic-embed` returns one deterministic unit vector per input, of `dimensions`
(768 by default): each lowercase word (a run of letters and digits) hashed to a dimension, so related text scores
higher; a text with no words is the first axis. `input` may be a string; `encoding_format: base64` is refused.
`prompt_tokens` is the word count, and `/_calls` records these calls with `schema: "embeddings"`, `n` the number of
inputs and `prompt` the inputs joined by newlines.

## C44. Templates for the connectors

Six built-in templates use the newer connectors, in C14's format. Every section starts as Ask first, and Add new items
sections have no instruction, so they write the built-in format and work without AI.

| Key | Sections (mode, rhythm, inputs) | Slots (connector: fields; config defaults; check interval) |
|---|---|---|
| `release-notes` | **Unreleased changes** (Keep current, on change, both slots); **Released** (Add new items, on change, `releases`) | `commits` (GitHub: owner, repo; `mode: commits`; every 6 hours); `releases` (GitHub: owner, repo; `mode: releases`; daily) |
| `policy-page` | **Summary** (Keep current, weekly Monday 09:00); **Policy** (a person's text, Watch); both on `policyDocument` | `policyDocument` (GoogleDrive: file; daily) |
| `team-digest` | **This week** (Add new items, weekly Friday 16:00); **Decisions** (Keep current, daily 09:00); both on `channel`. **Open questions** (a person's text, Watch on Decisions) | `channel` (Slack: channel; hourly) |
| `sprint-status-jira` | **Open issues** (Keep current, on change, `openIssues`); **Done this week** (Add new items, weekly Friday 16:00, `doneIssues`); **Risks** (a person's text, Watch on the other two) | `openIssues`, `doneIssues` (Jira: jql; hourly) |
| `sprint-status-linear` | The same | `openIssues` (Linear: team; `states: [Todo, In Progress, In Review]`), `doneIssues` (Linear: team; `states: [Done]`); hourly |
| `inbox-digest` | **Latest messages** (Add new items, on change, `inbox`); **Summary** (Keep current, daily 09:00, from Latest messages) | `inbox` (InboundEmail: no fields; daily) |

- **Sprint status has two slots** on the same connector. Add new items adds an item the first time its key appears, and
  an issue that moves to Done keeps its key, so Done this week reads a query of done issues of its own.
- **`TemplateSummary`** (C12) gains `requires: ConnectorType[]`, its slots' connectors in order, and `available:
  boolean`, true when every one of them is available in the catalog (C31.4). Each input gains `hint` (a string or null),
  which the form shows under the slot.
- **The gallery** shows an unavailable template disabled: "Needs <names> set up on this server", naming the required
  connectors missing from `settings.connectors.available`. Home's shelf shows the available templates first.
- **At creation,** each slot that makes a new source is checked before anything is made (the connector the request
  names, when it names one). Its connector must be available, or it's 400 "<Label> sources aren't set up on this
  server.". When the connector's credential is `Required`, the project needs an `Active` account for its provider, or
  it's 400 "<slot label> reads through the project's <Provider> account: connect <Provider> in its sources first.". A
  slot filled with an existing source isn't checked. The web app offers Connect in place of the slot's fields while the
  project lacks the account.
- **An InboundEmail slot's** new source gets its address (C40.1), as every new Email source does. The document response
  doesn't carry it: editors find it with the source in the project's sources, as the slot's hint says.

## C47. Project channels

A project can post its live sections' events to a chat in Slack or Teams, or to a server of its own. The shared packages
do it: the table (`Channels` and `ChannelPosts` in the LiveSections context), the routes under
`/api/workspaces/{slug}/projects/{projectId}/channel`, the card on the project's **Settings** tab, and the worker that
sends the posts and tries them again (`docs/server.md`, "Posts to a channel", in the shared packages' repository).
[ARXTIC.md](writing.md#notifications) has what a receiver gets. Arxtic adds:

- **Who may change it** (`ProjectChannelAccess`): members who may edit content. 403 for a Viewer, 404 for a project of
  another workspace.
- **What is posted** (`ProjectPosts`), beside the notifications to the people responsible. It never carries anything a
  member of the chat couldn't be told: titles, a link into Arxtic, and the run's one-line summary, reason or error.

| Event | When | `detail` | `url` |
|---|---|---|---|
| `changes-waiting` | A section's run, or an agent (C26), left a suggestion to review | The suggestion's summary | The suggestion, in the Changes panel |
| `updated` | An `ApplyAutomatically` run applied its changes directly | The run's summary | The section |
| `stale` | A Watch section's inputs changed | What changed | The section |
| `failing` | A section's run failed for good | The error | The section |
| `report` | A document's weekly report was made (C12.4) | What changed since the last one | The report, in the History panel |

Nothing is posted about a restricted document (C16.9), since anyone in the chat may not open it. A post that can't be
written is logged and never fails the run. Erasing a workspace deletes its projects' channels.

**Tests:** the connector stub's `channels` provider keeps every post (`POST /channels/in/<name>`;
`GET /_channels/posts?name=`). `specs/app/channels.spec.ts` connects a Slack channel from Settings, and checks a signed
`changes-waiting` post from a section's first fill.

## C48. Zip export and import

A project, or a whole workspace, can be exported as a zip of Markdown files that other tools read, and a zip of
Markdown or HTML files (a Notion, Obsidian or Outline export, or Arxtic's own) can be imported into a project. Both run
as jobs on the worker, with progress, and finish with a report of what they did and left out.

### C48.1 Export

`POST /api/workspaces/{slug}/projects/{projectId}/export` (members who may read the project, Viewers too) and
`POST /api/workspaces/{slug}/export` (Owners and Admins, `ManageSettings`: every project of the workspace, archived ones
included) answer 201 with an `ArchiveView` (C48.5) and queue an `ExportArchive` job. Rate limit `exports`. A workspace
with two exports or imports queued or running answers 429 `archive-busy`. Nothing in it, its counts included, tells of a
document that is hidden from whoever asked for it (C16.9).

The zip, `<workspace slug>[-<project name>]-<yyyy-MM-dd>.zip`:

```text
arxtic.json                      the manifest
Handbook/                        a folder per project
  Onboarding.md                  a file per document, in C2's Markdown
  Onboarding/diagram.png         the files it shows, in a folder named after it
  Release notes.md
  release notes 2.md             a name that differs from another only in case gets a number
```

Names are made safe as one path segment everywhere (no separators, characters Windows refuses, control or format
characters, leading or trailing dots or spaces, or reserved device names; at most 120 characters before the
extension). Each Markdown file starts with YAML front matter holding its title (`title: "Onboarding"`, a JSON string),
then the document as the exporting person reads it, through collab's `POST …/export {format: "md", embeds, paths}`
(C7): live sections between their `<!-- live:<id> -->` markers, embedded sections resolved for the requester (C42.5),
images (`![alt](Onboarding/diagram.png)`) and links to the archive's other documents (`[Release
notes](Release%20notes.md)`) as relative, URL-encoded paths. Links to documents outside the archive keep their
`arxtic-document:` form. The files written are the ones the document shows (its projection's `files`, and those of the
sections it embeds); one storage can't read is left out and listed in the manifest's `skipped`. Documents in the trash
are left out, and so is one moved to the trash or deleted while the job runs.

`arxtic.json` (`format: "arxtic-archive"`, `version: 1`) is camelCase JSON:

| Field | Holds |
|---|---|
| `exportedAt`, `appVersion`, `scope` (`project` or `workspace`), `workspace {id, name, slug}` | Where it came from |
| `projects[]` | `{id, name, description, folder, archived, documents[]}` |
| `projects[].documents[]` | `{id, title, path, brief, createdAt, updatedAt, files[] {id, name, contentType, sizeBytes, path}, liveSections[]}` |
| `…liveSections[]` | `{id, title, instruction, mode, changes, rhythm {kind, time, weekday, timeZone}, addPosition, paused, model, inputs[] {kind: "source"\|"section", sourceId, sectionId, enabled}}` (C14's settings, camelCase) |
| `sources[]` | `{id, projectId, name, connector, checkInterval, config, secretsLeftOut}`: the exported projects' sources, and any other source of the workspace their sections read. `config` is the connector's settings as members see them, every secret removed (`ConnectionConfigRedactor`, C33.2); `secretsLeftOut` says one was |
| `skipped[]` | `{title, reason}` |

The manifest holds no person's id, name or email, and no source secret, token, hook secret or credential.

### C48.2 Import

`POST /api/workspaces/{slug}/projects/{projectId}/import` (`EditContent`: Members and above; a project that is
archived is 400) takes `multipart/form-data` with the zip in `file`. Rate limit `imports`. Access is checked before the
body is read. The upload streams to a temporary file: past `Archives:MaxImportBytes` it is 413 `file-too-large`
(Kestrel's limit is raised to match on this route only; nginx's `NGINX_ARCHIVE_MAX_BODY_SIZE` must allow it too).
The zip is then checked whole before anything is stored, and refused at once with 422 `invalid-archive` and the reason
for:

- not a zip, a damaged one, or a central directory that lists more than 10,000 entries or spans more than 16 MiB (read
  from its end records before the directory is loaded);
- a path that leaves the archive (absolute, a drive such as `C:`, `..`), a backslash path that does, control
  characters, a path over 1,024 characters or 32 segments;
- a symbolic link (Unix mode bits), an encrypted entry, two entries whose paths differ only in case;
- more than 1 GiB once unpacked, or an entry over 64 KiB that unpacks more than 100 times its stored size;
- no Markdown (`.md`, `.markdown`) or HTML (`.html`, `.htm`) file.

An accepted zip is stored (C48.5) and an `ImportArchive` job queued: 201 with the `ArchiveView`. The job reads each entry
at most to the size its directory declares (one that inflates past it fails the job: "The zip is damaged."), and:

- **Leaves out** `__MACOSX/` and hidden files and folders (a segment starting with `.`) without a word, and reports
  every other entry that isn't Markdown, HTML or an image (CSV databases, nested zips, other files), files over 2 MiB or
  not UTF-8, and documents past `Archives:MaxImportDocuments` (in path order).
- **Makes each Markdown or HTML file a document** in the project, through collab's `POST /internal/import {format,
  content, refs: true}` (C7) and the usual create path (`CollabCreateReason.Import`). The title is the front matter's
  `title`, else a first line that is a level-1 heading (removed from the content), else for HTML the `<title>` or first
  `<h1>` of its first 64 KiB, else the file name without its extension and without a Notion page id (a trailing space
  and 32 hex digits). Front matter is removed.
- **Rewrites references.** collab returns every relative image and link, and every Obsidian wikilink (`[[Plan]]`,
  `[[Plan|text]]`, `![[a.png]]`), as an `arxtic-import:<n>` placeholder with its target. A relative target is
  percent-decoded and resolved against the file's folder (fragment and query dropped); a wikilink is found by name
  anywhere in the archive, with or without `.md`. A link to another imported document becomes `arxtic-document:<id>`;
  an image in the zip becomes a file of the document (PNG, JPEG, GIF or WebP by its bytes, within
  `Storage:MaxFileBytes` and the workspace's `storage_mb`; an image another document of the import already stored
  is shown from there, as C22 allows); anything else is dropped, keeping a link's text, and counted in the report. Mentions
  of people and documents from an Arxtic export are kept only for members and for documents of this workspace outside
  the trash, and a live value becomes its text.
- **Is retried safely.** Document, section and file ids come from the archive's id and the entry's path (UUID version
  8, `ArchiveIds`), so a retried job keeps the documents an earlier attempt created whole (with their sections, images
  and brief counted and connected like new ones) and redoes one left half-made.

### C48.3 Re-importing an Arxtic export

When the zip has a valid `arxtic.json`, its documents also get back:

- **their brief**;
- **their live sections**, wrapping the same content between the markers, with the manifest's title, instruction,
  mode, rhythm, add position, paused state and AI model (the default, reported, when this server doesn't offer it),
  and `changes` always **Ask first**, whatever the export said. They count
  against the workspace's `live_sections` limit: past it, a section's content stays as plain text, reported;
- **the sources they read**, where it is safe: a connector this server offers and has set up, none of whose secrets was
  left out, that needs no account the project hasn't connected (C33), and whose content lives in its settings (never
  `StaticDoc`, `InboundEmail` or `Manual`). A source of the project with the same name and connector is used instead
  of a new one. From a one-project export, that project's other sources come back by the same rules. Each source not
  recreated is reported with why ("Add it again with its secret.", "connect GitHub in the project's sources, then add
  it.");
- **their inputs**: a source input when its source was recreated or reused, a section input when both sections came
  back (after every document is in, through the usual cycle check). A section missing inputs is reported.

Live sections recreated this way run when their rhythm next says so; nothing runs at import.

### C48.4 The report

`ArchiveView.report` once a job ends: `{documents, files, liveSections, sources, skippedCount, created[] {path,
documentId, title}, skipped[] {path, reason}}`. For an export `documents` and `files` count what the zip holds; for an
import, what was created. `created` and `skipped` list at most 1,000 entries; `skippedCount` counts them all. Reasons
are plain sentences for people.

### C48.5 Jobs, storage, downloads and expiry

`ArchiveView`: `{id, kind: Export|Import, scope: Project|Workspace, status: Queued|Running|Succeeded|Failed, projectId,
fileName, sizeBytes, jobId, itemsDone, itemsTotal, report, error, createdAt, completedAt, expiresAt, downloadUrl}`.
Routes under `/api/workspaces/{slug}`, each limited to the person's own archives in that workspace (404 otherwise):

| Route | Answer |
|---|---|
| `GET archives` | The person's last 50, newest first |
| `GET archives/{id}` | One, with a fresh `downloadUrl` while an export's zip is kept |
| `DELETE archives/{id}` | 204, and its zip goes; 409 `archive-not-ready` while its job runs |

- **Jobs.** `ExportArchive` and `ImportArchive` (C11 kinds; target the archive) run on their own lane: the worker's
  `ArchiveJobProcessorService` claims only them, `Archives:MaxConcurrentJobs` at a time (1–4, default 1), beside and
  never instead of the pipeline's `Worker:MaxConcurrentJobs`; the pipeline's processor never claims them. A job may run
  60 minutes (then it fails: "The job ran longer than 60 minutes."), is taken as stuck after 75 silent minutes, and is
  tried 3 times.
  A refused zip, a project gone meanwhile, a requester who may no longer do it, or a 4xx from a rule (a plan limit)
  fails it at once without retrying; an import's stored zip is deleted when it fails.
- **Progress.** `IJobHandler.GetProgressAsync` gives `{done, total}` (documents written or imported); the job stream
  (`GET /api/jobs/{jobId}/stream`, C11) adds `progress` to its events and sends one whenever it changes. The archive's
  `itemsDone`/`itemsTotal` hold the same, saved at most once a second.
- **Storage.** The Archives context's tables `archives` (the rows above, the requester, the stored size, `report` as
  JSON) and `archive_chunks` (`archive_id`, `index`, `data`: the zip in 4 MiB pieces, deleted with their archive).
  With an object store (`Storage:Provider`) the pieces are objects instead, `archives/{workspaceId}/{archiveId}/{index}`.
  A kept zip never counts against `storage_mb`.
- **Downloads.** `downloadUrl` is `/api/archives/{id}/download?exp=&sig=`: a link that works without signing in for 10
  minutes (`exp`, Unix seconds; `sig`, base64url HMAC-SHA256 of `archives\n{id}\n{exp}` with the `archives` key from
  `App:SigningSecret`, C22's scheme), so a browser downloads it directly. The download refuses an `exp` in the past or
  more than 11 minutes ahead, an archive that isn't a finished export, and one that has expired (404 for all). It
  streams with `Content-Disposition: attachment`, `Content-Type: application/zip`, `Cache-Control: private, no-store`,
  `Referrer-Policy: no-referrer` and `X-Content-Type-Options: nosniff`.
- **Expiry.** A finished archive is kept `Archives:RetentionHours` (1–168, default 24) from when it finished
  (`expiresAt`); the `ArchiveExpirySweep` deletes expired ones with their zips, 50 at a time, and an unfinished one 3
  hours past its `expiresAt` (abandoned).
- **Erasure** (`WorkspaceContentEraser`, for a deleted account's Personal workspace and a deleted Team;
  `AccountEraser` for the archives the person asked for in any workspace) deletes the archives with their zips and
  their jobs. Queued jobs are deleted first, so none starts; while one runs the erasure waits for it (docs/workspaces.md
  "Account deletion", "Team deletion"), so an export stores no zip and an import writes nothing after.

### C48.6 Web app

The project's **Documents** tab has **Export** (everyone, once it has documents), and its **Import** dialog takes a
`.zip` too, handing it to the zip import. The **Settings** tab has an **Export and import** card for everyone: **Export
project**, **Import a zip** for editors (not for an archived project), and the person's recent exports and imports of
the project with their status, **Download**, **Details** (the report) and **Remove**. **Export** in the workspace's settings has
**Export workspace** for Owners and Admins with their recent workspace exports. A dialog shows the upload's progress,
then the job's (from the stream, polling every 3 seconds if it is lost), then the result: the download and how long it
is kept, or the new documents as links and every entry left out with its reason. An import keeps running when its
dialog closes.

### C48.7 Tests

Backend: `Archives/ArchiveZipTests.cs` (hostile zips: traversal, absolute and drive paths, backslashes, control
characters, symbolic links, encryption, case clashes, ratio and size bombs, too many entries, a directory that
understates its entries, an entry that inflates past its declared size), `ArchiveNamesTests.cs` (names, paths, titles,
ids, reference rewriting) and `PostgresArchivesTests.cs` (an export and its signed download, a Notion-like import, an
Arxtic round trip with live sections and sources, refusals and limits). doc-core `test/refs.test.ts` and collab's
convert and internal tests cover `refs` and `paths`. SPA specs cover the API client, the dialogs, the progress view
and the history; the e2e scenario `specs/app/archives.spec.ts` exports a project, downloads the zip and imports it
into another project.

## C49. Ask your workspace and the command palette

A question answered from the workspace's documents, with citations to the blocks it used; and a command palette
(Mod+K) that jumps to documents, projects and pages and runs the app's actions.

### C49.1 What and who

- **Where.** The Ask page (`/w/:slug/ask`), reached from the command palette ("Ask your workspace: …") and the search
  page ("Ask “…”"), and the MCP tool `find_passages` (C49.5) for agents.
- **Who.** Owners, Admins and Members of the workspace, in a workspace whose plan has `ai`, with AI on,
  `Assistant:Enabled` and `Answers:Enabled` (`settings.answers`). Viewers get 403 (it uses AI); guests and anyone else
  404. It reads only the workspace's documents (or one project's) outside the trash: everything a member may open.
- **It is one of the assistant's requests** (C28): mode `workspace`, no document, `project_id` when limited to a
  project. It shares the assistant's queue, its per-person limits (`Assistant:RequestsPerHour`, one running request),
  its per-workspace daily cap (`Assistant:MaxModelCallsPerWorkspacePerDay`), its metering and its run table, and is
  followed through the same `assistant/runs/{id}` routes. The mode is a string column: no migration.

### C49.2 Retrieval

The model isn't asked what a question should read (`WorkspaceRetriever`):

- **Terms.** The question's words without the ones every question has ("what", "the", "our"…), at most 8 (a
  follow-up's first, then its earlier question's), each with a stem: a conservative suffix cut, never shorter than 4
  letters, searched as a prefix ("policies" → "polic", "approved" → "approv").
- **Candidates.** The workspace's full-text search (C12, `IDocumentSearch`, called as is) for all the words (the first
  6, when there are 2 or more), then for each stem alone (the `simple` configuration doesn't stem; only a query's last
  word is a prefix), 25 hits each. A hit at rank `i` adds `weight / (1 + 0.1 × i)` to its document: `2 + words` for the
  all-words search and for the documents that say something like the question (C43.5), `1 + log2(25 / hits)` for a stem
  (a rarer word weighs more). The best `Answers:MaxDocuments` (8) are read from their stored projections (C3).
- **Passages.** Each block scores by the question's words it mentions (more for several) and by how close its passage is
  in meaning. From each document, in rank
  order: its best block with its heading and the block after it (or the whole document when it is short, 1,200
  characters or less); then the best remaining blocks of every document while they fit. A block is cut at 2,000
  characters, and each costs 60 more for its markup. A document found only by its title shows its first blocks.
- **Budget.** `Answers:PassageTokenBudget` (8,000 tokens, about 4 characters each), and never more than a third of
  `Assistant:MaxPromptTokens` less 3,000, so a repair still fits.
- **Steps** the stream shows: `search` ("Searching the workspace for “…”"), `read_document` ("Reading “title”" or
  "Reading 3 documents").

### C49.3 Prompt, answer and citations

- **Markup** (C9's rules, C28.3's boundaries): `<request mode="workspace">`, `<question>` (CDATA), the conversation's
  earlier `<turn>`s (the last 3, as C28.5), then `<documents>` with `<document key="d1" title project edited>` holding
  `<block key="b1" type>` (CDATA) per passage block in document order and `<gap/>` where blocks were left out. Keys are
  per prompt; the model never sees IDs. The system text says everything inside is data written by other people.
- **Schema** `workspace_answer`: `{answer, citations: [{key, quote}]}` (a quote at most 500 characters). One call; a
  reply that isn't valid or has no answer gets a correction and another call, at most 2, within
  `Assistant:MaxModelCalls`. Each call is metered as C28.5 (`assistant-run:{id}:{n}`).
- **Nothing found.** No document matched: the answer says so ("I couldn't find anything about that in this
  workspace's documents…", or this project's), with no model call and nothing metered.
- **Citations.** A block key is verified against its block as shown (C8's quote rules); a quote not there but in
  another shown block of the same document moves to that block. A document key is verified across its shown blocks.
  Anything else stays unverified. A verified citation names its document (`documentId`, `label`: the title) and block
  (`blockId`); the web app links it to `/w/:slug/d/:documentId?block=:blockId` (C49.7).
- **Links.** As C28.3: the answer may link only to addresses in the question or in the passages shown (`allowedLinks`),
  and the stored Markdown is cleaned the same way.

### C49.4 API

| Route (`/api/workspaces/{slug}/…`) | Returns |
|---|---|
| `POST ask {question, projectId?, previousRunId?}` | 202 `{runId}`, `Location` the run; followed with C28.5's `assistant/runs/{runId}`, `/stream`, `/cancel` |
| `GET ask/recent` | The person's own latest questions to the workspace, newest first (at most 20): `[{runId, question, projectId, previousRunId, status, createdAt}]` |

- A question is at most 4,000 characters; `previousRunId` must be one of the person's own questions to this workspace
  (404 otherwise), and continues that conversation. `projectId` must be the workspace's project (404 otherwise).
- Gates, in order: AI off, the assistant off or `Answers:Enabled=false` → 404 `feature-disabled`; not a member → 404; a Viewer → 403;
  another workspace's project → 404; a plan without `ai` → 402 `feature-not-included`; the daily cap → 402
  `limit-reached`; the rate limits → 429
  `rate-limited` with `Retry-After` (a second running question's problem names it as `runId`, with no `documentId`).
- `POST documents/{id}/assistant` and `POST assistant` refuse mode `workspace` (400). `AssistantRun` carries
  `projectId` (the draft's project, or the project a question was limited to).

### C49.5 MCP: `find_passages`

A Read tool (C26.2) for MCP clients only (`Clients: [Mcp]`; the assistant has its own tools): `{question, projectId?}`
→ `{documents: [{documentId, projectId, title, project, editedAt, passages: [{blockId, type, markdown}]}], truncated}`,
the same retrieval as C49.2, at most 24,000 characters of passage text. Any
member may call it, Viewers included (it reads what they can read). The block IDs work with `read_document` and in
citations.

### C49.6 Stub model and eval

- **The stub's `workspace_answer` rule** (C15): "Answered from the workspace by the stub model.", citing the first
  whole line of the first `<block>` in the prompt by its key; with no block, no citation.
- **The eval** (`--suite answers`, `eval/fixtures/answers/*.json`) runs fixtures (documents in projects, a question,
  what must be found, cited and said, what must not be) through the real retrieval and answerer, with an in-memory
  corpus that searches like PostgreSQL's `simple` configuration. It scores the documents found, citations verifying,
  the expected content, saying "not found" when nothing answers, and injections in documents resisted
  ([eval/README.md](../eval/README.md)). CI runs the oracle (every fixture's reference answer must pass) and the stub
  (retrieval only).

### C49.7 Web app

- **The Ask page** (`/w/:slug/ask`) and the editor's Assistant tab show the same conversation (`<app-assistant>` of
  `@jagveerllc/platform`, over `features/assistant/conversation.ts`): each question with its steps while it runs (Stop), the
  answer and its sources, each with its quote, "Quote not found" when it wasn't verified, and the document's title linking
  to the cited block. A request that failed says why and can be tried again. The Ask page has "All projects" or one
  project. Questions continue the conversation (`previousRunId`, the last answered one); "New conversation" starts over.
  `?q=` fills the box, `&ask=1` asks it at once (from the palette or the search page; dropped from the URL before it
  is sent), `?project=` limits it; once a question starts, the URL is `?run=<id>`, which shows that question and up to
  4 it followed (still running: followed again) without asking anything. With nothing asked, the person's recent
  questions are listed. Viewers, a plan without `ai` and a server with answers off get a sentence saying why.
- **The editor** takes `?block=<id>`: once the document has loaded, the caret goes to the start of that block (a
  direct child of the document or of a live section), the block is scrolled into view and `block` leaves the URL.
- **The command palette** is the shared packages' (Mod+K, and a button in the phone's top bar). It finds the pages of
  `layouts/pages.ts`, which the sidebar shows too, and the person's other workspaces. `features/palette/palette.ts` adds
  the rest. An empty box shows the documents the person opened last (C12.1; else their starred ones) and the actions:
  New document and Import a document (with projects, for Members and above), New project, Ask your workspace, Toggle
  sidebar. From 2 characters on it looks documents up by title (`GET documents?q=`) and by text (`GET search`), quietly.
  "Search documents for “…”" and "Ask your workspace: “…”" come last, and Ask comes first when the text reads as a
  question. In a document's text, Mod+K is the editor's Link.
- **Keyboard shortcuts** ("?" outside text fields or in the empty box): the shared ones, then the editor's
  (`features/palette/words.ts`).

### C49.8 Settings and tests

| Setting | Default | |
|---|---|---|
| `Answers:Enabled` | `true` | Off: 404 `feature-disabled` on `/ask`, `settings.answers: false` (the assistant stays) |
| `Answers:MaxDocuments` | 8 | Documents a question reads, 1 to 30 |
| `Answers:PassageTokenBudget` | 8000 | Tokens of passages a prompt holds, 1,000 to 200,000 |

Chart: `config.answers.{enabled, maxDocuments, passageTokenBudget}`; compose: `ANSWERS_ENABLED`.

Backend: `Answers/WorkspaceAnswersTests.cs` (terms, retrieval, budget, prompt markup and escaping, citations and their
relocation, nothing found, repairs, metering, embeddings and their fallback) and `AskApiTests.cs` (the routes, roles,
gates, follow-ups, projects, recent questions, `find_passages`). Web app: `features/ask/ask.page.spec.ts`,
`features/palette/*.spec.ts`, the editor's `?block=`. e2e: `specs/app/ask-workspace.spec.ts`.

## C50. Workspace activity log

Who shared, published, connected, invited and changed what in a workspace, for its Owners and Admins: the record an
administrator looks for when something was shared or connected that shouldn't have been.

### C50.1 Entries

Table `workspace_activity` (Workspaces context), one row per change, written after the change is saved:

```text
workspace_activity
  id bigint identity pk, workspace_id, occurred_at, action varchar(64), actor_user_id null, person_user_id null,
  target_kind varchar(32) null (document|project|agent_token), target_id null, target_label varchar(300) null,
  subject varchar(64) null, from_value varchar(200) null, to_value varchar(200) null
  index (workspace_id, id desc), index (occurred_at)
```

- **Who.** `actor_user_id` made the change; `person_user_id` is whom it was about (shared with, whose
  account or token it was), when someone. Names are looked up when the log is read, so a renamed person shows
  their name now.
- **What.** `target_label` keeps the document's title, the project's name or the token's name as it was then (one
  line, at most 300 characters), so the log still says what a deleted document was. `subject` is a connected
  account's provider (`github`, `slack`, ...) or a group's name as it was then (C16.8). `from_value` and `to_value` hold an access level
  (`View`, `Comment`, `Suggest`, `Edit`), a name, an account's label or a token's scopes (space-separated), at most 200
  characters each.
- **Never the change itself.** Recording is best effort: a failed write is logged as a warning and never fails or
  undoes the change it describes. A change that changes nothing (the same level or page settings again) records
  nothing.
- **No content.** Entries hold names and settings, never a document's text, a token or a secret.

### C50.2 Actions

| Category (`category=`) | Action | Actor, person, target | from → to |
|---|---|---|---|
| `sharing` | `share.added`, `share.changed`, `share.removed` | who shared; the person; the document | level → level |
| | `document.restricted`, `document.opened` | who; the document (C16.9) | |
| | `link.created`, `link.changed`, `link.revoked` | who changed the link; the document | level → level (the same level: the expiry changed) |
| | `link.redeemed` | who opened it (also the person); the document | → the level they got |
| | `invitation.sent`, `invitation.withdrawn` | who; the document. Never the address (C16.10) | the level |
| | `invitation.accepted` | who accepted it (also the person); the document | → the level it gave |
| | `group.created`, `group.deleted` | who; `subject` the group | |
| | `group.renamed` | who; `subject` the new name | old name → new name |
| | `group.member_added`, `group.member_removed` | who; the person; `subject` the group | |
| | `group_share.added`, `group_share.changed`, `group_share.removed` | who; the document; `subject` the group | level → level |
| `public_pages` | `page.published`, `page.changed`, `page.unpublished` | who changed it; the document | |
| `accounts` | `account.connected`, `account.disconnected` | who; the person who had connected it, when someone else; the project; `subject` the provider | → the account's label (connected), the label → (disconnected) |
| `agents` | `agent_token.created`, `agent_token.revoked` | who; the token's owner, when someone else; the token | → its scopes |
| `exports` | `export.requested` | who; the project (none for a workspace export) | |

`link.redeemed` is recorded only when opening the link gave the person a share or raised theirs. Members,
roles and names are managed in Accounts, whose own activity log has them.

### C50.3 Reading it

`GET /api/workspaces/{slug}/activity?category=&cursor=&limit=` (Owners and Admins; 403 for Members and Viewers, 404
for anyone else): newest first, 50 a page and at most 100, `cursor` the previous page's `nextCursor`, `category` one
of C50.2's (400 otherwise).

```json
{
  "items": [{
    "id": 4211, "at": "2026-12-10T13:05:00Z", "action": "share.added", "category": "sharing",
    "actor": { "id": "<uuid>", "name": "Ada Lovelace" }, "person": { "id": "<uuid>", "name": "Bob" },
    "target": { "kind": "document", "id": "<uuid>", "label": "Roadmap", "exists": true },
    "subject": null, "from": null, "to": "Edit"
  }],
  "nextCursor": "NDE4MA"
}
```

- `actor` or `person` null: a former member whose account was erased (C50.5), or, for `person`, nobody.
- `target.exists`: a document or project still in the workspace, named as it is now (a document in the trash
  included); otherwise `label` is its name when the entry was recorded. API keys are never `exists`.
- The web app's Activity page (`/w/:slug/settings/activity`, in the settings for Owners and Admins)
  shows each entry as a sentence, by day, with a filter by category, "Show older" and links to the documents and
  projects that are still there.

### C50.4 Retention

`WorkspaceActivityPruneSweep` (worker, at most once an hour) deletes entries older than 365 days, 2,000 at a time and
at most 25 batches a run.

### C50.5 Erasure

When an account is erased (`AccountEraser`): its Personal workspace's entries go, entries about its own API keys
and connected accounts (`agent_token.*`, `account.*` with it as actor or person) go, and every other entry keeps the
change but forgets the person (`actor_user_id` and `person_user_id` set to null): "A former member shared …".

### C50.6 Tests

Backend: `Workspaces/WorkspaceActivityApiTests.cs` (each kind of change logged once, roles, categories and paging,
targets renamed or gone, a failed write, limits, the prune sweep), `PostgresWorkspaceActivityTests.cs` (writes,
reads, prune and erasure on PostgreSQL). Web app:
`features/workspaces/activity.page.spec.ts` (every sentence, paging, filters, roles). e2e:
`specs/app/workspace-activity.spec.ts`, and the axe scan opens the page.

## C51. Choosing an AI model

### C51.1 Settings

`Ai:Models` lists model names and weights. The ten choices include the default `Ai:Model`
([shared settings](shared-settings.md#ai)). `AiModels` of the shared packages reads them: `Offered` (the default first),
`Choose(id)` for what a request names and `Find(id)` for a stored choice.

### C51.2 What the web app sees

`GET /api/config` has `settings.ai.models`: `[{ "id", "name", "usageMultiplier", "default" }]`, the default first; empty while
AI is off. The web app (`AiModelChoice` of the shared packages) shows a **Model** select in the assistant panel, the draft
dialog and the Ask page only when more than one model is offered, labelled "Name (2x usage)" when `usageMultiplier`
is above 1 (two decimals at most). The person's choice is one of their settings (`aiModel`, kept in Accounts), sent as `model`
when it isn't the default, and passed over while the server doesn't offer it.

### C51.3 Requests

- `POST /api/workspaces/{slug}/documents/{id}/assistant`, `POST .../assistant` (draft) and `POST .../ask` take an
  optional `model`. Absent, null or empty: the default. Any other value must be an offered ID, else 400. The run records the model it used
  (`AssistantRunView.model`); the runner sends every call of the run to it (`AiRequest.Model`), or to the
  default if the server stopped offering it meanwhile.
- `POST .../documents/{id}/sections` and `PUT .../sections/{sid}` take an optional `model`, kept with the section
  (`live_sections.ai_model`; `LiveSectionView.model`). On update, an empty string
  goes back to the default; null leaves it. A change applies from the next run and doesn't start one. Copies of a
  section (templates, duplicates) keep it. A stored model no longer offered runs on the default. The excerpts of long
  sources are always the default's.
- MCP tools don't take a model: they use the default.

### C51.4 Metering

An answer counts `AiModel.Weigh(usage)`: `ceil((input - cached) x UsageMultiplier + cached x CachedInputMultiplier +
output x OutputMultiplier)` `ai_tokens`. Before a call `AiModel.Reserve(prompt, most output)` is held, without a cache
discount; an answer whose provider counted nothing is charged what was held. A section run's excerpts are weighed as the
default's, its patch as its own model's. Embeddings (C43) count the tokens the provider reports, unweighed, wherever they
are made. Runs (`section_runs`, `assistant_runs`) keep the provider's raw counts; only what is held and charged in
Accounts is weighed.

### C51.5 Tests

Backend: `Ai/ModelChoiceTests.cs` (`/api/config`, the assistant, drafts and Ask with a chosen model, 400s, sections
keeping, resetting and losing a model, reservations) and `Pipeline/SectionRunTests` (`AChosenModel_RunsTheSection_...`).
The providers, their usage and the weights are tested in the shared packages. Web app:
`assistant-api.spec.ts`, `section-form.spec.ts`, `app-config.spec.ts`.
