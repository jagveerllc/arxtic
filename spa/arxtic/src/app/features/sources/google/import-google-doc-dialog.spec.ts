import { TestBed } from '@angular/core/testing';
import { HttpTestingController } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { ToastService } from '@jagveerllc/platform/ui';
import { provideTestApi } from '@jagveerllc/platform/testing';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { testDocumentDetail } from '@/features/projects/testing';
import type { DocumentDetail } from '@/api/documents';
import type { ProjectCredential } from '@/api/sources';
import { CONNECT_CHANNEL, ConnectFlow } from '../accounts/connect-flow';
import { CREDENTIALS_URL, testGoogleAccount } from '../testing';
import { ImportGoogleDocDialogComponent } from './import-google-doc-dialog';

const IMPORT_URL = '/api/workspaces/acme/documents/import-google';
const GOOGLE = testGoogleAccount({ 'Travel policy': 'document', Prices: 'spreadsheet' });

async function render(credentials: ProjectCredential[] = [GOOGLE]) {
  TestBed.configureTestingModule({
    imports: [ImportGoogleDocDialogComponent],
    providers: [
      provideRouter([]),
      provideTestApi({ workspaces: () => TestBed.inject(WorkspaceService) }),
      provideSettings(),
      provideTestWorkspaces(),
    ],
  });
  vi.spyOn(window, 'open').mockReturnValue(null);
  const go = vi.spyOn(TestBed.inject(ConnectFlow), 'go').mockImplementation(() => undefined);
  const fixture = TestBed.createComponent(ImportGoogleDocDialogComponent);
  fixture.componentRef.setInput('projectId', 'project-1');
  const created: DocumentDetail[] = [];
  let closed = 0;
  fixture.componentInstance.created.subscribe((d) => created.push(d));
  fixture.componentInstance.closed.subscribe(() => closed++);
  fixture.detectChanges();
  const http = TestBed.inject(HttpTestingController);
  http.expectOne(CREDENTIALS_URL).flush(credentials);
  const element = fixture.nativeElement as HTMLElement;
  const settle = async () => {
    fixture.detectChanges();
    await fixture.whenStable();
    fixture.detectChanges();
  };
  await settle();
  const find = <T extends Element = HTMLElement>(testId: string) =>
    element.querySelector<T>(`[data-testid="${testId}"]`);
  const pick = async (value: string) => {
    const select = find<HTMLSelectElement>('drive-file')!;
    select.value = value;
    select.dispatchEvent(new Event('change'));
    await settle();
  };
  const submit = async () => {
    find<HTMLButtonElement>('import-google-submit')!.click();
    await settle();
  };
  return {
    fixture,
    element,
    http,
    settle,
    find,
    pick,
    submit,
    created,
    closed: () => closed,
    go,
    toasts: () => TestBed.inject(ToastService).toasts(),
  };
}

describe('ImportGoogleDocDialogComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('offers the Docs chosen before', async () => {
    const view = await render();

    expect(view.element.querySelector('label[for="import-google-file"]')!.textContent).toContain(
      'Google Doc'
    );
    expect(
      Array.from(view.find<HTMLSelectElement>('drive-file')!.options).map((o) => o.text.trim())
    ).toEqual(['Choose a file', 'Travel policy']);
  });

  it('imports a Doc, toasts what was left out, and hands the new document on', async () => {
    const view = await render();
    await view.submit();
    expect(view.find('drive-file-error')!.textContent).toContain('Choose a Google Doc.');
    view.http.expectNone(IMPORT_URL);

    await view.pick('file-travel-policy');
    expect(view.find('drive-file-error')).toBeNull();
    await view.submit();
    expect(view.find<HTMLButtonElement>('import-google-submit')!.disabled).toBe(true);
    const request = view.http.expectOne({ method: 'POST', url: IMPORT_URL });
    expect(request.request.body).toEqual({ projectId: 'project-1', file: 'file-travel-policy' });
    const document = {
      ...testDocumentDetail({ id: 'doc-9', title: 'Travel policy' }),
      warnings: ['An EMF image was left out.'],
    };
    request.flush(document, { status: 201, statusText: 'Created' });
    await view.settle();

    expect(view.created.map((d) => d.id)).toEqual(['doc-9']);
    expect(view.toasts().map((t) => [t.type, t.message])).toEqual([
      ['warning', 'Google Doc imported. An EMF image was left out.'],
    ]);
  });

  it("takes the file just chosen in Google's window, and says when it isn't a Doc", async () => {
    const view = await render([]);
    const choose = async (account: ProjectCredential) => {
      view.find<HTMLButtonElement>('drive-choose')!.click();
      await view.settle();
      view.http
        .expectOne((r) => r.url === '/api/connectors/google/authorize')
        .flush({ authorizeUrl: 'https://accounts.example/o/oauth2/v2/auth?state=abc' });
      const window = new BroadcastChannel(CONNECT_CHANNEL);
      window.postMessage({ connector: 'google', result: 'connected', reason: null });
      window.close();
      await vi.waitFor(() => view.http.expectOne(CREDENTIALS_URL).flush([account]));
      await view.settle();
    };
    await choose(testGoogleAccount({ Prices: 'spreadsheet' }));
    expect(view.go).toHaveBeenCalledWith(
      'https://accounts.example/o/oauth2/v2/auth?state=abc',
      null
    );
    expect(view.toasts().map((t) => t.message)).toEqual(['Google connected.']);
    expect(view.find('drive-file-error')!.textContent).toContain("Prices isn't a Google Doc.");

    await choose(testGoogleAccount({ 'Travel policy': 'document', Prices: 'spreadsheet' }));
    expect(view.find('drive-file-error')).toBeNull();
    expect(view.find<HTMLSelectElement>('drive-file')!.value).toBe('file-travel-policy');
  });

  it('closes on Escape, but not while importing', async () => {
    const view = await render();
    await view.pick('file-travel-policy');
    await view.submit();
    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    expect(view.closed()).toBe(0);
    view.http
      .expectOne(IMPORT_URL)
      .flush(testDocumentDetail(), { status: 201, statusText: 'Created' });
    await view.settle();

    document.dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape' }));
    expect(view.closed()).toBe(1);
  });
});
