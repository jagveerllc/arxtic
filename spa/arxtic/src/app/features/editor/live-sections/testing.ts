/**
 * Test data and helpers for the live section UI: sections, suggestions, a job stream the test plays, and an editor
 * page stand-in that provides the store as the editor page does. Not imported by application code.
 */
import { Component, Injector, inject, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Editor, type JSONContent } from '@tiptap/core';
import type { Workspace } from '@jagveerllc/platform/shell';
import { Subject, type Observable } from 'rxjs';
import { JobStreams } from '@/core/services/job-streams';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { testDocumentDetail } from '@/features/projects/testing';
import type { DocumentDetail } from '@/api/documents';
import type { Citation, JobUpdate, LiveSection, Suggestion, SuggestionEdit } from '@/api/sections';
import { documentExtensions } from '../editor-setup';
import { ImmediateFocus } from '../extensions/focus';
import { SuggestionMenu } from '../menus/suggestion-menu';
import { EDITOR_EDITABLE } from '../node-views/editable';
import { ImageCache } from '../node-views/image-cache';
import { stubLayout } from '../testing';
import { LIVE_POLL_INTERVALS, LiveSectionsStore } from './live-sections.store';

export const SECTION = '7d1c0a52-5b0e-4a51-9a39-0c6f7c0f2a11';
export const SECTION_2 = '8e2d1b63-6c1f-4b62-8a4a-1d7f8d1f3b22';
export const SUGGESTION = '11111111-2222-4333-8444-555555555555';
export const SUGGESTION_2 = '22222222-3333-4444-8555-666666666666';
export const BLOCK = '0a0a0a0a-0000-4000-8000-000000000001';
export const BLOCK_2 = '0a0a0a0a-0000-4000-8000-000000000002';
export const BLOCK_3 = '0a0a0a0a-0000-4000-8000-000000000003';

export function testSection(overrides: Partial<LiveSection> = {}): LiveSection {
  return {
    id: SECTION,
    documentId: 'd1',
    title: 'Pricing',
    instruction: "A table of Acme's plans",
    mode: 'KeepCurrent',
    changes: 'AskFirst',
    rhythm: { kind: 'OnChange', timezone: 'UTC' },
    addPosition: 'Top',
    status: 'Active',
    state: 'UpToDate',
    stateReason: null,
    nextRunAt: null,
    inputs: [
      {
        kind: 'Source',
        sourceId: 'source-1',
        sectionId: null,
        name: 'Acme pricing',
        enabled: true,
      },
    ],
    checkedAt: '2026-11-04T10:00:00Z',
    lastChangedAt: '2026-11-04T10:00:00Z',
    pendingSuggestionIds: [],
    ...overrides,
  };
}

export function testCitation(overrides: Partial<Citation> = {}): Citation {
  return {
    sourceId: 'source-1',
    sectionId: null,
    name: 'Acme pricing',
    quote: 'Starter $15/mo',
    url: 'https://acme.example/pricing',
    fetchedAt: '2026-11-04T09:00:00Z',
    verified: true,
    ...overrides,
  };
}

export function testEdit(overrides: Partial<SuggestionEdit> = {}): SuggestionEdit {
  return {
    block: BLOCK,
    op: 'replace',
    verdict: 'Ok',
    reasons: [],
    citations: [testCitation()],
    status: 'Pending',
    blocks: [overrides.block ?? BLOCK],
    conflictReason: null,
    ...overrides,
  };
}

export function testSuggestion(overrides: Partial<Suggestion> = {}): Suggestion {
  return {
    id: SUGGESTION,
    documentId: 'd1',
    sectionId: SECTION,
    author: { kind: 'Section', userId: null, name: 'Arxtic' },
    summary: 'Starter plan price rose from $12 to $15 per month.',
    status: 'Pending',
    createdAt: '2026-11-04T10:00:00Z',
    resolvedAt: null,
    resolvedBy: null,
    edits: [testEdit()],
    blocks: [BLOCK],
    ...overrides,
  };
}

const text = (value: string, marks?: JSONContent['marks']): JSONContent => ({
  type: 'text',
  text: value,
  ...(marks ? { marks } : {}),
});

/** A paragraph with an ID, optionally with a suggestion's `$12` → `$15` in it. */
export function paragraph(id: string, value: string, suggestionId?: string): JSONContent {
  const content = suggestionId
    ? [
        text(`${value} `),
        text('$12', [{ type: 'suggestionDelete', attrs: { suggestionId } }]),
        text('$15', [{ type: 'suggestionInsert', attrs: { suggestionId } }]),
      ]
    : [text(value)];
  return { type: 'paragraph', attrs: { id }, content };
}

export function liveSection(sectionId: string, ...content: JSONContent[]): JSONContent {
  return {
    type: 'liveSection',
    attrs: { sectionId, id: `${sectionId.slice(0, 8)}-0000-4000-8000-00000000000f` },
    content,
  };
}

export const doc = (...content: JSONContent[]): JSONContent => ({ type: 'doc', content });

/** A job the test plays: `emit('calling_llm')`, then `end('succeeded', { suggestionId })`. */
export class FakeJobStreams {
  readonly streams = new Map<string, Subject<JobUpdate>>();

  follow(jobId: string): Observable<JobUpdate> {
    const subject = new Subject<JobUpdate>();
    this.streams.set(jobId, subject);
    return subject.asObservable();
  }

  emit(jobId: string, event: JobUpdate['event'], data: Partial<JobUpdate['data']> = {}): void {
    this.streams.get(jobId)?.next({
      event,
      data: {
        jobId,
        kind: 'RunSection',
        sectionId: null,
        runId: null,
        suggestionId: null,
        message: null,
        progress: null,
        ...data,
      },
    });
  }

  end(jobId: string, event: JobUpdate['event'], data: Partial<JobUpdate['data']> = {}): void {
    this.emit(jobId, event, data);
    this.streams.get(jobId)?.complete();
  }
}

/** Gives the node views the page's injector: the store, the image cache and whether editing is on. */
@Component({
  selector: 'app-live-host',
  standalone: true,
  template: '',
  providers: [
    ImageCache,
    LiveSectionsStore,
    { provide: EDITOR_EDITABLE, useFactory: () => signal(true) },
  ],
})
export class LiveHostComponent {
  readonly injector = inject(Injector);
  readonly editable = inject(EDITOR_EDITABLE);
  readonly store = inject(LiveSectionsStore);
}

export interface LiveSetupOptions {
  editable?: boolean;
  document?: Partial<DocumentDetail>;
  workspace?: Partial<Workspace>;
  ai?: boolean;
  /** Attach the store to the editor (the live layer does this on the page). */
  attach?: boolean;
  /** Polling intervals; slow enough by default that tests never see a poll. */
  poll?: { running: number; idle: number };
}

const editors: Editor[] = [];

/** Destroys the editors {@link setupLive} made (call it in `afterEach`, before the test module goes). */
export function cleanupLive(): void {
  for (const editor of editors.splice(0)) if (!editor.isDestroyed) editor.destroy();
  document.body.innerHTML = '';
}

/** An editor on the page's extensions, with the store provided as the editor page provides it. */
export function setupLive(content: JSONContent, options: LiveSetupOptions = {}) {
  stubLayout();
  const jobs = new FakeJobStreams();
  const editable = options.editable ?? true;
  TestBed.configureTestingModule({
    imports: [LiveHostComponent],
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(options.ai === false ? { ai: { models: [] } } : {}),
      provideTestWorkspaces([testWorkspace(options.workspace)]),
      { provide: JobStreams, useValue: jobs },
      {
        provide: LIVE_POLL_INTERVALS,
        useValue: options.poll ?? { running: 60_000, idle: 600_000 },
      },
    ],
  });
  const host = TestBed.createComponent(LiveHostComponent);
  host.componentInstance.editable.set(editable);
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
      // As the editor page has it: focus() takes the focus at once.
      ImmediateFocus,
    ],
    content,
  });
  editors.push(editor);
  const store = host.componentInstance.store;
  const documentDetail = testDocumentDetail({ id: 'd1', ...options.document });
  if (options.attach ?? true) store.attach(editor, documentDetail);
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
  return { editor, element, store, http, jobs, settle, q, host, document: documentDetail };
}

export const SECTIONS_URL = '/api/workspaces/acme/documents/d1/sections';
export const SUGGESTIONS_URL = '/api/workspaces/acme/documents/d1/suggestions';
export const sectionUrl = (id: string) => `/api/workspaces/acme/sections/${id}`;
