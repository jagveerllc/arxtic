import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { testProject } from './testing';
import { ProjectsStore } from './projects.store';

function setup() {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces([
        testWorkspace(),
        testWorkspace({ id: 'ws-2', slug: 'beta', name: 'Beta' }),
      ]),
    ],
  });
  return {
    store: TestBed.inject(ProjectsStore),
    workspaces: TestBed.inject(WorkspaceService),
    http: TestBed.inject(HttpTestingController),
  };
}

describe('ProjectsStore', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('loads once per workspace', () => {
    const { store, http } = setup();

    store.ensureLoaded();
    store.ensureLoaded();
    http.expectOne('/api/workspaces/acme/projects').flush([testProject()]);
    store.ensureLoaded();

    expect(store.loaded()).toBe(true);
    expect(store.nameOf('project-1')).toBe('Payments');
  });

  it('drops a slow answer for a workspace the user has left', () => {
    const { store, workspaces, http } = setup();

    store.ensureLoaded();
    const slow = http.expectOne('/api/workspaces/acme/projects');
    workspaces.select('beta');
    store.ensureLoaded();
    const beta = http.expectOne('/api/workspaces/beta/projects');
    beta.flush([testProject({ id: 'b1', name: 'Beta project' })]);
    slow.flush([testProject({ id: 'a1', name: 'Acme project' })]);

    expect(store.projects().map((p) => p.id)).toEqual(['b1']);
  });

  it('adds and replaces projects', () => {
    const { store, http } = setup();
    store.ensureLoaded();
    http.expectOne('/api/workspaces/acme/projects').flush([testProject({ id: 'p1', name: 'One' })]);

    store.upsert(testProject({ id: 'p2', name: 'Two' }));
    store.upsert(
      testProject({ id: 'p1', name: 'One, renamed', archivedAt: '2026-10-31T00:00:00Z' })
    );

    expect(store.projects().map((p) => p.name)).toEqual(['Two', 'One, renamed']);
    expect(store.active().map((p) => p.name)).toEqual(['Two']);
  });

  it('loads again after a failure', () => {
    const { store, http } = setup();

    store.ensureLoaded();
    http
      .expectOne('/api/workspaces/acme/projects')
      .flush(null, { status: 500, statusText: 'Error' });
    expect(store.status()).toBe('error');
    store.ensureLoaded();
    http.expectOne('/api/workspaces/acme/projects').flush([]);

    expect(store.status()).toBe('ready');
  });
});
