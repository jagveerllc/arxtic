import { TestBed } from '@angular/core/testing';
import { HttpTestingController } from '@angular/common/http/testing';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import { MISSING_GRACE_MS, MISSING_RETRY_MS } from './section-embed-view';
import {
  FILE,
  SECTION,
  SOURCE,
  cleanupEmbeds,
  doc,
  embed,
  embedUrl,
  paragraph,
  setupEmbeds,
  testEmbedView,
} from './testing';

describe('SectionEmbedViewComponent', () => {
  afterEach(() => {
    TestBed.inject(HttpTestingController).verify();
    cleanupEmbeds();
    vi.useRealTimers();
  });

  const content = () => doc(paragraph('p1', 'Our brief.'), embed());

  it('shows the section as its document’s readers see it, with Live · title · from document, Open and Copy here', async () => {
    const view = setupEmbeds(content());
    await view.settle();
    const request = view.http.expectOne(embedUrl());
    expect(request.request.method).toBe('GET');
    expect(request.request.headers.has('If-None-Match')).toBe(false);
    expect(request.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    request.flush(
      testEmbedView({
        content: [
          {
            type: 'heading',
            attrs: { id: 'h1', level: 2 },
            content: [{ type: 'text', text: 'Plans' }],
          },
          {
            type: 'paragraph',
            attrs: { id: 'a1' },
            content: [
              { type: 'text', text: 'Starter is ' },
              {
                type: 'text',
                text: '$15',
                marks: [{ type: 'link', attrs: { href: 'https://example.com/pricing' } }],
              },
              { type: 'text', text: ' and ' },
              {
                type: 'text',
                text: 'script',
                marks: [{ type: 'link', attrs: { href: 'javascript:alert(1)' } }],
              },
            ],
          },
          { type: 'image', attrs: { id: 'i1', fileId: FILE, alt: 'chart' } },
        ],
      }),
      { headers: { ETag: '"r1.abc"' } }
    );
    await view.settle();
    view.http
      .expectOne((r) => r.url === '/api/workspaces/acme/files/sign')
      .flush({ urls: { [FILE]: `/api/files/${FILE}?exp=1&sig=x` } });
    await view.settle();

    const host = view.element.querySelector('app-section-embed-view')!;
    expect(host.getAttribute('data-section-id')).toBe(SECTION);
    expect(host.getAttribute('data-status')).toBe('ok');
    expect(host.getAttribute('contenteditable')).toBe('false');
    expect(view.q('embed-title')!.textContent).toContain('Plans');
    expect(view.q('embed-source')!.textContent).toContain('from Pricing source');
    expect(view.q('embed-updated')!.textContent).toContain('Updated');
    const shown = view.q('embed-content')!;
    expect(shown.querySelector('h2')!.textContent).toBe('Plans');
    const link = shown.querySelector('a')!;
    expect(link.getAttribute('href')).toBe('https://example.com/pricing');
    expect(link.getAttribute('rel')).toBe('noopener noreferrer');
    expect(link.getAttribute('target')).toBe('_blank');
    expect(shown.querySelectorAll('a')).toHaveLength(1);
    expect(shown.textContent).toContain('Starter is $15 and script');
    expect(shown.querySelector('img')!.getAttribute('src')).toBe(`/api/files/${FILE}?exp=1&sig=x`);
    expect(shown.querySelector('[id], [data-id]')).toBeNull();
    expect(view.q('embed-open')).not.toBeNull();
    expect(view.q('embed-copy-here')).not.toBeNull();
    // The document itself still holds only the reference.
    expect(view.editor.getJSON().content![1]).toEqual(embed(SECTION, { suggestion: null }));
    expect(view.editor.getText()).not.toContain('Starter');
  });

  it('polls every pollSeconds with If-None-Match, keeps its copy on a 304, and shows a new answer', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const view = setupEmbeds(content());
    await view.settle();
    view.http
      .expectOne(embedUrl())
      .flush(testEmbedView({ pollSeconds: 10 }), { headers: { ETag: '"r1.abc"' } });
    await view.settle();
    await vi.advanceTimersByTimeAsync(10_000);
    const again = view.http.expectOne(embedUrl());
    expect(again.request.headers.get('If-None-Match')).toBe('"r1.abc"');
    again.flush(null, { status: 304, statusText: 'Not Modified' });
    await view.settle();
    expect(view.q('embed-content')!.textContent).toContain('Starter is $15 a month.');

    await vi.advanceTimersByTimeAsync(10_000);
    view.http.expectOne(embedUrl()).flush(
      testEmbedView({
        pollSeconds: 10,
        content: [
          { type: 'paragraph', content: [{ type: 'text', text: 'Starter is $20 a month.' }] },
        ],
      }),
      { headers: { ETag: '"r2.abc"' } }
    );
    await view.settle();
    expect(view.q('embed-content')!.textContent).toContain('Starter is $20 a month.');
  });

  it('treats a 404 as loading for 30 s, every 5 s, then as not available, still asking at the usual pace', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const view = setupEmbeds(content());
    await view.settle();
    const notFound = () =>
      view.http
        .expectOne(embedUrl())
        .flush({ type: 'not-found' }, { status: 404, statusText: 'Not Found' });
    notFound();
    await view.settle();
    expect(view.q('embed-loading')).not.toBeNull();
    for (let waited = MISSING_RETRY_MS; waited < MISSING_GRACE_MS; waited += MISSING_RETRY_MS) {
      await vi.advanceTimersByTimeAsync(MISSING_RETRY_MS);
      notFound();
      await view.settle();
      expect(view.q('embed-loading')).not.toBeNull();
    }
    await vi.advanceTimersByTimeAsync(MISSING_RETRY_MS);
    notFound();
    await view.settle();
    expect(view.q('embed-placeholder')!.textContent).toContain("You can't see this section.");
    expect(view.q('embed-remove')).not.toBeNull();

    // Saved meanwhile: the next poll, at the usual pace, shows it.
    await vi.advanceTimersByTimeAsync(MISSING_RETRY_MS);
    view.http.expectNone(embedUrl());
    await vi.advanceTimersByTimeAsync(30_000);
    view.http.expectOne(embedUrl()).flush(testEmbedView());
    await view.settle();
    expect(view.q('embed-content')!.textContent).toContain('Starter is $15 a month.');
  });

  it('says a suggested embed shows once accepted, when the host doesn’t list it yet', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const view = setupEmbeds(
      doc(
        paragraph('p1', 'x'),
        embed(SECTION, { suggestion: { id: '7a7a7a7a-1111-4222-8333-444455556666', op: 'insert' } })
      )
    );
    await view.settle();
    for (let i = 0; i <= MISSING_GRACE_MS / MISSING_RETRY_MS; i++) {
      view.http.expectOne(embedUrl()).flush(null, { status: 404, statusText: 'Not Found' });
      await view.settle();
      await vi.advanceTimersByTimeAsync(MISSING_RETRY_MS);
    }
    expect(view.q('embed-placeholder')!.textContent).toContain(
      'shows once the suggestion is accepted'
    );
    view.http.match(embedUrl());
  });

  it('gives each reason its placeholder, naming the document it last showed, and nothing of it otherwise', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const view = setupEmbeds(content());
    await view.settle();
    view.http.expectOne(embedUrl()).flush(testEmbedView());
    await view.settle();
    const unavailable = (reason: 'not-available' | 'source-in-trash' | 'section-removed') =>
      testEmbedView({
        status: 'unavailable',
        reason,
        title: null,
        content: null,
        renderHash: null,
        lastChangedAt: null,
        source: null,
      });

    for (const [reason, text] of [
      ['source-in-trash', 'Pricing source is in the trash.'],
      ['section-removed', 'This section was removed from Pricing source.'],
      ['not-available', "You can't see this section."],
    ] as const) {
      await vi.advanceTimersByTimeAsync(30_000);
      view.http
        .expectOne(embedUrl())
        .flush(unavailable(reason), { headers: { ETag: `"u:${reason}"` } });
      await view.settle();
      expect(view.q('embed-placeholder')!.textContent).toContain(text);
      expect(view.q('embed-content')).toBeNull();
      expect(view.q('embed-open')).toBeNull();
      expect(view.q('embed-copy-here')).toBeNull();
      expect(view.element.textContent).not.toContain('Starter');
    }
  });

  it('Copy here replaces the node with its content as ordinary blocks, with this document’s own IDs', async () => {
    const view = setupEmbeds(content());
    await view.settle();
    view.http.expectOne(embedUrl()).flush(testEmbedView());
    await view.settle();
    view.q<HTMLButtonElement>('embed-copy-here')!.click();
    await view.settle();
    const json = view.editor.getJSON();
    expect(json.content!.map((n) => n.type)).toEqual(['paragraph', 'paragraph']);
    expect(view.editor.getText()).toContain('Starter is $15 a month.');
    expect(json.content![1]!.attrs?.['id']).not.toBe('a1');
    expect(view.element.querySelector('app-section-embed-view')).toBeNull();
  });

  it('Remove takes a placeholder out, for editors', async () => {
    const view = setupEmbeds(content());
    await view.settle();
    view.http.expectOne(embedUrl()).flush(
      testEmbedView({
        status: 'unavailable',
        reason: 'not-available',
        title: null,
        content: null,
        source: null,
      })
    );
    await view.settle();
    view.q<HTMLButtonElement>('embed-remove')!.click();
    await view.settle();
    expect(view.editor.getJSON().content!.map((n) => n.type)).toEqual(['paragraph']);
  });

  it('gives readers no Copy here or Remove', async () => {
    const view = setupEmbeds(content(), { editable: false });
    await view.settle();
    view.http.expectOne(embedUrl()).flush(testEmbedView());
    await view.settle();
    expect(view.q('embed-content')).not.toBeNull();
    expect(view.q('embed-open')).not.toBeNull();
    expect(view.q('embed-copy-here')).toBeNull();
  });

  it('asks through the shared routes for a guest, and signs images through the section’s document', async () => {
    const view = setupEmbeds(content(), { shared: true, editable: false });
    await view.settle();
    view.http.expectOne(embedUrl(SECTION, '/api/shared')).flush(
      testEmbedView({
        content: [{ type: 'image', attrs: { fileId: FILE } }],
        source: { documentId: SOURCE, title: 'Pricing source', url: `/shared/d/${SOURCE}` },
      })
    );
    await view.settle();
    const sign = view.http.expectOne(`/api/shared/documents/${SOURCE}/files/sign`);
    expect(sign.request.body).toEqual({ fileIds: [FILE] });
    sign.flush({ urls: {} });
    await view.settle();
    expect(view.q('embed-content')!.querySelector('img')).toBeNull();
  });

  it('pauses while the tab is hidden, and asks once it’s visible again', async () => {
    vi.useFakeTimers({ shouldAdvanceTime: true });
    const view = setupEmbeds(content());
    await view.settle();
    view.http.expectOne(embedUrl()).flush(testEmbedView({ pollSeconds: 10 }));
    await view.settle();
    const state = vi.spyOn(document, 'visibilityState', 'get').mockReturnValue('hidden');
    await vi.advanceTimersByTimeAsync(30_000);
    view.http.expectNone(embedUrl());
    state.mockReturnValue('visible');
    document.dispatchEvent(new Event('visibilitychange'));
    view.http.expectOne(embedUrl()).flush(null, { status: 304, statusText: 'Not Modified' });
  });
});
