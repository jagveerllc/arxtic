import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { ExportPageComponent } from './export.page';

async function render() {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings(),
      provideTestWorkspaces([testWorkspace({ role: 'Admin' })]),
    ],
  });
  const fixture = TestBed.createComponent(ExportPageComponent);
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  const element = fixture.nativeElement as HTMLElement;
  return {
    http: TestBed.inject(HttpTestingController),
    settle,
    element,
    find: (id: string) => element.querySelector<HTMLElement>(`[data-testid="${id}"]`),
  };
}

const EXPORTS = '/api/workspaces/acme/archives';

describe('ExportPageComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('exports the workspace, and lists the earlier exports', async () => {
    const view = await render();
    view.http.expectOne((r) => r.url === EXPORTS).flush([]);
    await view.settle();
    expect(view.element.querySelector('app-export-archive-dialog')).toBeNull();

    view.find('export-workspace-button')!.click();
    await view.settle();
    view.http.expectOne({ method: 'POST', url: '/api/workspaces/acme/export' });
    expect(view.element.querySelector('app-export-archive-dialog')).not.toBeNull();
  });
});
