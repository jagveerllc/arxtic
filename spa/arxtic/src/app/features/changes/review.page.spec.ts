import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import { SingleKeys } from '@jagveerllc/platform/palette';
import type { WaitingChange } from '@/api/sections';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import {
  BLOCK,
  BLOCK_2,
  SECTION,
  testEdit,
  testSuggestion,
} from '@/features/editor/live-sections/testing';
import { ReviewPageComponent } from './review.page';
import { ReviewStore } from './review.store';

const URL = '/api/workspaces/acme/review';

function waiting(id: string, document: string, blocks = [BLOCK]): WaitingChange {
  return {
    document: { id: document, title: `Document ${document}`, projectId: 'p1' },
    section: { id: SECTION, title: 'Pricing' },
    suggestion: testSuggestion({
      id,
      documentId: document,
      summary: `Change ${id}`,
      blocks,
      edits: blocks.map((block) => testEdit({ block })),
    }),
    changes: [...blocks, 'forged'].map((block) => ({
      suggestionId: id,
      block,
      type: 'paragraph',
      op: 'change',
      words: [
        { op: 'equal', text: 'Starter is ' },
        { op: 'delete', text: '$12' },
        { op: 'insert', text: '$15' },
      ],
    })),
  };
}

async function render(
  changes: WaitingChange[],
  { role = 'Member' as const, total = changes.length } = {}
) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces([testWorkspace({ role })]),
    ],
  });
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(ReviewPageComponent);
  const element = fixture.nativeElement as HTMLElement;
  document.body.append(element);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    await new Promise((r) => setTimeout(r, 0));
    fixture.detectChanges();
  };
  await settle();
  http.match((r) => r.url.endsWith('/projects')).forEach((r) => r.flush([]));
  const list = http.expectOne((r) => r.url === URL);
  expect(list.request.params.get('limit')).toBe('100');
  expect(list.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
  list.flush({ total, changes });
  await settle();
  const item = (id: string) => element.querySelector<HTMLElement>(`[data-review="${id}"]`)!;
  const q = (testId: string, root: Element = element) =>
    root.querySelector<HTMLElement>(`[data-testid="${testId}"]`);
  const key = async (name: string) => {
    const init = { key: name, bubbles: true, cancelable: true };
    document.activeElement!.dispatchEvent(new KeyboardEvent('keydown', init));
    await settle();
  };
  const answer = async (
    id: string,
    action: string,
    status: 'Pending' | 'Accepted' | 'Rejected',
    blocks: string[] = []
  ) => {
    const request = http.expectOne(`/api/workspaces/acme/suggestions/${id}/${action}`);
    request.flush({ ...changes.find((c) => c.suggestion.id === id)!.suggestion, status, blocks });
    await settle();
    return request.request;
  };
  const store = TestBed.inject(ReviewStore);
  return { http, element, settle, item, q, key, answer, store };
}

describe('ReviewPageComponent', () => {
  afterEach(() => {
    TestBed.inject(HttpTestingController).verify();
    document.body.innerHTML = '';
  });

  it('lists what waits by document, with the words that change and the sources', async () => {
    const view = await render([waiting('s1', 'd1'), waiting('s2', 'd2'), waiting('s3', 'd1')]);
    const documents = view.element.querySelectorAll('[data-testid="review-document"]');
    expect([...documents].map((d) => d.textContent)).toEqual(['Document d1', 'Document d2']);
    expect(documents[0].getAttribute('href')).toBe('/w/acme/d/d1');
    const first = view.item('s1');
    expect(first.textContent).toContain('Live section · Pricing');
    expect(first.querySelector('del')!.textContent).toBe('$12');
    expect(first.querySelector('ins')!.textContent).toBe('$15');
    // Only the blocks recorded for it, and its sources from the start.
    expect(first.querySelectorAll('[data-testid="change-block"]')).toHaveLength(1);
    expect(view.q('citation', first)!.textContent).toContain('Starter $15/mo');
    expect(view.store.waiting()).toBe(3);
  });

  it('leaves the keys alone when shortcuts of one key are off', async () => {
    const view = await render([waiting('s1', 'd1')]);
    const keys = TestBed.inject(SingleKeys);
    keys.turn(false);
    await view.settle();
    expect(view.q('review-keys')).toBeNull();
    view.item('s1').focus();
    await view.key('a');
    expect(view.store.waiting()).toBe(1);
    keys.turn(true);
  });

  it('is worked through with the keys: decide, go on, go back and undo', async () => {
    const view = await render([waiting('s1', 'd1'), waiting('s2', 'd1'), waiting('s3', 'd2')]);
    view.item('s1').focus();
    await view.key('a');
    expect((await view.answer('s1', 'accept', 'Accepted')).body).toEqual({});
    expect(view.q('review-decided', view.item('s1'))!.textContent).toContain('Accepted');
    expect(view.q('review-said')!.textContent).toBe('Accepted: Change s1');
    expect(document.activeElement).toBe(view.item('s2'));
    expect(view.store.waiting()).toBe(2);

    await view.key('j');
    expect(document.activeElement).toBe(view.item('s3'));
    await view.key('r');
    await view.answer('s3', 'reject', 'Rejected');
    // Nothing waits after it: back to what still does.
    expect(document.activeElement).toBe(view.item('s2'));

    await view.key('k');
    await view.key('u');
    expect((await view.answer('s1', 'undo', 'Pending', [BLOCK])).body).toEqual({ blocks: [BLOCK] });
    expect(document.activeElement).toBe(view.item('s1'));
    expect(view.q('accept', view.item('s1'))).not.toBeNull();
    expect(view.store.waiting()).toBe(2);
    // On one that waits, the change decided last comes back.
    await view.key('j');
    await view.key('u');
    await view.answer('s3', 'undo', 'Pending', [BLOCK]);
    expect(view.store.waiting()).toBe(3);

    const navigate = vi.spyOn(TestBed.inject(Router), 'navigate').mockResolvedValue(true);
    await view.key('o');
    expect(navigate).toHaveBeenCalledWith(['/w', 'acme', 'd', 'd2'], {
      queryParams: { panel: 'changes', suggestion: 's3', block: undefined },
    });
  });

  it('decides one part, and takes only that back', async () => {
    const view = await render([waiting('s1', 'd1', [BLOCK, BLOCK_2])]);
    view.q('reject-block', view.item('s1'))!.click();
    expect((await view.answer('s1', 'reject', 'Pending', [BLOCK_2])).body).toEqual({
      blocks: [BLOCK],
    });
    expect(view.item('s1').querySelectorAll('[data-testid="change-block"]')).toHaveLength(1);
    expect(view.store.waiting()).toBe(1);
    view.q('review-undo')!.click();
    expect((await view.answer('s1', 'undo', 'Pending', [BLOCK, BLOCK_2])).body).toEqual({
      blocks: [BLOCK],
    });
    expect(view.item('s1').querySelectorAll('[data-testid="change-block"]')).toHaveLength(2);
    expect(view.q('review-decided')).toBeNull();
  });

  it('asks why after a reject, and says it once it is too late to undo', async () => {
    const view = await render([waiting('s1', 'd1')]);
    view.q('reject')!.click();
    await view.answer('s1', 'reject', 'Rejected');
    view.q('reason-KeepWording')!.click();
    const why = view.http.expectOne({
      method: 'PUT',
      url: '/api/workspaces/acme/suggestions/s1/reason',
    });
    expect(why.request.body).toEqual({ reason: 'KeepWording' });
    why.flush(
      testSuggestion({ id: 's1', status: 'Rejected', blocks: [], rejectReason: 'KeepWording' })
    );
    await view.settle();
    expect(view.q('reason-KeepWording')!.getAttribute('aria-pressed')).toBe('true');

    view.q('review-undo')!.click();
    view.http
      .expectOne('/api/workspaces/acme/suggestions/s1/undo')
      .flush({ type: 'undo-expired' }, { status: 409, statusText: 'Conflict' });
    await view.settle();
    expect(view.q('review-undo')).toBeNull();
    expect(view.q('review-decided')).not.toBeNull();
  });

  it('reads the list again when someone else decided first, and offers what came since', async () => {
    const view = await render([waiting('s1', 'd1')], { total: 3 });
    expect(view.q('review-more')!.textContent).toContain('Show 2 more changes');
    view.q('accept')!.click();
    view.http
      .expectOne('/api/workspaces/acme/suggestions/s1/accept')
      .flush({ type: 'suggestion-resolved' }, { status: 409, statusText: 'Conflict' });
    await view.settle();
    view.http.expectOne((r) => r.url === URL).flush({ total: 0, changes: [] });
    await view.settle();
    expect(view.q('review-empty')).not.toBeNull();
  });
});
