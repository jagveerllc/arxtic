/**
 * Test helpers for the editor: a fake Hocuspocus provider, layout stubs ProseMirror needs under jsdom, and editors
 * on doc-core's schema. Not imported by application code.
 */
import type { HocuspocusProvider, HocuspocusProviderConfiguration } from '@hocuspocus/provider';
import { Editor, type AnyExtension, type JSONContent } from '@tiptap/core';
import { Awareness } from 'y-protocols/awareness';
import * as Y from 'yjs';
import { arxticExtensions, markdownToDoc } from '@arxtic/doc-core';
import type { CollabProviderFactory } from './collab/collab-session';
import type { CollabToken } from './editor-api';

/** jsdom has no layout (ProseMirror asks for rectangles when it scrolls or places menus), nor `Blob.text()`. */
export function stubLayout(): void {
  const empty = () => new DOMRect(0, 0, 0, 0);
  const rects = () => [] as unknown as DOMRectList;
  if (!Range.prototype.getClientRects) Range.prototype.getClientRects = rects;
  if (!Range.prototype.getBoundingClientRect) Range.prototype.getBoundingClientRect = empty;
  if (!document.elementFromPoint) document.elementFromPoint = () => null;
  if (!Element.prototype.scrollIntoView) Element.prototype.scrollIntoView = () => undefined;
  // jsdom's Blob has no text().
  if (!Blob.prototype.text) {
    Blob.prototype.text = function (this: Blob) {
      return new Promise<string>((resolve, reject) => {
        const reader = new FileReader();
        reader.onload = () => resolve(String(reader.result));
        reader.onerror = () => reject(reader.error);
        reader.readAsText(this);
      });
    };
  }
}

type Listener = (payload: unknown) => void;

/** Stands in for `HocuspocusProvider`: keeps its configuration so a test can play the server's part. */
export class FakeProvider {
  readonly document: Y.Doc;
  readonly awareness: Awareness;
  connects = 0;
  /** `connect()` calls the real provider ignores because its socket hasn't closed yet. */
  ignoredConnects = 0;
  disconnects = 0;
  destroyed = false;
  private socketOpen = false;
  private readonly listeners = new Map<string, Set<Listener>>();

  constructor(readonly configuration: Partial<HocuspocusProviderConfiguration>) {
    this.document = configuration.document ?? new Y.Doc();
    this.awareness = new Awareness(this.document);
  }

  on(event: string, listener: Listener): this {
    if (!this.listeners.has(event)) this.listeners.set(event, new Set());
    this.listeners.get(event)!.add(listener);
    return this;
  }

  off(event: string, listener: Listener): this {
    this.listeners.get(event)?.delete(listener);
    return this;
  }

  emit(event: string, payload: unknown): void {
    for (const listener of this.listeners.get(event) ?? []) listener(payload);
  }

  setAwarenessField(key: string, value: unknown): void {
    this.awareness.setLocalStateField(key, value);
  }

  connect(): Promise<void> {
    if (this.socketOpen) {
      this.ignoredConnects++;
    } else {
      this.connects++;
    }
    return Promise.resolve();
  }

  disconnect(): void {
    this.disconnects++;
  }

  destroy(): void {
    this.destroyed = true;
    this.awareness.destroy();
  }

  // ─── The server's part ──────────────────────────────────────────────────────

  /** Connects and syncs, as the server does after a good token (`readonly` for view and comment tokens). */
  async open(scope: 'read-write' | 'readonly' = 'read-write'): Promise<string> {
    this.configuration.onStatus?.({ status: 'connecting' as never });
    const token = await this.token();
    this.socketOpen = true;
    this.configuration.onStatus?.({ status: 'connected' as never });
    this.configuration.onAuthenticated?.({ scope });
    this.sync();
    return token;
  }

  /** The token the provider would send now (it asks for one on every connect). */
  async token(): Promise<string> {
    const token = this.configuration.token;
    return typeof token === 'function' ? ((await token()) ?? '') : (token ?? '');
  }

  sync(): void {
    this.configuration.onSynced?.({ state: true });
    this.emit('synced', { state: true });
  }

  status(status: 'connecting' | 'connected' | 'disconnected'): void {
    this.socketOpen = status === 'connected';
    this.configuration.onStatus?.({ status: status as never });
  }

  unsynced(number: number): void {
    this.configuration.onUnsyncedChanges?.({ number });
  }

  authenticationFailed(reason = 'permission-denied'): void {
    this.configuration.onAuthenticationFailed?.({ reason });
  }

  /** The server closes the connection with `code` (as the socket's close event reports it). */
  close(code: number, reason = ''): void {
    this.configuration.onClose?.({ event: { code, reason } } as never);
    this.status('disconnected');
  }

  /** A stateless message from the server. */
  stateless(payload: string): void {
    this.configuration.onStateless?.({ payload });
  }

  /** Someone else's awareness state, as the server relays it. */
  peers(states: { clientId: number; [key: string]: unknown }[]): void {
    this.configuration.onAwarenessChange?.({ states } as never);
  }
}

/** A provider factory that records the providers it makes. */
export function fakeProviders(): { factory: CollabProviderFactory; created: FakeProvider[] } {
  const created: FakeProvider[] = [];
  const factory: CollabProviderFactory = (configuration) => {
    const provider = new FakeProvider(configuration);
    created.push(provider);
    return provider as unknown as HocuspocusProvider;
  };
  return { factory, created };
}

/** A collab token whose payload carries `claims` (the signature is never checked in the browser). */
export function testToken(
  claims: Record<string, unknown> = {},
  overrides: Partial<CollabToken> = {}
): CollabToken {
  // base64url of the UTF-8 JSON, as a JWT carries it.
  const encode = (value: unknown) =>
    btoa(String.fromCharCode(...new TextEncoder().encode(JSON.stringify(value))))
      .replace(/\+/g, '-')
      .replace(/\//g, '_')
      .replace(/=+$/, '');
  const iat = Math.floor(Date.now() / 1000);
  const payload = {
    sub: 'user-1',
    name: 'Ada Lovelace',
    color: '#d1242f',
    acc: 'edit',
    doc: 'd1',
    iat,
    exp: iat + 900,
    ...claims,
  };
  return {
    token: `${encode({ alg: 'HS256', typ: 'JWT' })}.${encode(payload)}.signature`,
    url: '/collab',
    documentName: `doc:${String(payload.doc)}`,
    expiresAt: new Date((iat + 900) * 1000).toISOString(),
    ...overrides,
  };
}

/** An editor on doc-core's schema without Yjs, holding `content` (Markdown or ProseMirror JSON). */
export function testEditor(
  content: string | JSONContent,
  options: { extensions?: AnyExtension[]; editable?: boolean } = {}
): Editor {
  stubLayout();
  const element = document.createElement('div');
  document.body.append(element);
  return new Editor({
    element,
    editable: options.editable ?? true,
    extensions: [...arxticExtensions({ collaboration: false }), ...(options.extensions ?? [])],
    content: typeof content === 'string' ? markdownToDoc(content) : content,
  });
}

/** The position just inside the first text block whose text contains `text`, at the start of `text`. */
export function positionOf(editor: Editor, text: string): number {
  let found = -1;
  editor.state.doc.descendants((node, pos) => {
    if (found !== -1) return false;
    if (node.isTextblock) {
      const index = node.textContent.indexOf(text);
      if (index !== -1) found = pos + 1 + index;
      return false;
    }
    return true;
  });
  if (found === -1) throw new Error(`No text "${text}"`);
  return found;
}
