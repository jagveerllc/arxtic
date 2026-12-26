import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { Router } from '@angular/router';
import { HttpTestingController } from '@angular/common/http/testing';
import type { Editor } from '@tiptap/core';
import { ELSEWHERE_LIMIT, EmbedPickerComponent, SEARCH_DEBOUNCE_MS } from './embed-picker';
import type { EmbeddableSection } from './embeds-api';
import { EmbedsStore, pickEmbed } from './embeds.store';
import { EDITOR_EDITABLE } from '../node-views/editable';
import { HOST, SECTION, SOURCE, cleanupEmbeds, doc, paragraph, setupEmbeds } from './testing';

const option = (overrides: Partial<EmbeddableSection> = {}): EmbeddableSection => ({
  sectionId: SECTION,
  title: 'Plans',
  documentId: SOURCE,
  documentTitle: 'Pricing source',
  mode: 'KeepCurrent',
  lastChangedAt: null,
  embeddedIn: 2,
  ...overrides,
});

/** The page's part: it provides the store and the editable signal the picker shares. */
@Component({
  selector: 'app-picker-host',
  standalone: true,
  imports: [EmbedPickerComponent],
  providers: [EmbedsStore, { provide: EDITOR_EDITABLE, useFactory: () => signal(true) }],
  template: `<app-embed-picker [editor]="editor()" />`,
})
class PickerHostComponent {
  readonly editor = signal<Editor | null>(null);
}

describe('EmbedPickerComponent', () => {
  afterEach(() => {
    TestBed.inject(HttpTestingController).match(() => true);
    cleanupEmbeds();
    vi.useRealTimers();
  });

  function open(editableAtFirst = true) {
    const view = setupEmbeds(doc(paragraph('p1', 'One'), paragraph('p2', 'Two')));
    const fixture = TestBed.createComponent(PickerHostComponent);
    const store = fixture.debugElement.injector.get(EmbedsStore);
    const editable = fixture.debugElement.injector.get(EDITOR_EDITABLE);
    store.attach(HOST);
    editable.set(editableAtFirst);
    fixture.componentInstance.editor.set(view.editor);
    fixture.detectChanges();
    const q = <T extends Element = HTMLElement>(id: string) =>
      fixture.nativeElement.querySelector(`[data-testid="${id}"]`) as T | null;
    return { ...view, store, editable, fixture, q };
  }

  it('opens from the slash menu, searches the workspace without this document, and puts the chosen section in', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const view = open();
    expect(pickEmbed(view.editor, 'embed')).toBe(true);
    view.fixture.detectChanges();
    expect(view.q('embed-picker')).not.toBeNull();
    await vi.advanceTimersByTimeAsync(SEARCH_DEBOUNCE_MS);
    const first = view.http.expectOne((r) => r.url === '/api/workspaces/acme/sections');
    expect(first.request.params.get('exclude')).toBe(HOST);
    expect(first.request.params.has('q')).toBe(false);
    first.flush([option()]);
    view.fixture.detectChanges();
    expect(view.q('embed-option')!.textContent).toContain('in Pricing source');
    expect(view.q('embed-option')!.textContent).toContain('Shown in 2 documents');

    const search = view.q<HTMLInputElement>('embed-picker-search')!;
    search.value = 'pri';
    search.dispatchEvent(new Event('input'));
    search.value = 'pricing';
    search.dispatchEvent(new Event('input'));
    await vi.advanceTimersByTimeAsync(SEARCH_DEBOUNCE_MS);
    const searched = view.http.expectOne((r) => r.url === '/api/workspaces/acme/sections');
    expect(searched.request.params.get('q')).toBe('pricing');
    searched.flush([option()]);
    view.fixture.detectChanges();

    view.q<HTMLButtonElement>('embed-option')!.click();
    view.fixture.detectChanges();
    expect(view.q('embed-picker')).toBeNull();
    expect(view.editor.getJSON().content!.map((n) => n.type)).toContain('sectionEmbed');
    expect(
      view.editor.getJSON().content!.find((n) => n.type === 'sectionEmbed')!.attrs!['sectionId']
    ).toBe(SECTION);
  });

  it('shows a section in another document, searched on the server: that document opens with it', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const view = open();
    const router = TestBed.inject(Router);
    const navigate = vi.spyOn(router, 'navigate').mockResolvedValue(true);
    const summary = (id: string, title: string) => ({
      id,
      projectId: 'p',
      title,
      updatedAt: '',
      lastEditedAt: null,
      lastEditedBy: null,
      liveSectionCount: 0,
      changesWaiting: 0,
      staleSections: 0,
      deletedAt: null,
    });
    view.store.showElsewhere.set({ sectionId: SECTION, title: 'Plans', documentId: SOURCE });
    view.fixture.detectChanges();
    await vi.advanceTimersByTimeAsync(SEARCH_DEBOUNCE_MS);
    const first = view.http.expectOne((r) => r.url === '/api/workspaces/acme/documents');
    expect(first.request.params.has('q')).toBe(false);
    expect(first.request.params.get('limit')).toBe(String(ELSEWHERE_LIMIT + 1)); // never the whole workspace
    first.flush([summary(SOURCE, 'Pricing source'), summary('b2', 'Board memo')]);
    view.fixture.detectChanges();
    const titles = () =>
      (
        Array.from(
          view.fixture.nativeElement.querySelectorAll('[data-testid="embed-elsewhere-option"]')
        ) as HTMLButtonElement[]
      ).map((o) => o.textContent!.trim());
    expect(titles()).toEqual(['Board memo']); // not its own document

    const search = view.q<HTMLInputElement>('embed-elsewhere-search')!;
    search.value = 'quarter';
    search.dispatchEvent(new Event('input'));
    await vi.advanceTimersByTimeAsync(SEARCH_DEBOUNCE_MS);
    const searched = view.http.expectOne((r) => r.url === '/api/workspaces/acme/documents');
    expect(searched.request.params.get('q')).toBe('quarter');
    searched.flush([summary('b4', 'Quarterly memo')]);
    view.fixture.detectChanges();
    expect(titles()).toEqual(['Quarterly memo']);

    search.value = 'zzz';
    search.dispatchEvent(new Event('input'));
    await vi.advanceTimersByTimeAsync(SEARCH_DEBOUNCE_MS);
    view.http
      .expectOne((r) => r.url === '/api/workspaces/acme/documents')
      .flush('down', { status: 503, statusText: 'Unavailable' });
    view.fixture.detectChanges();
    expect(view.fixture.nativeElement.textContent).toContain('No other documents match.');

    search.value = '';
    search.dispatchEvent(new Event('input'));
    await vi.advanceTimersByTimeAsync(SEARCH_DEBOUNCE_MS);
    view.http
      .expectOne((r) => r.url === '/api/workspaces/acme/documents')
      .flush([summary('b2', 'Board memo')]);
    view.fixture.detectChanges();
    const options = Array.from(
      view.fixture.nativeElement.querySelectorAll('[data-testid="embed-elsewhere-option"]')
    ) as HTMLButtonElement[];
    options[0]!.click();
    expect(navigate).toHaveBeenCalledWith(['/w', 'acme', 'd', 'b2'], {
      state: { embed: { documentId: 'b2', sectionId: SECTION } },
    });
  });

  it('puts a section that was sent here at the end once the document can be edited, once', async () => {
    // Not editable yet (the first sync hasn't happened): nothing goes in.
    const view = open(false);
    const router = TestBed.inject(Router);
    await router.navigate([], { state: { embed: { documentId: HOST, sectionId: SECTION } } });
    view.fixture.detectChanges();
    await view.settle();
    expect(view.editor.getJSON().content!.map((n) => n.type)).toEqual(['paragraph', 'paragraph']);

    view.editable.set(true);
    view.fixture.detectChanges();
    await view.settle();
    expect(view.editor.getJSON().content!.map((n) => n.type)).toEqual([
      'paragraph',
      'paragraph',
      'sectionEmbed',
    ]);

    view.editable.set(false);
    view.fixture.detectChanges();
    view.editable.set(true);
    view.fixture.detectChanges();
    await view.settle();
    expect(view.editor.getJSON().content!.filter((n) => n.type === 'sectionEmbed')).toHaveLength(1);
  });

  it('puts nothing in because of an address, or of a section sent to another document', async () => {
    const view = open();
    const router = TestBed.inject(Router);
    await router.navigate([], { queryParams: { embed: SECTION } });
    await router.navigate([], { state: { embed: { documentId: SOURCE, sectionId: SECTION } } });
    view.fixture.detectChanges();
    await view.settle();
    expect(view.editor.getJSON().content!.map((n) => n.type)).toEqual(['paragraph', 'paragraph']);
  });
});
