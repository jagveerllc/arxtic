import { HttpErrorResponse } from '@angular/common/http';
import { type Provider, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap } from '@angular/router';
import { Subject, of, throwError } from 'rxjs';
import type { Suggestion } from '@/api/sections';
import { SectionsApiService } from '@/core/services/sections-api';
import { SourcesApiService } from '@/core/services/sources-api';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { AssistantApiService, type SectionProposal } from '@/features/assistant/assistant-api';
import {
  FakeAssistantApi,
  RUN,
  RUN_2,
  stillRunning,
  testCited,
  testRun,
} from '@/features/assistant/testing';
import { LiveSectionsStore } from '../live-sections/live-sections.store';
import { AssistantStore } from './assistant.store';

const DOC = 'd1d1d1d1-0000-4000-8000-000000000001';
const DOC_2 = 'd2d2d2d2-0000-4000-8000-000000000002';
const BLOCK = 'b1b1b1b1-0000-4000-8000-000000000001';

const opened = (assistantRun: string): Provider => ({
  provide: ActivatedRoute,
  useValue: { snapshot: { queryParamMap: convertToParamMap({ assistantRun }) } },
});

function setup(...extra: Provider[]) {
  const api = new FakeAssistantApi();
  const sections = { create: vi.fn((..._: unknown[]) => of({ id: 'section-1' })) };
  const sources = {
    create: vi.fn((..._: unknown[]) => of({ id: `source-${sources.create.mock.calls.length}` })),
  };
  const live = {
    document: signal({ projectId: 'p1' }),
    suggestion: (id?: string | null) => (id ? ({ id } as Suggestion) : undefined),
    resolve: vi.fn(() => Promise.resolve(true)),
    loadSuggestions: vi.fn(() => Promise.resolve()),
  };
  TestBed.configureTestingModule({
    providers: [
      AssistantStore,
      provideSettings(),
      provideTestWorkspaces(),
      { provide: AssistantApiService, useValue: api },
      { provide: SectionsApiService, useValue: sections },
      { provide: SourcesApiService, useValue: sources },
      { provide: LiveSectionsStore, useValue: live },
      ...extra,
    ],
  });
  const store = TestBed.inject(AssistantStore);
  store.attach(DOC);
  const last = () => store.turns().at(-1)!;
  return { store, api, sections, sources, live, last };
}

describe('AssistantStore', () => {
  afterEach(() => vi.useRealTimers());

  it('shows the steps as they come, then the answer with its sources', () => {
    const { store, api, live, last } = setup();
    store.send('ask', 'What does Starter cost?', []);
    expect(last()).toMatchObject({ question: 'What does Starter cost?', state: 'running' });
    api.step(RUN, 'Reading the document');
    api.step(RUN, 'Reading the pricing page');
    expect(last().steps).toHaveLength(2);

    api.finish(
      RUN,
      testRun({
        allowedLinks: ['https://acme.example/'],
        citations: [
          testCited({ documentId: DOC, blockId: BLOCK }),
          testCited({ documentId: DOC_2, label: 'Plans' }),
          testCited({ label: 'Pricing page', url: 'https://acme.example/', verified: false }),
          testCited({ label: 'Odd', url: 'javascript:alert(1)' }),
        ],
      })
    );
    const quote = 'Starter is $12';
    expect(last()).toMatchObject({
      state: 'done',
      answer: 'Starter costs **$12**.',
      allowedLinks: ['https://acme.example/'],
    });
    expect(last().sources).toEqual([
      {
        label: 'This document',
        link: ['/w', 'acme', 'd', DOC],
        queryParams: { block: BLOCK },
        quote,
        unverified: false,
      },
      { label: 'Plans', link: ['/w', 'acme', 'd', DOC_2], quote, unverified: false },
      { label: 'Pricing page', href: 'https://acme.example/', quote, unverified: true },
      { label: 'Odd', quote, unverified: false },
    ]);
    expect(live.loadSuggestions).toHaveBeenCalled();
  });

  it('reads the run once a second when its stream fails, until it ends', async () => {
    vi.useFakeTimers();
    const { store, api, last } = setup();
    store.send('ask', 'What changed?', []);
    api.runs.set(
      RUN,
      testRun({ status: 'Running', stepLog: [{ tool: 'search', label: 'Searched' }] })
    );
    api.streams.get(RUN)!.error(new Error('buffered by a proxy'));
    expect(last().steps).toEqual([]);
    await vi.advanceTimersByTimeAsync(1000);
    expect(last().steps).toMatchObject([{ label: 'Searched' }]);
    expect(store.running()).toBe(true);

    api.runs.set(RUN, testRun());
    await vi.advanceTimersByTimeAsync(1000);
    expect(last().state).toBe('done');
    expect(store.running()).toBe(false);
  });

  it('keeps a request that failed, with the reason, and sends it again', () => {
    const { store, api, last } = setup();
    api.answers.push(
      throwError(() => new HttpErrorResponse({ status: 402, error: { detail: 'No usage left.' } }))
    );
    store.send('refine', 'Shorter', ['b1']);
    expect(last()).toMatchObject({ state: 'failed', error: 'No usage left.' });

    store.retry(last(), ['b2']);
    expect(store.turns()).toHaveLength(1);
    expect(api.asks[1]).toEqual({
      mode: 'refine',
      prompt: 'Shorter',
      selection: { blocks: ['b2'] },
    });
    // Its run can't be read any more.
    api.streams.get(RUN)!.complete();
    expect(last().state).toBe('failed');
  });

  it('continues the last answer when asking, not after a refinement', () => {
    const { store, api } = setup();
    store.send('check', 'Check it', ['b1']);
    expect(api.asks[0]).toEqual({ mode: 'check', prompt: 'Check it' });
    api.finish(RUN, testRun({ mode: 'check' }));
    api.answers.push(of({ runId: RUN_2 }));
    store.send('refine', 'Shorter', ['b1']);
    api.finish(RUN_2, testRun({ id: RUN_2, mode: 'refine' }));

    store.send('ask', 'Only the first', []);
    expect(api.asks[2]).toEqual({ mode: 'ask', prompt: 'Only the first', previousRunId: RUN });
  });

  it('sends nothing while a request runs, and Stop cancels it', () => {
    const { store, api, last } = setup();
    store.stop();
    expect(api.cancels).toEqual([]);
    store.send('ask', 'One', []);
    store.send('ask', 'Two', []);
    expect(api.asks).toHaveLength(1);
    store.stop();
    expect(api.cancels).toEqual([RUN]);
    api.finish(RUN, testRun({ status: 'Cancelled', answer: null }));
    expect(last().state).toBe('stopped');
  });

  it('follows nothing of a conversation it started over', () => {
    const { store, api } = setup();
    const late = new Subject<{ runId: string }>();
    api.answers.push(late);
    store.send('ask', 'One', []);
    store.clear();
    late.next({ runId: RUN });
    expect(store.turns()).toEqual([]);
    expect(api.streams.size).toBe(0);

    store.send('ask', 'Two', []);
    store.attach(DOC_2);
    expect(api.streams.get(RUN)!.observed).toBe(false);
    expect(store.turns()).toEqual([]);
  });

  it('follows the request a 429 says still runs on this document, not one on another', () => {
    const { store, api, last } = setup();
    api.runs.set(RUN_2, testRun({ id: RUN_2, status: 'Running', prompt: 'In another tab' }));
    api.answers.push(throwError(() => stillRunning(RUN_2, DOC)));
    store.send('ask', 'Again', []);
    expect(store.turns()).toHaveLength(1);
    expect(last()).toMatchObject({ question: 'In another tab', runId: RUN_2, state: 'running' });

    store.clear();
    api.answers.push(throwError(() => stillRunning(RUN_2, DOC_2)));
    store.send('ask', 'Again', []);
    expect(last()).toMatchObject({ question: 'Again', state: 'failed' });
  });

  it("shows the run that drafted the document, and later the person's running request, each once", () => {
    const { store, api, last } = setup(opened(RUN));
    api.runs.set(RUN, testRun({ mode: 'draft', prompt: 'A note', createdDocumentId: DOC }));
    api.inProgress = testRun({ id: RUN_2, status: 'Running' });
    store.shown();
    expect(last()).toMatchObject({ question: 'A note', state: 'done' });
    expect(api.runningReads).toBe(0);

    store.clear();
    store.shown();
    expect(last()).toMatchObject({ runId: RUN_2, state: 'running' });
    store.clear();
    store.shown();
    expect(store.turns()).toEqual([]);
    expect(api.runningReads).toBe(1);
  });

  it.each(['../../admin', RUN])(
    'shows nothing for a link to a run that is not this document’s (%s)',
    (id) => {
      const { store, api } = setup(opened(id));
      api.runs.set(RUN, testRun({ mode: 'draft', createdDocumentId: DOC_2 }));
      store.shown();
      expect(store.turns()).toEqual([]);
    }
  );

  it('decides about its suggestion as the Changes panel does', async () => {
    const { store, api, live, last } = setup();
    store.send('refine', 'Shorter', ['b1']);
    api.finish(RUN, testRun({ mode: 'refine', suggestionId: 's1' }));
    live.resolve.mockResolvedValueOnce(false);
    await store.decide(last(), 'accept');
    expect(last().decided).toBeNull();
    await store.decide(last(), 'reject');
    expect(live.resolve).toHaveBeenLastCalledWith({ id: 's1' }, 'reject');
    expect(last().decided).toBe('reject');
  });

  it('creates a proposed section with its sources, and a failure leaves it ready to try again', async () => {
    const { store, api, sections, sources, last } = setup();
    store.send('suggest_sections', 'Find some', []);
    api.finish(RUN, testRun({ mode: 'suggest_sections' }));
    const proposal: SectionProposal = {
      title: 'Pricing',
      instruction: 'Keep the prices current.',
      mode: 'KeepCurrent',
      blocks: ['b1'],
      sources: [
        { sourceId: 'existing', url: null },
        { sourceId: null, url: 'https://acme.example/pricing' },
        { sourceId: null, url: 'not a url' },
      ],
    };

    sections.create.mockReturnValueOnce(throwError(() => new HttpErrorResponse({ status: 402 })));
    await store.createSection(last(), 0, proposal);
    expect([...last().created, ...last().creating]).toEqual([]);

    await store.createSection(last(), 0, proposal);
    expect([...last().created]).toEqual([0]);
    // The second try uses the sources the first one added.
    expect(sources.create.mock.calls).toEqual([
      [
        'p1',
        {
          connectorType: 'WebPage',
          name: 'acme.example',
          connectionConfig: JSON.stringify({ url: 'https://acme.example/pricing' }),
        },
      ],
      ['p1', expect.objectContaining({ name: 'not a url' })],
    ]);
    expect(sections.create).toHaveBeenLastCalledWith(DOC, {
      title: 'Pricing',
      instruction: 'Keep the prices current.',
      mode: 'KeepCurrent',
      inputs: ['existing', 'source-1', 'source-2'].map((sourceId) => ({
        kind: 'Source',
        sourceId,
      })),
      placement: { wrapBlocks: ['b1'] },
    });
  });
});
