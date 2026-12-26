// The client-update mark policy (C20.3) against a real PostgreSQL: suggestion and comment marks a client writes are
// kept only with an ID collab sanctioned (a patch, the user's own person suggestion, another person's suggestion
// where it already is, a registered thread); anything else is stripped right after the update applies, the text
// kept. Ordinary editing never triggers it.
import { randomUUID } from 'node:crypto';
import { afterAll, beforeAll, describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import { EditorState } from '@tiptap/pm/state';
import { updateYFragment } from '@tiptap/y-tiptap';
import { getArxticSchema, yDocToNode } from '@arxtic/doc-core';
import { collabToken, connect, eventually, type Client } from '../support/clients.js';
import { createDocument, MAX_DELETION_SHARE, projectionOf, SECTION, sectionBlock, suggestionBlocks, withSection } from '../support/documents.js';
import { createTestDatabase, describeWithDb, newUserId, type TestDatabase } from '../support/postgres.js';
import { startService, type RunningService } from '../support/service.js';

const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));
const schema = getArxticSchema();
const STRIPPED = 'removed suggestion or comment marks a client wrote without the right';

/** The first paragraph's Y.XmlText (inside the live section when `inSection`). */
function firstText(ydoc: Y.Doc, inSection = false): Y.XmlText {
  let parent: Y.XmlFragment | Y.XmlElement = ydoc.getXmlFragment('default');
  if (inSection) parent = parent.toArray().find((c) => c instanceof Y.XmlElement && c.nodeName === 'liveSection') as Y.XmlElement;
  const p = parent.toArray().find((c) => c instanceof Y.XmlElement && c.nodeName === 'paragraph') as Y.XmlElement;
  return p.toArray().find((c) => c instanceof Y.XmlText) as Y.XmlText;
}

/** Appends a new paragraph holding `text` with `attributes` (marks), and optionally a block `suggestion` attribute. */
function newParagraph(ydoc: Y.Doc, text: string, attributes: Record<string, unknown>, block?: unknown): void {
  ydoc.transact(() => {
    const p = new Y.XmlElement('paragraph');
    p.setAttribute('id', randomUUID());
    if (block !== undefined) p.setAttribute('suggestion', block as string);
    const t = new Y.XmlText();
    p.insert(0, [t]);
    ydoc.getXmlFragment('default').push([p]);
    t.insert(0, text, attributes);
  });
}

/** The ProseMirror document's marks of `name` (with their attrs), and its `suggestion` attributes. */
function marksOf(c: Client, name: string): unknown[] {
  const out: unknown[] = [];
  c.node().descendants((n) => {
    if (n.isText) for (const m of n.marks) if (m.type.name === name) out.push(m.attrs);
    if (name === 'suggestion' && n.attrs['suggestion']) out.push(n.attrs['suggestion']);
    return true;
  });
  return out;
}

/** An editor's keystroke as y-tiptap writes it: a ProseMirror change reconciled into the Y.Doc. */
function typeAsEditor(c: Client, meta: Parameters<typeof updateYFragment>[3], at: (doc: import('@tiptap/pm/model').Node) => number, text: string): void {
  const state = EditorState.create({ schema, doc: yDocToNode(c.ydoc) });
  const tr = state.tr.insertText(text, at(state.doc));
  c.ydoc.transact(() => updateYFragment(c.ydoc, c.ydoc.getXmlFragment('default'), tr.doc, meta));
}

describeWithDb('the client-update mark policy (C20.3)', () => {
  let db: TestDatabase;
  let svc: RunningService;
  const clients: Client[] = [];

  beforeAll(async () => {
    db = await createTestDatabase();
    svc = await startService(db.connectionString, { Collab__SaveDebounceMs: '200', Collab__SaveMaxDebounceMs: '1000' });
  });
  afterAll(async () => {
    for (const c of clients) c.close();
    await svc.stop();
    await db.drop();
  });

  const open = async (id: string, sub = newUserId()) => {
    const c = await connect(svc.wsUrl, id, () => collabToken({ doc: id, sub }));
    clients.push(c);
    return c;
  };
  const register = (id: string, suggestionId: string, userId: string) =>
    svc.internal('POST', `/internal/documents/${id}/suggestions/register`, { suggestionId, userId });
  const strips = (id: string) => svc.logs.filter((l) => l['message'] === STRIPPED && l['documentId'] === id);
  /** Stripped from the writer and a second client within 100 ms of the update (plus the round trip). */
  const strippedSoon = async (writer: Client, watcher: Client, name: string) => {
    const started = Date.now();
    await eventually(() => {
      expect(marksOf(writer, name)).toEqual([]);
      expect(marksOf(watcher, name)).toEqual([]);
    }, 3000, 10);
    return Date.now() - started;
  };

  it('strips a forged suggestion ID, a forged thread ID, and another user\'s person ID in a new block, keeping the text', async () => {
    const { id } = await createDocument(svc, db, 'Plain text.');
    const ada = newUserId();
    const writer = await open(id, ada);
    const watcher = await open(id);
    const other = randomUUID();
    expect((await register(id, other, newUserId())).status).toBe(204);

    const cases: [string, () => void, string][] = [
      ['a forged suggestion ID', () => firstText(writer.ydoc).insert(firstText(writer.ydoc).length, ' forged', { suggestionInsert: { suggestionId: randomUUID() } }), 'suggestionInsert'],
      ['a forged thread ID', () => firstText(writer.ydoc).format(0, 5, { 'comment--AbCdEf12': { threadId: randomUUID() } }), 'comment'],
      ["another user's person ID in a new block", () => newParagraph(writer.ydoc, 'Borrowed name.', { suggestionInsert: { suggestionId: other } }), 'suggestionInsert'],
      ["another user's person ID on a new block", () => newParagraph(writer.ydoc, 'Borrowed block.', {}, { id: other, op: 'insert' }), 'suggestion'],
    ];
    for (const [name, write, mark] of cases) {
      const before = strips(id).length;
      writer.ydoc.transact(write);
      const ms = await strippedSoon(writer, watcher, mark);
      expect(ms, name).toBeLessThan(1000);
      expect(strips(id).length, name).toBe(before + 1);
    }
    // The text stayed, as plain text, for everyone, and is stored that way.
    await eventually(() => expect(watcher.node().textContent).toBe('Plain text. forgedBorrowed name.Borrowed block.'));
    await eventually(async () => {
      const projection = await projectionOf(svc, id);
      expect(projection.suggestions).toEqual([]);
      expect(projection.blocks.map((b) => b.text)).toEqual(['Plain text. forged', 'Borrowed name.', 'Borrowed block.']);
    });
  });

  it("keeps the user's own person suggestion, and another person's where it already is in the block", async () => {
    const { id } = await createDocument(svc, db, 'Before the change.');
    const ada = newUserId();
    const bob = newUserId();
    const mine = randomUUID();
    const hers = randomUUID();
    expect((await register(id, mine, ada)).status).toBe(204);
    expect((await register(id, hers, bob)).status).toBe(204);
    const a = await open(id, ada);
    const b = await open(id, bob);
    // Ada suggests text and a new block, with her own ID.
    a.ydoc.transact(() => firstText(a.ydoc).insert(firstText(a.ydoc).length, ' Mine.', { suggestionInsert: { suggestionId: mine } }));
    newParagraph(a.ydoc, 'My block.', { suggestionInsert: { suggestionId: mine } }, { id: mine, op: 'insert' });
    // Bob suggests in the first block; Ada's client then writes Bob's ID again in that block (as a reconciliation does).
    b.ydoc.transact(() => firstText(b.ydoc).insert(0, 'His words ', { suggestionInsert: { suggestionId: hers } }));
    await eventually(() => expect(marksOf(a, 'suggestionInsert')).toContainEqual({ suggestionId: hers }));
    a.ydoc.transact(() => firstText(a.ydoc).format(10, 6, { suggestionInsert: { suggestionId: hers } }));
    await sleep(500);
    await eventually(() => expect(b.node().textContent).toBe('His words Before the change. Mine.My block.'));
    expect(marksOf(b, 'suggestionInsert')).toEqual(expect.arrayContaining([{ suggestionId: hers }, { suggestionId: mine }]));
    expect(marksOf(b, 'suggestion')).toContainEqual({ id: mine, op: 'insert' });
    expect(strips(id)).toEqual([]);
  });

  it("known limit: deleting all of another person's suggestion in a block and undoing it brings the text back plain", async () => {
    const { id } = await createDocument(svc, db, 'Before the change.');
    const ada = newUserId();
    const bob = newUserId();
    const hers = randomUUID();
    expect((await register(id, hers, bob)).status).toBe(204);
    const a = await open(id, ada);
    const b = await open(id, bob);
    b.ydoc.transact(() => firstText(b.ydoc).insert(0, 'His ', { suggestionInsert: { suggestionId: hers } }));
    await eventually(() => expect(marksOf(a, 'suggestionInsert')).toContainEqual({ suggestionId: hers }));
    const undo = new Y.UndoManager(a.ydoc.getXmlFragment('default'), { trackedOrigins: new Set(['ada']) });
    a.ydoc.transact(() => firstText(a.ydoc).delete(0, 4), 'ada');
    await eventually(() => expect(b.node().textContent).toBe('Before the change.'));
    undo.undo();
    await eventually(() => expect(b.node().textContent).toBe('His Before the change.'));
    await eventually(() => expect(marksOf(b, 'suggestionInsert')).toEqual([]));
    expect(strips(id)).toHaveLength(1);
  });

  it('keeps a patch\'s marks re-inserted by an undo', async () => {
    const { id, projection } = await createDocument(svc, db, withSection());
    const suggestionId = randomUUID();
    const res = await svc.internal('POST', `/internal/documents/${id}/patch`, {
      sectionId: SECTION,
      suggestionId,
      mode: 'suggest',
      edits: [{ op: 'replace', ...sectionBlock(projection), markdown: 'Starter costs $15 per month.' }],
    });
    expect(res.status).toBe(200);
    const a = await open(id);
    const b = await open(id);
    await eventually(() => expect(marksOf(a, 'suggestionInsert')).toContainEqual({ suggestionId }));
    // Deleting the whole paragraph's text, AI marks and all, and undoing it.
    const undo = new Y.UndoManager(a.ydoc.getXmlFragment('default'), { trackedOrigins: new Set(['ada']) });
    a.ydoc.transact(() => {
      const t = firstText(a.ydoc, true);
      t.delete(0, t.length);
    }, 'ada');
    await eventually(() => expect(marksOf(b, 'suggestionInsert')).toEqual([]));
    undo.undo();
    await eventually(() => expect(marksOf(b, 'suggestionInsert')).toContainEqual({ suggestionId }));
    await sleep(500);
    expect(marksOf(b, 'suggestionInsert')).toContainEqual({ suggestionId });
    expect(strips(id)).toEqual([]);
  });

  it('never repairs ordinary typing inside a comment or a pending suggestion', async () => {
    const { id, projection } = await createDocument(svc, db, withSection('Starter costs twelve dollars.'));
    const thread = randomUUID();
    const anchored = await svc.internal('POST', `/internal/documents/${id}/comments`, {
      action: 'add',
      threadId: thread,
      start: { block: sectionBlock(projection).block, offset: 0 },
      end: { block: sectionBlock(projection).block, offset: 7 },
      quote: 'Starter',
    });
    expect(anchored.status, await anchored.clone().text()).toBe(200);
    // A word-level replace: "twelve" pending deletion, "fifteen" pending insertion, in the same paragraph.
    const suggestionId = randomUUID();
    const patched = await svc.internal('POST', `/internal/documents/${id}/patch`, {
      sectionId: SECTION,
      suggestionId,
      mode: 'suggest',
      edits: [{ op: 'replace', ...sectionBlock((await projectionOf(svc, id))), markdown: 'Starter costs fifteen dollars.' }],
    });
    expect(patched.status, await patched.clone().text()).toBe(200);
    const editor = await open(id);
    await eventually(() => expect(marksOf(editor, 'comment')).toContainEqual({ threadId: thread }));
    await eventually(() => expect(marksOf(editor, 'suggestionInsert')).toContainEqual({ suggestionId }));
    const meta = { mapping: new Map(), isOMark: new Map() } as Parameters<typeof updateYFragment>[3];
    const textPos = (needle: string, offset: number) => (doc: import('@tiptap/pm/model').Node) => {
      let at = -1;
      doc.descendants((n, pos) => {
        if (at < 0 && n.isText && n.text!.includes(needle)) at = pos + n.text!.indexOf(needle) + offset;
        return at < 0;
      });
      return at;
    };
    // Inside the comment ("Sta|rter"), and inside the pending insertion ("fif|teen").
    for (const k of [0, 1, 2]) typeAsEditor(editor, meta, textPos('Sta', 3), `x${k}`);
    for (const k of [0, 1, 2]) typeAsEditor(editor, meta, textPos('fif', 3), `y${k}`);
    await sleep(800);
    expect(strips(id)).toEqual([]);
    expect(marksOf(editor, 'comment')).toContainEqual({ threadId: thread });
    expect(marksOf(editor, 'suggestionInsert')).toContainEqual({ suggestionId });
    expect(editor.node().textContent).toContain('Stax2x1x0rter');
    expect(editor.node().textContent).toContain('fify2y1y0teen');
    // The server holds the same: the typing stayed inside the marks.
    await eventually(async () => {
      const p = await projectionOf(svc, id);
      expect(p.threads.map((t) => t.threadId)).toEqual([thread]);
      expect(p.threads[0]!.quote).toBe('Stax2x1x0rter');
    });
  });

  it('closes a connection that needs more than 10 repairs a minute (4429 forged-marks)', async () => {
    const { id } = await createDocument(svc, db, 'Repeat offender.');
    const writer = await open(id);
    for (let k = 0; k < 11; k++) {
      writer.ydoc.transact(() => firstText(writer.ydoc).format(0, 3, { suggestionDelete: { suggestionId: randomUUID() } }));
      await sleep(80);
    }
    await eventually(() => expect(writer.closes).toContain(4429));
    await eventually(() => expect(svc.logs.some((l) => l['message'] === 'closing a connection that keeps writing marks it may not' && l['documentId'] === id)).toBe(true));
  });

  it('takes only their own suggestions from someone who can only suggest (acc `suggest`), and closes on anything else', async () => {
    const { id } = await createDocument(svc, db, 'The starter plan costs $12.');
    const ada = newUserId();
    const mine = randomUUID();
    expect((await register(id, mine, ada)).status).toBe(204);
    const guest = await connect(svc.wsUrl, id, () => collabToken({ doc: id, sub: ada, acc: 'suggest' }));
    clients.push(guest);
    expect(guest.result.authenticated).toBe('read-write');
    const editor = await open(id);
    const text = () => editor.node().textContent;

    guest.ydoc.transact(() => firstText(guest.ydoc).insert(4, 'new ', { suggestionInsert: { suggestionId: mine } }));
    await eventually(() => expect(text()).toBe('The new starter plan costs $12.'));
    // Others edit meanwhile, inside what was suggested too.
    firstText(editor.ydoc).insert(0, 'Note: ');
    await eventually(() => expect(guest.node().textContent).toBe('Note: The new starter plan costs $12.'));
    guest.ydoc.transact(() => firstText(guest.ydoc).format(14, 7, { suggestionDelete: { suggestionId: mine } }));
    await eventually(() => expect(marksOf(editor, 'suggestionDelete')).toEqual([{ suggestionId: mine }]));
    expect(guest.closes).toEqual([]);

    firstText(guest.ydoc).insert(0, 'Direct. ');
    await eventually(() => expect(guest.closes).toContain(4429));
    expect(svc.logs.some((l) => l['message'] === 'refusing an update' && l['documentId'] === id && l['reason'] === 'not-a-suggestion')).toBe(true);
    expect(text()).toBe('Note: The new starter plan costs $12.');
    guest.close();

    // The next connection starts clean, on a document that changed meanwhile.
    firstText(editor.ydoc).insert(0, 'Later. ');
    const again = await connect(svc.wsUrl, id, () => collabToken({ doc: id, sub: ada, acc: 'suggest' }));
    clients.push(again);
    again.ydoc.transact(() => firstText(again.ydoc).insert(0, 'Hi. ', { suggestionInsert: { suggestionId: mine } }));
    await eventually(() => expect(text()).toBe('Hi. Later. Note: The new starter plan costs $12.'));
  });

  describe('only pending suggestions, and only blocks with their own ID', () => {
    const resolve = (id: string, suggestionId: string, action: 'accept' | 'reject', blocks: string[]) =>
      svc.internal('POST', `/internal/documents/${id}/suggestions/${suggestionId}/resolve`, { action, blocks, userId: newUserId() });
    const suggest = async (id: string, suggestionId: string, mode: 'suggest' | 'direct' = 'suggest') => {
      const target = sectionBlock(await projectionOf(svc, id));
      const res = await svc.internal('POST', `/internal/documents/${id}/patch`, {
        sectionId: SECTION,
        suggestionId,
        mode,
        maxDeletionShare: MAX_DELETION_SHARE,
        edits: [{ op: 'insert_after', block: target.block, markdown: `Added by ${suggestionId.slice(0, 8)}.` }],
      });
      const text = await res.text();
      expect(res.status, text).toBe(200);
      expect((JSON.parse(text) as { applied: number[] }).applied).toEqual([0]);
    };
    /** Whether a client's document holds `suggestionId` in a mark or a `suggestion` attribute. */
    const holds = (c: Client, suggestionId: string) =>
      [...marksOf(c, 'suggestionInsert'), ...marksOf(c, 'suggestionDelete')].some((m) => (m as { suggestionId?: string }).suggestionId === suggestionId) ||
      marksOf(c, 'suggestion').some((m) => (m as { id?: string }).id === suggestionId);
    const strippedOf = (writer: Client, watcher: Client, suggestionId: string) =>
      eventually(() => {
        expect(holds(writer, suggestionId)).toBe(false);
        expect(holds(watcher, suggestionId)).toBe(false);
      }, 3000, 10);
    const unloaded = (id: string, since: number) =>
      eventually(() => expect(svc.logs.slice(since).some((l) => l['message'] === 'unloaded' && l['documentId'] === id)).toBe(true), 30_000);

    it("strips a patch's ID once collab accepted or rejected all of it, or when it was applied directly, and keeps a pending one's", async () => {
      const { id } = await createDocument(svc, db, withSection());
      const [accepted, rejected, direct, pending] = [randomUUID(), randomUUID(), randomUUID(), randomUUID()];
      for (const s of [accepted, rejected, pending]) await suggest(id, s);
      await suggest(id, direct, 'direct');
      expect((await resolve(id, accepted, 'accept', await suggestionBlocks(svc, id, accepted))).status).toBe(200);
      expect((await resolve(id, rejected, 'reject', await suggestionBlocks(svc, id, rejected))).status).toBe(200);
      const writer = await open(id);
      const watcher = await open(id);

      for (const [name, s] of [['accepted', accepted], ['rejected', rejected], ['direct', direct]] as const) {
        const before = strips(id).length;
        newParagraph(writer.ydoc, `Under the ${name} patch.`, { suggestionInsert: { suggestionId: s } });
        await eventually(() => expect(holds(watcher, s)).toBe(true)).catch(() => undefined);
        await strippedOf(writer, watcher, s);
        await eventually(() => expect(strips(id).length, name).toBe(before + 1));
        await eventually(() => expect(watcher.node().textContent).toContain(`Under the ${name} patch.`));
      }
      // A pending patch's ID is still kept (an undo, a reconciliation).
      newParagraph(writer.ydoc, 'Under the pending patch.', { suggestionInsert: { suggestionId: pending } });
      await eventually(() => expect(marksOf(watcher, 'suggestionInsert')).toContainEqual({ suggestionId: pending }));
      await sleep(400);
      expect(marksOf(watcher, 'suggestionInsert')).toContainEqual({ suggestionId: pending });
      expect(strips(id)).toHaveLength(3);
    });

    it("after a reload, a patch whose marks are all gone is no longer pending; one still in the document is", async () => {
      const { id } = await createDocument(svc, db, withSection());
      const [gone, kept] = [randomUUID(), randomUUID()];
      await suggest(id, gone);
      await suggest(id, kept);
      const a = await open(id);
      await eventually(() => expect(marksOf(a, 'suggestion')).toContainEqual({ id: gone, op: 'insert' }));
      // Someone deletes all of `gone`'s inserted block; nobody resolves it through collab.
      a.ydoc.transact(() => {
        const section = a.ydoc.getXmlFragment('default').toArray().find((c) => c instanceof Y.XmlElement && c.nodeName === 'liveSection') as Y.XmlElement;
        const index = section.toArray().findIndex((c) => c instanceof Y.XmlElement && (c.getAttribute('suggestion') as unknown as { id?: string } | undefined)?.id === gone);
        section.delete(index, 1);
      });
      await eventually(async () => expect((await projectionOf(svc, id)).suggestions.map((s) => s.id)).toEqual([kept]));
      const since = svc.logs.length;
      a.close();
      await unloaded(id, since);

      const writer = await open(id);
      const watcher = await open(id);
      newParagraph(writer.ydoc, 'Under the gone patch.', { suggestionInsert: { suggestionId: gone } });
      await eventually(() => expect(strips(id)).toHaveLength(1));
      await strippedOf(writer, watcher, gone);
      await eventually(() => expect(watcher.node().textContent).toContain('Under the gone patch.'));
      newParagraph(writer.ydoc, 'Under the kept patch.', { suggestionInsert: { suggestionId: kept } });
      await eventually(() => expect(marksOf(watcher, 'suggestionInsert')).toContainEqual({ suggestionId: kept }));
      await sleep(400);
      expect(strips(id)).toHaveLength(1);
    });

    it("keeps a resolved person suggestion's ID for its author (the web app moves it on), and refuses it to anyone else", async () => {
      const { id } = await createDocument(svc, db, 'Before the change.');
      const ada = newUserId();
      const bob = newUserId();
      const mine = randomUUID();
      expect((await register(id, mine, ada)).status).toBe(204);
      const a = await open(id, ada);
      const b = await open(id, bob);
      a.ydoc.transact(() => firstText(a.ydoc).insert(firstText(a.ydoc).length, ' Mine.', { suggestionInsert: { suggestionId: mine } }));
      await eventually(async () => expect((await projectionOf(svc, id)).suggestions.map((s) => s.id)).toEqual([mine]));
      expect((await resolve(id, mine, 'accept', await suggestionBlocks(svc, id, mine))).status).toBe(200);
      await eventually(() => expect(marksOf(a, 'suggestionInsert')).toEqual([]));

      // Her editor still types under the resolved ID until it has her next one: kept, or her typing would go in as a
      // direct edit (the web app moves it to the next suggestion).
      a.ydoc.transact(() => {
        const p = new Y.XmlElement('paragraph');
        p.setAttribute('id', randomUUID());
        const t = new Y.XmlText();
        p.insert(0, [t]);
        a.ydoc.getXmlFragment('default').push([p]);
        t.insert(0, 'Plain. ');
        t.insert(7, 'Typed late.', { suggestionInsert: { suggestionId: mine } });
      });
      await eventually(() => expect(marksOf(b, 'suggestionInsert')).toEqual([{ suggestionId: mine }]));
      await sleep(400);
      expect(strips(id)).toEqual([]);

      // Nobody else may write it, even in the block that holds it (here, marking that block's plain text).
      const late = b.ydoc.getXmlFragment('default').toArray().find((c) => c instanceof Y.XmlElement && c.toString().includes('Typed late.')) as Y.XmlElement;
      const lateText = late.toArray().find((c) => c instanceof Y.XmlText) as Y.XmlText;
      b.ydoc.transact(() => lateText.format(0, 6, { suggestionInsert: { suggestionId: mine } }));
      await eventually(() => expect(strips(id)).toHaveLength(1));
      await eventually(() => expect(marksOf(a, 'suggestionInsert')).toEqual([{ suggestionId: mine }]));
      expect(a.node().textContent).toBe('Before the change. Mine.Plain. Typed late.');
    });

    it('still refuses a resolved person suggestion to anyone but its author after the document unloads, and after a restart', async () => {
      const { id } = await createDocument(svc, db, 'Before the change.');
      const ada = newUserId();
      const bob = newUserId();
      const mine = randomUUID();
      expect((await register(id, mine, ada)).status).toBe(204);
      const here: Client[] = [];
      const openHere = async (sub?: ReturnType<typeof newUserId>) => {
        const c = await open(id, sub);
        here.push(c);
        return c;
      };
      const a = await openHere(ada);
      a.ydoc.transact(() => firstText(a.ydoc).insert(firstText(a.ydoc).length, ' Mine.', { suggestionInsert: { suggestionId: mine } }));
      await eventually(async () => expect((await projectionOf(svc, id)).suggestions.map((s) => s.id)).toEqual([mine]));
      expect((await resolve(id, mine, 'accept', await suggestionBlocks(svc, id, mine))).status).toBe(200);
      await eventually(() => expect(marksOf(a, 'suggestionInsert')).toEqual([]));
      // She types under the resolved ID once more (her editor hasn't moved on yet), after some plain text, and it is
      // stored.
      a.ydoc.transact(() => {
        const p = new Y.XmlElement('paragraph');
        p.setAttribute('id', randomUUID());
        const t = new Y.XmlText();
        p.insert(0, [t]);
        a.ydoc.getXmlFragment('default').push([p]);
        t.insert(0, 'Plain. ');
        t.insert(7, 'Typed late.', { suggestionInsert: { suggestionId: mine } });
      });
      await eventually(async () => expect((await projectionOf(svc, id)).suggestions.map((s) => s.id)).toEqual([mine]));

      /**
       * Bob marks the plain text of the block that holds her ID with it: stripped, so only her own text holds it. (Were
       * it still pending, that would be allowed, as a re-insertion in its own block.)
       */
      const bobMayNot = async (label: string) => {
        const before = strips(id).length;
        const b = await openHere(bob);
        const watcher = await openHere();
        const late = b.ydoc.getXmlFragment('default').toArray().find((c) => c instanceof Y.XmlElement && c.toString().includes('Typed late.')) as Y.XmlElement;
        b.ydoc.transact(() => (late.toArray().find((c) => c instanceof Y.XmlText) as Y.XmlText).format(0, 6, { suggestionInsert: { suggestionId: mine } }));
        await eventually(() => expect(strips(id).length, label).toBe(before + 1));
        await eventually(() => expect(marksOf(watcher, 'suggestionInsert'), label).toEqual([{ suggestionId: mine }]));
        expect(watcher.node().textContent, label).toBe('Before the change. Mine.Plain. Typed late.');
      };
      /** Ada may still write it, in a new block: kept. The block goes again, so each check starts from the same text. */
      const adaMay = async (label: string, text: string) => {
        const before = strips(id).length;
        const author = await openHere(ada);
        const watcher = await openHere();
        newParagraph(author.ydoc, text, { suggestionInsert: { suggestionId: mine } });
        await eventually(() => expect(watcher.node().textContent, label).toContain(text));
        await sleep(400);
        expect(marksOf(watcher, 'suggestionInsert'), label).toEqual([{ suggestionId: mine }, { suggestionId: mine }]);
        expect(strips(id).length, label).toBe(before);
        author.ydoc.transact(() => {
          const fragment = author.ydoc.getXmlFragment('default');
          fragment.delete(fragment.toArray().findIndex((c) => c instanceof Y.XmlElement && c.toString().includes(text)), 1);
        });
        await eventually(() => expect(marksOf(watcher, 'suggestionInsert'), label).toEqual([{ suggestionId: mine }]));
      };
      /** Everyone leaves, and the document unloads (stored first). */
      const unload = async () => {
        const since = svc.logs.length;
        for (const c of here.splice(0)) c.close();
        await unloaded(id, since);
      };

      // Before any unload, as above.
      await bobMayNot('while loaded');

      await unload();
      await bobMayNot('after an unload');
      await adaMay('after an unload', 'Hers again.');

      await unload();
      await svc.stop();
      svc = await startService(db.connectionString, { Collab__SaveDebounceMs: '200', Collab__SaveMaxDebounceMs: '1000' });
      await bobMayNot('after a restart');
      await adaMay('after a restart', 'Hers once more.');
    });

    it("strips another person's ID in a block that copied the ID of the block holding it, and keeps it in a re-created block", async () => {
      const bob = newUserId();
      const setUp = async () => {
        const { id } = await createDocument(svc, db, 'Before the change.\n\nAnother paragraph.');
        const hers = randomUUID();
        expect((await register(id, hers, bob)).status).toBe(204);
        const a = await open(id);
        const b = await open(id, bob);
        b.ydoc.transact(() => firstText(b.ydoc).insert(0, 'His words ', { suggestionInsert: { suggestionId: hers } }));
        await eventually(() => expect(marksOf(a, 'suggestionInsert')).toContainEqual({ suggestionId: hers }));
        const first = a.ydoc.getXmlFragment('default').get(0) as Y.XmlElement;
        return { id, hers, a, b, blockId: first.getAttribute('id') as string };
      };
      const paragraph = (blockId: string, parts: [string, Record<string, unknown>][]) => {
        const p = new Y.XmlElement('paragraph');
        p.setAttribute('id', blockId);
        const t = new Y.XmlText();
        p.insert(0, [t]);
        return { p, fill: () => parts.reduce((at, [text, attributes]) => (t.insert(at, text, attributes), at + text.length), 0) };
      };

      // A new block given the first block's ID borrows nothing.
      const copied = await setUp();
      copied.a.ydoc.transact(() => {
        const { p, fill } = paragraph(copied.blockId, [['Borrowed. ', { suggestionInsert: { suggestionId: copied.hers } }]]);
        copied.a.ydoc.getXmlFragment('default').insert(1, [p]);
        fill();
      });
      await eventually(() => expect(strips(copied.id)).toHaveLength(1));
      await eventually(() => expect(copied.b.node().textContent).toContain('Borrowed. '));
      expect(marksOf(copied.b, 'suggestionInsert')).toEqual([{ suggestionId: copied.hers }]);

      // y-prosemirror re-creating the block (the old one deleted in the same update) keeps the suggestion.
      const recreated = await setUp();
      recreated.a.ydoc.transact(() => {
        const fragment = recreated.a.ydoc.getXmlFragment('default');
        const { p, fill } = paragraph(recreated.blockId, [['His words ', { suggestionInsert: { suggestionId: recreated.hers } }], ['Before the change.', {}]]);
        fragment.delete(0, 1);
        fragment.insert(0, [p]);
        fill();
      });
      await sleep(600);
      await eventually(() => expect(marksOf(recreated.b, 'suggestionInsert')).toEqual([{ suggestionId: recreated.hers }]));
      expect(recreated.b.node().textContent).toBe('His words Before the change.Another paragraph.');
      expect(strips(recreated.id)).toEqual([]);
    });
  });

  describe('registering a person suggestion', () => {
    it('is idempotent for its user, and refuses an ID that is someone else\'s or a patch\'s', async () => {
      const { id, projection } = await createDocument(svc, db, withSection());
      const ada = newUserId();
      const sid = randomUUID();
      expect((await register(id, sid, ada)).status).toBe(204);
      expect((await register(id, sid, ada)).status).toBe(204);
      const taken = await register(id, sid, newUserId());
      expect(taken.status).toBe(409);
      expect(((await taken.json()) as { reason: string }).reason).toBe('already-registered');
      const patchId = randomUUID();
      await svc.internal('POST', `/internal/documents/${id}/patch`, {
        sectionId: SECTION,
        suggestionId: patchId,
        mode: 'suggest',
        edits: [{ op: 'replace', ...sectionBlock(projection), markdown: 'Starter costs $15 per month.' }],
      });
      await eventually(async () => {
        const { rowCount } = await db.pool.query("SELECT 1 FROM document_applied_changes WHERE change_id = $1 AND kind = 'Patch'", [patchId]);
        expect(rowCount).toBe(1);
      });
      expect((await register(id, patchId, ada)).status).toBe(409);
      const { rows } = await db.pool.query("SELECT user_id FROM document_applied_changes WHERE change_id = $1 AND kind = 'PersonSuggestion'", [sid]);
      expect(rows).toEqual([{ user_id: ada }]);
    });

    it('refuses bad IDs, an unknown document and one in the trash', async () => {
      const { id } = await createDocument(svc, db, 'x');
      expect((await register(id, 'nope', newUserId())).status).toBe(400);
      expect((await register(id, randomUUID(), 'nope')).status).toBe(400);
      expect((await register(randomUUID(), randomUUID(), newUserId())).status).toBe(404);
      await db.pool.query('UPDATE documents SET deleted_at = now() WHERE id = $1', [id]);
      expect((await register(id, randomUUID(), newUserId())).status).toBe(409);
      expect((await svc.internal('GET', `/internal/documents/${id}/suggestions/register`)).status).toBe(405);
    });
  });
});
