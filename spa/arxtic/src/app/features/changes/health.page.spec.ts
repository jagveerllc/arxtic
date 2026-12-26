import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { Subject } from 'rxjs';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import { ToastService } from '@jagveerllc/platform/ui';
import type { DocumentSummary } from '@/api/documents';
import type { Health } from '@/api/sections';
import { JobStreams } from '@/core/services/job-streams';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { HealthPageComponent } from './health.page';

const URL = '/api/workspaces/acme/health';
const place = (id: string, title: string) => ({
  document: { id: 'd1', title: 'Pricing page', projectId: 'p1' },
  section: { id, title },
});
const listed = (id: string, review: DocumentSummary['review']) =>
  ({ id, projectId: 'p1', title: `Document ${id}`, review }) as DocumentSummary;

const EMPTY: Health = { sources: [], sections: [], documents: [] };
const HEALTH: Health = {
  sources: [
    {
      id: 'src1',
      name: 'Acme pricing',
      type: 'WebPage',
      projectId: 'p1',
      reason: 'The page answered 404.',
      lastReadAt: '2026-12-20T08:00:00Z',
      readBy: [place('s1', 'Plans'), place('s2', 'Limits')],
    },
    {
      id: 'src2',
      name: 'Old feed',
      type: 'Rss',
      projectId: 'p1',
      reason: null,
      lastReadAt: null,
      readBy: [],
    },
  ],
  sections: [
    { ...place('s3', 'Release notes'), state: 'Failing', reason: 'The last update failed.' },
    { ...place('s4', 'Summary'), state: 'Stale', reason: 'A change was rejected.' },
    { ...place('s5', 'FAQ'), state: 'NotFilled', reason: null },
    { ...place('s6', 'Contacts'), state: 'CannotCheck', reason: 'It has no source.' },
  ],
  documents: [
    listed('d2', {
      state: 'Overdue',
      owner: { id: 'u2', name: 'Bo' },
      dueAt: '2026-12-01T00:00:00Z',
      intervalDays: 90,
      intervalSource: 'Document',
      verifiedAt: null,
      verifiedBy: null,
      changedSinceVerified: false,
    }),
    listed('d3', null),
  ],
};

async function render(health: Health | null, { role = 'Member' as 'Member' | 'Viewer' } = {}) {
  const jobs = new Map<string, Subject<never>>();
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces([testWorkspace({ role })]),
      {
        provide: JobStreams,
        useValue: {
          follow: (id: string) => jobs.set(id, new Subject()).get(id),
        },
      },
    ],
  });
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(HealthPageComponent);
  const element = fixture.nativeElement as HTMLElement;
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
    http
      .match((r) => /\/(projects|review)$/.test(r.url))
      .forEach((r) => r.flush(r.request.url.endsWith('review') ? { total: 3, changes: [] } : []));
  };
  const loaded = async (answer: Health) => {
    const request = http.expectOne(URL);
    expect(request.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    request.flush(answer);
    await settle();
  };
  await settle();
  if (health) await loaded(health);
  const rows = (testId: string) => [
    ...element.querySelectorAll<HTMLElement>(`[data-testid="${testId}"]`),
  ];
  const fix = (row: HTMLElement) => row.querySelector<HTMLButtonElement>('[data-testid$="-fix"]')!;
  const end = async (jobId: string) => {
    jobs.get(jobId)!.complete();
    await settle();
  };
  return { http, element, settle, loaded, rows, fix, end };
}

describe('HealthPageComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('lists what needs someone, with why and where', async () => {
    const view = await render(HEALTH);
    const [pricing, feed] = view.rows('health-source');
    expect(pricing.textContent).toContain('The page answered 404.');
    expect(pricing.textContent).toMatch(/Read by\s+Plans,\s+Limits/);
    expect(pricing.querySelector('a.link')!.getAttribute('href')).toBe('/w/acme/d/d1?section=s1');
    expect(view.fix(feed)).toBeNull();

    const sections = view.rows('health-section');
    expect(sections.map((s) => s.querySelector('.badge')!.textContent)).toEqual([
      'Failing',
      'Stale',
      'Not filled yet',
      "Can't be checked",
    ]);
    expect(sections.map((s) => s.querySelector('.btn')!.textContent!.trim())).toEqual([
      'Try again',
      'Suggest an update',
      'Fill it in',
      'Choose a source',
    ]);
    expect(sections[2].textContent).toContain('It still holds only its placeholder.');

    const [overdue, unowned] = view.rows('health-document');
    expect(overdue.textContent).toContain("Bo hasn't reviewed it for a while.");
    expect(overdue.textContent).toContain('Review it');
    expect(unowned.textContent).toContain('Nobody is asked to review it.');
    expect(view.rows('health-review')[1].getAttribute('href')).toBe('/w/acme/d/d3?review=open');
    expect(view.rows('health-empty')).toEqual([]);
    expect(view.rows('review-tab-changes')[0].textContent).toContain('3');
  });

  it('follows a check it asked for, then reads the page again', async () => {
    const view = await render(HEALTH);
    const button = view.fix(view.rows('health-source')[0]);
    button.click();
    view.http
      .expectOne({ method: 'POST', url: '/api/workspaces/acme/projects/p1/sources/src1/check' })
      .flush({ outcome: 'Queued', jobId: 'job1' });
    await view.settle();
    expect(button.disabled).toBe(true);
    expect(button.textContent).toContain('Working…');
    await view.end('job1');
    await view.loaded(EMPTY);
    expect(view.rows('health-empty')).toHaveLength(1);
  });

  it('says why a check is not made', async () => {
    const view = await render(HEALTH);
    const info = vi.spyOn(TestBed.inject(ToastService), 'info');
    view.fix(view.rows('health-source')[0]).click();
    view.http
      .expectOne('/api/workspaces/acme/projects/p1/sources/src1/check')
      .flush({ outcome: 'BackingOff', jobId: null });
    await view.settle();
    expect(info).toHaveBeenCalledWith('The last check failed. The next try is a little later.');
    await view.loaded(HEALTH);
  });

  it('updates a section, and keeps the text of a stale one', async () => {
    const view = await render(HEALTH);
    const [failing, stale] = view.rows('health-section');
    view.fix(failing).click();
    view.http.expectOne('/api/workspaces/acme/sections/s3/run').flush({ jobId: 'job2' });
    await view.settle();
    expect(view.fix(failing).disabled).toBe(true);
    expect(view.fix(stale).disabled).toBe(false);
    stale.querySelector<HTMLButtonElement>('[data-testid="health-keep"]')!.click();
    view.http.expectOne('/api/workspaces/acme/sections/s4/keep').flush({});
    await view.settle();
    await view.loaded(HEALTH);
    // The other one still runs.
    expect(view.fix(view.rows('health-section')[0]).disabled).toBe(true);
    await view.end('job2');
    await view.loaded({ ...HEALTH, sections: [] });
    expect(view.rows('health-section')).toEqual([]);
  });

  it('can be used again after a refusal', async () => {
    const view = await render(HEALTH);
    const button = view.fix(view.rows('health-section')[0]);
    button.click();
    view.http
      .expectOne('/api/workspaces/acme/sections/s3/run')
      .flush({ type: 'usage-limit' }, { status: 402, statusText: 'Payment Required' });
    await view.settle();
    expect(button.disabled).toBe(false);
  });

  it('is only for people who can edit, and can be tried again', async () => {
    const viewer = await render(null, { role: 'Viewer' });
    expect(viewer.element.textContent).toContain('Members look after this');
    TestBed.resetTestingModule();

    const view = await render(null);
    view.http.expectOne(URL).flush(null, { status: 503, statusText: 'Unavailable' });
    await view.settle();
    view.rows('health-error')[0].querySelector('button')!.click();
    await view.loaded(EMPTY);
    expect(view.rows('health-empty')).toHaveLength(1);
  });
});
