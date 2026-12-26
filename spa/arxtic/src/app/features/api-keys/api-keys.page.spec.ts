import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import { provideStubAuth, StubAuthProvider } from '@jagveerllc/platform/testing';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import type { Workspace } from '@jagveerllc/platform/shell';
import { ApiKeysPage } from './api-keys.page';

const url = '/api/workspaces/acme/api-keys';
const scopes = ['read', 'comment', 'suggest', 'apply', 'manage'];

async function render(workspace: Partial<Workspace> = {}, features: Record<string, boolean> = {}) {
  const entitlements = { tier: 'team', features: ['agents'], limits: {}, included: true };
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings({}, features),
      provideStubAuth(new StubAuthProvider().signIn()),
      provideTestWorkspaces([testWorkspace({ entitlements, ...workspace })]),
    ],
  });
  const fixture = TestBed.createComponent(ApiKeysPage);
  const http = TestBed.inject(HttpTestingController);
  const element = fixture.nativeElement as HTMLElement;
  const field = (id: string) => element.querySelector<HTMLInputElement>(`[data-testid="${id}"]`)!;
  const update = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    // The page awaits the request before it updates its signals.
    await new Promise((resolve) => setTimeout(resolve, 0));
    fixture.detectChanges();
  };
  const click = async (id: string) => {
    field(id).click();
    await update();
  };
  await update();
  http.expectOne(url).flush({ items: [] });
  await update();
  const allowed = () => scopes.filter((scope) => !field('api-key-permission-' + scope).disabled);
  return { http, element, field, update, click, allowed };
}

describe('ApiKeysPage', () => {
  it('makes a key that reads, in the workspace that is open', async () => {
    const { http, field, update, click, allowed } = await render();
    await click('new-api-key');
    expect(allowed()).toEqual(['comment', 'suggest', 'apply', 'manage']);
    field('api-key-name').value = 'Script';
    field('api-key-name').dispatchEvent(new Event('input'));
    await click('create-api-key');
    const post = http.expectOne({ url, method: 'POST' });
    expect(post.request.body).toEqual({ name: 'Script', scopes: ['read'], expiresInDays: 90 });
    post.flush({ secret: 'one-time', key: {} });
    await update();
    expect(field('api-key-value').value).toBe('one-time');
  });

  it('says how to read a document, and shows a request that works', async () => {
    const { element, field } = await render({}, { mcp: false });
    expect(element.textContent).toContain('/ID/export?format=md');
    expect(field('api-key-example-text').textContent).toContain('/api/workspaces/acme/documents');
  });

  it('gives a Viewer keys that only read', async () => {
    const { click, allowed } = await render({ role: 'Viewer' });
    await click('new-api-key');
    expect(allowed()).toEqual([]);
  });

  it('leaves out what needs MCP while it is off', async () => {
    const { click, allowed } = await render({}, { mcp: false });
    await click('new-api-key');
    expect(allowed()).toEqual(['comment', 'apply']);
  });

  it('makes no key when the plan has no agents', async () => {
    const { field } = await render({
      entitlements: { tier: 'free', features: [], limits: {}, included: true },
    });
    expect(field('new-api-key')).toBeNull();
  });
});
