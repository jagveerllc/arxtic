import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { Subject, defer, of } from 'rxjs';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { SourcesApiService } from '@/core/services/sources-api';
import { ProjectsStore } from '@/features/projects/projects.store';
import { AssistantDraftButtonComponent, AssistantDraftDialogComponent } from './draft-dialog';
import { AssistantApiService, type AssistantEvent, type AssistantRun } from './assistant-api';

const RUN = 'aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa';

function setup(options: { ai?: boolean } = {}) {
  const events = new Subject<AssistantEvent>();
  const api = {
    draft: vi.fn(() => of({ runId: RUN })),
    stream: vi.fn(() => events.asObservable()),
    run: vi.fn(() =>
      of({
        id: RUN,
        status: 'Succeeded',
        createdDocumentId: 'new-doc',
        suggestionId: 'sug-1',
      } as AssistantRun)
    ),
    cancel: vi.fn(() => of(undefined)),
  };
  const sources = {
    list: vi.fn(() =>
      of([
        { id: 'src-1', name: 'Pricing page' },
        { id: 'src-2', name: 'Blog' },
      ])
    ),
  };
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      provideSettings(),
      provideTestWorkspaces([
        testWorkspace({
          entitlements: {
            tier: 't',
            features: options.ai === false ? [] : ['ai'],
            limits: {},
            included: true,
          },
        }),
      ]),
      { provide: AssistantApiService, useValue: api },
      { provide: SourcesApiService, useValue: sources },
      { provide: ProjectsStore, useValue: { active: () => [{ id: 'proj-1', name: 'Roadmap' }] } },
    ],
  });
  return { api, sources, events };
}

describe('AssistantDraftDialogComponent', () => {
  it('drafts in the project from the chosen sources, then opens the new document at its suggestion', async () => {
    const { api, events } = setup();
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const fixture = TestBed.createComponent(AssistantDraftDialogComponent);
    fixture.componentRef.setInput('projectId', 'proj-1');
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const prompt = root.querySelector<HTMLTextAreaElement>('[data-testid="draft-prompt"]')!;
    prompt.value = 'A brief on Acme';
    prompt.dispatchEvent(new Event('input'));
    root.querySelectorAll<HTMLInputElement>('[data-testid="draft-source"]')[0]!.click();
    fixture.detectChanges();

    root.querySelector<HTMLButtonElement>('[data-testid="draft-submit"]')!.click();
    fixture.detectChanges();
    expect(api.draft).toHaveBeenCalledWith({
      mode: 'draft',
      prompt: 'A brief on Acme',
      projectId: 'proj-1',
      sourceIds: ['src-1'],
    });
    events.next({ event: 'step', data: { tool: 'read_document', label: 'Reading the document' } });
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="draft-steps"]')!.textContent).toContain(
      'Reading the document'
    );
    events.next({ event: 'done', data: { status: 'Succeeded' } });

    expect(navigate).toHaveBeenCalledWith(['/w', 'acme', 'd', 'new-doc'], {
      queryParams: { panel: 'changes', suggestion: 'sug-1', assistantRun: RUN },
    });
  });

  it('shows where the document goes, and follows a draft whose progress broke off only while it is open', async () => {
    const { api, events } = setup();
    let asked = 0;
    api.run.mockReturnValue(
      defer(() => {
        asked++;
        return of({ id: RUN, status: 'Running' } as AssistantRun);
      })
    );
    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    const fixture = TestBed.createComponent(AssistantDraftDialogComponent);
    const settle = async () => {
      fixture.detectChanges();
      await fixture.whenStable();
      fixture.detectChanges();
    };
    await settle();
    const root = fixture.nativeElement as HTMLElement;
    expect(root.querySelector<HTMLSelectElement>('[data-testid="draft-project"]')!.value).toBe(
      'proj-1'
    );
    const prompt = root.querySelector<HTMLTextAreaElement>('[data-testid="draft-prompt"]')!;
    prompt.value = 'x';
    prompt.dispatchEvent(new Event('input'));
    await settle();
    root.querySelector<HTMLButtonElement>('[data-testid="draft-submit"]')!.click();

    vi.useFakeTimers();
    try {
      events.error(new Error('gone'));
      await vi.advanceTimersByTimeAsync(2500);
      expect(asked).toBe(3);
      fixture.destroy();
      await vi.advanceTimersByTimeAsync(5000);
      expect(asked).toBe(3);
      expect(navigate).not.toHaveBeenCalled();
    } finally {
      vi.useRealTimers();
    }
  });

  it('says why a draft failed, and offers the document it left', async () => {
    const { api, events } = setup();
    api.run.mockReturnValue(
      of({
        id: RUN,
        status: 'Failed',
        error: 'The AI provider couldn’t be reached.',
        createdDocumentId: 'left',
      } as AssistantRun)
    );
    const fixture = TestBed.createComponent(AssistantDraftDialogComponent);
    fixture.componentRef.setInput('projectId', 'proj-1');
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    const root = fixture.nativeElement as HTMLElement;
    const prompt = root.querySelector<HTMLTextAreaElement>('[data-testid="draft-prompt"]')!;
    prompt.value = 'x';
    prompt.dispatchEvent(new Event('input'));
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    root.querySelector<HTMLButtonElement>('[data-testid="draft-submit"]')!.click();
    expect(api.draft).toHaveBeenCalled();
    events.next({ event: 'done', data: { status: 'Failed' } });
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    expect(root.querySelector('[data-testid="draft-error"]')!.textContent).toContain(
      'couldn’t be reached'
    );
    expect(root.textContent).toContain('Open the new document');
  });
});

describe('AssistantDraftButtonComponent', () => {
  it('shows only when the plan has ai', () => {
    setup({ ai: false });
    const fixture = TestBed.createComponent(AssistantDraftButtonComponent);
    fixture.detectChanges();
    expect(
      (fixture.nativeElement as HTMLElement).querySelector('[data-testid="assistant-draft"]')
    ).toBeNull();
  });

  it('opens the dialog', () => {
    setup();
    const fixture = TestBed.createComponent(AssistantDraftButtonComponent);
    fixture.detectChanges();
    (fixture.nativeElement as HTMLElement)
      .querySelector<HTMLButtonElement>('[data-testid="assistant-draft"]')!
      .click();
    fixture.detectChanges();
    expect(
      (fixture.nativeElement as HTMLElement).querySelector('[data-testid="assistant-draft-dialog"]')
    ).not.toBeNull();
  });
});
