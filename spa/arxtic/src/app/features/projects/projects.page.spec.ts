import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { testProject } from './testing';
import type { Project } from '@/api/types';
import type { WorkspaceRole } from '@jagveerllc/platform/shell';
import { ProjectsPageComponent } from './projects.page';

async function render(
  role: WorkspaceRole = 'Owner',
  limits: Record<string, number | null> = {},
  projects: Project[] = [
    testProject({ id: 'p1', name: 'Payments' }),
    testProject({ id: 'p2', name: 'Old', archivedAt: '2026-10-01T00:00:00Z' }),
  ]
) {
  TestBed.configureTestingModule({
    imports: [ProjectsPageComponent],
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces([
        testWorkspace({
          role,
          entitlements: { tier: 'free', features: [], limits, included: true },
        }),
      ]),
    ],
  });
  const fixture = TestBed.createComponent(ProjectsPageComponent);
  fixture.detectChanges();
  await fixture.whenStable();
  TestBed.inject(HttpTestingController).expectOne('/api/workspaces/acme/projects').flush(projects);
  fixture.detectChanges();
  await fixture.whenStable();
  return fixture.nativeElement as HTMLElement;
}

describe('ProjectsPageComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('lists every project, archived ones marked, with the plan limit', async () => {
    const element = await render('Owner', { projects: 3 });

    const cards = element.querySelectorAll('[data-testid="project-card"]');
    expect(cards.length).toBe(2);
    expect(cards[0].getAttribute('href')).toBe('/w/acme/projects/p1');
    expect(cards[1].textContent).toContain('Archived');
    expect(element.querySelector('[data-testid="projects-summary"]')!.textContent).toContain(
      'the sources they share. 1 of 3 active projects.'
    );
    expect(element.querySelector('[data-testid="create-project"]')).not.toBeNull();
  });

  it("doesn't let Viewers create projects", async () => {
    const element = await render('Viewer');

    expect(element.querySelector('[data-testid="create-project"]')).toBeNull();
    expect(element.textContent).toContain("You're a Viewer here");
  });

  it('says who can create the first project, or offers to', async () => {
    const viewer = await render('Viewer', {}, []);
    expect(viewer.textContent).toContain('Ask a Member, Admin or Owner to create the first one.');
    expect(viewer.querySelector('.empty-state button')).toBeNull();
    TestBed.resetTestingModule();

    const owner = await render('Owner', {}, []);
    expect(owner.querySelector('.empty-state button')!.textContent).toContain('Create your first');
  });
});
