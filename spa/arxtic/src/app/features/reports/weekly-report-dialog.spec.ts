import { TestBed } from '@angular/core/testing';
import { HttpTestingController } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideTestApi } from '@jagveerllc/platform/testing';
import { ToastService } from '@jagveerllc/platform/ui';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import type { WeeklyReportDetail } from '@/api/documents';
import { WeeklyReportDialogComponent } from './weekly-report-dialog';

const URL = '/api/workspaces/acme/documents/doc-1/report';
const PEOPLE = [
  { id: 'u-ada', name: 'Ada' },
  { id: 'u-max', name: 'Max' },
];

async function render(detail: Partial<WeeklyReportDetail> = {}) {
  TestBed.configureTestingModule({
    imports: [WeeklyReportDialogComponent],
    providers: [
      provideRouter([]),
      provideTestApi({ workspaces: () => TestBed.inject(WorkspaceService) }),
      provideSettings(),
      provideTestWorkspaces(),
    ],
  });
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(WeeklyReportDialogComponent);
  fixture.componentRef.setInput('documentId', 'doc-1');
  let closed = false;
  fixture.componentInstance.closed.subscribe(() => (closed = true));
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  fixture.detectChanges();
  http
    .expectOne({ method: 'GET', url: URL })
    .flush({ report: null, people: PEOPLE, you: 'u-max', lastReportAt: null, ...detail });
  await settle();
  const element = fixture.nativeElement as HTMLElement;
  const find = <T extends Element = HTMLElement>(testId: string) =>
    element.querySelector<T>(`[data-testid="${testId}"]`);
  const readers = () =>
    Array.from(element.querySelectorAll<HTMLInputElement>('[data-testid="report-reader"]'));
  return { http, find, readers, settle, closed: () => closed };
}

describe('WeeklyReportDialogComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('starts a report for the person who sets it up, and needs somebody to send it to', async () => {
    const view = await render();
    const save = view.find<HTMLButtonElement>('report-save')!;
    expect(save.textContent).toContain('Start');
    expect(view.find('report-stop')).toBeNull();
    expect(view.readers().map((r) => r.checked)).toEqual([false, true]);

    view.readers()[1]!.click();
    await view.settle();
    expect(save.disabled).toBe(true);
    view.readers()[0]!.click();
    const time = view.find<HTMLInputElement>('rhythm-time')!;
    time.value = '07:15';
    time.dispatchEvent(new Event('input'));
    await view.settle();
    save.click();
    const put = view.http.expectOne({ method: 'PUT', url: URL });
    expect(put.request.body).toMatchObject({
      weekday: 'Monday',
      time: '07:15',
      readers: ['u-ada'],
    });
    const success = vi.spyOn(TestBed.inject(ToastService), 'success');
    put.flush({});
    expect(success).toHaveBeenCalledWith(
      'A report every Monday at 07:15. Find them in the history.'
    );
    expect(view.closed()).toBe(true);
  });

  it('shows the report there is, leaves out who lost access, and stops it', async () => {
    const view = await render({
      report: {
        weekday: 'Friday',
        time: '16:00',
        timezone: 'UTC',
        readers: ['u-ada', 'u-gone'],
        nextAt: '2026-12-25T16:00:00Z',
      },
      lastReportAt: new Date(Date.now() - 3 * 86_400_000).toISOString(),
    });
    expect(view.find<HTMLSelectElement>('rhythm-weekday')!.value).toBe('Friday');
    expect(view.find('report-status')!.textContent).toMatch(/Dec 25, 2026.*3 days ago/s);
    view.find('report-save')!.click();
    const put = view.http.expectOne({ method: 'PUT', url: URL });
    expect(put.request.body.readers).toEqual(['u-ada']);
    put.flush(null, { status: 503, statusText: 'Unavailable' });
    await view.settle();
    expect(view.closed()).toBe(false);

    view.find('report-stop')!.click();
    view.http.expectOne({ method: 'DELETE', url: URL }).flush(null);
    expect(view.closed()).toBe(true);
  });
});
