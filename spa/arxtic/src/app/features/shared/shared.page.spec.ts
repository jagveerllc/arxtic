import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import type { SharedDocument } from '@/api/sharing';
import { SharedPageComponent } from './shared.page';
import { provideSettings } from '@/core/testing';
import { testSharedDocument } from '@/features/sharing/testing';

async function render(answer: SharedDocument[] | 'error') {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
    ],
  });
  const fixture = TestBed.createComponent(SharedPageComponent);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  const http = TestBed.inject(HttpTestingController);
  const request = http.expectOne('/api/shared');
  expect(request.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
  if (answer === 'error') request.flush({}, { status: 503, statusText: 'Unavailable' });
  else request.flush(answer);
  await settle();
  const element = fixture.nativeElement as HTMLElement;
  const q = (id: string) => element.querySelector<HTMLElement>(`[data-testid="${id}"]`);
  return { fixture, http, settle, element, q };
}

describe('SharedPageComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('lists what was shared, each opening in the guest shell', async () => {
    const view = await render([
      testSharedDocument(),
      testSharedDocument({ id: 'd2', title: '', access: 'View', workspaceName: 'Initech' }),
    ]);
    const rows = view.element.querySelectorAll('[data-testid="shared-document"]');
    expect(rows).toHaveLength(2);
    expect(rows[0].textContent).toContain('Roadmap');
    expect(rows[0].textContent).toContain('Globex · shared by Ada Lovelace 1 hour ago');
    expect(rows[0].textContent).toContain('Can comment');
    expect(rows[0].querySelector('a')!.getAttribute('href')).toBe('/shared/d/d1');
    expect(rows[1].textContent).toContain('Untitled');
    expect(rows[1].textContent).toContain('Can view');
  });

  it('leaves a document only after confirming', async () => {
    const view = await render([
      testSharedDocument(),
      testSharedDocument({ id: 'd2', title: 'Other' }),
    ]);
    view.q('shared-leave')!.click();
    await view.settle();
    expect(view.element.querySelector('[role="alertdialog"]')!.textContent).toContain(
      'You lose access to Roadmap'
    );
    view.q('confirm')!.click();
    view.http
      .expectOne({ method: 'DELETE', url: '/api/shared/documents/d1' })
      .flush(null, { status: 204, statusText: 'No Content' });
    await view.settle();
    expect(view.element.querySelectorAll('[data-testid="shared-document"]')).toHaveLength(1);
    expect(view.element.querySelector('[role="alertdialog"]')).toBeNull();
  });

  it('says when nothing is shared, and when the list can not be loaded', async () => {
    let view = await render([]);
    expect(view.q('shared-empty')).not.toBeNull();
    TestBed.resetTestingModule();

    view = await render('error');
    view.q('shared-error')!.querySelector('button')!.click();
    await view.settle();
    view.http.expectOne('/api/shared').flush([testSharedDocument()]);
    await view.settle();
    expect(view.element.querySelectorAll('[data-testid="shared-document"]')).toHaveLength(1);
  });
});
