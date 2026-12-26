import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { HttpTestingController } from '@angular/common/http/testing';
import { NodeSelection } from '@tiptap/pm/state';
import type { Editor, JSONContent } from '@tiptap/core';
import { ToastService } from '@jagveerllc/platform/ui';
import { EmbedPickerComponent, SEARCH_DEBOUNCE_MS } from '../embeds/embed-picker';
import type { LiveValue } from '../embeds/embeds-api';
import { EmbedsStore, pickEmbed } from '../embeds/embeds.store';
import {
  HOST,
  SECTION,
  SOURCE,
  cleanupEmbeds,
  doc,
  paragraph,
  setupEmbeds,
} from '../embeds/testing';
import { LiveSectionsStore } from '../live-sections/live-sections.store';
import { SUGGESTER_SLASH_ITEMS } from '../extensions/slash-command';
import { EDITOR_EDITABLE } from '../node-views/editable';
import { LiveValuesComponent, NO_VALUE_YET, ONLY_THE_VALUE, valuesIn } from './live-values';

const OTHER = '7c1a2f3e-5b6c-4d7e-8f9a-0b1c2d3e4f5a';
const ROUTES = '/api/workspaces/acme';
const valueUrl = (sectionId = SECTION) => `${ROUTES}/documents/${HOST}/values/${sectionId}`;

const value = (text: string, id = SECTION): JSONContent => ({
  type: 'mention',
  attrs: { kind: 'value', id, label: text },
});
const sentence = (id: string, ...content: JSONContent[]): JSONContent => ({
  type: 'paragraph',
  attrs: { id },
  content,
});
const text = (words: string): JSONContent => ({ type: 'text', text: words });

const view = (overrides: Partial<LiveValue> = {}): LiveValue => ({
  sectionId: SECTION,
  kept: true,
  source: {
    documentId: SOURCE,
    documentTitle: 'Live values',
    title: 'Starter price',
    value: '$49',
    lastChangedAt: '2026-12-20T10:00:00Z',
  },
  ...overrides,
});

/** The page's part: it provides the stores that the picker and the values share. */
@Component({
  selector: 'app-values-host',
  standalone: true,
  imports: [EmbedPickerComponent, LiveValuesComponent],
  providers: [
    EmbedsStore,
    { provide: EDITOR_EDITABLE, useFactory: () => signal(true) },
    {
      provide: LiveSectionsStore,
      useFactory: () => ({ document: signal({ projectId: 'p1', access: 'Edit' }) }),
    },
  ],
  template: `
    <app-embed-picker [editor]="editor()" />
    <app-live-values [editor]="editor()" />
  `,
})
class ValuesHostComponent {
  readonly editor = signal<Editor | null>(null);
}

describe('LiveValuesComponent', () => {
  afterEach(() => {
    TestBed.inject(HttpTestingController).match(() => true);
    cleanupEmbeds();
    vi.useRealTimers();
  });

  function open(content: JSONContent) {
    const setup = setupEmbeds(content);
    const fixture = TestBed.createComponent(ValuesHostComponent);
    fixture.debugElement.injector.get(EmbedsStore).attach(HOST);
    fixture.componentInstance.editor.set(setup.editor);
    fixture.detectChanges();
    const q = <T extends Element = HTMLElement>(id: string) =>
      fixture.nativeElement.querySelector(`[data-testid="${id}"]`) as T | null;
    const click = (id: string) => {
      q<HTMLButtonElement>(id)!.click();
      fixture.detectChanges();
    };
    const values = () => {
      const found: string[] = [];
      setup.editor.state.doc.descendants((node) => {
        if (node.type.name === 'mention') found.push(node.attrs['label'] as string);
      });
      return found;
    };
    const press = (pos: number) => {
      const node = setup.editor.state.doc.nodeAt(pos)!;
      const handled = setup.editor.view.someProp('handleClickOn', (handle) =>
        handle(setup.editor.view, pos, node, pos, new MouseEvent('click'), true)
      );
      fixture.detectChanges();
      return !!handled;
    };
    return { ...setup, fixture, q, click, values, press };
  }

  it('puts in what a section says, and keeps it current from then on', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const page = open(doc(paragraph('p1', 'Starter costs ')));
    page.editor.commands.setTextSelection(15);
    expect(pickEmbed(page.editor, 'value')).toBe(true);
    page.fixture.detectChanges();
    await vi.advanceTimersByTimeAsync(SEARCH_DEBOUNCE_MS);
    const request = page.http.expectOne((r) => r.url === `${ROUTES}/sections`);
    expect(request.request.params.get('valuesFor')).toBe(HOST);
    expect(request.request.params.has('exclude')).toBe(false);
    request.flush([
      {
        sectionId: SECTION,
        title: 'Starter price',
        documentId: SOURCE,
        documentTitle: 'Live values',
        mode: 'KeepCurrent',
        lastChangedAt: null,
        embeddedIn: 1,
        value: '$49',
      },
    ]);
    page.fixture.detectChanges();
    expect(page.q('embed-option')!.textContent).toMatch(/\$49\s+Starter price\s+in Live values/);

    page.click('embed-option');
    expect(page.editor.getText()).toBe('Starter costs $49');
    page.http.expectOne({ method: 'PUT', url: valueUrl() }).flush(view());
  });

  it("takes no value where a live section writes, and isn't in a suggester's menu", () => {
    const page = open(
      doc({
        type: 'liveSection',
        attrs: { sectionId: OTHER },
        content: [sentence('s1', text('It costs '), value('$49'))],
      })
    );
    page.editor.commands.setTextSelection(4);
    pickEmbed(page.editor, 'value');
    page.fixture.detectChanges();
    expect(page.q('embed-picker')!.textContent).toContain('which writes its own text');
    expect(page.q('new-value-open')).toBeNull();
    // And one that is there is only text.
    expect(page.press(11)).toBe(false);
    expect(valuesIn(page.editor.state.doc.content)).toEqual([]);
    expect(SUGGESTER_SLASH_ITEMS.map((item) => item.key)).not.toContain('value');
  });

  it('says where a value comes from, and turns it into text', () => {
    const page = open(doc(sentence('p1', text('It costs '), value('$49'))));
    expect(page.press(10)).toBe(true);
    page.http.expectOne({ method: 'GET', url: valueUrl() }).flush(view());
    page.fixture.detectChanges();
    const dialog = page.q('live-value')!;
    expect(dialog.querySelector('h2')!.textContent).toContain('Starter price');
    expect(page.q<HTMLAnchorElement>('live-value-source')!.getAttribute('href')).toBe(
      `/w/acme/d/${SOURCE}`
    );
    expect(dialog.textContent).toContain('it changes here within a minute or two');
    expect(page.q('live-value-keep')).toBeNull();

    page.click('live-value-text');
    expect(page.q('live-value')).toBeNull();
    expect(page.values()).toEqual([]);
    expect(page.editor.getText()).toBe('It costs $49');
  });

  it('opens with Enter, and keeps a value that nobody kept here yet', async () => {
    const page = open(doc(sentence('p1', value('$45'))));
    page.editor.view.dispatch(
      page.editor.state.tr.setSelection(NodeSelection.create(page.editor.state.doc, 1))
    );
    page.editor.view.someProp('handleKeyDown', (handle) =>
      handle(page.editor.view, new KeyboardEvent('keydown', { key: 'Enter' }))
    );
    page.http.expectOne({ method: 'GET', url: valueUrl() }).flush(view({ kept: false }));
    page.fixture.detectChanges();
    expect(page.q('live-value')!.textContent).toContain("isn't kept current in this document");

    page.click('live-value-keep');
    page.http.expectOne({ method: 'PUT', url: valueUrl() }).flush(view());
    await page.fixture.whenStable();
    page.fixture.detectChanges();
    expect(page.q('live-value')!.textContent).toContain('it changes here within a minute or two');
  });

  it.each([
    [view({ source: null }), 'Its live section is gone'],
    [view({ source: { ...view().source!, value: null } }), "doesn't say one short text right now"],
  ])('says when nothing can be kept', (answer, said) => {
    const page = open(doc(sentence('p1', value('$49'))));
    page.press(1);
    page.http.expectOne({ method: 'GET', url: valueUrl() }).flush(answer);
    page.fixture.detectChanges();
    expect(page.q('live-value')!.textContent).toContain(said);
  });

  it('keeps the values someone pastes', () => {
    const page = open(doc(paragraph('p1', '')));
    page.editor.view.pasteHTML(
      `<p>From <span data-mention data-kind="value" data-mention-id="${SECTION}" data-label="$49">$49</span></p>`,
      new Event('paste') as ClipboardEvent
    );
    expect(page.values()).toEqual(['$49']);
    // One that this document can't show stays as it is, and nobody is told off for a paste.
    page.http
      .expectOne({ method: 'PUT', url: valueUrl() })
      .flush(null, { status: 404, statusText: 'Not Found' });
    expect(TestBed.inject(ToastService).toasts()).toEqual([]);
  });

  it("makes a new value in the project's Live values document", async () => {
    const page = open(doc(paragraph('p1', 'It costs ')));
    page.editor.commands.setTextSelection(10);
    pickEmbed(page.editor, 'value');
    page.fixture.detectChanges();
    page.click('new-value-open');
    expect(page.q('embed-picker')).toBeNull();
    const component = page.fixture.debugElement.children.at(1)!
      .componentInstance as LiveValuesComponent;
    expect(page.q<HTMLButtonElement>('new-value-create')!.disabled).toBe(true);
    component.form.update((form) => ({
      ...form,
      title: 'Starter price',
      instruction: 'The monthly price of Starter.',
      inputs: ['source:a1'],
    }));
    page.fixture.detectChanges();
    page.click('new-value-create');

    // One that only some people can open isn't used: what it says shows nowhere else.
    page.http
      .expectOne((r) => r.method === 'GET' && r.url === `${ROUTES}/documents`)
      .flush([{ id: 'secret', title: 'Live values', restricted: true }]);
    await page.settle();
    const made = page.http.expectOne({ method: 'POST', url: `${ROUTES}/documents` });
    expect(made.request.body).toEqual({ projectId: 'p1', title: 'Live values' });
    made.flush({ id: SOURCE });
    await page.settle();
    const section = page.http.expectOne({
      method: 'POST',
      url: `${ROUTES}/documents/${SOURCE}/sections`,
    });
    expect(section.request.body).toMatchObject({
      title: 'Starter price',
      instruction: `The monthly price of Starter.\n\n${ONLY_THE_VALUE}`,
      changes: 'AskFirst',
      inputs: [{ kind: 'Source', sourceId: 'a1' }],
    });
    expect(section.request.body.placement).toBeUndefined();
    section.flush({ id: SECTION, title: 'Starter price' });
    await page.settle();
    page.fixture.detectChanges();

    expect(page.values()).toEqual([NO_VALUE_YET]);
    page.http.expectOne({ method: 'PUT', url: valueUrl() }).flush(view());
    expect(page.q('new-value')).toBeNull();
    expect(TestBed.inject(ToastService).toasts()[0]!.message).toContain('“Starter price”');
  });
});
