import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { provideStubAuth, StubAuthProvider } from '@jagveerllc/platform/testing';
import type { AppSettings } from '@/core/config';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { WorkspaceService } from './workspace.service';

function setup(features: string[], settings: Partial<AppSettings> = {}) {
  TestBed.configureTestingModule({
    providers: [
      provideHttpClient(),
      provideSettings(settings),
      provideStubAuth(new StubAuthProvider().signIn()),
      provideTestWorkspaces([testWorkspace({ entitlements: { features } })]),
    ],
  });
  return TestBed.inject(WorkspaceService);
}

describe('WorkspaceService', () => {
  it('has AI when the server offers a model and the plan includes it', () => {
    const service = setup(['ai']);
    expect(service.aiAvailable()).toBe(true);
    expect(service.aiUnavailable()).toBeNull();
  });

  it("says when the workspace's plan has no AI", () => {
    const service = setup([]);
    expect(service.aiAvailable()).toBe(false);
    expect(service.aiUnavailable()).toContain("isn't included in this workspace's plan");
  });

  it('says when the server has no AI', () => {
    const service = setup(['ai'], { ai: { models: [] } });
    expect(service.aiAvailable()).toBe(false);
    expect(service.aiUnavailable()).toContain('turned off on this server');
  });
});
