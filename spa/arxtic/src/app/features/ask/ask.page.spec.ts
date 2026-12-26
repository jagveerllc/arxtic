import { TestBed } from '@angular/core/testing';
import { Router, provideRouter, withComponentInputBinding } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { of, throwError } from 'rxjs';
import type { AppSettings } from '@/core/config';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { testProject } from '@/features/projects/testing';
import {
  AssistantApiService,
  type AssistantRun,
  type RecentQuestion,
} from '@/features/assistant/assistant-api';
import {
  FakeAssistantApi,
  RUN,
  RUN_2,
  stillRunning,
  testCited,
  testRun,
} from '@/features/assistant/testing';
import type { Workspace } from '@jagveerllc/platform/shell';
import { AskPageComponent } from './ask.page';

const DOC = '33333333-3333-4333-8333-333333333333';
const BLOCK = '44444444-4444-4444-8444-444444444444';
const PROJECT = '55555555-5555-4555-8555-555555555555';

const run = (overrides: Partial<AssistantRun> = {}): AssistantRun =>
  testRun({
    mode: 'workspace',
    prompt: 'How long is the refund window?',
    answer: 'Refunds are accepted for **30 days** [Refund policy].',
    citations: [
      testCited({
        quote: 'within 30 days of purchase',
        label: 'Refund policy',
        documentId: DOC,
        blockId: BLOCK,
      }),
    ],
    ...overrides,
  });

interface Options {
  workspace?: Partial<Workspace>;
  settings?: Partial<AppSettings>;
  recent?: RecentQuestion[];
  runs?: AssistantRun[];
}

async function render(
  url: string,
  { workspace = {}, settings, recent = [], runs = [] }: Options = {}
) {
  const api = new FakeAssistantApi();
  api.recent = recent;
  for (const r of runs) api.runs.set(r.id, r);
  TestBed.configureTestingModule({
    providers: [
      provideRouter([{ path: 'ask', component: AskPageComponent }], withComponentInputBinding()),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(settings),
      provideTestWorkspaces([testWorkspace(workspace)]),
      { provide: AssistantApiService, useValue: api },
    ],
  });
  const harness = await RouterTestingHarness.create();
  await harness.navigateByUrl(url);
  const http = TestBed.inject(HttpTestingController);
  const settle = async () => {
    harness.detectChanges();
    await harness.fixture.whenStable();
    harness.detectChanges();
  };
  await settle();
  for (const request of http.match('/api/workspaces/acme/projects'))
    request.flush([testProject({ id: PROJECT, name: 'Support' })]);
  await settle();
  const element = harness.routeNativeElement as HTMLElement;
  const find = <T extends HTMLElement = HTMLElement>(testId: string) =>
    element.querySelector<T>(`[data-testid="${testId}"]`);
  const all = (testId: string) =>
    Array.from(element.querySelectorAll<HTMLElement>(`[data-testid="${testId}"]`));
  const router = TestBed.inject(Router);
  const type = async (text: string) => {
    const input = find<HTMLTextAreaElement>('assistant-input')!;
    input.value = text;
    input.dispatchEvent(new Event('input'));
    await settle();
  };
  const key = async (init: KeyboardEventInit) => {
    find('assistant-input')!.dispatchEvent(
      new KeyboardEvent('keydown', { bubbles: true, cancelable: true, ...init })
    );
    await settle();
  };
  const questions = () => all('assistant-turn').map((turn) => turn.getAttribute('aria-label'));
  return { api, settle, find, all, router, type, key, questions };
}

describe('AskPageComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('asks the question in the URL at once, then shows the answer and its sources', async () => {
    const view = await render('/ask?q=How%20long%20is%20the%20refund%20window%3F&ask=1');

    expect(view.api.asks).toEqual([{ question: 'How long is the refund window?' }]);
    expect(view.find('assistant-turn')!.textContent).toContain('How long is the refund window?');
    // Once started, the URL names the question, so a reload or Back doesn't ask it again.
    await view.settle();
    expect(view.router.url).toBe(`/ask?run=${RUN}`);

    view.api.finish(RUN, run());
    await view.settle();
    expect(view.find('assistant-answer')!.querySelector('strong')!.textContent).toBe('30 days');
    const sources = view.find('assistant-sources')!;
    expect(sources.querySelector('a')!.getAttribute('href')).toBe(
      `/w/acme/d/${DOC}?block=${BLOCK}`
    );
    expect(sources.textContent).toContain('within 30 days of purchase');
  });

  it('fills the box from the URL without asking, and asks on Enter but not Shift+Enter', async () => {
    const view = await render('/ask?q=refunds');

    expect(view.find<HTMLTextAreaElement>('assistant-input')!.value).toBe('refunds');
    expect(view.api.asks).toEqual([]);

    await view.key({ key: 'Enter', shiftKey: true });
    expect(view.api.asks).toEqual([]);
    await view.key({ key: 'Enter' });
    expect(view.api.asks).toEqual([{ question: 'refunds' }]);
    expect(view.find<HTMLTextAreaElement>('assistant-input')!.value).toBe('');
  });

  it('continues the conversation with a follow-up, in the project chosen', async () => {
    const view = await render('/ask');
    await view.type('How long is the refund window?');
    await view.key({ key: 'Enter' });
    view.api.finish(RUN, run());
    await view.settle();

    view.api.answers.push(of({ runId: RUN_2 }));
    const select = view.find<HTMLSelectElement>('ask-project')!;
    select.value = PROJECT;
    select.dispatchEvent(new Event('change'));
    await view.type('And for annual plans?');
    await view.key({ key: 'Enter' });

    expect(view.api.asks[1]).toEqual({
      question: 'And for annual plans?',
      projectId: PROJECT,
      previousRunId: RUN,
    });
    expect(view.all('assistant-turn').length).toBe(2);
    expect(view.find('assistant-input')!.getAttribute('placeholder')).toBe(
      'Ask a follow-up question'
    );
  });

  it('shows a question from the URL with the ones it followed, without asking', async () => {
    const first = run({ id: RUN, prompt: 'How long is the refund window?' });
    const second = run({
      id: RUN_2,
      prompt: 'And for annual plans?',
      previousRunId: RUN,
      answer: 'Also 30 days.',
      citations: [],
    });
    const view = await render(`/ask?run=${RUN_2}`, { runs: [first, second] });

    expect(view.api.asks).toEqual([]);
    expect(view.questions()).toEqual(['How long is the refund window?', 'And for annual plans?']);
    expect(view.all('assistant-answer').length).toBe(2);
  });

  it('follows a question from the URL that is still running', async () => {
    const view = await render(`/ask?run=${RUN}`, {
      runs: [run({ status: 'Running', answer: null, citations: [], stepLog: [] })],
    });
    expect(view.find('assistant-stop')).not.toBeNull();

    view.api.finish(RUN, run());
    await view.settle();
    expect(view.find('assistant-answer')).not.toBeNull();
  });

  it("drops a question in the URL that can't be read", async () => {
    const view = await render(`/ask?run=${RUN}`);
    await view.settle();

    expect(view.router.url).toBe('/ask');
    expect(view.find('ask-idle')).not.toBeNull();
  });

  it("lists the person's recent questions, each opening its answer", async () => {
    const recent: RecentQuestion[] = [
      {
        runId: RUN,
        question: 'How long is the refund window?',
        projectId: null,
        previousRunId: null,
        status: 'Succeeded',
        createdAt: '2026-12-10T00:00:00Z',
      },
    ];
    const view = await render('/ask', { recent });

    const link = view.find<HTMLAnchorElement>('ask-recent-question')!;
    expect(link.textContent).toBe('How long is the refund window?');
    expect(link.getAttribute('href')).toBe(`/ask?run=${RUN}`);
  });

  it('follows the question a 429 says is still running', async () => {
    const view = await render('/ask', {
      runs: [
        run({
          id: RUN_2,
          prompt: 'Earlier question',
          status: 'Running',
          answer: null,
          citations: [],
        }),
      ],
    });
    view.api.answers.push(throwError(() => stillRunning(RUN_2)));
    await view.type('Another question');
    await view.key({ key: 'Enter' });

    expect(view.questions()).toEqual(['Earlier question']);
    expect(view.find('assistant-stop')).not.toBeNull();
  });

  it.each<[string, Options, string]>([
    ['Viewers', { workspace: { role: 'Viewer' } }, 'Viewer'],
    ['a server with answers off', { settings: { answers: false } }, 'turned off on this server'],
    ['a server with AI off', { settings: { ai: { models: [] } } }, 'AI generation is turned off'],
    [
      'a plan without AI',
      { workspace: { entitlements: { tier: 'free', features: [], limits: {}, included: true } } },
      "isn't included",
    ],
  ])('says why %s can’t ask, and asks nothing', async (_who, options, reason) => {
    const view = await render('/ask?q=refunds&ask=1', options);

    expect(view.find('ask-unavailable')!.textContent).toContain(reason);
    expect(view.find('assistant-input')).toBeNull();
    expect(view.api.asks).toEqual([]);
  });
});
