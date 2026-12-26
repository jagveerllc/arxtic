import { TestBed } from '@angular/core/testing';
import { Router, provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import { LinkPageComponent, redemptionRoute } from './link.page';
import { provideSettings } from '@/core/testing';

const TOKEN = 'abcDEF_123-xyz';
const REDEEM = `/api/links/${TOKEN}/redeem`;

async function render(inputs: Record<string, string> = { token: TOKEN }) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
    ],
  });
  const navigate = vi.spyOn(TestBed.inject(Router), 'navigateByUrl').mockResolvedValue(true);
  const fixture = TestBed.createComponent(LinkPageComponent);
  for (const [name, value] of Object.entries(inputs)) fixture.componentRef.setInput(name, value);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  const http = TestBed.inject(HttpTestingController);
  const page = () =>
    (fixture.nativeElement as HTMLElement).querySelector<HTMLElement>('[data-testid="link-page"]')!;
  return { fixture, http, navigate, settle, page };
}

describe('redemptionRoute', () => {
  it('only goes to a document of this app', () => {
    expect(redemptionRoute('/shared/d/d1')).toBe('/shared/d/d1');
    expect(redemptionRoute('/w/acme/d/d1')).toBe('/w/acme/d/d1');
    for (const url of [
      'https://evil.example/shared/d/d1',
      '//evil.example/w/a/d/d1',
      '/shared/d/',
      '/w/acme',
      '/w/a/d/d1/x',
      '/shared/d/d1?x=1',
      '/\\evil',
      null,
    ]) {
      expect(redemptionRoute(url), String(url)).toBeNull();
    }
  });
});

describe('LinkPageComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it("redeems the link quietly and opens the guest's document, replacing the link in the history", async () => {
    const view = await render();
    expect(view.page().dataset['phase']).toBe('opening');
    const request = view.http.expectOne({ method: 'POST', url: REDEEM });
    expect(request.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    request.flush({
      documentId: 'd1',
      access: 'Comment',
      url: '/shared/d/d1',
      workspaceSlug: null,
    });
    await view.settle();
    expect(view.navigate).toHaveBeenCalledWith('/shared/d/d1', { replaceUrl: true });
  });

  it('opens a member at the document in their workspace', async () => {
    const view = await render();
    view.http
      .expectOne(REDEEM)
      .flush({ documentId: 'd1', access: 'Edit', url: '/w/acme/d/d1', workspaceSlug: 'acme' });
    await view.settle();
    expect(view.navigate).toHaveBeenCalledWith('/w/acme/d/d1', { replaceUrl: true });
  });

  it('accepts an invitation by email, which opens only for the address it went to', async () => {
    const accept = '/api/shared/documents/d1/accept-invitation';
    const view = await render({ document: 'd1' });
    view.http.expectOne({ method: 'POST', url: accept }).flush({}, { status: 500, statusText: '' });
    await view.settle();
    view.page().querySelector('button')!.click();
    await view.settle();
    view.http
      .expectOne(accept)
      .flush({ type: 'link-not-found' }, { status: 404, statusText: 'Not Found' });
    await view.settle();
    expect(view.page().textContent).toContain("This invitation can't be opened");
    expect(view.page().textContent).toContain('opens only for the address it was sent to');
  });

  it('never follows a redemption to another site', async () => {
    const view = await render();
    view.http.expectOne(REDEEM).flush({
      documentId: 'd1',
      access: 'View',
      url: 'https://evil.example/',
      workspaceSlug: null,
    });
    await view.settle();
    expect(view.navigate).not.toHaveBeenCalled();
    expect(view.page().dataset['phase']).toBe('error');
  });

  it.each([
    [404, { type: 'link-not-found' }, 'not-found', "This link doesn't work"],
    [402, { type: 'limit-reached', limit: 'guests', max: 5 }, 'limit', "can't be opened yet"],
    [429, { type: 'rate-limited', retryAfter: 30 }, 'busy', 'Too many links'],
    [500, {}, 'error', "couldn't be opened"],
  ])('says in place what a %s means', async (status, body, phase, text) => {
    const view = await render();
    view.http.expectOne(REDEEM).flush(body, { status, statusText: 'Error' });
    await view.settle();
    expect(view.page().dataset['phase']).toBe(phase);
    expect(view.page().textContent).toContain(text);
  });

  it('tries again', async () => {
    const view = await render();
    view.http.expectOne(REDEEM).flush({}, { status: 503, statusText: 'Unavailable' });
    await view.settle();
    view.page().querySelector('button')!.click();
    await view.settle();
    view.http
      .expectOne(REDEEM)
      .flush({ documentId: 'd1', access: 'View', url: '/shared/d/d1', workspaceSlug: null });
    await view.settle();
    expect(view.navigate).toHaveBeenCalledWith('/shared/d/d1', { replaceUrl: true });
  });
});
