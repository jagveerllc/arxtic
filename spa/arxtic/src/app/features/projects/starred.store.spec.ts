import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { testDocument } from './testing';
import { StarredDocumentsStore } from './starred.store';

const STARRED = '/api/workspaces/acme/documents/starred';
const DOCUMENTS = '/api/workspaces/acme/documents';

function setup(
  workspaces = [testWorkspace(), testWorkspace({ id: 'ws-2', slug: 'beta', name: 'Beta' })]
) {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces(workspaces),
    ],
  });
  return {
    store: TestBed.inject(StarredDocumentsStore),
    workspaces: TestBed.inject(WorkspaceService),
    http: TestBed.inject(HttpTestingController),
  };
}

const titles = (store: StarredDocumentsStore) => store.documents().map((d) => d.title);

describe('StarredDocumentsStore', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('loads once per workspace, and again for another one', () => {
    const { store, workspaces, http } = setup();

    store.ensureLoaded();
    store.ensureLoaded();
    http.expectOne(STARRED).flush([testDocument({ id: 'a', title: 'Roadmap' })]);
    store.ensureLoaded();
    expect(store.loaded()).toBe(true);
    expect(store.isStarred('a')).toBe(true);

    workspaces.select('beta');
    store.ensureLoaded();
    expect(store.documents()).toEqual([]);
    http
      .expectOne('/api/workspaces/beta/documents/starred')
      .flush([testDocument({ id: 'b', title: 'Beta doc' })]);
    expect(titles(store)).toEqual(['Beta doc']);
    expect(store.isStarred('a')).toBe(false);
  });

  it("loads nothing for a workspace whose plan doesn't include the app", () => {
    const { store, http } = setup([
      testWorkspace({ entitlements: { tier: 'free', features: [], limits: {}, included: false } }),
    ]);

    store.ensureLoaded();
    http.expectNone(STARRED);
    expect(store.loaded()).toBe(false);
  });

  it('loads again after a failure', () => {
    const { store, http } = setup();

    store.ensureLoaded();
    http.expectOne(STARRED).flush({}, { status: 500, statusText: 'Server Error' });
    expect(store.loaded()).toBe(false);
    store.ensureLoaded();
    http.expectOne(STARRED).flush([testDocument({ id: 'a' })]);
    expect(store.loaded()).toBe(true);
  });

  it('stars at once, latest first, and takes the star back when the API refuses it', () => {
    const { store, http } = setup();
    store.ensureLoaded();
    http.expectOne(STARRED).flush([testDocument({ id: 'a', title: 'Older' })]);

    store.star(testDocument({ id: 'b', title: 'Newer' }));
    expect(titles(store)).toEqual(['Newer', 'Older']);
    store.star(testDocument({ id: 'b', title: 'Newer' }));
    const put = http.expectOne({ method: 'PUT', url: `${DOCUMENTS}/b/star` });
    put.flush({ type: 'conflict' }, { status: 409, statusText: 'Conflict' });

    expect(titles(store)).toEqual(['Older']);
  });

  it('unstars at once, and puts the document back where it was when the API refuses', () => {
    const { store, http } = setup();
    store.ensureLoaded();
    http
      .expectOne(STARRED)
      .flush([
        testDocument({ id: 'a', title: 'First' }),
        testDocument({ id: 'b', title: 'Second' }),
        testDocument({ id: 'c', title: 'Third' }),
      ]);

    store.unstar('b');
    expect(titles(store)).toEqual(['First', 'Third']);
    http
      .expectOne({ method: 'DELETE', url: `${DOCUMENTS}/b/star` })
      .flush({}, { status: 500, statusText: 'Server Error' });
    expect(titles(store)).toEqual(['First', 'Second', 'Third']);

    store.unstar('missing');
    http.expectNone(`${DOCUMENTS}/missing/star`);
  });

  it('keeps a star made while the list was loading', () => {
    const { store, http } = setup();
    store.ensureLoaded();
    const slow = http.expectOne(STARRED);

    store.star(testDocument({ id: 'new', title: 'Starred meanwhile' }));
    http
      .expectOne({ method: 'PUT', url: `${DOCUMENTS}/new/star` })
      .flush({ documentId: 'new', starredAt: '2026-12-10T00:00:00Z' });
    slow.flush([
      testDocument({ id: 'old', title: 'Starred before' }),
      testDocument({ id: 'new', title: 'Starred meanwhile' }),
    ]);

    expect(titles(store)).toEqual(['Starred meanwhile', 'Starred before']);
  });

  it('sends rapid toggles in order and restores the last confirmed choice when a later change fails', () => {
    const { store, http } = setup();
    store.ensureLoaded();
    http.expectOne(STARRED).flush([]);
    const doc = testDocument({ id: 'a', title: 'One' });
    store.star(doc);
    const first = http.expectOne({ method: 'PUT', url: `${DOCUMENTS}/a/star` });
    store.unstar('a');
    store.star(doc);
    http.expectNone(`${DOCUMENTS}/a/star`);
    first.flush(null, { status: 500, statusText: 'Unavailable' });
    expect(store.isStarred('a')).toBe(true);
    http.expectOne({ method: 'DELETE', url: `${DOCUMENTS}/a/star` }).flush(null);
    http
      .expectOne({ method: 'PUT', url: `${DOCUMENTS}/a/star` })
      .flush(null, { status: 500, statusText: 'Unavailable' });
    expect(store.isStarred('a')).toBe(false);
  });

  it('keeps an outstanding removal during a later refresh and ignores failures after trashing', () => {
    const { store, http } = setup();
    const before = [testDocument({ id: 'a' })];
    store.ensureLoaded();
    http.expectOne(STARRED).flush(before);
    store.unstar('a');
    store.reload();
    http.expectOne(STARRED).flush(before);
    expect(store.isStarred('a')).toBe(false);
    store.forget('a');
    http
      .expectOne({ method: 'DELETE', url: `${DOCUMENTS}/a/star` })
      .flush(null, { status: 500, statusText: 'Unavailable' });
    expect(store.isStarred('a')).toBe(false);
  });

  it('does not revive a star removed or trashed during a refresh, and keeps an unrelated new star', () => {
    const { store, http } = setup();
    const before = [
      testDocument({ id: 'a', title: 'First' }),
      testDocument({ id: 'b', title: 'Second' }),
    ];
    store.ensureLoaded();
    http.expectOne(STARRED).flush(before);
    store.reload();
    const slow = http.expectOne(STARRED);
    store.unstar('a');
    http.expectOne({ method: 'DELETE', url: `${DOCUMENTS}/a/star` }).flush(null);
    store.forget('b');
    slow.flush([...before, testDocument({ id: 'c', title: 'New' })]);
    expect(titles(store)).toEqual(['New']);
  });

  it('ignores superseded responses after returning to the same workspace', () => {
    const { store, workspaces, http } = setup();
    store.ensureLoaded();
    const old = http.expectOne(STARRED);
    workspaces.select('beta');
    store.ensureLoaded();
    http.expectOne('/api/workspaces/beta/documents/starred').flush([]);
    workspaces.select('acme');
    store.ensureLoaded();
    http.expectOne(STARRED).flush([testDocument({ id: 'current', title: 'Current' })]);
    old.flush([testDocument({ id: 'gone', title: 'Gone' })]);
    expect(titles(store)).toEqual(['Current']);
  });

  it('drops a slow answer for a workspace the person has left', () => {
    const { store, workspaces, http } = setup();
    store.ensureLoaded();
    const slow = http.expectOne(STARRED);
    workspaces.select('beta');
    store.ensureLoaded();
    http
      .expectOne('/api/workspaces/beta/documents/starred')
      .flush([testDocument({ id: 'b', title: 'Beta doc' })]);
    slow.flush([testDocument({ id: 'a', title: 'Acme doc' })]);

    expect(titles(store)).toEqual(['Beta doc']);
  });

  it('forgets a document sent to the trash, keeps titles current, and reloads on request', () => {
    const { store, http } = setup();
    store.ensureLoaded();
    http
      .expectOne(STARRED)
      .flush([
        testDocument({ id: 'a', title: 'Draft' }),
        testDocument({ id: 'b', title: 'Other' }),
      ]);

    store.update(testDocument({ id: 'a', title: 'Final' }));
    store.update(testDocument({ id: 'unstarred', title: 'Not listed' }));
    expect(titles(store)).toEqual(['Final', 'Other']);
    store.forget('b');
    expect(titles(store)).toEqual(['Final']);

    store.reload();
    http
      .expectOne(STARRED)
      .flush([
        testDocument({ id: 'a', title: 'Final' }),
        testDocument({ id: 'b', title: 'Other' }),
      ]);
    expect(titles(store)).toEqual(['Final', 'Other']);
  });
});
