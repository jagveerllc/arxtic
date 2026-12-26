import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { SKIP_ERROR_TOAST } from '@jagveerllc/platform/http';
import type { ShareGroupDetail } from '@/api/sharing';
import type { Workspace } from '@jagveerllc/platform/shell';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { testGroup } from '@/features/sharing/testing';
import { GroupsPageComponent } from './groups.page';

const WS = '/api/workspaces/acme';
const ADA = { id: 'u-ada', name: 'Ada Lovelace' };

function detail(overrides: Partial<ShareGroupDetail> = {}): ShareGroupDetail {
  return {
    id: 'g1',
    name: 'Client team',
    createdAt: '2026-11-05T10:00:00Z',
    createdBy: ADA,
    canManage: true,
    members: [
      {
        user: { id: 'u-bea', name: 'Bea Guest' },
        isMember: false,
        role: null,
        addedAt: '2026-11-05T10:00:00Z',
      },
      {
        user: { id: 'u-vic', name: 'Vic' },
        isMember: true,
        role: 'Viewer',
        addedAt: '2026-11-05T10:00:00Z',
      },
    ],
    documentCount: 2,
    documents: [
      {
        shareId: 's1',
        documentId: 'd1',
        title: 'Roadmap',
        access: 'Comment',
        isTrashed: false,
        sharedAt: '2026-11-05T10:00:00Z',
      },
      {
        shareId: 's2',
        documentId: 'd2',
        title: 'Old plan',
        access: 'View',
        isTrashed: true,
        sharedAt: '2026-11-04T10:00:00Z',
      },
    ],
    ...overrides,
  };
}

async function render(options: { workspace?: Partial<Workspace> } = {}) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces([testWorkspace(options.workspace)]),
    ],
  });
  const fixture = TestBed.createComponent(GroupsPageComponent);
  const element = fixture.nativeElement as HTMLElement;
  const http = TestBed.inject(HttpTestingController);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    await new Promise((r) => setTimeout(r, 0));
    fixture.detectChanges();
  };
  await settle();
  const q = <T extends HTMLElement = HTMLElement>(id: string) =>
    element.querySelector<T>(`[data-testid="${id}"]`);
  const all = (id: string) =>
    Array.from(element.querySelectorAll<HTMLElement>(`[data-testid="${id}"]`));
  return { fixture, element, http, settle, q, all };
}

describe('GroupsPageComponent (C16.8)', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('lists the groups quietly, and opens one with its people and documents', async () => {
    const view = await render();
    const list = view.http.expectOne(`${WS}/groups`);
    expect(list.request.context.get(SKIP_ERROR_TOAST)).toBe(true);
    list.flush([
      testGroup(),
      testGroup({ id: 'g2', name: 'Board', memberCount: 1, documentCount: 0 }),
    ]);
    await view.settle();

    const rows = view.all('group-row');
    expect(rows.map((r) => r.textContent!.replace(/\s+/g, ' ').trim())).toEqual([
      'C Client team 3 people · shared with 1 document',
      'B Board 1 person · not shared yet',
    ]);
    const open = view.all('group-open')[0];
    expect(open.getAttribute('aria-expanded')).toBe('false');
    open.click();
    await view.settle();
    view.http.expectOne(`${WS}/groups/g1`).flush(detail());
    await view.settle();

    expect(open.getAttribute('aria-expanded')).toBe('true');
    expect(open.getAttribute('aria-controls')).toBe('group-detail');
    expect(view.q('group-title')!.textContent).toContain('Client team');
    const members = view.all('group-member');
    expect(members.map((m) => m.querySelector('.badge')!.textContent!.trim())).toEqual([
      'Guest',
      'Viewer',
    ]);
    expect(members[0].textContent).toContain('Bea Guest');
    const documents = view.all('group-document');
    expect(documents[0].querySelector('a')!.getAttribute('href')).toBe('/w/acme/d/d1');
    expect(documents[0].textContent).toContain('Can comment');
    expect(documents[1].querySelector('a')).toBeNull();
    expect(documents[1].textContent).toContain('In the trash');
  });

  it('creates, renames and deletes a group, and adds and removes people', async () => {
    const view = await render();
    view.http.expectOne(`${WS}/groups`).flush([]);
    await view.settle();
    expect(view.q('groups-empty')).not.toBeNull();
    expect(view.q<HTMLButtonElement>('group-create')!.disabled).toBe(true);

    const name = view.q<HTMLInputElement>('group-new-name')!;
    name.value = '  Client   team ';
    name.dispatchEvent(new Event('input'));
    await view.settle();
    view.q<HTMLButtonElement>('group-create')!.click();
    await view.settle();
    const create = view.http.expectOne({ method: 'POST', url: `${WS}/groups` });
    expect(create.request.body).toEqual({ name: 'Client team' });
    create.flush(testGroup({ memberCount: 0, documentCount: 0 }));
    await view.settle();
    view.http
      .expectOne(`${WS}/groups/g1`)
      .flush(detail({ members: [], documents: [], documentCount: 0 }));
    view.http.expectOne(`${WS}/groups`).flush([testGroup({ memberCount: 0, documentCount: 0 })]);
    await view.settle();
    expect(view.q('groups-status')!.textContent).toContain(
      'Group Client team made. Add people to it next.'
    );
    expect(view.q('group-members-none')).not.toBeNull();

    // Add someone found by name.
    const search = view.q<HTMLInputElement>('people-search')!;
    search.value = '@bea';
    search.dispatchEvent(new Event('input'));
    await view.settle();
    const lookup = await vi.waitFor(() =>
      view.http.expectOne((r) => r.url === `${WS}/groups/g1/candidates`)
    );
    expect(lookup.request.body).toEqual({ q: '@bea' });
    lookup.flush([{ userId: 'u-bea', name: 'Bea Guest', isMember: false, role: null }]);
    await view.settle();
    expect(view.all('people-candidate')[0].textContent).toContain('Guest');
    search.dispatchEvent(new KeyboardEvent('keydown', { key: 'Enter' }));
    await view.settle();
    const add = view.http.expectOne({ method: 'PUT', url: `${WS}/groups/g1/members/u-bea` });
    add.flush(detail().members[0]);
    await view.settle();
    view.http
      .expectOne(`${WS}/groups/g1`)
      .flush(detail({ members: [detail().members[0]], documents: [], documentCount: 0 }));
    view.http.expectOne(`${WS}/groups`).flush([testGroup({ memberCount: 1, documentCount: 0 })]);
    await view.settle();
    expect(view.q('groups-status')!.textContent).toContain('Bea Guest added to Client team.');
    expect(search.value).toBe('');

    // Remove her again.
    const remove = view.q<HTMLButtonElement>('group-member-remove')!;
    expect(remove.textContent!.replace(/\s+/g, ' ').trim()).toBe('Remove Bea Guest');
    remove.click();
    await view.settle();
    view.http.expectOne({ method: 'DELETE', url: `${WS}/groups/g1/members/u-bea` }).flush(null);
    await view.settle();
    view.http
      .expectOne(`${WS}/groups/g1`)
      .flush(detail({ members: [], documents: [], documentCount: 0 }));
    view.http.expectOne(`${WS}/groups`).flush([testGroup({ memberCount: 0, documentCount: 0 })]);
    await view.settle();

    // Rename.
    view.q('group-rename')!.click();
    await view.settle();
    const rename = view.q<HTMLInputElement>('group-rename-input')!;
    expect(rename.value).toBe('Client team');
    rename.value = 'Clients';
    rename.dispatchEvent(new Event('input'));
    await view.settle();
    view.q<HTMLButtonElement>('group-rename-save')!.click();
    await view.settle();
    const put = view.http.expectOne({ method: 'PUT', url: `${WS}/groups/g1` });
    expect(put.request.body).toEqual({ name: 'Clients' });
    put.flush(testGroup({ name: 'Clients' }));
    await view.settle();
    view.http.expectOne(`${WS}/groups/g1`).flush(detail({ name: 'Clients' }));
    view.http.expectOne(`${WS}/groups`).flush([testGroup({ name: 'Clients' })]);
    await view.settle();
    expect(view.q('group-title')!.textContent).toContain('Clients');

    // Delete, after saying what it takes away.
    view.q('group-delete')!.click();
    await view.settle();
    expect(view.element.textContent).toContain('Delete this group?');
    expect(view.element.textContent).toContain(
      'Everyone in it (2 people) loses the access it gave them to 2 documents at once'
    );
    view.q('confirm')!.click();
    await view.settle();
    view.http.expectOne({ method: 'DELETE', url: `${WS}/groups/g1` }).flush(null);
    await view.settle();
    view.http.expectOne(`${WS}/groups`).flush([]);
    await view.settle();
    expect(view.q('group-detail')).toBeNull();
    expect(view.q('groups-status')!.textContent).toContain('Group Clients deleted.');
  });

  it('is read-only for Members', async () => {
    const view = await render({ workspace: { role: 'Member' } });
    expect(view.q('group-create-form')).toBeNull();
    expect(view.q('groups-read-only')).not.toBeNull();
    view.http.expectOne(`${WS}/groups`).flush([testGroup()]);
    await view.settle();
    view.all('group-open')[0].click();
    await view.settle();
    view.http.expectOne(`${WS}/groups/g1`).flush(detail({ canManage: false }));
    await view.settle();
    expect(view.q('people-search')).toBeNull();
    expect(view.q('group-member-remove')).toBeNull();
    expect(view.q('group-delete')).toBeNull();
  });

  it('says so when the groups or a group can not be read, and tries again', async () => {
    const view = await render();
    view.http.expectOne(`${WS}/groups`).flush({}, { status: 500, statusText: 'Server Error' });
    await view.settle();
    view.q('groups-error')!.querySelector('button')!.click();
    await view.settle();
    view.http.expectOne(`${WS}/groups`).flush([testGroup()]);
    await view.settle();
    view.all('group-open')[0].click();
    await view.settle();
    view.http.expectOne(`${WS}/groups/g1`).flush({}, { status: 404, statusText: 'Not Found' });
    await view.settle();
    view.q('group-error')!.querySelector('button')!.click();
    await view.settle();
    view.http.expectOne(`${WS}/groups/g1`).flush(detail());
    await view.settle();
    expect(view.all('group-member')).toHaveLength(2);
  });
});
