import { TestBed } from '@angular/core/testing';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import {
  provideRouter,
  Router,
  withComponentInputBinding,
  type Route,
  type Routes,
} from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { provideStubAuth, StubAuthProvider } from '@jagveerllc/platform/testing';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { COLLAB_PROVIDER_FACTORY } from '@/features/editor/collab/collab-session';
import { fakeProviders, stubLayout, testToken } from '@/features/editor/testing';
import { testDocumentDetail } from '@/features/projects/testing';
import { routes } from './app.routes';

/** By path, with the pages that are in the settings' frame. */
function byPath(children: Routes): Map<string, Route> {
  const pages = children.flatMap((r) => (r.data?.['settings'] ? r.children! : [r]));
  return new Map(pages.map((r) => [r.path!, r]));
}

/** The main layout's children (signed in), by path. */
function signedInRoutes(): Map<string, Route> {
  return byPath(routes.find((r) => r.path === '')!.children!);
}

/** The `/w/:slug` children, by path. */
function workspaceRoutes(): Map<string, Route> {
  const shell = signedInRoutes().get('w/:slug')!;
  return byPath(shell.children!);
}

describe('routes', () => {
  it('gives the editor route the full layout (CONTRACTS C12, SPA contract)', () => {
    expect(workspaceRoutes().get('d/:docId')!.data).toEqual({ layout: 'full' });
  });

  it('guards the open document and checks it again when only the workspace part of the URL changes', async () => {
    stubLayout();
    const providers = fakeProviders();
    const route = workspaceRoutes().get('d/:docId')!;
    TestBed.configureTestingModule({
      providers: [
        provideRouter(
          [{ ...signedInRoutes().get('w/:slug')!, children: [route] }],
          withComponentInputBinding()
        ),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideSettings(),
        provideStubAuth(new StubAuthProvider().signIn()),
        provideTestWorkspaces([testWorkspace(), testWorkspace({ id: 'ws-2', slug: 'beta' })]),
        { provide: COLLAB_PROVIDER_FACTORY, useValue: providers.factory },
      ],
    });
    const http = TestBed.inject(HttpTestingController);
    const harness = await RouterTestingHarness.create('/w/acme/d/d1');
    const first = '/api/workspaces/acme/documents/d1';
    http.expectOne('/api/workspaces/acme/projects').flush([]);
    http.expectOne(first).flush(testDocumentDetail({ id: 'd1', title: 'Private draft' }));
    http.expectOne(`${first}/collab-token`).flush(testToken());
    http.expectOne(`${first}/visits`).flush(null, { status: 204, statusText: 'No Content' });
    http.expectOne('/api/workspaces/acme/documents/starred').flush([]);
    const provider = providers.created[0];
    await provider.open();
    provider.unsynced(1);
    harness.detectChanges();
    expect(harness.routeNativeElement?.textContent).toContain('Private draft');
    const navigation = harness.navigateByUrl('/w/beta/d/d1');
    await vi.waitFor(
      () => {
        harness.detectChanges();
        expect(harness.routeNativeElement?.querySelector('app-confirm-dialog')).toBeTruthy();
      },
      { timeout: 3000 }
    );
    expect(provider.destroyed).toBe(false);
    provider.unsynced(0);
    harness.detectChanges();
    await navigation;
    expect(provider.destroyed).toBe(true);
    http.expectOne('/api/workspaces/beta/projects').flush([]);
    const next = '/api/workspaces/beta/documents/d1';
    const token = http.expectOne(`${next}/collab-token`);
    http.expectOne(next).flush(null, { status: 404, statusText: 'Not Found' });
    expect(token.cancelled).toBe(true);
    harness.detectChanges();
    expect(harness.routeNativeElement?.textContent).not.toContain('Private draft');
    expect(harness.routeNativeElement?.textContent).toContain('Document not found');
    http.verify();
  });

  it('loads every workspace page', async () => {
    for (const [path, route] of workspaceRoutes()) {
      expect(await route.loadComponent!(), path).toBeTruthy();
    }
  });

  it('keeps what is outside any workspace behind sign-in', async () => {
    const signedIn = signedInRoutes();
    for (const path of ['notifications', 'settings/notifications']) {
      expect(signedIn.get(path)!.component, path).toBeTruthy();
    }
    for (const path of [
      'shared',
      'l/:token',
      'invited/:document',
      'connect',
      'settings',
      'settings/api-keys',
    ]) {
      expect(await signedIn.get(path)!.loadComponent!(), path).toBeTruthy();
    }
  });

  it('leads a link to a template to its form in the last workspace used', async () => {
    TestBed.configureTestingModule({
      providers: [
        provideRouter([
          signedInRoutes().get('templates/:key')!,
          { path: 'w/:slug/templates', children: [] },
        ]),
        provideHttpClient(),
        provideHttpClientTesting(),
        provideSettings(),
        provideStubAuth(new StubAuthProvider().signIn()),
        provideTestWorkspaces([testWorkspace()]),
      ],
    });
    await RouterTestingHarness.create('/templates/battlecard');
    expect(TestBed.inject(Router).url).toBe('/w/acme/templates?template=battlecard');
  });

  it('serves public pages outside the app shell and sign-in, in their own chunk', async () => {
    const page = routes.find((r) => r.path === 'p/:token')!;
    expect(page.canActivate ?? page.canActivateChild ?? page.canMatch).toBeUndefined();
    expect(page.component).toBeUndefined();
    expect(await page.loadComponent!()).toBeTruthy();
    // Before the catch-all and the signed-in shell, so it never meets their guards.
    expect(routes.indexOf(page)).toBeLessThan(routes.findIndex((r) => r.path === ''));
  });
});
