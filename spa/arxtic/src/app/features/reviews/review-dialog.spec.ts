import { TestBed } from '@angular/core/testing';
import { HttpTestingController } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { provideTestApi } from '@jagveerllc/platform/testing';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import {
  intervalLabel,
  reviewLabel,
  type DocumentReview,
  type DocumentReviewDetail,
} from '@/api/reviews';
import type { WorkspaceRole } from '@jagveerllc/platform/shell';
import { ProjectReviewCardComponent } from './project-review-card';
import { ReviewDialogComponent } from './review-dialog';
import { ReviewBadgeComponent } from './review-badge';

const REVIEW_URL = '/api/workspaces/acme/documents/doc-1/review';

function testReview(overrides: Partial<DocumentReview> = {}): DocumentReview {
  return {
    state: 'Verified',
    dueAt: '2027-03-01T09:00:00Z',
    owner: { id: 'u-max', name: 'Max' },
    intervalDays: 90,
    intervalSource: 'Default',
    verifiedAt: '2026-12-01T09:00:00Z',
    verifiedBy: { id: 'u-max', name: 'Max' },
    changedSinceVerified: false,
    ...overrides,
  };
}

function testDetail(overrides: Partial<DocumentReviewDetail> = {}): DocumentReviewDetail {
  return {
    documentId: 'doc-1',
    review: testReview(),
    intervalDays: null,
    projectIntervalDays: null,
    effectiveIntervalDays: 90,
    intervalSource: 'Default',
    verifications: [
      {
        id: 'v-1',
        verifiedBy: { id: 'u-max', name: 'Max' },
        note: 'Prices checked',
        verifiedAt: '2026-12-01T09:00:00Z',
      },
    ],
    checkedAt: null,
    canVerify: true,
    canAssign: false,
    ...overrides,
  };
}

async function render(detail: DocumentReviewDetail, role: WorkspaceRole = 'Member') {
  TestBed.configureTestingModule({
    imports: [ReviewDialogComponent],
    providers: [
      provideRouter([]),
      provideTestApi({ workspaces: () => TestBed.inject(WorkspaceService) }),
      provideSettings(),
      provideTestWorkspaces([testWorkspace({ role })]),
    ],
  });
  const http = TestBed.inject(HttpTestingController);
  const fixture = TestBed.createComponent(ReviewDialogComponent);
  fixture.componentRef.setInput('documentId', 'doc-1');
  const changed: (DocumentReview | null)[] = [];
  fixture.componentInstance.changed.subscribe((review) => changed.push(review));
  fixture.detectChanges();
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  http.expectOne({ method: 'GET', url: REVIEW_URL }).flush(detail);
  await settle();
  const element = fixture.nativeElement as HTMLElement;
  const find = <T extends Element = HTMLElement>(testId: string) =>
    element.querySelector<T>(`[data-testid="${testId}"]`);
  return { http, fixture, element, find, settle, changed };
}

describe('review helpers', () => {
  it('names states and intervals in words', () => {
    expect(reviewLabel({ state: 'Verified', verifiedAt: '2026-12-01T09:00:00Z' })).toBe('Verified');
    expect(reviewLabel({ state: 'Due', verifiedAt: '2026-12-01T09:00:00Z' })).toBe('Review due');
    expect(reviewLabel({ state: 'Overdue', verifiedAt: '2026-12-01T09:00:00Z' })).toBe(
      'Review overdue'
    );
    expect(reviewLabel({ state: 'Due', verifiedAt: null })).toBe('Not verified yet');
    expect(intervalLabel(1)).toBe('Every day');
    expect(intervalLabel(7)).toBe('Every week');
    expect(intervalLabel(30)).toBe('Every 30 days');
    expect(intervalLabel(365)).toBe('Every year');
  });
});

describe('ReviewBadgeComponent', () => {
  function badge(review: DocumentReview | null, compact = false): HTMLElement | null {
    TestBed.resetTestingModule();
    TestBed.configureTestingModule({ imports: [ReviewBadgeComponent] });
    const fixture = TestBed.createComponent(ReviewBadgeComponent);
    fixture.componentRef.setInput('review', review);
    fixture.componentRef.setInput('compact', compact);
    fixture.detectChanges();
    return (fixture.nativeElement as HTMLElement).querySelector('[data-testid="review-badge"]');
  }

  it('shows the state, and nothing for a document nobody reviews', () => {
    expect(badge(null)).toBeNull();
    const overdue = badge(testReview({ state: 'Overdue' }))!;
    expect(overdue.textContent?.trim()).toBe('Review overdue');
    expect(overdue.classList).toContain('badge-danger');
  });

  it('leaves Verified out when compact (lists show what needs doing)', () => {
    expect(badge(testReview(), true)).toBeNull();
    expect(badge(testReview({ state: 'Due' }), true)?.classList).toContain('badge-warning');
  });
});

describe('ReviewDialogComponent', () => {
  it('shows the state, the settings read-only for Members, and the history', async () => {
    const { find, http } = await render(testDetail());

    expect(find('review-status')?.textContent).toContain('Verified by Max');
    expect(find('review-settings')?.textContent).toContain('Owned by Max.');
    expect(find('review-settings')?.textContent).toContain(
      "It's due for review every 90 days, the default."
    );
    expect(find('review-owner')).toBeNull();
    expect(find('review-history')?.textContent).toContain('Prices checked');
    expect(find('review-changed')).toBeNull();
    http.verify();
  });

  it('says when a weekly check last compared it with its sources', async () => {
    const { find } = await render(testDetail({ checkedAt: '2026-12-01T09:00:00Z' }));

    expect(find('review-checked')?.textContent).toContain('Last checked against its sources');
  });

  it('verifies with a trimmed note and passes the new review on', async () => {
    const { find, http, settle, changed } = await render(
      testDetail({ review: testReview({ state: 'Due' }) })
    );

    const note = find<HTMLTextAreaElement>('review-note')!;
    note.value = '  Checked the dates  ';
    note.dispatchEvent(new Event('input'));
    await settle();
    find<HTMLButtonElement>('review-verify')!.click();
    const request = http.expectOne({ method: 'POST', url: `${REVIEW_URL}/verify` });
    expect(request.request.body).toEqual({ note: 'Checked the dates' });
    const verified = testDetail({ review: testReview({ verifiedAt: '2026-12-10T09:00:00Z' }) });
    request.flush(verified);
    await settle();

    expect(changed).toEqual([verified.review]);
    expect(find<HTMLTextAreaElement>('review-note')!.value).toBe('');
  });

  it('hides Verify from those who can only read', async () => {
    const { find } = await render(testDetail({ canVerify: false }), 'Viewer');

    expect(find('review-verify')).toBeNull();
  });

  it('lets Owners and Admins pick an owner among members who edit, and an interval', async () => {
    const { find, http, settle, changed } = await render(
      testDetail({ canAssign: true, review: null, verifications: [] }),
      'Admin'
    );
    http.expectOne({ method: 'GET', url: '/api/workspaces/acme' }).flush({
      workspace: testWorkspace(),
      pendingInvitations: [],
      members: [
        { userId: 'u-vera', name: 'Vera', role: 'Viewer', joinedAtUtc: '2026-11-01T00:00:00Z' },
        { userId: 'u-max', name: 'Max', role: 'Member', joinedAtUtc: '2026-11-01T00:00:00Z' },
        { userId: 'u-ada', name: 'Ada', role: 'Admin', joinedAtUtc: '2026-11-01T00:00:00Z' },
      ],
    });
    await settle();

    const owner = find<HTMLSelectElement>('review-owner')!;
    expect([...owner.options].map((option) => option.textContent?.trim())).toEqual([
      'Nobody',
      'Ada',
      'Max',
    ]);
    expect(find<HTMLButtonElement>('review-save')!.disabled).toBe(true);
    owner.value = 'u-max';
    owner.dispatchEvent(new Event('change'));
    const interval = find<HTMLSelectElement>('review-interval')!;
    interval.value = '30';
    interval.dispatchEvent(new Event('change'));
    await settle();
    find<HTMLButtonElement>('review-save')!.click();

    const request = http.expectOne({ method: 'PUT', url: REVIEW_URL });
    expect(request.request.body).toEqual({ ownerUserId: 'u-max', intervalDays: 30 });
    const saved = testDetail({
      canAssign: true,
      intervalDays: 30,
      review: testReview({ state: 'Due', verifiedAt: null, verifiedBy: null }),
    });
    request.flush(saved);
    await settle();
    expect(changed).toEqual([saved.review]);
    expect(find('review-status')?.textContent).toContain(
      "It hasn't been verified since Max became its owner."
    );
  });

  it('says when people edited it after the last verification', async () => {
    const { find } = await render(
      testDetail({ review: testReview({ changedSinceVerified: true }) })
    );

    expect(find('review-changed')?.textContent).toContain(
      'People have edited it since it was last verified.'
    );
  });
});

describe('ProjectReviewCardComponent', () => {
  const URL = '/api/workspaces/acme/projects/p-1/review-settings';

  async function card(role: WorkspaceRole, settings: Parameters<typeof provideSettings>[0] = {}) {
    TestBed.configureTestingModule({
      imports: [ProjectReviewCardComponent],
      providers: [
        provideTestApi({ workspaces: () => TestBed.inject(WorkspaceService) }),
        provideSettings(settings),
        provideTestWorkspaces([testWorkspace({ role })]),
      ],
    });
    const http = TestBed.inject(HttpTestingController);
    const fixture = TestBed.createComponent(ProjectReviewCardComponent);
    fixture.componentRef.setInput('projectId', 'p-1');
    fixture.detectChanges();
    http
      .expectOne({ method: 'GET', url: URL })
      .flush({ projectId: 'p-1', intervalDays: 30, defaultIntervalDays: 90, weeklyChecks: false });
    const settle = async () => {
      fixture.detectChanges();
      await fixture.whenStable();
      fixture.detectChanges();
    };
    await settle();
    const find = <T extends HTMLElement>(testId: string) =>
      (fixture.nativeElement as HTMLElement).querySelector<T>(`[data-testid="${testId}"]`);
    return { http, settle, find };
  }

  it('lets Owners and Admins turn weekly checks on, keeping the interval', async () => {
    const { http, settle, find } = await card('Admin');
    expect(find<HTMLButtonElement>('project-review-save')!.disabled).toBe(true);

    find<HTMLInputElement>('project-weekly-checks')!.click();
    await settle();
    find<HTMLButtonElement>('project-review-save')!.click();
    const request = http.expectOne({ method: 'PUT', url: URL });
    expect(request.request.body).toEqual({ intervalDays: 30, weeklyChecks: true });
    request.flush({
      projectId: 'p-1',
      intervalDays: 30,
      defaultIntervalDays: 90,
      weeklyChecks: true,
    });
    await settle();

    expect(find<HTMLInputElement>('project-weekly-checks')!.checked).toBe(true);
    expect(find<HTMLButtonElement>('project-review-save')!.disabled).toBe(true);
  });

  it('shows Members the switch read-only', async () => {
    const { find } = await card('Member');

    expect(find<HTMLInputElement>('project-weekly-checks')!.disabled).toBe(true);
    expect(find('project-review-save')).toBeNull();
  });

  it('has no switch on a server without the assistant', async () => {
    const { find } = await card('Owner', { assistant: false });

    expect(find('project-weekly-checks')).toBeNull();
  });
});
