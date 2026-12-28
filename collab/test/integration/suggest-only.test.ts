// What someone at Suggest sends (C20.3), against the running service: a client that isn't the web app can send any bytes.
import { randomUUID } from 'node:crypto';
import * as encoding from 'lib0/encoding';
import { afterAll, beforeAll, expect, it } from 'vitest';
import * as Y from 'yjs';
import { collabToken, connect, eventually, type Client } from '../support/clients.js';
import { createDocument, projectionOf } from '../support/documents.js';
import { createTestDatabase, describeWithDb, newUserId, type TestDatabase } from '../support/postgres.js';
import { openRaw, type RawClient } from '../support/raw-client.js';
import { startService, type RunningService } from '../support/service.js';

const TEXT = 'The plan costs $12.\n\nThe end.';

describeWithDb('someone who can only suggest', () => {
  let db: TestDatabase;
  let svc: RunningService;
  const open: { close(): void }[] = [];

  beforeAll(async () => {
    db = await createTestDatabase();
    svc = await startService(db.connectionString, { Collab__SaveDebounceMs: '100', Collab__SaveMaxDebounceMs: '500' });
  });
  afterAll(async () => {
    for (const client of open) client.close();
    await svc?.stop();
    await db?.drop();
  });

  const text = (doc: Y.Doc, block: number) => (doc.getXmlFragment('default').get(block) as Y.XmlElement).get(0) as Y.XmlText;
  const stored = async (id: string) => (await projectionOf(svc, id)).blocks.map((b) => b.text);
  const unloaded = (id: string) => eventually(() => expect(svc.logs.some((l) => l['message'] === 'unloaded' && l['documentId'] === id)).toBe(true));
  const refused = (client: RawClient) => eventually(() => expect(client.closeCode).toBe(4429));

  /** A document with an editor on it, and Ada, who can only suggest: her suggestion's ID and a way to connect. */
  const setUp = async () => {
    const { id } = await createDocument(svc, db, TEXT);
    const [ada, mine] = [newUserId(), randomUUID()];
    expect((await svc.internal('POST', `/internal/documents/${id}/suggestions/register`, { suggestionId: mine, userId: ada })).status).toBe(204);
    const editor: Client = await connect(svc.wsUrl, id, () => collabToken({ doc: id }));
    open.push(editor);
    const suggester = async (): Promise<RawClient> => {
      const client = await openRaw(svc.port, id, await collabToken({ doc: id, sub: ada, acc: 'suggest' }));
      open.push({ close: () => client.destroy() });
      return client;
    };
    return { id, mine, editor, suggester };
  };
  /** The bytes of a change to a copy of the document. */
  const craft = (from: Y.Doc, change: (doc: Y.Doc) => void, clientID?: number): Uint8Array => {
    const doc = new Y.Doc();
    Y.applyUpdate(doc, Y.encodeStateAsUpdate(from));
    if (clientID !== undefined) doc.clientID = clientID;
    const before = Y.encodeStateVector(doc);
    doc.transact(() => change(doc));
    return Y.encodeStateAsUpdate(doc, before);
  };
  const hers = (mine: string) => ({ suggestionInsert: { suggestionId: mine } });

  it('adds a suggestion, but nothing with a damaged update', async () => {
    const { id, mine, editor, suggester } = await setUp();
    const ada = await suggester();
    ada.sendUpdate(craft(ada.ydoc, (doc) => text(doc, 0).insert(4, 'new ', hers(mine))));
    await eventually(() => expect(editor.node().textContent).toContain('new '));
    const change = craft(ada.ydoc, (doc) => {
      text(doc, 1).insert(0, 'Not ');
      text(doc, 1).delete(6, 2);
    });
    ada.sendUpdate(change.slice(0, -1));
    await refused(ada);
    expect(await stored(id)).toEqual(['The plan costs $12.', 'The end.']);
    expect(editor.node().textContent).toBe('The new plan costs $12.The end.');
  });

  it('is refused the same change again on another connection', async () => {
    const { id, mine, editor, suggester } = await setUp();
    const [first, second, third] = [await suggester(), await suggester(), await suggester()];
    first.sendUpdate(
      craft(first.ydoc, (doc) => {
        const block = new Y.XmlElement('paragraph');
        block.setAttribute('suggestion', { id: mine, op: 'insert' } as never);
        block.insert(0, [new Y.XmlText('Mine.')]);
        doc.getXmlFragment('default').push([block]);
      }),
    );
    await eventually(() => expect(third.ydoc.getXmlFragment('default').length).toBe(3));
    const change = craft(third.ydoc, (doc) => {
      text(doc, 0).insert(0, 'Not ');
      (doc.getXmlFragment('default').get(2) as Y.XmlElement).setAttribute('suggestion', { id: 'x', n: 1n } as never);
    });
    first.sendUpdate(change);
    await refused(first);
    editor.ydoc.getXmlFragment('default').delete(2, 1);
    await eventually(() => expect(third.ydoc.getXmlFragment('default').length).toBe(2));
    second.sendUpdate(change);
    await refused(second);
    expect(await stored(id)).toEqual(['The plan costs $12.', 'The end.']);
  });

  it.each(['stays open', 'is closed in between'])("can't write under the client ID of someone else, who is offline: the document %s", async (how) => {
    const { id, mine, editor, suggester } = await setUp();
    text(editor.ydoc, 0).insert(0, 'Now. ');
    await eventually(async () => expect(await stored(id)).toEqual(['Now. The plan costs $12.', 'The end.']));
    const before = how === 'stays open' ? await suggester() : null;
    editor.provider.configuration.websocketProvider.disconnect();
    if (!before) await unloaded(id);
    text(editor.ydoc, 0).insert(0, 'Wait. ');
    const ada = before ?? (await suggester());
    ada.sendUpdate(craft(ada.ydoc, (doc) => text(doc, 1).insert(0, 'x'.repeat(40), hers(mine)), editor.ydoc.clientID));
    await refused(ada);
    await editor.provider.configuration.websocketProvider.connect();
    await eventually(async () => expect(await stored(id)).toEqual(['Wait. Now. The plan costs $12.', 'The end.']));
  });

  it("can't keep someone else from a client ID of theirs by announcing it first", async () => {
    const { id, editor } = await setUp();
    const [bob, his, client] = [newUserId(), randomUUID(), 777];
    expect((await svc.internal('POST', `/internal/documents/${id}/suggestions/register`, { suggestionId: his, userId: bob })).status).toBe(204);
    const asBob = async (port: number) => openRaw(port, id, await collabToken({ doc: id, sub: bob, acc: 'suggest' }));
    const first = await asBob(svc.port);
    first.sendUpdate(craft(first.ydoc, (doc) => text(doc, 0).insert(0, 'One. ', hers(his)), client));
    await eventually(() => expect(editor.node().textContent).toContain('One. '));
    first.destroy();
    editor.close();
    await unloaded(id);

    // Another copy of the service: it knows nobody yet.
    const other = await startService(db.connectionString, { Collab__SaveDebounceMs: '100', Collab__SaveMaxDebounceMs: '500' });
    try {
      const ada = await openRaw(other.port, id, await collabToken({ doc: id, sub: newUserId(), acc: 'suggest' }));
      ada.send(1, (e) => {
        const states = encoding.createEncoder();
        for (const n of [1, client, 9]) encoding.writeVarUint(states, n);
        encoding.writeVarString(states, '{}');
        encoding.writeVarUint8Array(e, encoding.toUint8Array(states));
      });
      const again = await asBob(other.port);
      again.sendUpdate(craft(again.ydoc, (doc) => text(doc, 0).insert(5, 'Two. ', hers(his)), client));
      await eventually(() => expect(text(ada.ydoc, 0).toString()).toContain('Two. '));
      expect(again.closeCode).toBeUndefined();
      for (const each of [ada, again]) each.destroy();
    } finally {
      await other.stop();
    }
  });
});
