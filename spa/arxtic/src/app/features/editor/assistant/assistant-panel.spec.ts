import { Component, signal } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { Editor } from '@tiptap/core';
import { arxticExtensions } from '@arxtic/doc-core';
import { of } from 'rxjs';
import type { Suggestion } from '@/api/sections';
import { SectionsApiService } from '@/core/services/sections-api';
import { SourcesApiService } from '@/core/services/sources-api';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { AssistantApiService } from '@/features/assistant/assistant-api';
import { FakeAssistantApi, RUN, testRun } from '@/features/assistant/testing';
import { LiveSectionsStore } from '../live-sections/live-sections.store';
import { EditorSidePanelComponent, type PanelTab } from '../panel/side-panel';
import { stubLayout } from '../testing';
import { AssistantStore } from './assistant.store';

const B1 = '11111111-1111-4111-8111-111111111111';
const B2 = '22222222-2222-4222-8222-222222222222';
const SUGGESTION = 'bbbbbbbb-bbbb-4bbb-8bbb-bbbbbbbbbbbb';

/** The editor page's part: it provides the store, and the side panel comes and goes (a sheet on a phone). */
@Component({
  selector: 'app-host',
  imports: [EditorSidePanelComponent],
  providers: [AssistantStore],
  template: `
    @if (editor(); as ed) {
      @if (open()) {
        <app-editor-side-panel
          documentId="doc-1"
          [editor]="ed"
          [editable]="true"
          [(tab)]="tab"
          (closed)="open.set(false)"
        />
      }
    }
  `,
})
class HostComponent {
  readonly editor = signal<Editor | null>(null);
  readonly open = signal(true);
  readonly tab = signal<PanelTab>('assistant');
}

let editor: Editor;

async function render({ assistant = true, access = 'Edit', tab = 'assistant' as PanelTab } = {}) {
  stubLayout();
  const api = new FakeAssistantApi();
  const suggestions = signal<Suggestion[]>([]);
  const live = {
    document: signal({ access, projectId: 'proj-1' }),
    suggestions,
    suggestion: (id?: string | null) => suggestions().find((s) => s.id === id),
    suggestionsState: signal('ready'),
    showsSuggestions: signal(true),
    isResolving: () => false,
    resolve: vi.fn(() => {
      suggestions.set([]);
      return Promise.resolve(true);
    }),
    loadSuggestions: () => Promise.resolve(),
    // What the Sources tab reads: a document without live sections.
    sectionIds: signal([]),
    sections: signal([]),
    sectionsState: signal('idle'),
  };
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      provideSettings({ assistant }),
      provideTestWorkspaces(),
      { provide: AssistantApiService, useValue: api },
      { provide: SectionsApiService, useValue: { create: () => of({ id: 'sec-1' }) } },
      { provide: SourcesApiService, useValue: { create: () => of({ id: 'src-new' }) } },
      { provide: LiveSectionsStore, useValue: live },
    ],
  });
  const fixture = TestBed.createComponent(HostComponent);
  const element = document.createElement('div');
  document.body.append(element);
  editor = new Editor({
    element,
    extensions: arxticExtensions({ collaboration: false }),
    content: {
      type: 'doc',
      content: [
        { type: 'paragraph', attrs: { id: B1 }, content: [{ type: 'text', text: 'Starter: $12' }] },
        { type: 'paragraph', attrs: { id: B2 }, content: [{ type: 'text', text: 'Pro: $30' }] },
      ],
    },
  });
  fixture.componentInstance.tab.set(tab);
  fixture.componentInstance.editor.set(editor);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  const root = fixture.nativeElement as HTMLElement;
  const q = <T extends HTMLElement = HTMLElement>(id: string) =>
    root.querySelector<T>(`[data-testid="${id}"]`);
  const click = async (id: string) => {
    q(id)!.click();
    await settle();
  };
  const type = async (text: string) => {
    const box = q<HTMLTextAreaElement>('assistant-input')!;
    box.value = text;
    box.dispatchEvent(new Event('input'));
    await settle();
  };
  return { host: fixture.componentInstance, root, api, live, suggestions, settle, q, click, type };
}

describe('AssistantPanelComponent', () => {
  afterEach(() => editor.destroy());

  it('refines the selected blocks, and its suggestion can be accepted, and again after Undo', async () => {
    const { api, live, suggestions, settle, q, click, type } = await render();
    await click('assistant-mode-refine');
    editor.commands.setTextSelection({ from: 2, to: 5 });
    await settle();
    expect(q('assistant-selection')!.textContent).toContain('1 block selected');
    editor.commands.setTextSelection({ from: 2, to: editor.state.doc.content.size - 1 });
    await settle();
    expect(q('assistant-selection')!.textContent).toContain('2 blocks selected');

    await type('Shorter');
    await click('assistant-send');
    expect(api.asks).toEqual([
      { mode: 'refine', prompt: 'Shorter', selection: { blocks: [B1, B2] } },
    ]);
    api.finish(
      RUN,
      testRun({
        mode: 'refine',
        suggestionId: SUGGESTION,
        edits: {
          proposed: 2,
          applied: 1,
          notes: [{ edit: 1, block: B2, outcome: 'dropped', reason: 'OutsideScope' }],
        },
      })
    );
    await settle();
    expect(q('assistant-suggestion')!.textContent).toContain('1 of 2 changes made');
    expect(q('assistant-notes')!.textContent).toContain('outside the selection');
    // It can be decided once the document's list has it.
    expect(q<HTMLButtonElement>('assistant-accept')!.disabled).toBe(true);
    const listed = { id: SUGGESTION } as Suggestion;
    suggestions.set([listed]);
    await settle();
    await click('assistant-accept');
    await settle();
    expect(live.resolve).toHaveBeenCalledWith(listed, 'accept');
    expect(q('assistant-decided')!.textContent).toContain('Accepted.');

    suggestions.set([listed]);
    await settle();
    expect(q<HTMLButtonElement>('assistant-accept')!.disabled).toBe(false);
  });

  it('puts the request of a mode that has one in the box, but never over what the person wrote', async () => {
    const { q, click, type } = await render();
    const box = () => q<HTMLTextAreaElement>('assistant-input')!.value;
    await click('assistant-mode-check');
    expect(q('assistant-hint')!.textContent).toContain('against its sources');
    expect(box()).toBe('Check the whole document against its sources.');
    await click('assistant-mode-ask');
    expect(box()).toBe('');
    await type('Only the prices');
    await click('assistant-mode-check');
    expect(box()).toBe('Only the prices');
  });

  it('creates a proposed live section, and says which web page it adds first', async () => {
    const { api, settle, q, click } = await render();
    await click('assistant-mode-suggest_sections');
    await click('assistant-send');
    api.finish(
      RUN,
      testRun({
        mode: 'suggest_sections',
        proposals: [
          {
            title: 'Prices',
            instruction: 'Keep prices current.',
            mode: 'KeepCurrent',
            blocks: [B1],
            sources: [{ sourceId: null, url: 'https://acme.example/pricing' }],
          },
        ],
      })
    );
    await settle();
    expect(q('assistant-proposal-url')!.textContent).toContain('https://acme.example/pricing');
    await click('assistant-create-section');
    await settle();
    expect(q('assistant-proposal-created')).not.toBeNull();
  });

  it('keeps the conversation and a running request across another tab, and the panel closed and opened again', async () => {
    const { host, root, api, settle, q, click, type } = await render();
    await type('What does Starter cost?');
    await click('assistant-send');
    await click('panel-tab-sources');
    expect(q('assistant-panel')).toBeNull();
    api.step(RUN, 'Reading the document');
    await click('panel-tab-assistant');
    expect(q('assistant-turn')!.textContent).toContain('What does Starter cost?');
    expect(q('assistant-steps')!.textContent).toContain('Reading the document');
    await type('Half-written');

    root.querySelector<HTMLButtonElement>('button[aria-label="Close panel"]')!.click();
    await settle();
    expect(q('assistant-panel')).toBeNull();
    host.open.set(true);
    await settle();
    expect(q<HTMLTextAreaElement>('assistant-input')!.value).toBe('Half-written');
    await click('assistant-stop');
    expect(api.cancels).toEqual([RUN]);

    api.finish(RUN, testRun());
    await settle();
    expect(q('assistant-answer')!.querySelector('strong')!.textContent).toBe('$12');
  });

  it('is only for people who can edit, on a server that has it', async () => {
    const reader = await render({ access: 'View' });
    expect(reader.q('assistant-read-only')).not.toBeNull();
    expect(reader.q('assistant-input')).toBeNull();
    TestBed.resetTestingModule();
    editor.destroy();
    const off = await render({ assistant: false, tab: 'sources' });
    expect(off.q('panel-tab-assistant')).toBeNull();
  });
});
