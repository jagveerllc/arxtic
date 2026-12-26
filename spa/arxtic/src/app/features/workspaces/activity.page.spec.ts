import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import type { ActivityEntry, ActivityPage } from '@/api/activity';
import type { Workspace } from '@jagveerllc/platform/shell';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { ActivityPageComponent } from './activity.page';
import { activitySentence } from './activity-sentence';

/** The sentence as plain text. */
function activityText(entry: ActivityEntry): string {
  return activitySentence(entry)
    .map((part) =>
      part.kind === 'text'
        ? part.text
        : part.kind === 'person'
          ? part.name
          : `“${part.target.label}”`
    )
    .join('');
}

const URL = '/api/workspaces/acme/activity';
const ADA = { id: 'u-ada', name: 'Ada Lovelace' };
const BOB = { id: 'u-bob', name: 'Bob' };

let nextId = 100;
function entry(overrides: Partial<ActivityEntry> = {}): ActivityEntry {
  return {
    id: nextId--,
    at: new Date().toISOString(),
    action: 'share.added',
    category: 'sharing',
    actor: ADA,
    person: BOB,
    target: { kind: 'document', id: 'd1', label: 'Roadmap', exists: true },
    subject: null,
    from: null,
    to: 'Edit',
    ...overrides,
  };
}

describe('activitySentence (C50.2)', () => {
  it('says who did what to whom, for every action', () => {
    const doc = { kind: 'document' as const, id: 'd1', label: 'Roadmap', exists: true };
    const project = { kind: 'project' as const, id: 'p1', label: 'Research', exists: true };
    const token = { kind: 'agent_token' as const, id: 't1', label: 'CI bot', exists: false };
    const cases: [Partial<ActivityEntry>, string][] = [
      [
        { action: 'share.added', target: doc, to: 'Comment' },
        'Ada Lovelace shared “Roadmap” with Bob (can comment).',
      ],
      [
        { action: 'share.changed', target: doc, from: 'View', to: 'Edit' },
        "Ada Lovelace changed Bob's access to “Roadmap” from can view to can edit.",
      ],
      [
        { action: 'share.removed', target: doc, from: 'View', to: null },
        'Ada Lovelace stopped sharing “Roadmap” with Bob.',
      ],
      [
        { action: 'link.created', person: null, target: doc, to: 'View' },
        'Ada Lovelace turned on the link to “Roadmap” (people with it can view).',
      ],
      [
        { action: 'link.changed', person: null, target: doc, from: 'View', to: 'Comment' },
        'Ada Lovelace changed the link to “Roadmap” from can view to can comment.',
      ],
      [
        { action: 'link.changed', person: null, target: doc, from: 'View', to: 'View' },
        'Ada Lovelace changed when the link to “Roadmap” expires.',
      ],
      [
        { action: 'link.revoked', person: null, target: doc, from: 'View', to: null },
        'Ada Lovelace turned off the link to “Roadmap”.',
      ],
      [
        { action: 'link.redeemed', actor: BOB, target: doc, to: 'View' },
        'Bob opened “Roadmap” with its link (can view).',
      ],
      [
        { action: 'invitation.sent', person: null, target: doc, to: 'Comment' },
        'Ada Lovelace invited someone by email to “Roadmap” (can comment).',
      ],
      [
        { action: 'invitation.withdrawn', person: null, target: doc, from: 'Comment' },
        'Ada Lovelace withdrew an invitation to “Roadmap”.',
      ],
      [
        { action: 'invitation.accepted', actor: BOB, target: doc, to: 'Comment' },
        'Bob accepted an invitation to “Roadmap” (can comment).',
      ],
      [
        { action: 'group.created', person: null, target: null, subject: 'Client team', to: null },
        'Ada Lovelace created the group “Client team”.',
      ],
      [
        {
          action: 'group.renamed',
          person: null,
          target: null,
          subject: 'Clients',
          from: 'Client team',
          to: 'Clients',
        },
        'Ada Lovelace renamed the group “Client team” to “Clients”.',
      ],
      [
        { action: 'group.deleted', person: null, target: null, subject: 'Clients', to: null },
        'Ada Lovelace deleted the group “Clients”.',
      ],
      [
        { action: 'group.member_added', target: null, subject: 'Clients', to: null },
        'Ada Lovelace added Bob to the group “Clients”.',
      ],
      [
        { action: 'group.member_removed', target: null, subject: 'Clients', to: null },
        'Ada Lovelace removed Bob from the group “Clients”.',
      ],
      [
        {
          action: 'group_share.added',
          person: null,
          target: doc,
          subject: 'Clients',
          to: 'Comment',
        },
        'Ada Lovelace shared “Roadmap” with the group “Clients” (can comment).',
      ],
      [
        {
          action: 'group_share.changed',
          person: null,
          target: doc,
          subject: 'Clients',
          from: 'Comment',
          to: 'View',
        },
        "Ada Lovelace changed the group “Clients”'s access to “Roadmap” from can comment to can view.",
      ],
      [
        {
          action: 'group_share.removed',
          person: null,
          target: doc,
          subject: 'Clients',
          from: 'View',
          to: null,
        },
        'Ada Lovelace stopped sharing “Roadmap” with the group “Clients”.',
      ],
      [
        { action: 'page.published', person: null, target: doc, to: null },
        'Ada Lovelace published “Roadmap” as a public page.',
      ],
      [
        { action: 'page.changed', person: null, target: doc, to: null },
        'Ada Lovelace changed the public page of “Roadmap”.',
      ],
      [
        { action: 'page.unpublished', person: null, target: doc, to: null },
        'Ada Lovelace unpublished the public page of “Roadmap”.',
      ],
      [
        {
          action: 'account.connected',
          person: null,
          target: project,
          subject: 'github',
          to: 'octocat',
        },
        'Ada Lovelace connected an account to the project “Research”: GitHub (octocat).',
      ],
      [
        {
          action: 'account.disconnected',
          target: project,
          subject: 'slack',
          from: 'Acme Slack',
          to: null,
        },
        "Ada Lovelace disconnected Bob's account from the project “Research”: Slack (Acme Slack).",
      ],
      [
        {
          action: 'account.disconnected',
          person: null,
          target: project,
          subject: null,
          from: null,
          to: null,
        },
        'Ada Lovelace disconnected an account from the project “Research”.',
      ],
      [
        { action: 'agent_token.created', person: null, target: token, to: 'read comment' },
        'Ada Lovelace created the API key “CI bot” (read, comment).',
      ],
      [
        { action: 'agent_token.revoked', target: token, to: null },
        "Ada Lovelace revoked Bob's API key “CI bot”.",
      ],
      [
        { action: 'agent_token.revoked', person: null, target: token, to: null },
        'Ada Lovelace revoked the API key “CI bot”.',
      ],
      [
        { action: 'export.requested', person: null, target: project, to: null },
        'Ada Lovelace exported the project “Research” as a zip.',
      ],
      [
        { action: 'export.requested', person: null, target: null, to: null },
        'Ada Lovelace exported the workspace as a zip.',
      ],
      [
        { action: 'something.new', person: null, target: null, to: null },
        'Ada Lovelace something.new.',
      ],
    ];
    for (const [overrides, text] of cases) {
      expect(activityText(entry(overrides))).toBe(text);
    }
  });

  it('calls an erased actor or person a former member', () => {
    expect(activityText(entry({ actor: null, person: null, action: 'share.removed' }))).toBe(
      'A former member stopped sharing “Roadmap” with a former member.'
    );
  });
});

describe('ActivityPageComponent', () => {
  async function open(workspace: Partial<Workspace> = {}) {
    TestBed.configureTestingModule({
      imports: [ActivityPageComponent],
      providers: [
        provideRouter([]),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideSettings(),
        provideTestWorkspaces([testWorkspace(workspace)]),
      ],
    });
    const fixture = TestBed.createComponent(ActivityPageComponent);
    const element = fixture.nativeElement as HTMLElement;
    const detect = async () => {
      fixture.detectChanges();
      await fixture.whenStable();
      fixture.detectChanges();
    };
    await detect();
    const http = TestBed.inject(HttpTestingController);
    return {
      element,
      detect,
      http,
      find: (id: string) => element.querySelector<HTMLElement>(`[data-testid="${id}"]`),
      texts: () =>
        [...element.querySelectorAll('[data-testid="activity-text"]')].map((p) =>
          p.textContent?.replace(/\s+/g, ' ').trim()
        ),
      respond: async (page: ActivityPage, url = URL) => {
        http.expectOne((r) => r.url === url).flush(page);
        await detect();
      },
    };
  }

  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('lists the newest entries by day, linking documents that are still there', async () => {
    const view = await open();
    const request = view.http.expectOne((r) => r.url === URL);
    expect(request.request.params.has('category')).toBe(false);
    request.flush({
      items: [
        entry(),
        entry({
          action: 'page.unpublished',
          person: null,
          target: { kind: 'document', id: 'd2', label: 'Old plan', exists: false },
        }),
        entry({
          action: 'export.requested',
          actor: null,
          person: null,
          target: null,
          at: '2026-01-05T10:00:00Z',
        }),
      ],
      nextCursor: null,
    });
    await view.detect();

    expect(view.texts()).toEqual([
      'Ada Lovelace shared Roadmap with Bob (can edit).',
      'Ada Lovelace unpublished the public page of “Old plan”.',
      'A former member exported the workspace as a zip.',
    ]);
    const headings = [...view.element.querySelectorAll('h2')].map((h) => h.textContent?.trim());
    expect(headings[0]).toBe('Today');
    expect(headings[1]).toContain('2026');
    const links = view.element.querySelectorAll<HTMLAnchorElement>(
      '[data-testid="activity-target"]'
    );
    expect(links.length).toBe(1);
    expect(links[0].getAttribute('href')).toBe('/w/acme/d/d1');
    expect(view.find('activity-older')!.querySelector('button')).toBeNull();
    expect(view.element.textContent).toContain('Activity is kept for a year.');
  });

  it('pages in older entries and filters by category', async () => {
    const view = await open();
    await view.respond({ items: [entry({ id: 9 })], nextCursor: 'page-2' });

    view.find('activity-older')!.querySelector('button')!.click();
    const older = view.http.expectOne((r) => r.url === URL);
    expect(older.request.params.get('cursor')).toBe('page-2');
    older.flush({ items: [entry({ id: 5, action: 'share.removed' })], nextCursor: null });
    await view.detect();
    expect(view.texts().length).toBe(2);
    expect(view.find('activity-older')!.querySelector('button')).toBeNull();

    const select = view.find('activity-category') as HTMLSelectElement;
    select.value = 'public_pages';
    select.dispatchEvent(new Event('change'));
    await view.detect();
    const filtered = view.http.expectOne((r) => r.url === URL);
    expect(filtered.request.params.get('category')).toBe('public_pages');
    expect(filtered.request.params.has('cursor')).toBe(false);
    filtered.flush({ items: [], nextCursor: null });
    await view.detect();
    expect(view.find('activity-empty')!.textContent).toContain('Nothing of this kind yet');
  });

  it('says so when the log cannot be read, and tries again', async () => {
    const view = await open();
    view.http
      .expectOne((r) => r.url === URL)
      .flush({}, { status: 500, statusText: 'Server Error' });
    await view.detect();
    expect(view.find('activity-error')).not.toBeNull();

    (view.find('activity-error')!.querySelector('button') as HTMLButtonElement).click();
    await view.respond({ items: [entry()], nextCursor: null });
    expect(view.texts().length).toBe(1);
  });
});
