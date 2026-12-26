import { Component, Injector, inject, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Editor, type JSONContent } from '@tiptap/core';
import { JobStreams } from '@/core/services/job-streams';
import { ToastService } from '@jagveerllc/platform/ui';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { testDocumentDetail, testSource } from '@/features/projects/testing';
import type { Source } from '@/api/types';
import { documentExtensions } from '../editor-setup';
import { SuggestionMenu } from '../menus/suggestion-menu';
import { EDITOR_EDITABLE } from '../node-views/editable';
import { ImageCache } from '../node-views/image-cache';
import { stubLayout } from '../testing';
import {
  LIVE_POLL_INTERVALS,
  LiveSectionsStore,
  REVEAL_MS,
} from '../live-sections/live-sections.store';
import {
  BLOCK,
  BLOCK_2,
  FakeJobStreams,
  SECTION,
  SECTION_2,
  SECTIONS_URL,
  doc,
  liveSection,
  paragraph,
  testSection,
} from '../live-sections/testing';
import { AFTER_CHECK_MS, SourcesPanelComponent, nextCheckLabel } from './sources-panel';

@Component({
  selector: 'app-sources-host',
  standalone: true,
  imports: [SourcesPanelComponent],
  providers: [
    ImageCache,
    LiveSectionsStore,
    { provide: EDITOR_EDITABLE, useFactory: () => signal(true) },
  ],
  template: `<app-sources-panel />`,
})
class SourcesHostComponent {
  readonly injector = inject(Injector);
  readonly store = inject(LiveSectionsStore);
  readonly editable = inject(EDITOR_EDITABLE);
}

const SOURCES_URL = '/api/workspaces/acme/projects/project-1/sources';
const CHECK_URL = (id: string) => `/api/workspaces/acme/projects/project-1/sources/${id}/check`;
let editors: Editor[] = [];

async function render(content: JSONContent, options: { viewer?: boolean } = {}) {
  stubLayout();
  TestBed.configureTestingModule({
    imports: [SourcesHostComponent],
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces([testWorkspace({ role: options.viewer ? 'Viewer' : 'Owner' })]),
      { provide: JobStreams, useValue: new FakeJobStreams() },
      { provide: LIVE_POLL_INTERVALS, useValue: { running: 60_000, idle: 600_000 } },
    ],
  });
  const fixture = TestBed.createComponent(SourcesHostComponent);
  const host = fixture.componentInstance;
  host.editable.set(!options.viewer);
  const element = document.createElement('div');
  document.body.append(element);
  const editor = new Editor({
    element,
    editable: !options.viewer,
    extensions: documentExtensions({
      injector: host.injector,
      editable: !options.viewer,
      mentionItems: () => [],
      menus: {
        slash: new SuggestionMenu('s'),
        mention: new SuggestionMenu('m'),
        emoji: new SuggestionMenu('e'),
      },
    }),
    content,
  });
  editors.push(editor);
  host.store.attach(
    editor,
    testDocumentDetail({
      id: 'd1',
      projectId: 'project-1',
      access: options.viewer ? 'View' : 'Edit',
    })
  );
  const http = TestBed.inject(HttpTestingController);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    await new Promise((r) => setTimeout(r, 0));
    fixture.detectChanges();
  };
  await settle();
  const panel = () => fixture.nativeElement as HTMLElement;
  const q = <T extends Element = HTMLElement>(id: string) =>
    panel().querySelector<T>(`[data-testid="${id}"]`);
  const all = (id: string) =>
    Array.from(panel().querySelectorAll<HTMLElement>(`[data-testid="${id}"]`));
  const toasts = () =>
    TestBed.inject(ToastService)
      .toasts()
      .map((t) => t.message);
  return { fixture, host, editor, http, settle, q, all, panel, toasts, store: host.store };
}

const twoSections = () =>
  doc(
    liveSection(SECTION, paragraph(BLOCK, 'Starter')),
    liveSection(SECTION_2, paragraph(BLOCK_2, 'Shipped'))
  );

async function withSources(sources: Source[], options: { viewer?: boolean } = {}) {
  const view = await render(twoSections(), options);
  view.http.expectOne(SECTIONS_URL).flush([
    testSection(),
    testSection({
      id: SECTION_2,
      title: 'What they shipped',
      mode: 'AddItems',
      state: 'Stale',
      inputs: [
        {
          kind: 'Source',
          sourceId: 'source-2',
          sectionId: null,
          name: 'Acme changelog',
          enabled: true,
        },
        {
          kind: 'Source',
          sourceId: 'source-1',
          sectionId: null,
          name: 'Acme pricing',
          enabled: false,
        },
        { kind: 'Section', sourceId: null, sectionId: SECTION, name: 'Pricing', enabled: true },
      ],
    }),
  ]);
  view.http.expectOne(SOURCES_URL).flush(sources);
  await view.settle();
  return view;
}

describe('SourcesPanelComponent', () => {
  afterEach(() => {
    TestBed.inject(HttpTestingController).verify();
    for (const editor of editors) if (!editor.isDestroyed) editor.destroy();
    editors = [];
    document.body.innerHTML = '';
    vi.useRealTimers();
  });

  it('says how to start when the document has no live sections, and reads nothing', async () => {
    const view = await render(doc(paragraph(BLOCK, 'Plain text')));

    expect(view.q('sources-empty')!.textContent).toContain('No live sections yet');
    view.http.expectNone(SECTIONS_URL);
    view.http.expectNone(SOURCES_URL);
  });

  it('lists each source the sections read once, needing attention first, with the sections reading it', async () => {
    const view = await withSources([
      testSource(),
      testSource({
        id: 'source-2',
        name: 'Acme changelog',
        connectorType: 'Rss',
        connectionConfig: JSON.stringify({ feedUrl: 'https://acme.example/feed' }),
      }),
    ]);

    const lines = view.all('source-line');
    // The changelog feeds a stale section, so it comes first; pricing is read by both, once.
    expect(lines.map((l) => l.querySelector('h3')!.textContent!.trim())).toEqual([
      'Acme changelog',
      'Acme pricing',
    ]);
    expect(lines[0]!.textContent).toContain('RSS feed');
    expect(lines[0]!.textContent).toContain('https://acme.example/feed');
    const readers = (line: HTMLElement) =>
      Array.from(line.querySelectorAll('li')).map((li) =>
        li.textContent!.replace(/\s+/g, ' ').trim()
      );
    expect(readers(lines[0]!)).toEqual(['What they shipped Stale']);
    expect(readers(lines[1]!)).toEqual(['Pricing Up to date', 'What they shipped Switched off']);
    expect(view.q('sources-summary')!.textContent).toContain(
      '2 live sections, 2 sources. 1 stale.'
    );
    expect(view.q('upstream')!.textContent).toContain('read by What they shipped');
  });

  it('shows how fresh a source is: health, last check, last change, the next check and its hook', async () => {
    vi.useFakeTimers({ toFake: ['Date'] });
    vi.setSystemTime(new Date('2026-11-01T06:00:00Z'));
    const view = await withSources([
      testSource({
        lastFetchedAtUtc: '2026-11-01T05:00:00Z',
        lastChangedAt: '2026-10-29T06:00:00Z',
        nextCheckAt: '2026-11-01T09:00:00Z',
        hook: { enabled: true, mode: 'Token', lastReceivedAt: null },
      }),
      testSource({
        id: 'source-2',
        name: 'Acme changelog',
        healthStatus: 'Unhealthy',
        lastError: 'The page answered 404.',
        lastReadAtUtc: '2026-10-30T06:00:00Z',
        checkInterval: 'Manual',
      }),
    ]);

    const [changelog, pricing] = view.all('source-line');
    // An unreachable source comes first, and the summary says so.
    expect(changelog!.querySelector('h3')!.textContent).toContain('Acme changelog');
    const health = changelog!.querySelector('[data-testid="source-health"]')!.textContent;
    expect(health).toContain('Can’t be read');
    expect(health).toContain('The page answered 404.');
    expect(health).toContain('Last read 2 days ago.');
    expect(changelog!.querySelector('[data-testid="source-next"]')!.textContent).toContain(
      'Only when asked'
    );
    expect(view.q('sources-summary')!.textContent).toContain('1 source unreadable');
    expect(view.q('sources-summary')!.getAttribute('data-tone')).toBe('danger');
    expect(pricing!.querySelector('[data-testid="source-checked"]')!.textContent).toContain(
      '1 hour ago'
    );
    expect(pricing!.querySelector('[data-testid="source-changed"]')!.textContent).toContain(
      '3 days ago'
    );
    expect(pricing!.querySelector('[data-testid="source-next"]')!.textContent).toContain(
      'In 3 hours'
    );
    expect(pricing!.querySelector('[data-testid="source-hook"]')!.textContent).toContain(
      'On, nothing received yet'
    );
  });

  it('says when a source a section reads is gone from the project', async () => {
    const view = await withSources([testSource()]);

    const changelog = view.all('source-line')[0]!;
    expect(changelog.querySelector('h3')!.textContent).toContain('Acme changelog');
    expect(changelog.querySelector('[data-testid="source-gone"]')).not.toBeNull();
    expect(changelog.querySelector('[data-testid="source-check"]')).toBeNull();
  });

  it('asks for a check, says how it went, and reads the sources and sections again a moment later', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const view = await withSources([
      testSource(),
      testSource({ id: 'source-2', name: 'Acme changelog' }),
    ]);

    view.all('source-check')[1]!.click();
    await view.settle();
    expect((view.all('source-check')[1] as HTMLButtonElement).disabled).toBe(true);
    const request = view.http.expectOne(CHECK_URL('source-1'));
    expect(request.request.method).toBe('POST');
    request.flush({ outcome: 'Queued', jobId: 'job-1' });
    await view.settle();
    expect(view.toasts()).toEqual(['A check is on its way.']);
    expect((view.all('source-check')[1] as HTMLButtonElement).disabled).toBe(false);

    await vi.advanceTimersByTimeAsync(AFTER_CHECK_MS);
    view.http
      .expectOne(SOURCES_URL)
      .flush([
        testSource({ lastChangedAt: '2026-11-01T06:00:00Z' }),
        testSource({ id: 'source-2', name: 'Acme changelog' }),
      ]);
    view.http.expectOne(SECTIONS_URL).flush([testSection()]);
    await view.settle();
  });

  it("doesn't offer Check now to Viewers", async () => {
    const view = await withSources(
      [testSource(), testSource({ id: 'source-2', name: 'Acme changelog' })],
      { viewer: true }
    );

    expect(view.all('source-line')).toHaveLength(2);
    expect(view.q('source-check')).toBeNull();
  });

  it('brings a section into view when its name is clicked', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const view = await withSources([
      testSource(),
      testSource({ id: 'source-2', name: 'Acme changelog' }),
    ]);

    view.all('source-reader')[0]!.click();
    expect(view.store.highlighted()).toBe(SECTION_2);
    await vi.advanceTimersByTimeAsync(REVEAL_MS);
    expect(view.store.highlighted()).toBeNull();
  });

  it('offers to try again when the sources could not be read', async () => {
    const view = await render(twoSections());
    view.http.expectOne(SECTIONS_URL).flush([testSection()]);
    view.http.expectOne(SOURCES_URL).flush(null, { status: 500, statusText: 'Error' });
    await view.settle();

    view.q('sources-error')!.querySelector('button')!.click();
    view.http.expectOne(SOURCES_URL).flush([testSource()]);
    await view.settle();
    expect(view.all('source-line')).toHaveLength(1);
  });
});

describe('nextCheckLabel', () => {
  const now = new Date('2026-11-01T06:00:00Z').getTime();

  it('counts down to the next scheduled check', () => {
    expect(nextCheckLabel(testSource({ nextCheckAt: '2026-11-01T06:20:00Z' }), now)).toBe(
      'In 20 minutes'
    );
    expect(nextCheckLabel(testSource({ nextCheckAt: '2026-11-01T07:00:00Z' }), now)).toBe(
      'In 1 hour'
    );
    expect(nextCheckLabel(testSource({ nextCheckAt: '2026-11-04T06:00:00Z' }), now)).toBe(
      'In 3 days'
    );
    expect(nextCheckLabel(testSource({ nextCheckAt: '2026-11-01T05:00:00Z' }), now)).toBe(
      'Due now'
    );
  });

  it("says why a source isn't on a schedule", () => {
    expect(nextCheckLabel(testSource({ connectorType: 'Manual' }), now)).toBe('When edited');
    expect(nextCheckLabel(testSource({ connectorType: 'StaticDoc' }), now)).toBe('When edited');
    expect(nextCheckLabel(testSource({ checkInterval: 'Manual' }), now)).toBe('Only when asked');
    expect(nextCheckLabel(testSource({ nextCheckAt: null }), now)).toBe('Not scheduled');
  });
});
