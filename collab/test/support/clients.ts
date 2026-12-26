// Collab tokens as the API signs them (C6), and browser-like clients: a HocuspocusProvider on a Y.Doc.
import { randomUUID } from 'node:crypto';
import { HocuspocusProvider } from '@hocuspocus/provider';
import { SignJWT } from 'jose';
import * as Y from 'yjs';
import type { Node as PMNode } from '@tiptap/pm/model';
import { yDocToNode } from '@arxtic/doc-core';
import { TEST_WORKSPACE, TOKEN_SECRET } from './service.js';

export interface TokenOptions {
  doc: string;
  sub?: string;
  ws?: string;
  acc?: 'view' | 'comment' | 'edit' | string;
  name?: string;
  color?: string;
  iss?: string;
  aud?: string;
  /** Seconds since the epoch. */
  iat?: number;
  /** `iat_ms`, milliseconds since the epoch (the API's tokens have it): now by default, or `iat` in milliseconds. */
  iatMs?: number;
  exp?: number;
  secret?: string;
  omit?: string[];
  /** More claims (`gst`, or odd values). */
  extra?: Record<string, unknown>;
}

export async function collabToken(o: TokenOptions): Promise<string> {
  const nowMs = o.iatMs ?? (o.iat !== undefined ? o.iat * 1000 : Date.now());
  const now = Math.floor(nowMs / 1000);
  const claims: Record<string, unknown> = {
    iat_ms: nowMs,
    sub: o.sub ?? randomUUID(),
    doc: o.doc,
    ws: o.ws ?? TEST_WORKSPACE,
    acc: o.acc ?? 'edit',
    name: o.name ?? 'Ada',
    color: o.color ?? '#2563eb',
    jti: randomUUID(),
    ...o.extra,
  };
  for (const key of o.omit ?? []) delete claims[key];
  const jwt = new SignJWT(claims).setProtectedHeader({ alg: 'HS256', typ: 'JWT' });
  if (!o.omit?.includes('iss')) jwt.setIssuer(o.iss ?? 'arxtic-api');
  if (!o.omit?.includes('aud')) jwt.setAudience(o.aud ?? 'arxtic-collab');
  if (!o.omit?.includes('iat')) jwt.setIssuedAt(o.iat ?? now);
  if (!o.omit?.includes('exp')) jwt.setExpirationTime(o.exp ?? (o.iat ?? now) + 900);
  return jwt.sign(new TextEncoder().encode(o.secret ?? TOKEN_SECRET));
}

export interface Client {
  provider: HocuspocusProvider;
  ydoc: Y.Doc;
  /** authenticated scope ('read-write' or 'read-only'), or the failure reason. */
  result: { authenticated?: string; failed?: string };
  node(): PMNode;
  tokenCalls: number;
  /** The codes of the closes the provider saw (Hocuspocus's close message is 1000, then the socket's own code). */
  closes: number[];
  close(): void;
}

/** Connects and waits until synced, or until authentication fails (then `result.failed` is set). */
export async function connect(
  wsUrl: string,
  documentId: string,
  token: string | (() => Promise<string>),
  opts: { name?: string; timeoutMs?: number } = {},
): Promise<Client> {
  const ydoc = new Y.Doc();
  const client = { ydoc, result: {}, tokenCalls: 0, closes: [] as number[] } as Client;
  const tokenFn = async () => {
    client.tokenCalls++;
    return typeof token === 'function' ? token() : token;
  };
  const settled = new Promise<void>((resolve) => {
    client.provider = new HocuspocusProvider({
      url: wsUrl,
      name: opts.name ?? `doc:${documentId}`,
      document: ydoc,
      token: tokenFn,
      onAuthenticated: ({ scope }) => {
        client.result.authenticated = scope;
      },
      onAuthenticationFailed: ({ reason }) => {
        client.result.failed = reason;
        resolve();
      },
      onSynced: () => resolve(),
      onClose: ({ event }) => {
        client.closes.push(event.code);
      },
    });
  });
  const timeout = new Promise<void>((_, reject) =>
    setTimeout(() => reject(new Error('the client neither synced nor failed authentication')), opts.timeoutMs ?? 20_000),
  );
  await Promise.race([settled, timeout]);
  client.node = () => yDocToNode(ydoc);
  client.close = () => {
    client.provider.destroy();
  };
  return client;
}

/** Polls until `check` passes (or throws its last error after the timeout). */
export async function eventually<T>(check: () => T | Promise<T>, timeoutMs = 15_000, intervalMs = 50): Promise<T> {
  const deadline = Date.now() + timeoutMs;
  for (;;) {
    try {
      return await check();
    } catch (e) {
      if (Date.now() > deadline) throw e;
      await new Promise((r) => setTimeout(r, intervalMs));
    }
  }
}

/** Appends text to the document's first paragraph, as a person typing at its end would. */
export function typeInFirstParagraph(ydoc: Y.Doc, text: string): void {
  const fragment = ydoc.getXmlFragment('default');
  const find = (el: Y.XmlFragment | Y.XmlElement): Y.XmlText | null => {
    for (const child of el.toArray()) {
      if (child instanceof Y.XmlElement) {
        if (child.nodeName === 'paragraph') {
          const t = child.toArray().find((c) => c instanceof Y.XmlText) as Y.XmlText | undefined;
          if (t) return t;
          const created = new Y.XmlText();
          child.insert(0, [created]);
          return created;
        }
        const nested = find(child);
        if (nested) return nested;
      }
    }
    return null;
  };
  ydoc.transact(() => {
    const t = find(fragment);
    if (!t) throw new Error('no paragraph to type in');
    t.insert(t.length, text);
  });
}
