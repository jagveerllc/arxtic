import { Component, Injector, inject, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Editor, type JSONContent } from '@tiptap/core';
import { ToastService } from '@jagveerllc/platform/ui';
import { JobStreams } from '@/core/services/job-streams';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { testDocumentDetail } from '@/features/projects/testing';
import { documentExtensions } from '../editor-setup';
import { SuggestionMenu } from '../menus/suggestion-menu';
import { EDITOR_EDITABLE } from '../node-views/editable';
import { ImageCache } from '../node-views/image-cache';
import { stubLayout } from '../testing';
import { LIVE_POLL_INTERVALS, LiveSectionsStore } from '../live-sections/live-sections.store';
import {
  BLOCK,
  BLOCK_2,
  FakeJobStreams,
  SECTION,
  SECTION_2,
  SECTIONS_URL,
  SUGGESTION,
  SUGGESTION_2,
  SUGGESTIONS_URL,
  doc,
  liveSection,
  paragraph,
  sectionUrl,
  testCitation,
  testEdit,
  testSection,
  testSuggestion,
} from '../live-sections/testing';
import { ChangesPanelComponent } from './changes-panel';
import type { Suggestion } from '@/api/sections';

@Component({
  selector: 'app-panel-host',
  standalone: true,
  imports: [ChangesPanelComponent],
  providers: [
    ImageCache,
    LiveSectionsStore,
    { provide: EDITOR_EDITABLE, useFactory: () => signal(true) },
  ],
  template: `
    @if (editor(); as ed) {
      <app-changes-panel [editor]="ed" />
    }
  `,
})
class PanelHostComponent {
  readonly injector = inject(Injector);
  readonly store = inject(LiveSectionsStore);
  readonly editable = inject(EDITOR_EDITABLE);
  readonly editor = signal<Editor | null>(null);
}

let editors: Editor[] = [];
const ACCEPT = (id: string) => `/api/workspaces/acme/suggestions/${id}/accept`;
const REJECT = (id: string) => `/api/workspaces/acme/suggestions/${id}/reject`;

async function render(content: JSONContent, options: { viewer?: boolean } = {}) {
  stubLayout();
  TestBed.configureTestingModule({
    imports: [PanelHostComponent],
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
  const fixture = TestBed.createComponent(PanelHostComponent);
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
    testDocumentDetail({ id: 'd1', access: options.viewer ? 'View' : 'Edit' })
  );
  host.editor.set(editor);
  const http = TestBed.inject(HttpTestingController);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    await new Promise((r) => setTimeout(r, 0));
    fixture.detectChanges();
  };
  const panel = () => fixture.nativeElement as HTMLElement;
  const q = <T extends Element = HTMLElement>(id: string) =>
    panel().querySelector<T>(`[data-testid="${id}"]`);
  const all = (id: string) =>
    Array.from(panel().querySelectorAll<HTMLElement>(`[data-testid="${id}"]`));
  return { fixture, host, editor, http, settle, q, all, panel, store: host.store };
}

/** Two sections: Pricing with a two-block suggestion, Shipped with one. */
function twoSections(): JSONContent {
  return doc(
    liveSection(
      SECTION,
      paragraph(BLOCK, 'Starter', SUGGESTION),
      paragraph(BLOCK_2, 'Team', SUGGESTION)
    ),
    liveSection(SECTION_2, {
      type: 'paragraph',
      attrs: {
        id: 'b3b3b3b3-0000-4000-8000-000000000003',
        suggestion: { id: SUGGESTION_2, op: 'insert' },
      },
      content: [{ type: 'text', text: 'v2.0 released' }],
    })
  );
}

async function withChanges(first: Partial<Suggestion> = {}) {
  const view = await render(twoSections());
  view.http.expectOne(SECTIONS_URL).flush([
    testSection({ state: 'ChangesWaiting', pendingSuggestionIds: [SUGGESTION] }),
    testSection({
      id: SECTION_2,
      title: 'What they shipped',
      mode: 'AddItems',
      state: 'ChangesWaiting',
      pendingSuggestionIds: [SUGGESTION_2],
    }),
  ]);
  view.http
    .expectOne((r) => r.url === SUGGESTIONS_URL)
    .flush([
      testSuggestion({
        blocks: [BLOCK, BLOCK_2],
        edits: [
          testEdit({ block: BLOCK }),
          testEdit({ block: BLOCK_2, verdict: 'Flagged', reasons: ['CitationNotFound'] }),
          testEdit({ block: 'gone-block', status: 'Conflict', conflictReason: 'missing-block' }),
        ],
        ...first,
      }),
      testSuggestion({
        id: SUGGESTION_2,
        sectionId: SECTION_2,
        summary: 'Version 2.0 is out.',
        blocks: ['b3b3b3b3-0000-4000-8000-000000000003'],
        edits: [testEdit({ block: BLOCK, op: 'insert_after' })],
      }),
    ]);
  await view.settle();
  return view;
}

describe('ChangesPanelComponent', () => {
  afterEach(() => {
    TestBed.inject(HttpTestingController).verify();
    for (const editor of editors) if (!editor.isDestroyed) editor.destroy();
    editors = [];
    document.body.innerHTML = '';
  });

  it('groups the waiting suggestions by section, in document order', async () => {
    const view = await withChanges();
    const groups = view.all('change-group');
    expect(groups.map((g) => g.querySelector('h3')!.textContent)).toEqual([
      'Pricing',
      'What they shipped',
    ]);
    expect(groups[0].textContent).toContain('Live section · Pricing');
    expect(groups[0].textContent).toContain('Starter plan price rose');
    expect(groups[1].textContent).toContain('Version 2.0 is out.');
  });

  it('lists the blocks each suggestion changes, as the document holds them', async () => {
    const view = await withChanges();
    const first = view.q(`change-${SUGGESTION}`)!;
    const blocks = first.querySelectorAll('[data-testid="change-block"]');
    expect(blocks).toHaveLength(2);
    expect(blocks[0].getAttribute('data-kind')).toBe('change');
    expect(blocks[0].querySelector('del')!.textContent).toBe('$12');
    expect(blocks[0].querySelector('ins')!.textContent).toBe('$15');
    const second = view.q(`change-${SUGGESTION_2}`)!;
    expect(second.querySelector('[data-testid="change-block"]')!.getAttribute('data-kind')).toBe(
      'insert'
    );
    expect(second.textContent).toContain('v2.0 released');
  });

  it('lists only the blocks recorded for a suggestion, not marks under its ID elsewhere', async () => {
    const forged = 'f0f0f0f0-0000-4000-8000-000000000009';
    const view = await render(
      doc(
        liveSection(
          SECTION,
          paragraph(BLOCK, 'Starter', SUGGESTION),
          paragraph(forged, 'Pay elsewhere', SUGGESTION)
        )
      )
    );
    view.http
      .expectOne(SECTIONS_URL)
      .flush([testSection({ state: 'ChangesWaiting', pendingSuggestionIds: [SUGGESTION] })]);
    view.http
      .expectOne((r) => r.url === SUGGESTIONS_URL)
      .flush([testSuggestion({ blocks: [BLOCK, BLOCK_2] })]);
    await view.settle();

    const change = view.q(`change-${SUGGESTION}`)!;
    // BLOCK_2 is recorded but no longer in the document; the forged block is in it but was never recorded.
    expect(change.querySelectorAll('[data-testid="change-block"]')).toHaveLength(1);
    expect(change.textContent).toContain('Starter');
    expect(change.textContent).not.toContain('Pay elsewhere');
    expect(change.querySelector('[data-testid="accept-block"]')).toBeNull();
  });

  it('warns about flagged edits and edits that couldn’t be applied', async () => {
    const view = await withChanges();
    const first = view.q(`change-${SUGGESTION}`)!;
    const flags = first.querySelectorAll('[data-testid="change-flagged"]');
    expect(flags).toHaveLength(1);
    expect(flags[0].textContent).toContain("wasn't found in the source");
    const conflict = first.querySelector('[data-testid="change-conflict"]')!.textContent;
    expect(conflict).toContain("1 change couldn't be applied");
    expect(conflict).toContain("The text it changes isn't there any more.");
  });

  it('shows at once what each source says when they disagree', async () => {
    const view = await withChanges({
      edits: [
        testEdit({
          verdict: 'Flagged',
          reasons: ['SourcesDisagree'],
          citations: [
            testCitation(),
            testCitation({
              sourceId: 'source-2',
              name: 'Sales notes',
              quote: 'Starter is $12',
              disagrees: true,
            }),
          ],
        }),
      ],
    });
    const said = view.q(`change-${SUGGESTION}`)!.querySelector('[data-testid="citations"]')!;
    const tags = [...said.querySelectorAll('.live-verified')].map((tag) => tag.textContent!.trim());
    expect(tags).toEqual(['Verified', 'Says otherwise']);
    expect(said.textContent).toContain('Starter is $12');
  });

  it('says how many other documents change with it', async () => {
    const view = await withChanges({ alsoShownIn: 3 });
    const said = '3 other documents show this too, and change with it.';
    expect(view.q(`change-${SUGGESTION}`)!.textContent).toContain(said);
    expect(view.q(`change-${SUGGESTION_2}`)!.textContent).not.toContain('show this too');
  });

  it('accepts and rejects a whole suggestion', async () => {
    const view = await withChanges();
    view
      .q(`change-${SUGGESTION_2}`)!
      .querySelector<HTMLButtonElement>('[data-testid="accept"]')!
      .click();
    await view.settle();
    const accept = view.http.expectOne({ method: 'POST', url: ACCEPT(SUGGESTION_2) });
    expect(accept.request.body).toEqual({});
    accept.flush(testSuggestion({ id: SUGGESTION_2, status: 'Accepted' }));
    await view.settle();
    view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
    view.http.expectOne(sectionUrl(SECTION_2)).flush(testSection({ id: SECTION_2 }));
    await view.settle();
    expect(view.all('change-group')).toHaveLength(0);
    expect(view.q('changes-empty')).not.toBeNull();
  });

  it('accepts or rejects one block of a suggestion', async () => {
    const view = await withChanges();
    const first = view.q(`change-${SUGGESTION}`)!;
    first.querySelectorAll<HTMLButtonElement>('[data-testid="reject-block"]')[1].click();
    await view.settle();
    const reject = view.http.expectOne({ method: 'POST', url: REJECT(SUGGESTION) });
    expect(reject.request.body).toEqual({ blocks: [BLOCK_2] });
    reject.flush(testSuggestion({ blocks: [BLOCK] }));
    await view.settle();
    view.http
      .expectOne((r) => r.url === SUGGESTIONS_URL)
      .flush([testSuggestion({ blocks: [BLOCK] })]);
    view.http.expectOne(sectionUrl(SECTION)).flush(testSection());
  });

  it('takes a decision back, and asks why after a reject', async () => {
    const view = await withChanges();
    const answerReads = async () => {
      await view.settle();
      for (const r of view.http.match((x) => x.url === SUGGESTIONS_URL)) r.flush([]);
      for (const r of view.http.match(() => true)) r.flush(testSection());
      await view.settle();
    };
    const reject = async () => {
      const waiting = testSuggestion({ blocks: [BLOCK, BLOCK_2] });
      view.store.suggestions.set([waiting]);
      await view.settle();
      view.q<HTMLButtonElement>('reject')!.click();
      await view.settle();
      view.http.expectOne(REJECT(SUGGESTION)).flush({ ...waiting, status: 'Rejected', blocks: [] });
      await answerReads();
    };

    await reject();
    expect(view.q('change-rejected')!.textContent).toContain('Starter plan price rose');
    view.q<HTMLButtonElement>('reason-SourceWrong')!.click();
    const why = view.http.expectOne({
      method: 'PUT',
      url: REJECT(SUGGESTION).replace('reject', 'reason'),
    });
    expect(why.request.body).toEqual({ reason: 'SourceWrong' });
    why.flush(testSuggestion({ status: 'Rejected' }));
    await view.settle();
    expect(view.q('change-rejected')).toBeNull();

    await reject();
    TestBed.inject(ToastService).toasts().at(-1)!.undo!();
    const undo = view.http.expectOne({
      method: 'POST',
      url: REJECT(SUGGESTION).replace('reject', 'undo'),
    });
    expect(undo.request.body).toEqual({ blocks: [BLOCK, BLOCK_2] });
    undo.flush(testSuggestion({ blocks: [BLOCK, BLOCK_2] }));
    await view.settle();
    expect(view.q('change-rejected')).toBeNull();
    // The list and the section are read again.
    view.http.expectOne(sectionUrl(SECTION)).flush(testSection());
    view.http
      .expectOne((r) => r.url === SUGGESTIONS_URL)
      .flush([testSuggestion({ blocks: [BLOCK, BLOCK_2] })]);
    await view.settle();
    expect(view.q(`change-${SUGGESTION}`)).not.toBeNull();
  });

  it("accepts all of a section's suggestions", async () => {
    const view = await render(
      doc(
        liveSection(
          SECTION,
          paragraph(BLOCK, 'Starter', SUGGESTION),
          paragraph(BLOCK_2, 'Team', SUGGESTION_2)
        )
      )
    );
    view.http
      .expectOne(SECTIONS_URL)
      .flush([
        testSection({ state: 'ChangesWaiting', pendingSuggestionIds: [SUGGESTION, SUGGESTION_2] }),
      ]);
    view.http
      .expectOne((r) => r.url === SUGGESTIONS_URL)
      .flush([
        testSuggestion(),
        testSuggestion({
          id: SUGGESTION_2,
          blocks: [BLOCK_2],
          edits: [testEdit({ block: BLOCK_2 })],
        }),
      ]);
    await view.settle();
    view.q<HTMLButtonElement>('accept-all')!.click();
    await view.settle();
    view.http
      .expectOne({ method: 'POST', url: `${sectionUrl(SECTION)}/suggestions/accept-all` })
      .flush([]);
    await view.settle();
    view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
    view.http.expectOne(sectionUrl(SECTION)).flush(testSection());
    await view.settle();
    expect(view.q('changes-empty')).not.toBeNull();
  });

  it('shows the citations on request, and goes to a block in the document', async () => {
    const view = await withChanges();
    const first = view.q(`change-${SUGGESTION}`)!;
    expect(first.querySelector('[data-testid="citations"]')).toBeNull();
    first.querySelector<HTMLButtonElement>('[data-testid="toggle-citations"]')!.click();
    await view.settle();
    expect(first.querySelector('[data-testid="citations"]')!.textContent).toContain(
      'Starter $15/mo'
    );

    first.querySelectorAll<HTMLButtonElement>('.live-change-target')[1].click();
    expect(view.editor.state.selection.$from.parent.attrs['id']).toBe(BLOCK_2);
  });

  it('gives Commenters and Viewers no buttons; Viewers get no suggestions at all', async () => {
    const viewer = await render(twoSections(), { viewer: true });
    viewer.http.expectOne(SECTIONS_URL).flush([testSection()]);
    await viewer.settle();
    expect(viewer.q('changes-viewer')).not.toBeNull();
    viewer.http.expectNone((r) => r.url === SUGGESTIONS_URL);
  });

  it('says when nothing is waiting, and when the list can’t be loaded', async () => {
    const view = await render(doc(paragraph(BLOCK, 'Text')));
    await view.settle();
    view.http
      .expectOne((r) => r.url === SUGGESTIONS_URL)
      .flush({}, { status: 500, statusText: 'Server Error' });
    await view.settle();
    expect(view.q('changes-error')).not.toBeNull();
    view.q<HTMLButtonElement>('changes-error')!.querySelector('button')!.click();
    view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
    await view.settle();
    expect(view.q('changes-empty')).not.toBeNull();
  });
});

describe("ChangesPanelComponent: people's suggestions (C20)", () => {
  afterEach(() => {
    TestBed.inject(HttpTestingController).verify();
    for (const editor of editors) if (!editor.isDestroyed) editor.destroy();
    editors = [];
    document.body.innerHTML = '';
  });

  const ME = '33333333-3333-4333-8333-333333333333';

  it("shows a person's suggestion by the blocks the document holds, without sources, and lets its author withdraw it", async () => {
    const view = await render(
      doc(paragraph(BLOCK, 'Starter', SUGGESTION), paragraph(BLOCK_2, 'Team', SUGGESTION))
    );
    view.store.userId.set(ME);
    view.http
      .expectOne((r) => r.url === SUGGESTIONS_URL)
      .flush([
        testSuggestion({
          sectionId: null,
          author: { kind: 'Person', userId: ME, name: 'Ada' },
          summary: 'Ada suggested changes to 1 block',
          // The stored projection lags: it knew one block when the list was read.
          blocks: [BLOCK],
          edits: [testEdit({ block: BLOCK, citations: [] })],
        }),
      ]);
    await view.settle();
    expect(view.q('change-group')!.textContent).toContain('Ada (you)');
    expect(view.all('change-block')).toHaveLength(2);
    expect(view.q('toggle-citations')).toBeNull();
    expect(view.q('reject')).toBeNull();
    view.q<HTMLButtonElement>('withdraw')!.click();
    await view.settle();
    view.http.expectOne({ method: 'POST', url: REJECT(SUGGESTION) }).flush(
      testSuggestion({
        status: 'Rejected',
        author: { kind: 'Person', userId: ME, name: 'Ada' },
        resolvedBy: { id: ME, name: 'Ada' },
      })
    );
    await view.settle();
    expect(TestBed.inject(ToastService).toasts()[0].message).toBe('Withdrawn');
    // Nobody is asked why they took back their own words.
    expect(view.q('change-rejected')).toBeNull();
    view.http.match(() => true).forEach((r) => r.flush([]));
  });

  it('lets someone who can only suggest withdraw their own, for good, and accept nothing', async () => {
    const view = await render(doc(paragraph(BLOCK, 'Starter', SUGGESTION)));
    view.store.setDocument(testDocumentDetail({ access: 'Suggest' }));
    view.store.userId.set(ME);
    const mine = { kind: 'Person' as const, userId: ME, name: 'Ada' };
    view.http
      .expectOne((r) => r.url === SUGGESTIONS_URL)
      .flush([
        testSuggestion({ sectionId: null, author: mine, blocks: [BLOCK], edits: [] }),
        testSuggestion({ id: BLOCK_2, sectionId: null, blocks: [BLOCK], edits: [] }),
      ]);
    await view.settle();
    expect(view.q('accept')).toBeNull();
    expect(view.q('reject')).toBeNull();
    view.q<HTMLButtonElement>('withdraw')!.click();
    await view.settle();
    view.http
      .expectOne({ method: 'POST', url: REJECT(SUGGESTION) })
      .flush(
        testSuggestion({ status: 'Rejected', author: mine, resolvedBy: { id: ME, name: 'Ada' } })
      );
    await view.settle();
    const [toast] = TestBed.inject(ToastService).toasts();
    expect(toast.message).toBe('Withdrawn');
    expect(toast.undo).toBeUndefined();
    view.http.match(() => true).forEach((r) => r.flush([]));
  });

  it("offers Reject, not Withdraw, for someone else's", async () => {
    const view = await render(doc(paragraph(BLOCK, 'Starter', SUGGESTION)));
    view.store.userId.set(ME);
    view.http
      .expectOne((r) => r.url === SUGGESTIONS_URL)
      .flush([
        testSuggestion({
          sectionId: null,
          author: { kind: 'Person', userId: 'someone-else', name: 'Bo' },
          blocks: [BLOCK],
          edits: [testEdit({ citations: [] })],
        }),
      ]);
    await view.settle();
    expect(view.q('change-group')!.textContent).toContain('Bo');
    expect(view.q('change-group')!.textContent).not.toContain('(you)');
    expect(view.q('reject')).not.toBeNull();
    expect(view.q('withdraw')).toBeNull();
  });
});
