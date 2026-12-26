import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { diffDocs, markdownToDoc, type DocDiff } from '@arxtic/doc-core';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { ToastService } from '@jagveerllc/platform/ui';
import type { Version } from '@/api/documents';
import { testEditor } from '../testing';
import { HistoryPanelComponent } from './history-panel';
import { diffRows, VersionDiffComponent } from './version-diff';

const URL = '/api/workspaces/acme/documents/d1/versions';

function version(number: number, overrides: Partial<Version> = {}): Version {
  return {
    id: `v${number}`,
    number,
    reason: 'Auto',
    name: null,
    summary: null,
    createdAt: '2026-11-01T10:00:00Z',
    editors: [{ id: 'u1', name: 'Ada Lovelace' }],
    suggestionId: null,
    ...overrides,
  };
}

async function render(editable = true) {
  TestBed.configureTestingModule({
    imports: [HistoryPanelComponent],
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces(),
    ],
  });
  const editor = testEditor('# Plan\n\nPrice is $15.\n\nNew paragraph.');
  const fixture = TestBed.createComponent(HistoryPanelComponent);
  fixture.componentRef.setInput('documentId', 'd1');
  fixture.componentRef.setInput('editor', editor);
  fixture.componentRef.setInput('editable', editable);
  fixture.detectChanges();
  const http = TestBed.inject(HttpTestingController);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  const element = fixture.nativeElement as HTMLElement;
  const click = async (testId: string) => {
    element.querySelector<HTMLElement>(`[data-testid="${testId}"]`)!.click();
    await settle();
  };
  return { fixture, editor, http, settle, element, click };
}

describe('HistoryPanelComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('lists the versions newest first, with their reason, name and editors', async () => {
    const view = await render();
    view.http
      .expectOne(URL)
      .flush([
        version(1, { reason: 'Created' }),
        version(3, { reason: 'Named', name: 'Sent to legal' }),
        version(2),
      ]);
    await view.settle();

    const rows = view.element.querySelectorAll('[data-testid="version-list"] li');
    expect(
      Array.from(rows).map((r) => r.textContent!.replace(/\s+/g, ' ').trim().split(' ')[0])
    ).toEqual(['Sent', 'Version', 'Version']);
    expect(rows[0]!.textContent).toContain('Named');
    expect(rows[1]!.textContent).toContain('Autosaved');
    expect(rows[2]!.textContent).toContain('Created');
    expect(rows[0]!.textContent).toContain('Ada Lovelace');
    view.editor.destroy();
  });

  it('shows what a version changed from the one before it, or from now', async () => {
    const view = await render();
    view.http.expectOne(URL).flush([version(2), version(1)]);
    await view.settle();

    await view.click('version-2');
    const before = markdownToDoc('# Plan\n\nPrice is $12.');
    const after = markdownToDoc('# Plan\n\nPrice is $15.');
    // Same block IDs in both versions, as the document keeps them.
    after.content!.forEach(
      (block, i) => (block.attrs = { ...block.attrs, id: before.content![i]!.attrs!['id'] })
    );
    view.http.expectOne(`${URL}/v2`).flush({ version: version(2), content: after, markdown: '' });
    view.http.expectOne(`${URL}/v1`).flush({ version: version(1), content: before, markdown: '' });
    await view.settle();

    expect(view.element.querySelector('[data-testid="version-title"]')!.textContent).toContain(
      'Version 2'
    );
    const edited = view.element.querySelector('[data-testid="diff-edited"]')!;
    expect(edited.querySelector('del')!.textContent).toContain('12');
    expect(edited.querySelector('ins')!.textContent).toContain('15');

    await view.click('compare-current');
    expect(view.element.querySelector('[data-testid="diff-summary"]')!.textContent).toMatch(
      /added|removed|edited/
    );
    view.editor.destroy();
  });

  it('shows an empty starting document and omits its synthetic paragraph in both directions', async () => {
    const view = await render();
    view.http.expectOne(URL).flush([version(1, { reason: 'Created' })]);
    await view.settle();
    await view.click('version-1');
    view.http.expectOne(`${URL}/v1`).flush({
      version: version(1),
      content: { type: 'doc', content: [{ type: 'paragraph', attrs: { id: 'blank' } }] },
      markdown: '',
    });
    await view.settle();
    expect(view.element.querySelector('[data-testid="version-blank"]')!.textContent).toContain(
      'started blank'
    );
    expect(view.element.querySelector('[data-testid="diff-summary"]')).toBeNull();
    await view.click('compare-current');
    const summary = view.element.querySelector('[data-testid="diff-summary"]')!;
    expect(summary.textContent).toContain('3 added');
    expect(summary.textContent).not.toContain('removed');
    expect(view.element.querySelector('[data-testid="diff-removed"]')).toBeNull();
    view.editor.destroy();
  });

  it('opens the report a link names, with what changed since the report before it', async () => {
    const view = await render();
    const { wanted } = view.fixture.componentInstance;
    view.http
      .expectOne(URL)
      .flush([version(1, { reason: 'Report', name: 'Report of 14 December' })]);
    await view.settle();
    expect(view.element.querySelector('[data-testid="version-1"]')!.textContent).toContain(
      'Weekly report'
    );

    // From a notification while the document is open: the list is older than the report.
    wanted.set('report');
    await view.settle();
    const report = version(3, { reason: 'Report', name: 'Report of 21 December' });
    view.http.expectOne(URL).flush([version(1, { reason: 'Report' }), report, version(2)]);
    await view.settle();
    expect(wanted()).toBeNull();
    for (const v of [report, version(1, { reason: 'Report' })])
      view.http
        .expectOne(`${URL}/${v.id}`)
        .flush({ version: v, content: markdownToDoc(`Text ${v.number}`), markdown: '' });
    await view.settle();
    expect(view.element.querySelector('[data-testid="version-title"]')!.textContent).toContain(
      'Report of 21 December'
    );
    expect(view.element.querySelector('.segment-active')!.textContent).toContain(
      'Since the last report'
    );
    view.editor.destroy();
  });

  it('names the current version', async () => {
    const view = await render();
    view.http.expectOne(URL).flush([version(1)]);
    await view.settle();
    const success = vi.spyOn(TestBed.inject(ToastService), 'success');

    await view.click('name-version');
    const input = view.element.querySelector<HTMLInputElement>('[data-testid="version-name"]')!;
    input.value = '  Sent to legal ';
    input.dispatchEvent(new Event('input'));
    input.form!.dispatchEvent(new Event('submit'));
    const post = view.http.expectOne({ method: 'POST', url: URL });
    expect(post.request.body).toEqual({ name: 'Sent to legal' });
    post.flush(version(2, { reason: 'Named', name: 'Sent to legal' }));
    await view.settle();

    expect(success).toHaveBeenCalledWith('Saved “Sent to legal”');
    expect(view.element.querySelector('[data-testid="version-2"]')!.textContent).toContain(
      'Sent to legal'
    );
    view.editor.destroy();
  });

  it('restores a version after asking, then reloads the list', async () => {
    const view = await render();
    view.http.expectOne(URL).flush([version(2), version(1)]);
    await view.settle();
    await view.click('version-1');
    view.http
      .expectOne(`${URL}/v1`)
      .flush({ version: version(1), content: markdownToDoc('Old'), markdown: 'Old' });
    await view.settle();

    await view.click('restore-version');
    await view.click('confirm');
    view.http
      .expectOne({ method: 'POST', url: `${URL}/v1/restore` })
      .flush(version(3, { reason: 'Restore' }));
    await view.settle();
    view.http.expectOne(URL).flush([version(3, { reason: 'Restore' }), version(2), version(1)]);
    await view.settle();

    expect(view.element.querySelector('[data-testid="version-3"]')!.textContent).toContain(
      'Restored'
    );
    view.editor.destroy();
  });

  it("offers no restore or naming to someone who can't edit", async () => {
    const view = await render(false);
    view.http.expectOne(URL).flush([version(1)]);
    await view.settle();
    expect(view.element.querySelector('[data-testid="name-version"]')).toBeNull();
    await view.click('version-1');
    view.http
      .expectOne(`${URL}/v1`)
      .flush({ version: version(1), content: markdownToDoc('Old'), markdown: 'Old' });
    await view.settle();
    expect(view.element.querySelector('[data-testid="restore-version"]')).toBeNull();
    view.editor.destroy();
  });

  it('says when the history could not be loaded, and tries again', async () => {
    const view = await render();
    view.http.expectOne(URL).flush(null, { status: 502, statusText: 'Bad Gateway' });
    await view.settle();
    expect(view.element.textContent).toContain("couldn't be loaded");
    view.element.querySelector<HTMLButtonElement>('.link')!.click();
    view.http.expectOne(URL).flush([]);
    await view.settle();
    expect(view.element.textContent).toContain('No versions yet');
    view.editor.destroy();
  });
});

describe('diffRows', () => {
  it('folds unchanged runs, keeping one block of context around a change', () => {
    const a = markdownToDoc(['one', 'two', 'three', 'four', 'five', 'six'].join('\n\n'));
    const b = structuredClone(a);
    b.content![4] = { ...b.content![4]!, content: [{ type: 'text', text: 'FIVE' }] };
    const diff: DocDiff = diffDocs(a, b);
    const rows = diffRows(diff);
    expect(
      rows.map((r) => (r.kind === 'unchanged' ? `fold:${r.blocks.length}` : r.block.status))
    ).toEqual(['fold:3', 'unchanged', 'edited', 'unchanged']);
  });
});

describe('VersionDiffComponent', () => {
  it('shows an embedded section as a placeholder, never its reference', async () => {
    const section = '33333333-3333-4333-8333-333333333333';
    const a = markdownToDoc('Intro');
    const b = structuredClone(a);
    b.content!.push({
      type: 'sectionEmbed',
      attrs: { id: '22222222-2222-4222-8222-222222222222', sectionId: section },
    });
    TestBed.configureTestingModule({ imports: [VersionDiffComponent] });
    const fixture = TestBed.createComponent(VersionDiffComponent);
    fixture.componentRef.setInput('diff', diffDocs(a, b));
    fixture.detectChanges();
    const element = fixture.nativeElement as HTMLElement;
    const added = element.querySelector('[data-testid="diff-added"]')!;
    expect(element.querySelectorAll('[data-testid="diff-added"]')).toHaveLength(1);
    expect(added.textContent).toContain('Embedded section added');
    expect(added.textContent).toContain('Embedded live section');
    expect(element.textContent).not.toContain('arxtic:embed');
    expect(element.textContent).not.toContain(section);
  });
});
