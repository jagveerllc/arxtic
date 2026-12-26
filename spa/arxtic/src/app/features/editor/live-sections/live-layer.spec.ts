import { Component, Injector, inject, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { ActivatedRoute, convertToParamMap, provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Editor, type JSONContent } from '@tiptap/core';
import { TextSelection } from '@tiptap/pm/state';
import { BehaviorSubject } from 'rxjs';
import { ySyncPluginKey } from '@tiptap/y-tiptap';
import { JobStreams } from '@/core/services/job-streams';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { testDocumentDetail, testSource } from '@/features/projects/testing';
import type { DocumentDetail } from '@/api/documents';
import { documentExtensions } from '../editor-setup';
import { SuggestionMenu } from '../menus/suggestion-menu';
import { EDITOR_EDITABLE } from '../node-views/editable';
import { ImageCache } from '../node-views/image-cache';
import { stubLayout } from '../testing';
import { keepSelectionCurrent } from './keep-current';
import { LiveLayerComponent, cardPlacement } from './live-layer';
import { LIVE_POLL_INTERVALS, LiveSectionsStore } from './live-sections.store';
import {
  BLOCK,
  BLOCK_2,
  FakeJobStreams,
  SECTION,
  SECTIONS_URL,
  SUGGESTION,
  SUGGESTIONS_URL,
  doc,
  liveSection,
  paragraph,
  sectionUrl,
  testCitation,
  testEdit,
  testSection,
  testSuggestion,
} from './testing';

@Component({
  selector: 'app-layer-host',
  standalone: true,
  imports: [LiveLayerComponent],
  providers: [
    ImageCache,
    LiveSectionsStore,
    { provide: EDITOR_EDITABLE, useFactory: () => signal(true) },
  ],
  template: `
    @if (editor(); as ed) {
      <app-live-layer [editor]="ed" [document]="document()" (openChanges)="opened = opened + 1" />
    }
  `,
})
class LayerHostComponent {
  readonly injector = inject(Injector);
  readonly store = inject(LiveSectionsStore);
  readonly editable = inject(EDITOR_EDITABLE);
  readonly editor = signal<Editor | null>(null);
  readonly document = signal<DocumentDetail>(
    testDocumentDetail({ id: 'd1', brief: 'For the sales team.' })
  );
  opened = 0;
}

const SOURCES_URL = '/api/workspaces/acme/projects/project-1/sources';
let editors: Editor[] = [];

async function render(
  content: JSONContent,
  options: { viewer?: boolean; section?: string | null } = {}
) {
  stubLayout();
  const query = new BehaviorSubject(
    convertToParamMap(options.section ? { section: options.section } : {})
  );
  TestBed.configureTestingModule({
    imports: [LayerHostComponent],
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces([testWorkspace({ role: options.viewer ? 'Viewer' : 'Owner' })]),
      { provide: JobStreams, useValue: new FakeJobStreams() },
      { provide: LIVE_POLL_INTERVALS, useValue: { running: 60_000, idle: 600_000 } },
      { provide: ActivatedRoute, useValue: { queryParamMap: query.asObservable() } },
    ],
  });
  const fixture = TestBed.createComponent(LayerHostComponent);
  const host = fixture.componentInstance;
  const editable = !options.viewer;
  host.editable.set(editable);
  if (options.viewer) host.document.set(testDocumentDetail({ id: 'd1', access: 'View' }));
  const element = document.createElement('div');
  document.body.append(element);
  const editor = new Editor({
    element,
    editable,
    extensions: documentExtensions({
      injector: host.injector,
      editable,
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
  host.editor.set(editor);
  const http = TestBed.inject(HttpTestingController);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    await new Promise((r) => setTimeout(r, 0));
    fixture.detectChanges();
  };
  await settle();
  const page = fixture.nativeElement as HTMLElement;
  const q = <T extends Element = HTMLElement>(id: string) =>
    page.querySelector<T>(`[data-testid="${id}"]`) ??
    element.querySelector<T>(`[data-testid="${id}"]`);
  return { fixture, host, editor, element, page, http, settle, q, store: host.store };
}

const withSuggestion = () =>
  doc(liveSection(SECTION, paragraph(BLOCK, 'Starter', SUGGESTION), paragraph(BLOCK_2, 'Seats')));

/**
 * The editor reports focus (jsdom gives it none). A getter alone would turn `isFocused` read-only on the instance,
 * and Tiptap's own focus handler, which sets it when the focus event arrives later, would throw.
 */
function focused(editor: { isFocused: boolean }): void {
  Object.defineProperty(editor, 'isFocused', {
    configurable: true,
    get: () => true,
    set: () => undefined,
  });
}

describe('LiveLayerComponent', () => {
  afterEach(() => {
    TestBed.inject(HttpTestingController).verify();
    for (const editor of editors) if (!editor.isDestroyed) editor.destroy();
    editors = [];
    document.body.innerHTML = '';
  });

  describe('settings', () => {
    async function openSettings() {
      const view = await render(doc(liveSection(SECTION, paragraph(BLOCK, 'Starter'))));
      view.http.expectOne(SECTIONS_URL).flush([testSection()]);
      await view.settle();
      view.q<HTMLButtonElement>('live-settings')!.click();
      await view.settle();
      view.http
        .expectOne(SOURCES_URL)
        .flush([
          testSource({ id: 'source-1', name: 'Acme pricing' }),
          testSource({ id: 'source-2', name: 'Changelog' }),
        ]);
      await view.settle();
      return view;
    }

    it('shows the section’s settings and the document’s brief, and saves only what changed', async () => {
      const view = await openSettings();
      expect(view.q('section-settings')).not.toBeNull();
      expect(view.q('section-brief')!.textContent).toContain('For the sales team.');
      expect(view.q<HTMLInputElement>('section-title')!.value).toBe('Pricing');
      expect(view.q<HTMLInputElement>('section-input-source:source-1')!.checked).toBe(true);
      expect(view.q<HTMLButtonElement>('section-save')!.disabled).toBe(true);

      const instruction = view.q<HTMLTextAreaElement>('section-instruction')!;
      instruction.value = 'Only the paid plans';
      instruction.dispatchEvent(new Event('input'));
      view.q<HTMLInputElement>('section-input-source:source-2')!.click();
      await view.settle();
      view.q<HTMLButtonElement>('section-save')!.click();
      await view.settle();
      const put = view.http.expectOne({ method: 'PUT', url: sectionUrl(SECTION) });
      expect(put.request.body).toEqual({
        instruction: 'Only the paid plans',
        inputs: [
          { kind: 'Source', sourceId: 'source-1' },
          { kind: 'Source', sourceId: 'source-2' },
        ],
      });
      put.flush(testSection({ instruction: 'Only the paid plans' }));
      await view.settle();
      expect(view.q('section-settings')).toBeNull();
      expect(view.store.section(SECTION)?.instruction).toBe('Only the paid plans');
    });

    it("follows another member's change while open, and never sends it back", async () => {
      const view = await openSettings();
      // Someone else changes the instruction; the poll brings it.
      void view.store.refreshSection(SECTION);
      view.http
        .expectOne(sectionUrl(SECTION))
        .flush(testSection({ instruction: 'Their new instruction' }));
      await view.settle();
      expect(view.q<HTMLTextAreaElement>('section-instruction')!.value).toBe(
        'Their new instruction'
      );
      expect(view.q<HTMLButtonElement>('section-save')!.disabled).toBe(true);

      // This reader changes only the rhythm: only the rhythm is sent.
      view.q<HTMLButtonElement>('section-rhythm-Daily')!.click();
      await view.settle();
      view.q<HTMLButtonElement>('section-save')!.click();
      await view.settle();
      const put = view.http.expectOne({ method: 'PUT', url: sectionUrl(SECTION) });
      expect(Object.keys(put.request.body)).toEqual(['rhythm']);
      put.flush(
        testSection({
          instruction: 'Their new instruction',
          rhythm: { kind: 'Daily', time: '09:00', timezone: 'UTC' },
        })
      );
      await view.settle();
    });

    it('stays open when saving is refused (a dependency cycle)', async () => {
      const view = await openSettings();
      view.q<HTMLButtonElement>('section-changes-ApplyAutomatically')!.click();
      await view.settle();
      expect(view.q('section-preview')!.textContent).toContain('Starter');
      expect(view.q<HTMLButtonElement>('section-save')!.disabled).toBe(true);
      view.q<HTMLInputElement>('section-confirm-auto')!.click();
      await view.settle();
      view.q<HTMLButtonElement>('section-save')!.click();
      await view.settle();
      view.http
        .expectOne({ method: 'PUT', url: sectionUrl(SECTION) })
        .flush(
          { type: 'dependency-cycle', sectionId: SECTION },
          { status: 422, statusText: 'Unprocessable' }
        );
      await view.settle();
      expect(view.q('section-settings')).not.toBeNull();
      expect(view.q<HTMLButtonElement>('section-save')!.disabled).toBe(false);
    });

    it('pauses and resumes', async () => {
      const view = await openSettings();
      view.q<HTMLButtonElement>('section-pause')!.click();
      const put = view.http.expectOne({ method: 'PUT', url: sectionUrl(SECTION) });
      expect(put.request.body).toEqual({ status: 'Paused' });
      put.flush(testSection({ status: 'Paused' }));
      await view.settle();
      expect(view.q('section-pause')!.textContent).toContain('Resume');
      expect(view.q('live-state')!.textContent).toContain('Paused');
    });

    it('stops keeping it current after asking, keeping the text', async () => {
      const view = await openSettings();
      view.q<HTMLButtonElement>('section-remove')!.click();
      await view.settle();
      // Where else it's shown (C42.7): nothing keeps it current there afterwards.
      view.http.expectOne(`/api/workspaces/acme/sections/${SECTION}/embedded-in`).flush({
        documents: [
          { id: 'd1', title: 'This one' },
          { id: 'd9', title: 'Board memo' },
        ],
      });
      await view.settle();
      expect(view.page.textContent).toContain('also shown in 1 other document (“Board memo”)');
      expect(view.page.textContent).toContain('Its text stays in the document');
      // Its waiting suggestions aren't lost: they stay, resolvable, under Other suggestions.
      expect(view.page.textContent).toContain('Other suggestions');
      view.page.querySelector<HTMLButtonElement>('[data-testid="confirm"]')!.click();
      await view.settle();
      view.http
        .expectOne({ method: 'DELETE', url: sectionUrl(SECTION) })
        .flush(null, { status: 204, statusText: 'No Content' });
      await view.settle();
      expect(view.q('section-settings')).toBeNull();
    });

    it('closes on Escape', async () => {
      const view = await openSettings();
      document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
      await view.settle();
      expect(view.q('section-settings')).toBeNull();
    });
  });

  it('requires approval for all the affected text and renews it after a collaborative change', async () => {
    const view = await render(doc(paragraph(BLOCK, 'Review field measurements.')));
    view.editor.commands.setTextSelection({ from: 8, to: 13 });
    expect(keepSelectionCurrent(view.editor)).toBe(true);
    await view.settle();
    view.http.expectOne(SOURCES_URL).flush([testSource({ id: 'source-1' })]);
    await view.settle();
    view.q<HTMLInputElement>('section-input-source:source-1')!.click();
    const instruction = view.q<HTMLTextAreaElement>('section-instruction')!;
    instruction.value = 'Use the latest measurements.';
    instruction.dispatchEvent(new Event('input'));
    view.q<HTMLButtonElement>('section-changes-ApplyAutomatically')!.click();
    await view.settle();
    const submit = view.q<HTMLButtonElement>('keep-current-create')!;
    expect(view.q('section-preview')!.textContent).toContain('Review field measurements.');
    expect(submit.disabled).toBe(true);
    view.q<HTMLInputElement>('section-confirm-auto')!.click();
    await view.settle();
    expect(submit.disabled).toBe(false);

    view.editor.commands.insertContentAt(1, 'New: ');
    submit.click();
    await view.settle();
    view.http.expectNone({ method: 'POST', url: SECTIONS_URL });
    expect(view.q('section-preview')!.textContent).toContain('New: Review field measurements.');
    expect(submit.disabled).toBe(true);
  });

  it('makes the selected blocks a live section with "Keep this current"', async () => {
    const view = await render(doc(paragraph(BLOCK, 'Intro'), paragraph(BLOCK_2, 'Plans')));
    const { state } = view.editor;
    view.editor.view.dispatch(state.tr.setSelection(TextSelection.create(state.doc, 9, 12)));
    expect(keepSelectionCurrent(view.editor)).toBe(true);
    await view.settle();
    expect(view.q('keep-current-dialog')!.textContent).toContain('whole paragraphs');
    expect(view.q('section-preview')!.textContent).toContain('Plans');
    expect(view.q('section-preview')!.textContent).not.toContain('Intro');
    view.http.expectOne(SOURCES_URL).flush([testSource({ id: 'source-1', name: 'Acme pricing' })]);
    await view.settle();
    expect(view.q<HTMLInputElement>('section-title')!.value).toBe('Plans');
    expect(view.q<HTMLButtonElement>('keep-current-create')!.disabled).toBe(true);
    expect(view.q('keep-current-needs-input')).not.toBeNull();

    view.q<HTMLInputElement>('section-input-source:source-1')!.click();
    const instruction = view.q<HTMLTextAreaElement>('section-instruction')!;
    instruction.value = 'The plans and their prices';
    instruction.dispatchEvent(new Event('input'));
    await view.settle();
    view.q<HTMLButtonElement>('keep-current-create')!.click();
    await view.settle();

    const post = view.http.expectOne({ method: 'POST', url: SECTIONS_URL });
    expect(post.request.body).toMatchObject({
      title: 'Plans',
      instruction: 'The plans and their prices',
      mode: 'KeepCurrent',
      changes: 'AskFirst',
      inputs: [{ kind: 'Source', sourceId: 'source-1' }],
      placement: { clientInserted: true },
    });
    post.flush(testSection({ title: 'Plans' }));
    await view.settle();
    await view.settle();
    expect(view.q('keep-current-dialog')).toBeNull();
    expect(view.editor.state.doc.child(1).type.name).toBe('liveSection');
    expect(view.q('live-title')!.textContent).toContain('Plans');
  });

  describe('suggestion cards', () => {
    async function hover(viewer = false) {
      const view = await render(withSuggestion(), { viewer });
      view.http
        .expectOne(SECTIONS_URL)
        .flush([testSection({ state: 'ChangesWaiting', pendingSuggestionIds: [SUGGESTION] })]);
      if (!viewer) {
        view.http
          .expectOne((r) => r.url === SUGGESTIONS_URL)
          .flush([
            testSuggestion({
              blocks: [BLOCK],
              edits: [
                testEdit({
                  verdict: 'Flagged',
                  reasons: ['UnsupportedNumber'],
                  citations: [
                    testCitation(),
                    testCitation({
                      name: 'Notes',
                      quote: 'Seats: 3',
                      url: 'javascript:alert(1)',
                      verified: false,
                    }),
                  ],
                }),
              ],
            }),
          ]);
      }
      await view.settle();
      const ins = view.element.querySelector('ins[data-suggestion-id]')!;
      ins.dispatchEvent(new MouseEvent('mouseover', { bubbles: true }));
      await new Promise((r) => setTimeout(r, 150));
      await view.settle();
      return view;
    }

    it('shows who suggested it, why, a flag, and its citations (links only for web addresses)', async () => {
      const view = await hover();
      const card = view.q('suggestion-card')!;
      expect(card.textContent).toContain('Live section · Pricing');
      expect(view.q('card-summary')!.textContent).toContain('$12 to $15');
      expect(view.q('card-flagged')!.textContent).toContain("figure the sources don't show");
      const citations = card.querySelectorAll('[data-testid="citation"]');
      expect(citations).toHaveLength(2);
      const link = citations[0].querySelector('a')!;
      expect(link.getAttribute('href')).toBe('https://acme.example/pricing');
      expect(link.getAttribute('rel')).toBe('noopener noreferrer nofollow ugc');
      expect(citations[0].textContent).toContain('Starter $15/mo');
      expect(citations[0].textContent).toContain('Verified');
      expect(citations[0].textContent).toContain('Fetched');
      expect(citations[1].querySelector('a')).toBeNull();
      expect(citations[1].textContent).toContain('Not verified');
    });

    it('accepts from the card', async () => {
      const view = await hover();
      view.q<HTMLButtonElement>('card-accept')!.click();
      await view.settle();
      const accept = view.http.expectOne({
        method: 'POST',
        url: `/api/workspaces/acme/suggestions/${SUGGESTION}/accept`,
      });
      // One block: the whole suggestion.
      expect(accept.request.body).toEqual({});
      accept.flush(testSuggestion({ status: 'Accepted' }));
      await view.settle();
      view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
      view.http.expectOne(sectionUrl(SECTION)).flush(testSection());
      await view.settle();
      expect(view.q('suggestion-card')).toBeNull();
    });

    it('rejects from the card', async () => {
      const view = await hover();
      view.q<HTMLButtonElement>('card-reject')!.click();
      await view.settle();
      view.http
        .expectOne({ method: 'POST', url: `/api/workspaces/acme/suggestions/${SUGGESTION}/reject` })
        .flush(testSuggestion({ status: 'Rejected' }));
      await view.settle();
      view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
      view.http.expectOne(sectionUrl(SECTION)).flush(testSection());
    });

    it('shows only over the suggestion’s own blocks: marks under its ID elsewhere get no card', async () => {
      // BLOCK_2 carries marks with the suggestion's ID that the API never recorded for it (a client wrote them).
      const view = await render(
        doc(
          liveSection(
            SECTION,
            paragraph(BLOCK, 'Starter', SUGGESTION),
            paragraph(BLOCK_2, 'Seats', SUGGESTION)
          )
        )
      );
      view.http
        .expectOne(SECTIONS_URL)
        .flush([testSection({ state: 'ChangesWaiting', pendingSuggestionIds: [SUGGESTION] })]);
      view.http
        .expectOne((r) => r.url === SUGGESTIONS_URL)
        .flush([testSuggestion({ blocks: [BLOCK] })]);
      await view.settle();
      const over = async (blockId: string) => {
        view.element
          .querySelector(`[data-id="${blockId}"] ins[data-suggestion-id]`)!
          .dispatchEvent(new MouseEvent('mouseover', { bubbles: true }));
        await new Promise((r) => setTimeout(r, 150));
        await view.settle();
      };

      await over(BLOCK_2);
      expect(view.q('suggestion-card')).toBeNull();

      await over(BLOCK);
      expect(view.q('suggestion-card')).not.toBeNull();
      // One block of its own, so no "2 changes in this update".
      expect(view.q('card-review')).toBeNull();
      view.q<HTMLButtonElement>('card-accept')!.click();
      await view.settle();
      const accept = view.http.expectOne({
        method: 'POST',
        url: `/api/workspaces/acme/suggestions/${SUGGESTION}/accept`,
      });
      expect(accept.request.body).toEqual({});
      accept.flush(testSuggestion({ status: 'Accepted' }));
      await view.settle();
      view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
      view.http.expectOne(sectionUrl(SECTION)).flush(testSection());
    });

    it('never shows for a suggestion that isn’t waiting', async () => {
      const view = await render(withSuggestion());
      view.http.expectOne(SECTIONS_URL).flush([testSection()]);
      view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([]);
      await view.settle();
      view.element
        .querySelector('ins[data-suggestion-id]')!
        .dispatchEvent(new MouseEvent('mouseover', { bubbles: true }));
      await new Promise((r) => setTimeout(r, 150));
      await view.settle();
      expect(view.q('suggestion-card')).toBeNull();
    });

    it('never shows for Viewers, who read the accepted view', async () => {
      const view = await hover(true);
      expect(view.q('suggestion-card')).toBeNull();
    });

    it('shows with the caret in a suggestion (keyboard and touch)', async () => {
      const view = await render(withSuggestion());
      view.http.expectOne(SECTIONS_URL).flush([testSection()]);
      view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([testSuggestion()]);
      await view.settle();
      view.editor.commands.focus();
      focused(view.editor);
      vi.spyOn(view.editor.view, 'coordsAtPos').mockReturnValue({
        top: 100,
        bottom: 120,
        left: 40,
        right: 41,
      });
      // Inside the inserted "$15": "Starter " + "$12" + "$" → the caret.
      view.editor.commands.setTextSelection(3 + 'Starter $12$'.length);
      await view.settle();
      expect(view.q('suggestion-card')).not.toBeNull();
    });

    it('doesn’t show for a caret that a remote change moved (a run, someone typing)', async () => {
      const view = await render(withSuggestion());
      view.http.expectOne(SECTIONS_URL).flush([testSection()]);
      view.http.expectOne((r) => r.url === SUGGESTIONS_URL).flush([testSuggestion()]);
      await view.settle();
      focused(view.editor);
      vi.spyOn(view.editor.view, 'coordsAtPos').mockReturnValue({
        top: 100,
        bottom: 120,
        left: 40,
        right: 41,
      });
      const { state } = view.editor;
      view.editor.view.dispatch(
        state.tr
          .setSelection(TextSelection.create(state.doc, 3 + 'Starter $12$'.length))
          .setMeta(ySyncPluginKey, { isChangeOrigin: true })
      );
      await view.settle();
      expect(view.q('suggestion-card')).toBeNull();
    });
  });

  it('brings a notification’s section into view (?section=)', async () => {
    const view = await render(doc(liveSection(SECTION, paragraph(BLOCK, 'Starter'))), {
      section: SECTION,
    });
    view.http.expectOne(SECTIONS_URL).flush([testSection()]);
    await view.settle();
    expect(view.store.highlighted()).toBe(SECTION);
    expect(view.element.querySelector('app-live-section-view')!.classList).toContain(
      'is-highlighted'
    );
  });

  it('asks the page to open the Changes panel', async () => {
    const view = await render(doc(liveSection(SECTION, paragraph(BLOCK, 'Starter'))));
    view.http.expectOne(SECTIONS_URL).flush([testSection()]);
    view.store.showChanges(SECTION);
    expect(view.host.opened).toBe(1);
  });
});

describe('cardPlacement', () => {
  it('places cards below the text, or above it near the bottom of the screen', () => {
    expect(
      cardPlacement({ top: 100, bottom: 120, left: 900 }, { width: 1000, height: 800 })
    ).toEqual({ top: 126, bottom: null, left: 640 });
    expect(
      cardPlacement({ top: 700, bottom: 720, left: 10 }, { width: 1000, height: 800 })
    ).toEqual({ top: null, bottom: 106, left: 10 });
  });
});
