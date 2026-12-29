import { TestBed } from '@angular/core/testing';
import type { PublicNodeJson, PublicPageView } from '@/api/sharing';
import { PUBLIC_FETCH } from './public-page-client';
import { PublicPageComponent } from './public.page';
import { provideSettings } from '@/core/testing';

const TOKEN = 'pub_TOKEN';
const URL = `/api/public/${TOKEN}`;
const A = '11111111-1111-4111-8111-111111111111';
const B = '22222222-2222-4222-8222-222222222222';

const block = (id: string, words: string): PublicNodeJson => ({
  type: 'paragraph',
  attrs: { id },
  content: [{ type: 'text', text: words }],
});

function testView(overrides: Partial<PublicPageView> = {}): PublicPageView {
  return {
    title: 'Pricing brief',
    updatedAt: new Date(Date.now() - 2 * 3_600_000).toISOString(),
    content: {
      type: 'doc',
      content: [block(A, 'Starter costs $12.'), block(B, 'Teams cost $40.')],
    },
    sections: [],
    citations: null,
    pollSeconds: 30,
    ...overrides,
  };
}

const json = (body: unknown, etag = '"h1.1"') =>
  new Response(JSON.stringify(body), {
    status: 200,
    headers: { 'Content-Type': 'application/json', ETag: etag },
  });

async function render(...answers: (Response | Error)[]) {
  const queue = [...answers];
  const fetch = vi.fn<typeof globalThis.fetch>(async () => {
    const next = queue.shift();
    if (!next) throw new Error('no answer queued');
    if (next instanceof Error) throw next;
    return next;
  });
  TestBed.configureTestingModule({
    providers: [provideSettings(), { provide: PUBLIC_FETCH, useValue: fetch }],
  });
  const fixture = TestBed.createComponent(PublicPageComponent);
  fixture.componentRef.setInput('token', TOKEN);
  const element = fixture.nativeElement as HTMLElement;
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    await vi.advanceTimersByTimeAsync(0);
    fixture.detectChanges();
  };
  await settle();
  const q = (id: string) => element.querySelector<HTMLElement>(`[data-testid="${id}"]`);
  return { fixture, element, fetch, queue, settle, q };
}

describe('PublicPageComponent', () => {
  beforeEach(() => {
    vi.useFakeTimers();
    localStorage.removeItem('arxtic.visits');
  });
  afterEach(() => {
    vi.useRealTimers();
    Object.defineProperty(document, 'visibilityState', { value: 'visible', configurable: true });
  });

  it('renders the page anonymously, and asks search engines and links to leave it alone', async () => {
    const view = await render(json(testView()));
    expect(view.q('public-page')!.dataset['phase']).toBe('ready');
    expect(view.q('public-title')!.textContent).toBe('Pricing brief');
    expect(view.q('public-updated')!.textContent).toBe('2 hours ago');
    expect(view.q('public-content')!.textContent).toBe('Starter costs $12.Teams cost $40.');
    expect(view.element.textContent).toContain('Published with Arxtic');
    expect(view.q('report')!.textContent!.trim()).toBe('Report this page');
    expect(document.title).toBe('Pricing brief');
    expect(document.head.querySelector('meta[name="robots"]')!.getAttribute('content')).toBe(
      'noindex, nofollow'
    );
    expect(document.head.querySelector('meta[name="referrer"]')!.getAttribute('content')).toBe(
      'no-referrer'
    );

    const [url, init] = view.fetch.mock.calls[0]!;
    expect(url).toBe(URL);
    expect(init).toMatchObject({
      credentials: 'omit',
      referrerPolicy: 'no-referrer',
      cache: 'no-cache',
    });
    expect((init!.headers as Record<string, string>)['If-None-Match']).toBeUndefined();
    expect((init!.headers as Record<string, string>)['Authorization']).toBeUndefined();

    view.fixture.destroy();
    expect(document.head.querySelector('meta[name="robots"]')).toBeNull();
  });

  it("changes the app's own robots tag while it is open, and puts it back", async () => {
    const own = document.createElement('meta');
    own.name = 'robots';
    own.content = 'noindex, follow';
    document.head.append(own);
    try {
      const view = await render(json(testView()));
      const tags = document.head.querySelectorAll('meta[name="robots"]');
      expect([...tags].map((t) => t.getAttribute('content'))).toEqual(['noindex, nofollow']);
      view.fixture.destroy();
      expect(own.isConnected).toBe(true);
      expect(own.content).toBe('noindex, follow');
    } finally {
      own.remove();
    }
  });

  it('says when the document was last verified', async () => {
    const view = await render(
      json(testView({ lastVerifiedAt: new Date(Date.now() - 3 * 86_400_000).toISOString() }))
    );
    expect(view.q('public-verified')!.textContent).toBe('3 days ago');
    expect(view.q('public-verified')!.parentElement!.textContent).toContain('Last verified');
    view.fixture.destroy();
  });

  it('says nothing about verification when nobody verified it', async () => {
    const view = await render(json(testView()));
    expect(view.q('public-verified')).toBeNull();
    view.fixture.destroy();
  });

  it('checks again every pollSeconds with its ETag, and replaces only the blocks that changed', async () => {
    const view = await render(json(testView({ pollSeconds: 20 })));
    const [first, second] = Array.from(view.q('public-content')!.children);

    view.queue.push(new Response(null, { status: 304 }));
    await vi.advanceTimersByTimeAsync(20_000);
    await view.settle();
    expect(view.fetch).toHaveBeenCalledTimes(2);
    expect((view.fetch.mock.calls[1]![1]!.headers as Record<string, string>)['If-None-Match']).toBe(
      '"h1.1"'
    );

    view.queue.push(
      json(
        testView({
          pollSeconds: 20,
          content: {
            type: 'doc',
            content: [block(A, 'Starter costs $12.'), block(B, 'Teams cost $45.')],
          },
        }),
        '"h2.1"'
      )
    );
    await vi.advanceTimersByTimeAsync(20_000);
    await view.settle();
    const [keptFirst, newSecond] = Array.from(view.q('public-content')!.children);
    expect(keptFirst).toBe(first);
    expect(newSecond).not.toBe(second);
    expect(newSecond.textContent).toBe('Teams cost $45.');

    view.queue.push(new Response(null, { status: 304 }));
    await vi.advanceTimersByTimeAsync(20_000);
    expect((view.fetch.mock.calls[3]![1]!.headers as Record<string, string>)['If-None-Match']).toBe(
      '"h2.1"'
    );
    view.fixture.destroy();
  });

  it('pauses while hidden, and checks at once when shown again', async () => {
    const view = await render(json(testView()));
    Object.defineProperty(document, 'visibilityState', { value: 'hidden', configurable: true });
    document.dispatchEvent(new Event('visibilitychange'));
    await vi.advanceTimersByTimeAsync(120_000);
    expect(view.fetch).toHaveBeenCalledTimes(1);

    view.queue.push(new Response(null, { status: 304 }));
    Object.defineProperty(document, 'visibilityState', { value: 'visible', configurable: true });
    document.dispatchEvent(new Event('visibilitychange'));
    await vi.advanceTimersByTimeAsync(0);
    expect(view.fetch).toHaveBeenCalledTimes(2);
    view.fixture.destroy();
  });

  it('turns into "not available" when the page is unpublished, keeping nothing of it', async () => {
    const view = await render(json(testView()));
    view.queue.push(new Response(null, { status: 404 }));
    await vi.advanceTimersByTimeAsync(30_000);
    await view.settle();
    expect(view.q('public-missing')).not.toBeNull();
    expect(view.q('public-content')!.childElementCount).toBe(0);
    expect(view.element.textContent).not.toContain('Starter');
    // It stops asking.
    await vi.advanceTimersByTimeAsync(300_000);
    expect(view.fetch).toHaveBeenCalledTimes(2);
  });

  it('says when an address is unknown, and offers to try again when the API is down', async () => {
    let view = await render(new Response(null, { status: 404 }));
    expect(view.q('public-missing')!.textContent).toContain("This page isn't available");
    TestBed.resetTestingModule();

    view = await render(new TypeError('Failed to fetch'), json(testView()));
    expect(view.q('public-error')).not.toBeNull();
    view.q('public-error')!.querySelector('button')!.click();
    await view.settle();
    expect(view.q('public-title')!.textContent).toBe('Pricing brief');
    view.fixture.destroy();
  });

  it('waits as long as it is told after a 429', async () => {
    const view = await render(json(testView()));
    view.queue.push(
      new Response(null, { status: 429, headers: { 'Retry-After': '90' } }),
      new Response(null, { status: 304 })
    );
    await vi.advanceTimersByTimeAsync(30_000);
    expect(view.fetch).toHaveBeenCalledTimes(2);
    await vi.advanceTimersByTimeAsync(89_000);
    expect(view.fetch).toHaveBeenCalledTimes(2);
    await vi.advanceTimersByTimeAsync(1_000);
    expect(view.fetch).toHaveBeenCalledTimes(3);
    view.fixture.destroy();
  });

  it('lists its sources when the publisher turned the footer on, linking only web addresses', async () => {
    const view = await render(
      json(
        testView({
          citations: [
            {
              name: 'Acme pricing',
              url: 'https://acme.example/pricing',
              fetchedAt: new Date().toISOString(),
            },
            { name: 'Odd', url: 'javascript:alert(1)', fetchedAt: null },
          ],
        })
      )
    );
    const footer = view.q('public-citations')!;
    const links = footer.querySelectorAll('a');
    expect(links).toHaveLength(1);
    expect(links[0].getAttribute('href')).toBe('https://acme.example/pricing');
    expect(links[0].getAttribute('rel')).toBe('nofollow ugc noopener noreferrer');
    expect(footer.textContent).toContain('Odd');
    view.fixture.destroy();
  });

  it('marks what changed since the reader last had the page open', async () => {
    const page = () =>
      json(
        testView({
          content: {
            type: 'doc',
            content: [
              { type: 'liveSection', attrs: { sectionId: 'sec-1' }, content: [block(A, '$15')] },
            ],
          },
          sections: [
            {
              sectionId: 'sec-1',
              title: 'Prices',
              lastChangedAt: new Date(Date.now() - 60_000).toISOString(),
              checkedAt: null,
              underReview: false,
            },
          ],
        })
      );
    localStorage.setItem('arxtic.visits', JSON.stringify([[TOKEN, Date.now() - 86_400_000]]));
    const view = await render(page());
    expect(view.q('public-changed')!.textContent).toBe('Changed since your last visit');
    view.fixture.destroy();
    TestBed.resetTestingModule();

    const again = await render(page());
    expect(again.q('public-changed')).toBeNull();
    again.fixture.destroy();
  });

  it('marks live sections, and follows a #fragment link to its heading', async () => {
    const heading: PublicNodeJson = {
      type: 'heading',
      attrs: { id: A, level: 2 },
      content: [{ type: 'text', text: 'Pricing' }],
    };
    const toc: PublicNodeJson = {
      type: 'paragraph',
      attrs: { id: B },
      content: [
        {
          type: 'text',
          text: 'See pricing',
          marks: [{ type: 'link', attrs: { href: '#pricing' } }],
        },
      ],
    };
    const section: PublicNodeJson = {
      type: 'liveSection',
      attrs: { sectionId: 'sec-1' },
      content: [
        {
          type: 'paragraph',
          attrs: { id: crypto.randomUUID() },
          content: [{ type: 'text', text: '$15' }],
        },
      ],
    };
    const view = await render(
      json(
        testView({
          content: { type: 'doc', content: [toc, heading, section] },
          sections: [
            {
              sectionId: 'sec-1',
              title: 'Prices',
              lastChangedAt: new Date(Date.now() - 60_000).toISOString(),
              checkedAt: new Date(Date.now() - 30_000).toISOString(),
              underReview: false,
            },
          ],
        })
      )
    );
    const live = view.q('public-live')!;
    expect(live.textContent).toContain('Live');
    expect(live.textContent).toContain('Prices');
    expect(live.textContent).toMatch(/checked .+updated 1 minute ago/);
    expect(view.q('public-changed'), 'the first visit').toBeNull();

    const target = view.element.querySelector<HTMLElement>('[data-anchor="pricing"]')!;
    target.scrollIntoView = vi.fn();
    view.element.querySelector<HTMLAnchorElement>('a[href="#pricing"]')!.click();
    expect(target.scrollIntoView).toHaveBeenCalled();
    view.fixture.destroy();
  });
});
