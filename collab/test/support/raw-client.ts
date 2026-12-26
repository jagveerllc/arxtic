// A Hocuspocus client over a bare TCP socket, with hand-made WebSocket frames, so it can do what a browser's
// WebSocket never does: ignore the server's close frame and keep sending. The server must not apply anything
// it sends after closing it (C7 "Closing really closes").
import { randomBytes } from 'node:crypto';
import { connect as tcp, type Socket } from 'node:net';
import * as decoding from 'lib0/decoding';
import * as encoding from 'lib0/encoding';
import * as syncProtocol from 'y-protocols/sync';
import * as Y from 'yjs';

const MESSAGE_SYNC = 0;
const MESSAGE_AUTH = 2;
const MESSAGE_STATELESS = 5;
const MESSAGE_SYNC_STATUS = 8;
const AUTH_TOKEN = 0;
const AUTH_PERMISSION_DENIED = 1;
const AUTH_AUTHENTICATED = 2;

export interface RawClient {
  ydoc: Y.Doc;
  /** 'read-write' / 'readonly', or the denial reason. */
  auth: { scope?: string; denied?: string };
  /** Opcodes of frames received (8 = close). */
  opcodes: number[];
  /** The code of the close frame the server sent, if it sent one. */
  closeCode?: number;
  /** Stateless messages the server sent. */
  stateless: string[];
  /** Whether each sync message was applied, as the server reported it. */
  syncStatus: boolean[];
  /** True once the server ended the TCP connection. */
  socketClosed: boolean;
  /** Sends any message for the document: its type, then what `write` writes. */
  send(type: number, write: (e: encoding.Encoder) => void): void;
  /** Sends a Yjs update for the document, whatever the server said before. */
  sendUpdate(update: Uint8Array): void;
  /** Sends a new auth message (a reconnect on the same socket with a token it kept). */
  authenticate(token: string): void;
  destroy(): void;
}

function frame(payload: Uint8Array, opcode = 2): Buffer {
  const mask = randomBytes(4);
  const len = payload.length;
  const header = len < 126 ? Buffer.from([0x80 | opcode, 0x80 | len]) : len < 65536
    ? Buffer.from([0x80 | opcode, 0x80 | 126, len >> 8, len & 0xff])
    : (() => {
        const h = Buffer.alloc(10);
        h[0] = 0x80 | opcode;
        h[1] = 0x80 | 127;
        h.writeBigUInt64BE(BigInt(len), 2);
        return h;
      })();
  const body = Buffer.alloc(len);
  for (let i = 0; i < len; i++) body[i] = payload[i]! ^ mask[i % 4]!;
  return Buffer.concat([header, mask, body]);
}

/** Opens `doc:<id>`, or the given name (`view:<id>` for a reader). */
export async function openRaw(port: number, documentId: string, token: string, opts: { name?: string } = {}): Promise<RawClient> {
  const name = opts.name ?? `doc:${documentId}`;
  const socket: Socket = tcp(port, '127.0.0.1');
  const ydoc = new Y.Doc();
  const client: RawClient = {
    ydoc,
    auth: {},
    opcodes: [],
    stateless: [],
    syncStatus: [],
    socketClosed: false,
    send(type, write) {
      const e = encoding.createEncoder();
      encoding.writeVarString(e, name);
      encoding.writeVarUint(e, type);
      write(e);
      if (!socket.destroyed) socket.write(frame(encoding.toUint8Array(e)));
    },
    sendUpdate(update) {
      const e = encoding.createEncoder();
      encoding.writeVarString(e, name);
      encoding.writeVarUint(e, MESSAGE_SYNC);
      syncProtocol.writeUpdate(e, update);
      if (!socket.destroyed) socket.write(frame(encoding.toUint8Array(e)));
    },
    authenticate(t) {
      const e = encoding.createEncoder();
      encoding.writeVarString(e, name);
      encoding.writeVarUint(e, MESSAGE_AUTH);
      encoding.writeVarUint(e, AUTH_TOKEN);
      encoding.writeVarString(e, t);
      if (!socket.destroyed) socket.write(frame(encoding.toUint8Array(e)));
    },
    destroy() {
      socket.destroy();
    },
  };
  socket.on('close', () => (client.socketClosed = true));
  socket.on('error', () => undefined);

  let buffer = Buffer.alloc(0);
  let upgraded = false;
  let resolveSynced: () => void = () => undefined;
  const synced = new Promise<void>((r) => (resolveSynced = r));

  const handleMessage = (data: Uint8Array) => {
    const d = decoding.createDecoder(data);
    decoding.readVarString(d);
    const type = decoding.readVarUint(d);
    if (type === MESSAGE_AUTH) {
      const sub = decoding.readVarUint(d);
      if (sub === AUTH_AUTHENTICATED) client.auth = { scope: decoding.readVarString(d) };
      if (sub === AUTH_PERMISSION_DENIED) {
        client.auth = { denied: decoding.readVarString(d) };
        resolveSynced();
      }
    } else if (type === MESSAGE_SYNC) {
      const reply = encoding.createEncoder();
      encoding.writeVarString(reply, name);
      encoding.writeVarUint(reply, MESSAGE_SYNC);
      const kind = syncProtocol.readSyncMessage(d, reply, ydoc, 'server');
      if (kind === syncProtocol.messageYjsSyncStep2) resolveSynced();
      if (encoding.length(reply) > name.length + 2 && kind === syncProtocol.messageYjsSyncStep1) socket.write(frame(encoding.toUint8Array(reply)));
    } else if (type === MESSAGE_STATELESS) {
      client.stateless.push(decoding.readVarString(d));
    } else if (type === MESSAGE_SYNC_STATUS) {
      client.syncStatus.push(decoding.readVarInt(d) === 1);
    }
  };

  socket.on('data', (chunk: Buffer) => {
    buffer = Buffer.concat([buffer, chunk]);
    if (!upgraded) {
      const end = buffer.indexOf('\r\n\r\n');
      if (end < 0) return;
      if (!buffer.subarray(0, end).toString().startsWith('HTTP/1.1 101')) throw new Error('the upgrade was refused');
      upgraded = true;
      buffer = buffer.subarray(end + 4);
    }
    // Server frames are unmasked. A close frame (8) is recorded and deliberately not answered.
    for (;;) {
      if (buffer.length < 2) return;
      const opcode = buffer[0]! & 0x0f;
      let len = buffer[1]! & 0x7f;
      let offset = 2;
      if (len === 126) {
        if (buffer.length < 4) return;
        len = buffer.readUInt16BE(2);
        offset = 4;
      } else if (len === 127) {
        if (buffer.length < 10) return;
        len = Number(buffer.readBigUInt64BE(2));
        offset = 10;
      }
      if (buffer.length < offset + len) return;
      const payload = buffer.subarray(offset, offset + len);
      buffer = buffer.subarray(offset + len);
      client.opcodes.push(opcode);
      if (opcode === 8 && payload.length >= 2) client.closeCode = payload.readUInt16BE(0);
      if (opcode === 2) handleMessage(new Uint8Array(payload));
    }
  });

  await new Promise<void>((resolve, reject) => {
    socket.once('connect', resolve);
    socket.once('error', reject);
  });
  socket.write(
    [
      'GET /collab HTTP/1.1',
      `Host: 127.0.0.1:${port}`,
      'Upgrade: websocket',
      'Connection: Upgrade',
      `Sec-WebSocket-Key: ${randomBytes(16).toString('base64')}`,
      'Sec-WebSocket-Version: 13',
      '',
      '',
    ].join('\r\n'),
  );
  client.authenticate(token);
  const step1 = encoding.createEncoder();
  encoding.writeVarString(step1, name);
  encoding.writeVarUint(step1, MESSAGE_SYNC);
  syncProtocol.writeSyncStep1(step1, ydoc);
  socket.write(frame(encoding.toUint8Array(step1)));
  await Promise.race([synced, new Promise<void>((_, reject) => setTimeout(() => reject(new Error('the raw client never synced')), 15_000))]);
  return client;
}

/** An update that appends a paragraph with `text` to the client's copy of the document. */
export function appendParagraph(ydoc: Y.Doc, text: string): Uint8Array {
  const before = Y.encodeStateVector(ydoc);
  ydoc.transact(() => {
    const p = new Y.XmlElement('paragraph');
    p.insert(0, [new Y.XmlText(text)]);
    const fragment = ydoc.getXmlFragment('default');
    fragment.insert(fragment.length, [p]);
  });
  return Y.encodeStateAsUpdate(ydoc, before);
}
