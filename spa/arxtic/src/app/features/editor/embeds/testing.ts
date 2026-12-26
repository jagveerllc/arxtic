/**
 * Test helpers for embeds (CONTRACTS C42.7): an editor on doc-core's schema with the SPA's node views, inside a page
 * stand-in that provides the embeds store as the editor page does. Not imported by application code.
 */
import { Component, Injector, inject, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { HttpClient, provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Editor, type JSONContent } from '@tiptap/core';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { documentExtensions } from '../editor-setup';
import { EDITOR_DOCUMENT_API, type EditorDocumentApi } from '../editor-document-api';
import { ImmediateFocus } from '../extensions/focus';
import { SuggestionMenu } from '../menus/suggestion-menu';
import { EDITOR_EDITABLE } from '../node-views/editable';
import { ImageCache } from '../node-views/image-cache';
import { stubLayout } from '../testing';
import type { SectionEmbedView } from './embeds-api';
import { EmbedsStore } from './embeds.store';

export const HOST = 'd1';
export const SECTION = '4d1a2f3e-5b6c-4d7e-8f9a-0b1c2d3e4f5a';
export const SOURCE = '9a8b7c6d-5e4f-4a3b-8c2d-1e0f9a8b7c6d';
export const FILE = '1f2e3d4c-5b6a-4978-8a9b-0c1d2e3f4a5b';
export const EMBED_BLOCK = 'e0e0e0e0-1111-4222-8333-444455556666';
export const embedUrl = (sectionId = SECTION, base = '/api/workspaces/acme') =>
  `${base}/documents/${HOST}/embeds/${sectionId}`;

export function testEmbedView(overrides: Partial<SectionEmbedView> = {}): SectionEmbedView {
  return {
    sectionId: SECTION,
    status: 'ok',
    reason: null,
    title: 'Plans',
    content: [
      {
        type: 'paragraph',
        attrs: { id: 'a1' },
        content: [{ type: 'text', text: 'Starter is $15 a month.' }],
      },
    ],
    renderHash: 'r1',
    lastChangedAt: '2026-11-20T10:00:00Z',
    source: { documentId: SOURCE, title: 'Pricing source', url: `/w/acme/d/${SOURCE}` },
    pollSeconds: 30,
    ...overrides,
  };
}

export const paragraph = (id: string, text: string): JSONContent => ({
  type: 'paragraph',
  attrs: { id },
  content: text ? [{ type: 'text', text }] : [],
});

export const embed = (sectionId = SECTION, attrs: Record<string, unknown> = {}): JSONContent => ({
  type: 'sectionEmbed',
  attrs: { id: EMBED_BLOCK, sectionId, ...attrs },
});

export const doc = (...content: JSONContent[]): JSONContent => ({ type: 'doc', content });

@Component({
  selector: 'app-embed-host',
  standalone: true,
  template: '',
  providers: [
    ImageCache,
    EmbedsStore,
    { provide: EDITOR_EDITABLE, useFactory: () => signal(true) },
  ],
})
export class EmbedHostComponent {
  readonly injector = inject(Injector);
  readonly editable = inject(EDITOR_EDITABLE);
  readonly store = inject(EmbedsStore);
}

const editors: Editor[] = [];

export interface EmbedSetupOptions {
  editable?: boolean;
  /** A guest's document API (`/api/shared/…`) instead of the workspace's. */
  shared?: boolean;
  attach?: boolean;
}

/** A guest's routes, as the guest shell provides them: `/api/shared/…`, signing through the document's own route. */
export function sharedDocumentApi(): Partial<EditorDocumentApi> {
  const http = inject(HttpClient);
  return {
    scope: 'shared',
    routesBase: () => '/api/shared',
    signFiles: (documentId, fileIds) =>
      http.post<{ urls: Record<string, string> }>(
        `/api/shared/documents/${documentId}/files/sign`,
        { fileIds }
      ),
  };
}

export function setupEmbeds(content: JSONContent, options: EmbedSetupOptions = {}) {
  stubLayout();
  const editable = options.editable ?? true;
  TestBed.configureTestingModule({
    imports: [EmbedHostComponent],
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces([testWorkspace()]),
      ...(options.shared ? [{ provide: EDITOR_DOCUMENT_API, useFactory: sharedDocumentApi }] : []),
    ],
  });
  const host = TestBed.createComponent(EmbedHostComponent);
  host.componentInstance.editable.set(editable);
  if (options.attach ?? true) host.componentInstance.store.attach(HOST);
  const element = document.createElement('div');
  document.body.append(element);
  const editor = new Editor({
    element,
    editable,
    extensions: [
      ...documentExtensions({
        injector: host.componentInstance.injector,
        editable,
        mentionItems: () => [],
        menus: {
          slash: new SuggestionMenu('s'),
          mention: new SuggestionMenu('m'),
          emoji: new SuggestionMenu('e'),
        },
      }),
      ImmediateFocus,
    ],
    content,
  });
  editors.push(editor);
  const http = TestBed.inject(HttpTestingController);
  const settle = async () => {
    await new Promise((r) => setTimeout(r, 0));
    TestBed.tick();
    await host.whenStable();
    await new Promise((r) => setTimeout(r, 0));
    TestBed.tick();
  };
  const q = <T extends Element = HTMLElement>(testId: string) =>
    element.querySelector<T>(`[data-testid="${testId}"]`);
  return { editor, element, store: host.componentInstance.store, http, settle, q, host };
}

export function cleanupEmbeds(): void {
  for (const editor of editors.splice(0)) {
    if (!editor.isDestroyed) editor.destroy();
  }
  document.body.replaceChildren();
}
