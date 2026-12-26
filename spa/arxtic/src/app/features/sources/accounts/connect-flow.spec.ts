import { TestBed } from '@angular/core/testing';
import { HttpTestingController } from '@angular/common/http/testing';
import { provideRouter } from '@angular/router';
import { RouterTestingHarness } from '@angular/router/testing';
import { ToastService } from '@jagveerllc/platform/ui';
import { provideTestApi } from '@jagveerllc/platform/testing';
import { WorkspaceService } from '@/core/workspaces/workspace.service';
import { provideSettings, provideTestWorkspaces } from '@/core/testing';
import { CREDENTIALS_URL, testCredential } from '../testing';
import { CONNECT_CHANNEL, ConnectFlow, type ConnectResult } from './connect-flow';
import { ConnectedPageComponent } from './connected.page';

const AUTHORIZE = 'https://accounts.example/authorize?state=abc';

function setup() {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([{ path: 'connected', component: ConnectedPageComponent }]),
      provideTestApi({ workspaces: () => TestBed.inject(WorkspaceService) }),
      provideSettings(),
      provideTestWorkspaces(),
    ],
  });
  const popup = { opener: window, location: { href: '' }, focus: vi.fn(), close: vi.fn() };
  vi.spyOn(window, 'open').mockReturnValue(popup as unknown as Window);
  const http = TestBed.inject(HttpTestingController);
  const flow = TestBed.inject(ConnectFlow);
  const connected: string[] = [];
  flow.connected.subscribe((provider) => connected.push(provider));
  const answer = (authorizeUrl: string) =>
    http.expectOne((r) => r.url === '/api/connectors/linear/authorize').flush({ authorizeUrl });
  return { flow, http, popup, answer, connected, toasts: TestBed.inject(ToastService).toasts };
}

function post(result: ConnectResult): void {
  const channel = new BroadcastChannel(CONNECT_CHANNEL);
  channel.postMessage(result);
  channel.close();
}

describe('ConnectFlow', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it("goes to the provider in a window that can't reach back, and loads the accounts when it's done", async () => {
    const { flow, http, popup, answer, connected, toasts } = setup();
    flow.start('linear', 'project-1');
    expect(flow.starting()).toBe('linear');
    answer(AUTHORIZE);
    expect(popup.opener).toBeNull();
    expect(popup.location.href).toBe(AUTHORIZE);
    expect(flow.starting()).toBeNull();

    // Another provider's window, from another tab, isn't this one's.
    post({ connector: 'slack', result: 'connected', reason: null });
    post({ connector: 'linear', result: 'connected', reason: null });
    await vi.waitFor(() =>
      http.expectOne(CREDENTIALS_URL).flush([testCredential({ provider: 'linear' })])
    );
    expect(connected).toEqual(['linear']);
    expect(toasts().map((t) => [t.type, t.message])).toEqual([['success', 'Linear connected.']]);
  });

  it('says why nothing was connected', async () => {
    const { flow, answer, connected, toasts } = setup();
    flow.start('linear', 'project-1');
    answer(AUTHORIZE);
    post({ connector: 'linear', result: 'error', reason: 'denied' });

    await vi.waitFor(() => expect(toasts().length).toBe(1));
    expect(toasts()[0].message).toContain("Linear didn't give access");
    expect(connected).toEqual([]);
  });

  it('closes the window when there is nowhere to go', () => {
    const { flow, http, popup, answer } = setup();
    flow.start('linear', 'project-1');
    answer('javascript:alert(1)');
    expect(popup.close).toHaveBeenCalledTimes(1);
    expect(popup.location.href).toBe('');

    flow.start('linear', 'project-1');
    http
      .expectOne((r) => r.url === '/api/connectors/linear/authorize')
      .flush(null, { status: 403, statusText: 'Forbidden' });
    expect(popup.close).toHaveBeenCalledTimes(2);
    expect(flow.starting()).toBeNull();
  });
});

describe('ConnectedPageComponent', () => {
  it('tells the app how it went, closes, and says it too in case the window stays', async () => {
    setup();
    const close = vi.spyOn(window, 'close').mockImplementation(() => undefined);
    const heard: ConnectResult[] = [];
    const channel = new BroadcastChannel(CONNECT_CHANNEL);
    channel.onmessage = ({ data }: MessageEvent<ConnectResult>) => heard.push(data);

    const page = await RouterTestingHarness.create(
      '/connected?connector=github&result=error&reason=%3Cscript%3E'
    );
    expect(page.routeNativeElement!.querySelector('h1')!.textContent).toBe(
      "GitHub couldn't be connected."
    );
    expect(close).toHaveBeenCalled();
    await vi.waitFor(() =>
      expect(heard).toEqual([{ connector: 'github', result: 'error', reason: '<script>' }])
    );
    channel.close();
  });
});
