// HTTP routes. The public listener (Collab:Port, 8080, beside the /collab WebSockets) serves only /health/live
// and /health/ready, and answers everything else, /internal* included, with 404 before any secret check. The
// internal API (CONTRACTS C7) has its own listener (Collab:InternalPort, 8081), which only the API and the worker
// reach; every call needs `Authorization: Bearer <Collab:InternalSecret>`, and errors are RFC 9457 problems.
import type { IncomingMessage, ServerResponse } from 'node:http';
import type { Node as PMNode } from '@tiptap/pm/model';
import type { EditorState, Transaction } from '@tiptap/pm/state';
import type { JSONContent } from '@tiptap/core';
import {
  addCommentMark,
  applyBlockPatch,
  buildProjection,
  changedHeadings,
  docHash,
  listCommentThreads,
  listSuggestions,
  MAX_COMMENT_BLOCKS,
  MAX_COMMENT_UNITS,
  MAX_VALUE_LENGTH,
  newId,
  normalizeText,
  rangeExtent,
  removeCommentMarks,
  resolvedBlocks,
  resolveSuggestion,
  resolveTextPoint,
  sectionDeletion,
  setValues,
  textOfRange,
  undoResolve,
  type EmbedContent,
  type ExportPaths,
  type ImportRef,
  type PatchEdit,
  type RenderView,
  type ResolvedBlock,
  type TextPoint,
} from '@arxtic/doc-core';
import { contentHash, schema } from './content.js';
import { DOCX_CONTENT_TYPE, type ExportImage } from './convert/docx-export.js';
import { ConversionError } from './convert/pool.js';
import type { CreatedState, ExportFormat, ImportFormat, TaskName } from './convert/tasks.js';
import type { AppliedChangeRecord, Snapshot, VersionRecord, VersionRef } from './db.js';
import { HttpError, hasBearerSecret, invalid, readJson, sendJson, sendProblem, sendText } from './http.js';
import { exportImages, importDocx } from './internal-docx.js';
import { errorFields } from './log.js';
import { isUuidAnyCase } from './names.js';
import { storedRefs, type AppliedChange, type CollabService, type HttpHandler } from './service.js';

/** Largest request body (a document created from JSON can be several times its Markdown). */
const MAX_BODY_BYTES = 32 * 1024 * 1024;
/** Import is capped at 2 MiB (C7; the API applies the same cap). */
export const MAX_IMPORT_BYTES = 2 * 1024 * 1024;
/** Markdown for a new document (the API allows 1,000,000 characters). */
const MAX_MARKDOWN_BYTES = 4 * 1024 * 1024;
/** Patch limits, as C8 bounds a section run's output. */
export const MAX_EDITS = 40;
export const MAX_EDIT_MARKDOWN_BYTES = 64 * 1024;
export const MAX_PATCH_BODY_BYTES = 512 * 1024;
/** A patch with more Markdown than this is read in the conversion pool first (checkPatchMarkdown). */
const CHECKED_PATCH_LENGTH = 4096;
/** Markdown for a new live section. */
const MAX_SECTION_MARKDOWN_BYTES = 1024 * 1024;
const MAX_NAME_LENGTH = 200;
/** Changed places a report names. */
const MAX_PLACES = 5;
const READY_TIMEOUT_MS = 3000;
/** Users one disconnect may name (C16.7: the API closes the whole document past this). */
export const MAX_DISCONNECT_USERS = 1000;
/** Suggestions one patch may supersede by ID (C25.1). */
const MAX_SUPERSEDE_IDS = 1000;
/** A comment's quote (C19.3): the text of at most MAX_COMMENT_UNITS units, mentions as their labels. */
const MAX_QUOTE_BYTES = 256 * 1024;
/** `blockText` in an `anchor-moved` answer (C19.3). */
const BLOCK_TEXT_CHARS = 2000;
const EDIT_OPS = new Set(['replace', 'insert_after', 'insert_before', 'delete']);
/** `fileUrl` for HTML export: a relative or http(s) URL template holding `{id}`. */
const FILE_URL = /^(\/|https?:\/\/)[^\s"'<>\\]*\{id\}[^\s"'<>\\]*$/;
/** Embedded sections one export may be given content for (C42.3). */
export const MAX_EXPORT_EMBEDS = 1000;

type Json = Record<string, unknown>;

/** A change route's 503: the change is applied and live, but storing it (or its versions) failed for now. */
const notStoredYet = () =>
  new HttpError(503, 'unavailable', 'The change is applied but not stored yet. Retry the same request: it returns the result once it is stored.');

const alreadyApplied = () => new HttpError(409, 'already-applied', 'This suggestion was already applied.');

// ---- validation ---------------------------------------------------------------------------------------------

function object(body: unknown): Json {
  if (typeof body !== 'object' || body === null || Array.isArray(body)) throw invalid('The request body must be a JSON object.');
  return body as Json;
}

function uuid(value: unknown, field: string): string {
  if (!isUuidAnyCase(value)) throw invalid(`${field} must be a UUID.`);
  return value.toLowerCase();
}

function optionalString(value: unknown, field: string, maxBytes: number): string | undefined {
  if (value === undefined || value === null) return undefined;
  if (typeof value !== 'string') throw invalid(`${field} must be a string.`);
  if (Buffer.byteLength(value, 'utf8') > maxBytes) throw new HttpError(413, 'invalid-request', `${field} is larger than ${maxBytes} bytes.`);
  return value;
}

function blockIds(value: unknown, field: string): string[] {
  if (!Array.isArray(value) || value.length === 0 || value.length > 10_000) throw invalid(`${field} must be a non-empty array of block IDs.`);
  for (const b of value) if (typeof b !== 'string' || !b || b.length > 200) throw invalid(`${field} must hold block IDs.`);
  return value as string[];
}

/** A share of a section's text, 0 to 1 (`maxDeletionShare`). */
function share(value: unknown, field: string): number {
  if (typeof value !== 'number' || !Number.isFinite(value) || value < 0 || value > 1) throw invalid(`${field} must be a number from 0 to 1.`);
  return value;
}

function edits(value: unknown): PatchEdit[] {
  if (!Array.isArray(value)) throw invalid('edits must be an array.');
  if (value.length > MAX_EDITS) throw new HttpError(413, 'invalid-request', `A patch has at most ${MAX_EDITS} edits.`);
  return value.map((raw, i) => {
    const e = object(raw);
    const op = e['op'];
    if (typeof op !== 'string' || !EDIT_OPS.has(op)) throw invalid(`Edit ${i}: op must be replace, insert_after, insert_before or delete.`);
    const block = e['block'];
    if (typeof block !== 'string' || !block || block.length > 200) throw invalid(`Edit ${i}: block must be a block ID.`);
    const markdown = optionalString(e['markdown'], `Edit ${i}: markdown`, MAX_EDIT_MARKDOWN_BYTES);
    if (op !== 'delete' && markdown === undefined) throw invalid(`Edit ${i}: ${op} needs markdown.`);
    const baseHash = optionalString(e['baseHash'], `Edit ${i}: baseHash`, 200);
    if ((op === 'replace' || op === 'delete') && !baseHash) throw invalid(`Edit ${i}: ${op} needs the block's baseHash.`);
    return { op: op as PatchEdit['op'], block, ...(markdown !== undefined ? { markdown } : {}), ...(baseHash ? { baseHash } : {}) };
  });
}

// ---- conversions ----------------------------------------------------------------------------------------------

/**
 * Runs a conversion in the pool, mapping its failures to problems: too large (the structural cap, or a worker out
 * of memory) is 413 `too-large-to-convert`; other content failures and the time limit are 422.
 */
export async function convert<T>(svc: CollabService, task: TaskName, args: unknown[]): Promise<T> {
  try {
    return await svc.pool.run<T>(task, args);
  } catch (e) {
    throw conversionProblem(e);
  }
}

/** A conversion's failure as a problem (see convert); anything else as it is. */
function conversionProblem(e: unknown): unknown {
  if (!(e instanceof ConversionError)) return e;
  if (e.kind === 'busy' || e.kind === 'closed') return new HttpError(503, 'unavailable', e.message);
  if (e.kind === 'memory' || e.workerErrorName === 'TooLargeToConvertError') return new HttpError(413, 'too-large-to-convert', e.message.slice(0, 300));
  const detail = e.kind === 'timeout' ? e.message : `The content could not be converted: ${e.message}`;
  return new HttpError(422, 'invalid-request', detail.slice(0, 300));
}

const EMPTY_DOC: JSONContent = { type: 'doc', content: [{ type: 'paragraph', attrs: { id: null } }] };

function nodeFromJson(json: JSONContent): PMNode {
  try {
    const node = schema.nodeFromJSON(json);
    node.check();
    return node;
  } catch (e) {
    throw new HttpError(422, 'invalid-request', `The content doesn't fit the document schema: ${(e as Error).message}`.slice(0, 300));
  }
}

/** Steps of `b` (made on the result of `a`) appended to `a`. */
function chain(a: Transaction, b: Transaction): Transaction {
  for (const step of b.steps) a.step(step);
  return a;
}

/** The BeforeAi/AfterAi pair of a change's stored versions, when it has one. */
function versionPair(refs: VersionRef[] | null): { versions?: { before: VersionRef; after: VersionRef } } {
  const [before, after] = refs ?? [];
  return before && after ? { versions: { before, after } } : {};
}

/**
 * Before redoing a change, settles one that is applied but not stored (C7 "Idempotent changes"): if the
 * remembered result, or a queued version `pending` matches, belongs to it, the document is stored now; still
 * failing is 503 again. Returns the remembered result (null if there's none), once everything is stored.
 */
async function settle(
  svc: CollabService,
  id: string,
  key: string,
  pending: (v: VersionRecord) => boolean,
  change?: { changeId: string; kind: AppliedChangeRecord['kind'] },
): Promise<AppliedChange | null> {
  const cached = svc.appliedResult(id, key) ?? null;
  const queued = svc.hasPendingVersion(id, pending) || (change ? svc.hasPendingApplied(id, change.changeId, change.kind) : false);
  if (queued || (cached && (!svc.isStored(id) || !storedRefs(cached.queued)))) {
    if (!(await svc.flush(id))) throw notStoredYet();
  }
  return cached;
}

/** A remembered result, answered again with the current projection. */
async function replayed(svc: CollabService, id: string, key: string, change: AppliedChange): Promise<Record<string, unknown>> {
  svc.log.info('answered a retried change with its result', { documentId: id, key });
  return { ...change.result, ...versionPair(storedRefs(change.queued)), projection: await svc.projection(id) };
}

// ---- routes ---------------------------------------------------------------------------------------------------

async function createDocument(svc: CollabService, req: IncomingMessage, res: ServerResponse): Promise<void> {
  const body = object(await readJson(req, MAX_BODY_BYTES));
  const id = uuid(body['documentId'], 'documentId');
  const reason = body['reason'] ?? 'Created';
  if (reason !== 'Created' && reason !== 'Import') throw invalid('reason must be Created or Import.');
  const content = body['content'];
  let source: { markdown: string } | { json: unknown } | null = null;
  if (content !== undefined && content !== null) {
    const c = object(content);
    const markdown = optionalString(c['markdown'], 'content.markdown', MAX_MARKDOWN_BYTES);
    const hasJson = c['json'] !== undefined && c['json'] !== null;
    if ((markdown !== undefined) === hasJson) throw invalid('content must be {markdown} or {json}.');
    source = markdown !== undefined ? { markdown } : { json: c['json'] };
  }

  const result = await svc.locks.run(id, async () => {
    // A create retried after a 503: done when its state and version 1 are stored (C7 "Durable").
    await settle(svc, id, 'create', (v) => v.reason === 'Created' || v.reason === 'Import', { changeId: id, kind: 'Create' });
    const row = await svc.db.getDocument(id);
    if (!row) throw new HttpError(404, 'not-found', 'The documents row must exist before its content is created.');
    if (row.hasState) {
      if ((await svc.db.hasAppliedChange(id, id, 'Create')) || (await svc.db.hasCreationVersion(id))) {
        svc.log.info('answered a retried create with the stored document', { documentId: id });
        return { body: `{"projection":${await svc.projectionJson(id)}}` };
      }
      throw new HttpError(409, 'conflict', 'The document already has content.');
    }
    // Nobody can have it loaded (a document without content takes no connection and no other change): built whole
    // off the event loop, and stored in one SQL transaction.
    if (!svc.loaded(id)) {
      const input = source && 'markdown' in source ? { imported: await convert<string>(svc, 'importText', ['md', source.markdown]) } : source;
      const created = await convert<CreatedState>(svc, 'createState', [input]);
      const version = await svc.storeCreated(id, created, reason);
      svc.log.info('created a document', { documentId: id, reason, version: version.number, blocks: created.blocks });
      return { body: `{"projection":${created.projection}}` };
    }
    const json = !source
      ? EMPTY_DOC
      : 'markdown' in source
        ? await convert<JSONContent>(svc, 'importContent', ['md', source.markdown])
        : await convert<JSONContent>(svc, 'repairJson', [source.json]);
    const node = nodeFromJson(json);
    const outcome = await svc.transact(
      id,
      {
        captureAfter: true,
        versions: (o) => [{ reason, snapshot: o.after!, editors: [] }],
        applied: () => [{ changeId: id, kind: 'Create', mode: null }],
      },
      (state) => {
        if (svc.loaded(id)?.getXmlFragment('default').length) throw new HttpError(409, 'conflict', 'The document already has content.');
        return { tr: state.tr.replaceWith(0, state.doc.content.size, node.content), value: null };
      },
    );
    if (!outcome.stored) throw notStoredYet();
    svc.log.info('created a document', { documentId: id, reason, version: outcome.queued[0]?.ref?.number });
    return { body: JSON.stringify({ projection: buildProjection(outcome.doc) }) };
  });
  sendRawJson(res, 201, 'body' in result ? result.body : JSON.stringify(result));
}

/** A JSON body already serialized (a large projection comes from a worker as text). */
function sendRawJson(res: ServerResponse, status: number, body: string): void {
  res.writeHead(status, { 'Content-Type': 'application/json; charset=utf-8', 'Content-Length': Buffer.byteLength(body), 'Cache-Control': 'no-store' });
  res.end(body);
}

async function getProjection(svc: CollabService, id: string, res: ServerResponse): Promise<void> {
  const projection = await svc.projectionJson(id);
  if (projection === null) throw new HttpError(404, 'not-found', 'The document does not exist or has no content.');
  sendRawJson(res, 200, `{"projection":${projection}}`);
}

/**
 * Rejects pending suggestions in the section before a run's patch (C25.1): exactly those of `ids` (`supersedeIds`),
 * only within the section's blocks; an ID that isn't in the section is ignored.
 */
function supersede(
  state: EditorState,
  sectionId: string,
  suggestionId: string,
  ids: ReadonlySet<string>,
): { tr: Transaction; state: EditorState; superseded: string[] } {
  let section: PMNode | null = null;
  state.doc.forEach((n) => {
    if (!section && n.type.name === 'liveSection' && n.attrs['sectionId'] === sectionId) section = n;
  });
  const tr = state.tr;
  if (!section) return { tr, state, superseded: [] };
  const own = new Set<unknown>([(section as PMNode).attrs['id']]);
  (section as PMNode).forEach((c) => own.add(c.attrs['id']));
  const targets = listSuggestions(state.doc)
    .filter((s) => s.id !== suggestionId && ids.has(s.id))
    .map((s) => ({ id: s.id, blocks: s.blocks.filter((b) => own.has(b)) }))
    .filter((s) => s.blocks.length > 0);
  let current = state;
  for (const s of targets) {
    const r = resolveSuggestion(current, s.id, 'reject', s.blocks);
    chain(tr, r.tr);
    current = current.apply(r.tr);
  }
  return { tr, state: current, superseded: targets.map((s) => s.id) };
}

/** `supersedeIds`: suggestion UUIDs (C25.1). */
function supersedeIds(value: unknown): Set<string> {
  if (!Array.isArray(value)) throw invalid('supersedeIds must be an array of suggestion IDs.');
  if (value.length > MAX_SUPERSEDE_IDS) throw new HttpError(413, 'invalid-request', `supersedeIds holds at most ${MAX_SUPERSEDE_IDS} IDs.`);
  return new Set(value.map((v, i) => uuid(v, `supersedeIds[${i}]`)));
}

/**
 * The backstop for C8's LargeDeletion (C7): a direct patch is measured on the document itself, the section's accepted
 * view before and after it in the same transaction (placeholder paragraphs left out, as the API's validator counts).
 * Removing more than `maxDeletionShare` of the words a reader saw is 409 `conflict`, reason `large-deletion`, with
 * nothing applied; the API sends the same suggestion again in suggest mode. Otherwise returns the count, which a
 * direct patch answers as `deletion` (C25.3: the API adds it to the section's ledger).
 */
function measureDeletion(
  svc: CollabService,
  id: string,
  sectionId: string | null,
  suggestionId: string,
  before: PMNode,
  after: PMNode,
  maxDeletionShare: number,
): { removedWords: number; totalWords: number } {
  const { removed, total } = sectionDeletion(before, after, sectionId);
  if (total === 0 || removed / total <= maxDeletionShare) return { removedWords: removed, totalWords: total };
  const deletedShare = Math.round((removed / total) * 1000) / 1000;
  svc.log.info('refused a direct patch that removes too much of its section', { documentId: id, sectionId, suggestionId, removed, total, maxDeletionShare });
  throw new HttpError(
    409,
    'conflict',
    `The patch would remove ${removed} of the section's ${total} words, more than ${maxDeletionShare} of them; nothing was applied. Send it as a suggestion.`,
    { reason: 'large-deletion', deletedShare, maxDeletionShare },
  );
}

async function patch(svc: CollabService, id: string, req: IncomingMessage, res: ServerResponse): Promise<void> {
  const body = object(await readJson(req, MAX_PATCH_BODY_BYTES));
  // null: document scope (C3), the top-level blocks outside live sections, for the assistant and agents.
  const sectionId = body['sectionId'] === null ? null : uuid(body['sectionId'], 'sectionId');
  const suggestionId = uuid(body['suggestionId'], 'suggestionId');
  const mode = body['mode'];
  if (mode !== 'suggest' && mode !== 'direct') throw invalid('mode must be suggest or direct.');
  // The older `supersede: true` is gone (C7): a section run names what it supersedes.
  if (body['supersede'] !== undefined) throw invalid('supersede is no longer accepted: send supersedeIds.');
  const byIds = body['supersedeIds'] === undefined || body['supersedeIds'] === null ? null : supersedeIds(body['supersedeIds']);
  if (sectionId === null && byIds) throw invalid('Only a section run supersedes: supersedeIds needs a sectionId.');
  const patchEdits = edits(body['edits']);
  const direct = mode === 'direct';
  // A direct patch carries the API's LiveSections:AutoDeleteThreshold: past it, nothing is applied (C7, C8).
  const maxDeletionShare =
    body['maxDeletionShare'] === undefined || body['maxDeletionShare'] === null ? undefined : share(body['maxDeletionShare'], 'maxDeletionShare');
  if (direct && maxDeletionShare === undefined) throw invalid('A direct patch needs maxDeletionShare.');
  const markdown = patchEdits.flatMap((e) => e.markdown ?? []);
  if (markdown.join('').length > CHECKED_PATCH_LENGTH) await convert<void>(svc, 'checkPatchMarkdown', [markdown]);
  const key = `patch:${suggestionId}`;

  const result = await svc.locks.run(id, async () => {
    const cached = await settle(svc, id, key, (v) => v.reason === 'AfterAi' && v.suggestionId === suggestionId, {
      changeId: suggestionId,
      kind: 'Patch',
    });
    if (cached) return replayed(svc, id, key, cached);
    await svc.requireDocument(id, { forChange: true });
    // Already applied, decided from storage (C7 "Durable"): every applied patch has its applied-change row, which
    // outlives the suggestion (people may have accepted or rejected it since). The AfterAi version (direct) and
    // the suggestion's marks (suggest, checked in the transform) are quicker signs of the same.
    if (await svc.db.hasAppliedChange(id, suggestionId, 'Patch')) throw alreadyApplied();
    if (direct && (await svc.db.hasVersionForSuggestion(id, suggestionId, 'AfterAi'))) throw alreadyApplied();
    let registered = false;
    let written = false;
    let changed = false;
    const outcome = await svc.transact(
      id,
      {
        captureBefore: direct,
        captureAfter: direct,
        versions: (o) => {
          const applied = (o.value as { applied: number[] }).applied;
          if (!direct || !applied.length || !o.before || !o.after) return [];
          return [
            { reason: 'BeforeAi', snapshot: o.before, editors: svc.policy.takeEditors(id), suggestionId },
            { reason: 'AfterAi', snapshot: o.after, editors: [], suggestionId },
          ];
        },
        applied: () => {
          changed = true;
          return [{ changeId: suggestionId, kind: 'Patch', mode }];
        },
      },
      (state) => {
        if (listSuggestions(state.doc).some((s) => s.id === suggestionId)) throw alreadyApplied();
        // Its marks are the AI's: clients may write them back while it is pending (C20.3: an undo, a reconciliation).
        // Registered with the document loaded and before the change is visible, so no client update can race it. A
        // direct patch leaves no marks, so its ID is never pending.
        svc.registerId(id, 'Patch', suggestionId, undefined, !direct);
        registered = true;
        const cleared = byIds && sectionId ? supersede(state, sectionId, suggestionId, byIds) : { tr: state.tr, state, superseded: [] };
        const r = applyBlockPatch(cleared.state, { sectionId, suggestionId, mode, edits: patchEdits });
        // A patch that applies nothing replaces nothing: the older suggestions stay for people to review.
        written = r.applied.length > 0;
        const tr = written ? chain(cleared.tr, r.tr) : state.tr;
        const superseded = written ? cleared.superseded : [];
        const deletion = direct ? measureDeletion(svc, id, sectionId, suggestionId, state.doc, tr.doc, maxDeletionShare!) : undefined;
        // Applied (a refused large deletion threw above): what it superseded is resolved.
        svc.resolveIds(id, superseded);
        return {
          tr,
          value: { applied: r.applied, conflicts: r.conflicts, editBlocks: r.editBlocks, superseded, ...(deletion ? { deletion } : {}) },
        };
      },
    ).finally(() => {
      // Refused, or nothing applied: no mark of it is in the document, so no client may write its ID.
      if (registered && !(written && changed)) svc.resolveIds(id, [suggestionId]);
    });
    if (outcome.changed) svc.rememberApplied(id, key, { result: outcome.value, queued: outcome.queued });
    svc.log.info('applied a patch', {
      documentId: id,
      sectionId,
      suggestionId,
      mode,
      applied: outcome.value.applied.length,
      conflicts: outcome.value.conflicts.length,
      superseded: outcome.value.superseded.length,
      stored: outcome.stored,
    });
    if (!outcome.stored) throw notStoredYet();
    return { ...outcome.value, projection: buildProjection(outcome.doc), ...versionPair(storedRefs(outcome.queued)) };
  });
  sendJson(res, 200, result);
}

async function resolve(svc: CollabService, id: string, suggestionId: string, req: IncomingMessage, res: ServerResponse): Promise<void> {
  const body = object(await readJson(req, MAX_BODY_BYTES));
  const action = body['action'];
  if (action !== 'accept' && action !== 'reject') throw invalid('action must be accept or reject.');
  // Always some blocks (C7): a suggestion is resolved where it was recorded, never wherever its ID appears.
  const blocks = blockIds(body['blocks'], 'blocks');
  const userId = uuid(body['userId'], 'userId');
  const accept = action === 'accept';
  const key = `resolve:${suggestionId}:${action}:${blocks.join(',')}`;

  // A person's suggestion collab resolved all of: only its author may write its ID now (C20.3), after a reload too.
  const resolvedPerson: AppliedChangeRecord = { changeId: suggestionId, kind: 'PersonSuggestionResolved', mode: null };

  const result = await svc.locks.run(id, async () => {
    const cached = await settle(svc, id, key, (v) => accept && v.reason === 'AfterAi' && v.suggestionId === suggestionId, resolvedPerson);
    if (cached) return replayed(svc, id, key, cached);
    await svc.requireDocument(id, { forChange: true });
    let person = false;
    let undo: ResolvedBlock[] = [];
    const outcome = await svc.transact(
      id,
      {
        context: { userId },
        editedBy: userId,
        captureBefore: accept,
        captureAfter: accept,
        versions: (o) =>
          accept && o.before && o.after
            ? [
                { reason: 'BeforeAi', snapshot: o.before, editors: svc.policy.takeEditors(id), suggestionId },
                { reason: 'AfterAi', snapshot: o.after, editors: [userId], suggestionId },
              ]
            : [],
        // Stored with the state that resolves it.
        applied: () => (person ? [resolvedPerson] : []),
      },
      (state) => {
        const r = resolveSuggestion(state, suggestionId, action, blocks);
        // Nothing of it is left in the document: resolved, so clients may no longer write its ID (C20.3).
        if (!r.remainingBlocks.length) {
          svc.resolveIds(id, [suggestionId]);
          person = svc.isPersonSuggestion(id, suggestionId);
        }
        undo = resolvedBlocks(state.doc, r.tr.doc, r.resolvedBlocks);
        return { tr: r.tr, value: { remainingBlocks: r.remainingBlocks, resolvedBlocks: r.resolvedBlocks } };
      },
    );
    if (outcome.changed) {
      svc.rememberApplied(id, key, { result: outcome.value, queued: outcome.queued });
      svc.undo.remember({ documentId: id, suggestionId, userId, blocks: undo });
    }
    svc.log.info('resolved a suggestion', { documentId: id, suggestionId, action, changed: outcome.changed, blocks: blocks.length, stored: outcome.stored });
    if (!outcome.stored) throw notStoredYet();
    // Nothing of it was left to change (people deleted its text, or this is a retry): recorded on its own.
    if (person && !outcome.changed) await svc.db.recordAppliedChange(id, resolvedPerson);
    if (!outcome.changed && accept) {
      // Nothing left to accept: a retry of an accept that is stored answers with its versions (C7 "Durable").
      const pair = await svc.db.latestAiPair(id, suggestionId);
      if (pair) return { ...outcome.value, projection: buildProjection(outcome.doc), versions: pair };
    }
    return { ...outcome.value, projection: buildProjection(outcome.doc), ...versionPair(storedRefs(outcome.queued)) };
  });
  sendJson(res, 200, result);
}

/**
 * C7: takes back what this person last accepted or rejected in these blocks, so the suggestion waits again there. 409
 * `conflict` with `reason: "too-late"` when that is forgotten or the text changed since. A retry finds the blocks back
 * already and changes nothing.
 */
async function undoResolved(svc: CollabService, id: string, suggestionId: string, req: IncomingMessage, res: ServerResponse): Promise<void> {
  const body = object(await readJson(req, MAX_BODY_BYTES));
  const ids = blockIds(body['blocks'], 'blocks');
  const userId = uuid(body['userId'], 'userId');

  const result = await svc.locks.run(id, async () => {
    await svc.requireDocument(id, { forChange: true });
    const blocks = svc.undo.recall(id, suggestionId, userId, ids);
    if (!blocks.length) throw tooLate();
    const outcome = await svc.transact(id, { context: { userId }, editedBy: userId }, (state) => {
      const tr = undoResolve(state, blocks);
      if (!tr) throw tooLate();
      svc.reopenId(id, suggestionId);
      return { tr, value: null };
    });
    // Another accept or reject of it is a new one, not a retry of what was taken back.
    svc.forgetApplied(id, `resolve:${suggestionId}:`);
    svc.log.info('took back an accept or reject', { documentId: id, suggestionId, blocks: ids.length, changed: outcome.changed, stored: outcome.stored });
    if (!outcome.stored) throw notStoredYet();
    await svc.db.forgetAppliedChange(id, suggestionId, 'PersonSuggestionResolved');
    return { reopenedBlocks: blocks.map((block) => block.id), projection: buildProjection(outcome.doc) };
  });
  sendJson(res, 200, result);
}

const tooLate = () =>
  new HttpError(409, 'conflict', "This can't be undone any more: the text changed since, or too much time has passed.", { reason: 'too-late' });

/**
 * C20.3: registers a person's suggestion, so its author's client may write its marks. 204, and again for the same
 * user (idempotent); 409 `conflict` when the ID is another user's suggestion, or already a patch's or a thread's.
 */
async function registerSuggestion(svc: CollabService, id: string, req: IncomingMessage, res: ServerResponse): Promise<void> {
  const body = object(await readJson(req, MAX_BODY_BYTES));
  const suggestionId = uuid(body['suggestionId'], 'suggestionId');
  const userId = uuid(body['userId'], 'userId');
  await svc.requireDocument(id, { forChange: true });
  const { owner, kind } = await svc.db.registerPersonSuggestion(id, suggestionId, userId);
  if (kind !== 'PersonSuggestion' || owner !== userId) {
    throw new HttpError(409, 'conflict', 'This ID is already registered for something else.', { reason: 'already-registered' });
  }
  svc.registerId(id, 'PersonSuggestion', suggestionId, userId);
  svc.log.info('registered a person\'s suggestion', { documentId: id, suggestionId, userId });
  sendJson(res, 204);
}

/** A C19.2 point: `{block, offset}`, `offset` a whole number of inline units. */
function textPoint(value: unknown, field: string): TextPoint {
  const p = object(value);
  const block = p['block'];
  const offset = p['offset'];
  if (typeof block !== 'string' || !block || block.length > 200) throw invalid(`${field}.block must be a block ID.`);
  if (typeof offset !== 'number' || !Number.isSafeInteger(offset) || offset < 0) throw invalid(`${field}.offset must be a whole number of 0 or more.`);
  return { block, offset };
}

/** The text of a patchable block (a direct child of the document or of a live section), for `anchor-moved`. */
function blockTextOf(doc: PMNode, blockId: string): string | undefined {
  let found: string | undefined;
  doc.forEach((node, pos) => {
    if (found !== undefined) return;
    const visit = (n: PMNode, at: number) => {
      if (found === undefined && n.attrs['id'] === blockId) found = textOfRange(doc, at + 1, at + n.nodeSize - 1).slice(0, BLOCK_TEXT_CHARS);
    };
    if (node.type.name === 'liveSection') node.forEach((child, offset) => visit(child, pos + 1 + offset));
    else visit(node, pos);
  });
  return found;
}

const anchorMoved = (detail: string, blockText?: string) =>
  new HttpError(409, 'conflict', detail, { reason: 'anchor-moved', ...(blockText !== undefined ? { blockText } : {}) });

/**
 * C19.3: anchors a comment thread (`add`: its `comment` marks over the range, if the text there is still `quote`) or
 * removes its marks (`remove`, idempotent). An add is a server change, stored at once with the thread's
 * `document_applied_changes` row, which is its registration (C20.3); re-adding a registered thread whose marks are
 * there changes nothing, so a retry after a 503 is safe.
 */
async function comments(svc: CollabService, id: string, req: IncomingMessage, res: ServerResponse): Promise<void> {
  const body = object(await readJson(req, MAX_BODY_BYTES));
  const action = body['action'];
  if (action !== 'add' && action !== 'remove') throw invalid('action must be add or remove.');
  const threadId = uuid(body['threadId'], 'threadId');
  if (action === 'remove') return removeComment(svc, id, threadId, res);
  const start = textPoint(body['start'], 'start');
  const end = textPoint(body['end'], 'end');
  const quote = body['quote'];
  if (typeof quote !== 'string') throw invalid('quote must be a string.');
  if (Buffer.byteLength(quote, 'utf8') > MAX_QUOTE_BYTES) throw new HttpError(413, 'invalid-request', `quote is larger than ${MAX_QUOTE_BYTES} bytes.`);
  const key = `comment:${threadId}`;

  const result = await svc.locks.run(id, async () => {
    const cached = await settle(svc, id, key, () => false, { changeId: threadId, kind: 'CommentThread' });
    if (cached) return replayed(svc, id, key, cached);
    await svc.requireDocument(id, { forChange: true });
    if (svc.sizes.overCap(id)) throw new HttpError(409, 'conflict', 'The document is over its size limits, so only restoring a version can change it.');
    const registered = await svc.db.hasAppliedChange(id, threadId, 'CommentThread');
    const outcome = await svc.transact(id, { applied: () => [{ changeId: threadId, kind: 'CommentThread', mode: null }] }, (state) => {
      const doc = state.doc;
      // As for a patch: registered before its marks are visible (C20.3). A refused add leaves an ID only collab and the
      // API know registered in memory, which is harmless.
      svc.registerId(id, 'CommentThread', threadId);
      // A retry of an add that is stored: the thread's marks are there.
      if (registered && listCommentThreads(doc).some((t) => t.threadId === threadId)) return { value: null };
      const oneBlock = start.block === end.block ? start.block : null;
      const from = resolveTextPoint(doc, start, 'start');
      const to = resolveTextPoint(doc, end, 'end');
      if (from === null || to === null) {
        throw anchorMoved('A block of the range is gone, or the text is shorter than the range.', oneBlock ? blockTextOf(doc, oneBlock) : undefined);
      }
      if (from >= to) throw invalid('end must come after start.');
      const extent = rangeExtent(doc, from, to);
      if (extent.blocks > MAX_COMMENT_BLOCKS || extent.units > MAX_COMMENT_UNITS) {
        throw new HttpError(413, 'invalid-request', `A comment covers at most ${MAX_COMMENT_BLOCKS} blocks and ${MAX_COMMENT_UNITS} characters.`);
      }
      if (normalizeText(textOfRange(doc, from, to)) !== normalizeText(quote)) {
        throw anchorMoved('The text at the range is no longer the quote.', oneBlock ? blockTextOf(doc, oneBlock) : undefined);
      }
      const tr = addCommentMark(state, threadId, from, to);
      if (!tr.docChanged && !listCommentThreads(doc).some((t) => t.threadId === threadId)) {
        throw new HttpError(422, 'invalid-request', 'The range holds no text a comment can mark.');
      }
      return { tr, value: null };
    });
    const thread = listCommentThreads(outcome.doc).find((t) => t.threadId === threadId);
    if (!thread) throw new HttpError(500, 'internal', 'The thread has no marks after it was added.');
    // Marks a client wrote before the thread was registered (nothing to change): registered now.
    if (!outcome.changed && !registered) await svc.db.recordAppliedChange(id, { changeId: threadId, kind: 'CommentThread', mode: null });
    const value = { blocks: thread.blocks, quote: thread.quote };
    if (outcome.changed) svc.rememberApplied(id, key, { result: value, queued: outcome.queued });
    svc.log.info('anchored a comment thread', { documentId: id, threadId, blocks: thread.blocks.length, changed: outcome.changed, stored: outcome.stored });
    if (!outcome.stored) throw notStoredYet();
    return { ...value, projection: buildProjection(outcome.doc) };
  });
  sendJson(res, 200, result);
}

async function removeComment(svc: CollabService, id: string, threadId: string, res: ServerResponse): Promise<void> {
  const projection = await svc.locks.run(id, async () => {
    await svc.requireDocument(id, { forChange: true });
    const outcome = await svc.transact(id, {}, (state) => ({ tr: removeCommentMarks(state, threadId), value: null }));
    svc.log.info('removed a comment thread\'s marks', { documentId: id, threadId, changed: outcome.changed, stored: outcome.stored });
    // Retrying it after a 503 changes nothing more.
    if (!outcome.stored) throw notStoredYet();
    return buildProjection(outcome.doc);
  });
  sendJson(res, 200, { projection });
}

async function addLiveSection(svc: CollabService, id: string, req: IncomingMessage, res: ServerResponse): Promise<void> {
  const body = object(await readJson(req, MAX_BODY_BYTES));
  const sectionId = uuid(body['sectionId'], 'sectionId');
  const wrap = body['wrapBlocks'] === undefined || body['wrapBlocks'] === null ? undefined : blockIds(body['wrapBlocks'], 'wrapBlocks');
  const afterRaw = body['afterBlock'];
  if (afterRaw !== undefined && afterRaw !== null && (typeof afterRaw !== 'string' || !afterRaw)) throw invalid('afterBlock must be a block ID.');
  const afterBlock = typeof afterRaw === 'string' ? afterRaw : undefined;
  const markdown = optionalString(body['markdown'], 'markdown', MAX_SECTION_MARKDOWN_BYTES);
  if (wrap && (afterBlock !== undefined || markdown !== undefined)) throw invalid('Give wrapBlocks, or afterBlock and markdown, not both.');
  const blocks = markdown !== undefined ? await convert<JSONContent[]>(svc, 'parseBlocks', [markdown]) : [];

  const projection = await svc.locks.run(id, async () => {
    await svc.requireDocument(id, { forChange: true });
    const outcome = await svc.transact(id, {}, (state) => {
      const doc = state.doc;
      const type = schema.nodes['liveSection']!;
      let exists = false;
      doc.forEach((n) => (exists ||= n.type === type && n.attrs['sectionId'] === sectionId));
      if (exists) throw new HttpError(409, 'conflict', 'The document already has a live section with this ID.');

      if (wrap) {
        const top = new Map<string, { index: number; pos: number; node: PMNode }>();
        doc.forEach((node, pos, index) => {
          const bid = node.attrs['id'];
          if (node.type !== type && typeof bid === 'string') top.set(bid, { index, pos, node });
        });
        const found = wrap.map((b) => {
          const hit = top.get(b);
          if (!hit) throw new HttpError(409, 'conflict', `Block ${b} is not a top-level block outside a live section.`);
          // C42.1: a live section can't hold an embedded section.
          if (hit.node.type.name === 'sectionEmbed') throw new HttpError(409, 'conflict', `Block ${b} is an embedded section, which a live section can't hold.`);
          return hit;
        });
        found.sort((a, b) => a.index - b.index);
        if (found.some((f, i) => i > 0 && f.index !== found[i - 1]!.index + 1)) throw invalid('The blocks to wrap must be adjacent, each once.');
        const from = found[0]!.pos;
        const last = found[found.length - 1]!;
        const to = last.pos + last.node.nodeSize;
        const section = type.createChecked({ sectionId, id: newId() }, doc.slice(from, to).content);
        return { tr: state.tr.replaceWith(from, to, section), value: null };
      }

      let pos = doc.content.size;
      if (afterBlock !== undefined) {
        let at: number | null = null;
        doc.forEach((node, offset) => {
          if (at !== null) return;
          if (node.attrs['id'] === afterBlock) at = offset + node.nodeSize;
          else if (node.type === type) node.forEach((child) => {
            if (child.attrs['id'] === afterBlock) at = offset + node.nodeSize;
          });
        });
        if (at === null) throw new HttpError(409, 'conflict', `Block ${afterBlock} does not exist.`);
        pos = at;
      }
      let children: PMNode[];
      try {
        children = blocks.length ? blocks.map((b) => schema.nodeFromJSON(b)) : [schema.nodes['paragraph']!.create()];
      } catch (e) {
        throw new HttpError(422, 'invalid-request', `The Markdown doesn't fit a live section: ${(e as Error).message}`.slice(0, 300));
      }
      const section = type.createChecked({ sectionId, id: newId() }, children);
      return { tr: state.tr.insert(pos, section), value: null };
    });
    svc.log.info('added a live section', { documentId: id, sectionId, wrapped: wrap?.length ?? 0, stored: outcome.stored });
    // Retrying it after a 503 is a 409 (the section exists), which the caller can read as success.
    if (!outcome.stored) throw notStoredYet();
    return buildProjection(outcome.doc);
  });
  sendJson(res, 200, { projection });
}

/** C7: unwraps a live section, keeping its content as plain blocks (for the API's DELETE sections/{sid}). */
async function removeLiveSection(svc: CollabService, id: string, sectionId: string, res: ServerResponse): Promise<void> {
  const projection = await svc.locks.run(id, async () => {
    await svc.requireDocument(id, { forChange: true });
    const outcome = await svc.transact(id, {}, (state) => {
      let found: { pos: number; node: PMNode } | null = null;
      state.doc.forEach((node, pos) => {
        if (!found && node.type.name === 'liveSection' && node.attrs['sectionId'] === sectionId) found = { pos, node };
      });
      if (!found) throw new HttpError(404, 'not-found', 'The document has no live section with this ID.');
      const { pos, node } = found as { pos: number; node: PMNode };
      return { tr: state.tr.replaceWith(pos, pos + node.nodeSize, node.content), value: null };
    });
    svc.log.info('removed a live section', { documentId: id, sectionId, stored: outcome.stored });
    // Retrying it after a 503 is a 404 (it's gone), which the caller reads as done.
    if (!outcome.stored) throw notStoredYet();
    return buildProjection(outcome.doc);
  });
  sendJson(res, 200, { projection });
}

/** C42.8: writes what live values say now into a document that shows them. People edited nothing, so no version is made. */
async function updateValues(svc: CollabService, id: string, req: IncomingMessage, res: ServerResponse): Promise<void> {
  const body = object(await readJson(req, MAX_BODY_BYTES));
  const values: Record<string, string> = {};
  for (const [sectionId, text] of Object.entries(object(body['values']))) {
    if (typeof text !== 'string' || !text.trim() || text.length > MAX_VALUE_LENGTH) throw invalid(`A value is a text of 1 to ${MAX_VALUE_LENGTH} characters.`);
    values[uuid(sectionId, 'values')] = text;
  }
  const changed = await svc.locks.run(id, async () => {
    await svc.requireDocument(id, { forChange: true });
    const outcome = await svc.transact(id, {}, (state) => {
      const { tr } = state;
      return { value: setValues(tr, values), tr };
    });
    if (outcome.changed && !outcome.stored) throw notStoredYet();
    return outcome.value;
  });
  if (changed) svc.log.info('updated live values', { documentId: id, changed });
  sendJson(res, 200, { changed });
}

/** Records the document as it is: as a version somebody names, or as a report (C12.4), which nobody in particular makes. */
async function nameVersion(svc: CollabService, id: string, req: IncomingMessage, res: ServerResponse): Promise<void> {
  const body = object(await readJson(req, MAX_BODY_BYTES));
  const reason = body['reason'];
  if (reason !== 'Named' && reason !== 'Report') throw invalid('reason must be Named or Report.');
  const name = typeof body['name'] === 'string' ? body['name'].trim() : '';
  if (!name || name.length > MAX_NAME_LENGTH) throw invalid(`name must be 1 to ${MAX_NAME_LENGTH} characters.`);
  const people = reason === 'Named' ? [uuid(body['userId'], 'userId')] : [];

  const recorded = await svc.locks.run(id, async () => {
    await svc.requireDocument(id, { forChange: false });
    if (svc.sizes.loadedOver(id)) throw new HttpError(409, 'conflict', 'The document is over its size limits, so only restoring a version can change it.');
    const current = await svc.currentSnapshot(id);
    if (!current) throw new HttpError(404, 'not-found', 'The document has no content.');
    const summary = reason === 'Report' ? reportSummary(await svc.db.latestReport(id), current.snapshot.content) : null;
    const editors = svc.policy.takeEditors(id);
    let version: VersionRef | undefined;
    try {
      [version] = await svc.recordVersions(id, [{ reason, snapshot: current.snapshot, editors: [...editors, ...people], name, summary }]);
    } catch (e) {
      svc.returnEditors(id, editors, e);
      throw e;
    }
    svc.log.info('recorded a version', { documentId: id, reason, number: version!.number });
    return version!;
  });
  sendJson(res, 201, recorded);
}

/** In one line, where a document changed since its last report; null for its first. */
function reportSummary(last: unknown | null, now: unknown): string | null {
  if (!last) return null;
  const places = changedHeadings(last as JSONContent, now as JSONContent).map((heading) => (heading.length > 80 ? `${heading.slice(0, 79)}…` : heading || 'the beginning'));
  if (places.length === 0) return 'Nothing changed since the last report.';
  const more = places.length - MAX_PLACES;
  return `Changed since the last report: ${places.slice(0, MAX_PLACES).join(', ')}${more > 0 ? ` and ${more} more` : ''}.`;
}

async function restore(svc: CollabService, id: string, req: IncomingMessage, res: ServerResponse): Promise<void> {
  const body = object(await readJson(req, MAX_BODY_BYTES));
  const versionId = uuid(body['versionId'], 'versionId');
  const userId = uuid(body['userId'], 'userId');

  const result = await svc.locks.run(id, async () => {
    await svc.requireDocument(id, { forChange: true });
    const content = await svc.db.getVersionContent(id, versionId);
    if (content === null) throw new HttpError(404, 'not-found', 'The version does not exist.');
    const node = nodeFromJson(await convert<JSONContent>(svc, 'repairJson', [content]));
    // A retry of a restore that was applied but not stored yet (503), or the same restore twice: answered with the
    // Restore version it has, instead of recording another.
    if (svc.hasPendingVersion(id, (v) => v.reason === 'Restore') && !(await svc.flush(id))) throw notStoredYet();
    const latest = await svc.db.latestVersion(id);
    if (latest?.reason === 'Restore' && contentHash(latest.content) === docHash(node) && (await svc.currentSnapshot(id))?.hash === docHash(node)) {
      svc.log.info('answered a repeated restore with its version', { documentId: id, versionId, number: latest.number });
      return { version: { id: latest.id, number: latest.number }, projection: await svc.projection(id) };
    }
    // What no version holds yet gets one first, so restoring never loses it from history. The content decides, not who
    // edited: that is only in memory, and gone after a crash.
    const latestHash = latest ? contentHash(latest.content) : null;
    const pending = svc.policy.takeEditors(id);
    const versions = (o: { before?: Snapshot; after?: Snapshot }): VersionRecord[] => [
      ...(o.before && contentHash(o.before.content) !== latestHash ? [{ reason: 'Auto' as const, snapshot: o.before, editors: pending }] : []),
      { reason: 'Restore', snapshot: o.after!, editors: [userId] },
    ];
    // Once the versions are queued with the change, they hold the editors, and are stored however often it takes.
    let queued = false;
    try {
      const outcome = await svc.transact(
        id,
        {
          context: { userId },
          editedBy: userId,
          captureBefore: true,
          captureAfter: true,
          versions: (o) => {
            queued = true;
            return versions(o);
          },
          replacesContent: true,
        },
        (state) => ({ tr: state.tr.replaceWith(0, state.doc.content.size, node.content), value: null }),
      );
      if (!outcome.stored) throw notStoredYet();
      // Restoring the current content changes nothing; its Restore version is recorded on its own.
      const refs = storedRefs(outcome.queued)?.length
        ? storedRefs(outcome.queued)!
        : await svc.recordVersions(id, versions({ before: outcome.before, after: (await svc.currentSnapshot(id))?.snapshot }));
      const version = refs[refs.length - 1]!;
      svc.log.info('restored a version', { documentId: id, versionId, number: version.number });
      return { version, projection: buildProjection(outcome.doc) };
    } catch (e) {
      if (!queued) svc.returnEditors(id, pending, e);
      throw e;
    }
  });
  sendJson(res, 200, result);
}

function fileUrlOf(value: unknown): string | null {
  if (value === undefined || value === null) return null;
  if (typeof value !== 'string' || !FILE_URL.test(value)) throw invalid('fileUrl must be a relative or http(s) URL holding {id}.');
  return value;
}

/**
 * C42.3's `embeds`: section IDs (any case, lower-cased) to `{content: [blocks]}` or `{unavailable: true}`, at most
 * MAX_EXPORT_EMBEDS. Other fields of an entry (a render's `renderHash`, a reason) are ignored; one that is both, or
 * neither, is refused. Only the shape is checked here; the conversion checks each block strictly (a live section, an
 * embed or anything else a section can't hold is refused, 422), so substituted content never holds another embed.
 */
function embedsOf(value: unknown): Record<string, EmbedContent> {
  if (value === undefined || value === null) return {};
  if (typeof value !== 'object' || Array.isArray(value)) throw invalid('embeds must be an object of section IDs.');
  const entries = Object.entries(value as Json);
  if (entries.length > MAX_EXPORT_EMBEDS) throw new HttpError(413, 'invalid-request', `An export carries at most ${MAX_EXPORT_EMBEDS} embeds.`);
  const out: Record<string, EmbedContent> = {};
  for (const [key, entry] of entries) {
    if (!isUuidAnyCase(key)) throw invalid('embeds must be keyed by section ID.');
    const sectionId = key.toLowerCase();
    if (Object.prototype.hasOwnProperty.call(out, sectionId)) throw invalid(`embeds holds section ${sectionId} twice.`);
    const fields = typeof entry === 'object' && entry !== null && !Array.isArray(entry) ? (entry as Json) : null;
    const content = fields && Array.isArray(fields['content']) ? (fields['content'] as JSONContent[]) : null;
    const unavailable = fields?.['unavailable'] === true;
    if (content && !unavailable) out[sectionId] = { content };
    else if (unavailable && fields?.['content'] === undefined) out[sectionId] = { unavailable: true };
    else throw invalid(`embeds.${sectionId} must be {content: [blocks]} or {unavailable: true}.`);
  }
  return out;
}

/** C7's GET export: Markdown or HTML, with every embedded section as the placeholder (C42.3: the API POSTs when it has embeds). */
async function exportDocument(svc: CollabService, id: string, url: URL, res: ServerResponse): Promise<void> {
  const format = url.searchParams.get('format') ?? 'md';
  if (format === 'docx') throw invalid('A DOCX export is a POST, with the images (C24.2).');
  if (format !== 'md' && format !== 'html') throw invalid('format must be md or html.');
  await exportAs(svc, id, format, { fileUrl: fileUrlOf(url.searchParams.get('fileUrl')), embeds: {} }, res);
}

/**
 * C42.3's POST export, for every format: `{format, images?, fileUrl?, embeds?}`. `images` is read for docx and
 * `fileUrl` for html; each is ignored for the other formats. Each embedded section becomes the blocks `embeds` gives
 * for it (images inside it use the same `images` or `fileUrl`), or the placeholder paragraph; a missing key counts as
 * unavailable.
 */
async function exportPosted(svc: CollabService, id: string, req: IncomingMessage, res: ServerResponse): Promise<void> {
  const body = object(await readJson(req, MAX_BODY_BYTES));
  const format = body['format'];
  if (format !== 'md' && format !== 'html' && format !== 'docx') throw invalid('format must be md, html or docx.');
  const embeds = embedsOf(body['embeds']);
  if (format === 'docx') return exportAs(svc, id, format, { images: exportImages(body['images']), embeds }, res);
  if (format === 'md') return exportAs(svc, id, format, { embeds, paths: exportPathsOf(body['paths']) }, res);
  return exportAs(svc, id, format, { fileUrl: fileUrlOf(body['fileUrl']), embeds }, res);
}

/** The most entries in each of `paths.files` and `paths.documents` (C48), and the longest path. */
export const MAX_EXPORT_PATHS = 10_000;
export const MAX_EXPORT_PATH_LENGTH = 1024;

/**
 * C48's `paths` (Markdown only): `{files?: {<fileId>: path}, documents?: {<documentId>: path}}`, the relative,
 * URL-encoded paths an archive export writes instead of `arxtic-file:` and `arxtic-document:` references. IDs are UUIDs
 * (lower-cased); a path is a non-empty string without control characters, spaces or a scheme.
 */
function exportPathsOf(value: unknown): ExportPaths | undefined {
  if (value === undefined || value === null) return undefined;
  if (typeof value !== 'object' || Array.isArray(value)) throw invalid('paths must be an object.');
  const fields = value as Json;
  const map = (name: 'files' | 'documents'): Record<string, string> | undefined => {
    const raw = fields[name];
    if (raw === undefined || raw === null) return undefined;
    if (typeof raw !== 'object' || Array.isArray(raw)) throw invalid(`paths.${name} must be an object of IDs.`);
    const entries = Object.entries(raw as Json);
    if (entries.length > MAX_EXPORT_PATHS) throw new HttpError(413, 'invalid-request', `paths.${name} holds at most ${MAX_EXPORT_PATHS} entries.`);
    const out: Record<string, string> = {};
    for (const [key, path] of entries) {
      if (!isUuidAnyCase(key)) throw invalid(`paths.${name} must be keyed by ID.`);
      if (typeof path !== 'string' || !EXPORT_PATH.test(path) || path.length > MAX_EXPORT_PATH_LENGTH) {
        throw invalid(`paths.${name}.${key} must be a relative, URL-encoded path.`);
      }
      out[key.toLowerCase()] = path;
    }
    return out;
  };
  return { files: map('files'), documents: map('documents') };
}

/** A relative, URL-encoded path: no scheme, no whitespace or control characters, not a `//host`. */
const EXPORT_PATH = /^(?![A-Za-z][A-Za-z0-9+.-]*:)(?!\/\/)[^\s\p{Cc}]+$/u;

async function exportAs(
  svc: CollabService,
  id: string,
  format: 'md' | 'html' | 'docx',
  opts: { fileUrl?: string | null; images?: Record<string, ExportImage>; embeds: Record<string, EmbedContent>; paths?: ExportPaths },
  res: ServerResponse,
): Promise<void> {
  const row = await svc.db.getDocument(id);
  if (!row) throw new HttpError(404, 'not-found', 'The document does not exist.');
  const state = await svc.state(id);
  if (!state) throw new HttpError(404, 'not-found', 'The document has no content.');
  const embedded = Object.keys(opts.embeds).length;
  if (format === 'docx') {
    const file = await convert<Uint8Array>(svc, 'exportDocx', [state, { title: row.title, images: opts.images ?? {}, embeds: opts.embeds }]);
    svc.log.debug('exported a document', { documentId: id, format, embeds: embedded, bytes: file.byteLength });
    res.writeHead(200, {
      'Content-Type': DOCX_CONTENT_TYPE,
      'Content-Length': file.byteLength,
      'Cache-Control': 'no-store',
      'X-Content-Type-Options': 'nosniff',
    });
    res.end(file);
    return;
  }
  const text = await convert<string>(svc, 'exportState', [
    state,
    format as ExportFormat,
    { title: row.title, fileUrl: opts.fileUrl ?? null, embeds: opts.embeds, paths: opts.paths },
  ]);
  svc.log.debug('exported a document', { documentId: id, format, embeds: embedded, bytes: Buffer.byteLength(text, 'utf8') });
  sendText(res, 200, format === 'html' ? 'text/html; charset=utf-8' : 'text/markdown; charset=utf-8', text);
}

const RENDER_VIEWS: ReadonlySet<string> = new Set(['reader', 'public']);

/**
 * C21 and C42.2: `{render: {content, renderHash, stateHash}}`. `view=public` is the public page's content (publicView: the reader
 * view with mentions as `@label` text, `arxtic-*` links as their text, only C2 links); `view=reader` what View access
 * sees (readerView). With `section=<sectionId>`, the content is that live section's children in the view, and the
 * hash covers just them: what an embed of the section shows; 404 `section-not-found` when the view has no attached
 * node for it. A document in the trash renders too; the API decides who sees it.
 */
async function render(svc: CollabService, id: string, url: URL, res: ServerResponse): Promise<void> {
  const view = url.searchParams.get('view') ?? '';
  if (!RENDER_VIEWS.has(view)) throw invalid('view must be reader or public.');
  const rawSection = url.searchParams.get('section');
  const sectionId = rawSection === null ? null : uuid(rawSection, 'section');
  await svc.requireDocument(id, { forChange: false });
  let rendered;
  try {
    rendered = await svc.render(id, view as RenderView, sectionId);
  } catch (e) {
    throw conversionProblem(e);
  }
  if (!rendered) throw new HttpError(404, 'section-not-found', 'The document has no live section with this ID.');
  svc.log.debug('rendered a view', { documentId: id, view, sectionId, renderHash: rendered.renderHash, cached: rendered.cached, bytes: rendered.body.length });
  sendRawJson(res, 200, rendered.body);
}

async function importContent(svc: CollabService, req: IncomingMessage, res: ServerResponse): Promise<void> {
  const body = object(await readJson(req, MAX_BODY_BYTES));
  const format = body['format'];
  if (format === 'docx') return importDocx(svc, body, res);
  if (format !== 'md' && format !== 'html') throw invalid('format must be md or html.');
  const content = body['content'];
  if (typeof content !== 'string') throw invalid('content must be a string.');
  if (Buffer.byteLength(content, 'utf8') > MAX_IMPORT_BYTES) {
    throw new HttpError(413, 'invalid-request', `An import is at most ${MAX_IMPORT_BYTES / (1024 * 1024)} MiB.`);
  }
  if (body['refs'] === true) {
    // An archive import (C48): relative images and links come back as placeholders, listed with their targets.
    const result = await convert<{ json: JSONContent; refs: ImportRef[] }>(svc, 'importContentWithRefs', [format as ImportFormat, content]);
    sendJson(res, 200, result);
    return;
  }
  if (body['refs'] !== undefined && body['refs'] !== false && body['refs'] !== null) throw invalid('refs must be true or false.');
  const json = await convert<JSONContent>(svc, 'importContent', [format as ImportFormat, content]);
  sendJson(res, 200, { json });
}

/** `issuedBefore`: when the change was made, in milliseconds since the epoch on the API's clock (C7); optional. */
function issuedBefore(value: unknown): number | undefined {
  if (value === undefined || value === null) return undefined;
  if (typeof value !== 'number' || !Number.isSafeInteger(value) || value <= 0) throw invalid('issuedBefore must be milliseconds since the epoch.');
  return value;
}

/** `userIds`: the users a link let in (C16.7), at most MAX_DISCONNECT_USERS. */
function userIdList(value: unknown): string[] {
  if (!Array.isArray(value) || value.length === 0) throw invalid('userIds must be a non-empty array of user IDs.');
  if (value.length > MAX_DISCONNECT_USERS) throw new HttpError(413, 'invalid-request', `userIds holds at most ${MAX_DISCONNECT_USERS} users.`);
  return [...new Set(value.map((u, i) => uuid(u, `userIds[${i}]`)))];
}

/**
 * C7 disconnect: refuses the tokens issued before `issuedBefore` of one user (`userId`), several (`userIds`), or
 * everyone, and closes their connections to the full document and to its reader document.
 */
async function disconnect(svc: CollabService, id: string, req: IncomingMessage, res: ServerResponse): Promise<void> {
  const body = object(await readJson(req, MAX_BODY_BYTES));
  const userId = body['userId'] === undefined || body['userId'] === null ? undefined : uuid(body['userId'], 'userId');
  const userIds = body['userIds'] === undefined || body['userIds'] === null ? undefined : userIdList(body['userIds']);
  if (userId && userIds) throw invalid('Give userId or userIds, not both.');
  const before = issuedBefore(body['issuedBefore']);
  const closed = userIds ? svc.disconnectDocumentUsers(id, userIds, before) : svc.disconnectDocument(id, userId, before);
  svc.log.info('closed connections', { documentId: id, userId, users: userIds?.length, issuedBefore: before, closed });
  sendJson(res, 204);
}

async function disconnectWorkspace(svc: CollabService, workspaceId: string, req: IncomingMessage, res: ServerResponse): Promise<void> {
  const body = object(await readJson(req, MAX_BODY_BYTES));
  const userId = uuid(body['userId'], 'userId');
  const before = issuedBefore(body['issuedBefore']);
  const closed = svc.disconnectWorkspaceUser(workspaceId, userId, before);
  svc.log.info('closed a user\'s connections in a workspace', { workspaceId, userId, issuedBefore: before, closed });
  sendJson(res, 204);
}

async function deleteDocument(svc: CollabService, id: string, res: ServerResponse): Promise<void> {
  await svc.locks.run(id, () => svc.unloadDocument(id));
  svc.log.info('unloaded a deleted document', { documentId: id });
  sendJson(res, 204);
}

// ---- dispatch -------------------------------------------------------------------------------------------------

const DOCUMENT_ROUTE = /^\/internal\/documents\/([^/]+)(\/.*)?$/;
const WORKSPACE_ROUTE = /^\/internal\/workspaces\/([^/]+)\/disconnect$/;

function methodNotAllowed(allow: string): HttpError {
  return new HttpError(405, 'invalid-request', `Use ${allow}.`, { allow });
}

async function routeInternal(svc: CollabService, req: IncomingMessage, res: ServerResponse, url: URL): Promise<void> {
  const method = req.method ?? 'GET';
  const path = url.pathname;
  const expect = (allowed: string) => {
    if (method !== allowed) throw methodNotAllowed(allowed);
  };

  if (path === '/internal/documents') {
    expect('POST');
    return createDocument(svc, req, res);
  }
  if (path === '/internal/import') {
    expect('POST');
    return importContent(svc, req, res);
  }
  const w = WORKSPACE_ROUTE.exec(path);
  if (w) {
    expect('POST');
    if (!isUuidAnyCase(w[1])) throw new HttpError(404, 'not-found', 'Workspace IDs are UUIDs.');
    return disconnectWorkspace(svc, w[1].toLowerCase(), req, res);
  }
  const m = DOCUMENT_ROUTE.exec(path);
  if (!m) throw new HttpError(404, 'not-found', 'No such route.');
  if (!isUuidAnyCase(m[1])) throw new HttpError(404, 'not-found', 'Document IDs are UUIDs.');
  const id = m[1].toLowerCase();
  const rest = m[2] ?? '';

  switch (rest) {
    case '':
      expect('DELETE');
      return deleteDocument(svc, id, res);
    case '/projection':
      expect('GET');
      return getProjection(svc, id, res);
    case '/patch':
      expect('POST');
      return patch(svc, id, req, res);
    case '/live-sections':
      expect('POST');
      return addLiveSection(svc, id, req, res);
    case '/values':
      expect('POST');
      return updateValues(svc, id, req, res);
    case '/versions':
      expect('POST');
      return nameVersion(svc, id, req, res);
    case '/restore':
      expect('POST');
      return restore(svc, id, req, res);
    case '/export':
      if (method === 'POST') return exportPosted(svc, id, req, res);
      expect('GET');
      return exportDocument(svc, id, url, res);
    case '/render':
      expect('GET');
      return render(svc, id, url, res);
    case '/comments':
      expect('POST');
      return comments(svc, id, req, res);
    case '/suggestions/register':
      expect('POST');
      return registerSuggestion(svc, id, req, res);
    case '/disconnect':
      expect('POST');
      return disconnect(svc, id, req, res);
  }
  const section = /^\/live-sections\/([^/]+)$/.exec(rest);
  if (section) {
    expect('DELETE');
    if (!isUuidAnyCase(section[1])) throw new HttpError(404, 'not-found', 'Section IDs are UUIDs.');
    return removeLiveSection(svc, id, section[1].toLowerCase(), res);
  }
  const r = /^\/suggestions\/([^/]+)\/(resolve|undo)$/.exec(rest);
  if (r) {
    expect('POST');
    if (!isUuidAnyCase(r[1])) throw new HttpError(404, 'not-found', 'Suggestion IDs are UUIDs.');
    return (r[2] === 'undo' ? undoResolved : resolve)(svc, id, r[1].toLowerCase(), req, res);
  }
  throw new HttpError(404, 'not-found', 'No such route.');
}

async function ready(svc: CollabService, res: ServerResponse): Promise<void> {
  if (svc.isShuttingDown) return sendJson(res, 503, { status: 'Unhealthy', reason: 'shutting down' });
  try {
    await Promise.race([
      svc.db.ping(READY_TIMEOUT_MS),
      new Promise((_, reject) => setTimeout(() => reject(new Error('the database did not answer in time')), READY_TIMEOUT_MS).unref()),
    ]);
    sendJson(res, 200, { status: 'Healthy' });
  } catch (e) {
    svc.log.warn('not ready: the database is unreachable, or not migrated for this version yet', errorFields(e));
    sendJson(res, 503, { status: 'Unhealthy', reason: 'database unreachable or not migrated' });
  }
}

function urlOf(req: IncomingMessage): URL {
  try {
    return new URL(req.url ?? '/', 'http://collab');
  } catch {
    return new URL('http://collab/');
  }
}

function fail(svc: CollabService, req: IncomingMessage, res: ServerResponse, path: string, e: unknown): void {
  const error = e instanceof HttpError ? e : null;
  if (!error) svc.log.error('a request failed', { method: req.method, path, ...errorFields(e) });
  if (res.headersSent) {
    res.destroy();
    return;
  }
  const problem = error ?? new HttpError(500, 'internal', 'The request failed.');
  const headers: Record<string, string> = {};
  if (problem.status === 401) headers['WWW-Authenticate'] = 'Bearer';
  if (problem.status === 405 && typeof problem.extra['allow'] === 'string') headers['Allow'] = problem.extra['allow'];
  sendProblem(res, problem, headers);
}

/**
 * The public listener's plain HTTP requests (WebSocket upgrades on /collab are Hocuspocus's): health checks
 * only. Anything else, /internal* included, is 404 without looking at credentials. Never throws.
 */
export const handlePublicHttp: HttpHandler = async (svc, req, res) => {
  const path = urlOf(req).pathname;
  try {
    const read = req.method === 'GET' || req.method === 'HEAD';
    if (path === '/health/live' && read) return sendJson(res, 200, { status: 'Healthy' });
    if (path === '/health/ready' && read) return await ready(svc, res);
    req.resume();
    throw new HttpError(404, 'not-found', 'No such route.');
  } catch (e) {
    fail(svc, req, res, path, e);
  }
};

/** The internal listener: the C7 API, behind the internal secret. Never throws. */
export const handleInternalHttp: HttpHandler = async (svc, req, res) => {
  const started = performance.now();
  const url = urlOf(req);
  const path = url.pathname;
  try {
    if (path !== '/internal' && !path.startsWith('/internal/')) {
      req.resume();
      throw new HttpError(404, 'not-found', 'No such route.');
    }
    if (!hasBearerSecret(req, svc.settings.internalSecret)) {
      req.resume();
      throw new HttpError(401, 'unauthorized', 'The internal API needs the internal secret.');
    }
    await routeInternal(svc, req, res, url);
  } catch (e) {
    fail(svc, req, res, path, e);
  } finally {
    svc.log.info('internal request', { method: req.method, path, status: res.statusCode, ms: Math.round(performance.now() - started) });
  }
};
