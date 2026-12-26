import { Component } from '@angular/core';
import { TestBed } from '@angular/core/testing';
import { provideRouter } from '@angular/router';
import { provideHttpClient } from '@angular/common/http';
import { HttpTestingController, provideHttpClientTesting } from '@angular/common/http/testing';
import type { Workspace } from '@jagveerllc/platform/shell';
import { ConfirmOutletComponent } from '@jagveerllc/platform/ui';
import type { Sharing } from '@/api/sharing';
import { provideSettings, provideTestWorkspaces, testWorkspace } from '@/core/testing';
import { DocumentSharingComponent } from './share-dialog';
import {
  testCandidate,
  testGroup,
  testGroupShare,
  testLink,
  testPublicPage,
  testShare,
  testSharing,
} from './testing';

const WS = '/api/workspaces/acme';
const DOC = `${WS}/documents/d1`;

@Component({
  imports: [ConfirmOutletComponent, DocumentSharingComponent],
  template: `
    <app-document-sharing
      documentId="d1"
      documentTitle="Roadmap"
      (restricted)="restricted = $event"
      (closed)="closed()"
    />
    <app-confirm-outlet />
  `,
})
class Host {
  restricted?: boolean;
  closed = vi.fn();
}

interface Options {
  /** The instance's own switches. */
  features?: Record<string, boolean>;
  workspace?: Partial<Workspace>;
}

async function render(sharing: Sharing = testSharing(), options: Options = {}) {
  TestBed.configureTestingModule({
    providers: [
      provideRouter([]),
      provideHttpClient(),
      provideHttpClientTesting(),
      provideSettings({}, options.features),
      provideTestWorkspaces([
        testWorkspace({
          name: 'Acme',
          entitlements: {
            tier: 'team',
            features: ['ai', 'public_pages'],
            limits: {},
            included: true,
          },
          ...options.workspace,
        }),
      ]),
    ],
  });
  const fixture = TestBed.createComponent(Host);
  const http = TestBed.inject(HttpTestingController);
  const element = fixture.nativeElement as HTMLElement;
  await fixture.whenStable();
  http.expectOne(`${DOC}/sharing`).flush(sharing);
  await fixture.whenStable();

  const q = <T extends HTMLElement = HTMLElement>(id: string) =>
    element.querySelector<T>(`[data-testid="${id}"]`);
  const entries = () =>
    Array.from(element.querySelectorAll<HTMLElement>('[data-testid="share-entry"]'));
  const button = (name: string) =>
    Array.from(element.querySelectorAll('button')).find(
      (b) => (b.getAttribute('aria-label') ?? b.textContent.trim()) === name
    )!;
  return {
    fixture,
    element,
    http,
    q,
    entries,
    button,
    said: () => q('share-status')!.textContent,
    choose: (name: string, value: string) => {
      const select = element.querySelector<HTMLSelectElement>(`select[aria-label="${name}"]`)!;
      select.value = value;
      select.dispatchEvent(new Event('change'));
    },
    /** Presses the last button with this name: the confirmation's, once it asks. */
    confirm: async (name: string) => {
      await fixture.whenStable();
      const buttons = Array.from(
        element.querySelectorAll<HTMLButtonElement>('[role="alertdialog"] button')
      );
      buttons.find((b) => b.textContent.trim() === name)!.click();
      await fixture.whenStable();
    },
    /** Types into the search for people, and gives who is offered: a guest, a Viewer and the groups of this name. */
    find: async (text: string, nobody = false) => {
      const field = q<HTMLInputElement>('people-search')!;
      field.value = text;
      field.dispatchEvent(new Event('input'));
      const people = await vi.waitFor(() =>
        http.expectOne((r) => r.url === `${DOC}/share-candidates`)
      );
      expect(people.request.body).toEqual({ q: text });
      // The groups are read once.
      for (const groups of http.match(`${WS}/groups`))
        groups.flush([testGroup(), testGroup({ id: 'g2', name: 'Board' })]);
      const viewer = { isMember: true, role: 'Viewer', currentAccess: 'View' } as const;
      people.flush(
        nobody ? [] : [testCandidate(), testCandidate({ userId: 'u-vi', name: 'Vi', ...viewer })]
      );
      await fixture.whenStable();
      return Array.from(element.querySelectorAll<HTMLElement>('[data-testid="people-candidate"]'));
    },
    /** Answers a change and the reading that follows it, and gives what was sent. */
    answer: async (method: string, url: string, after: Sharing = testSharing(), body = {}) => {
      const change = http.expectOne({ method, url });
      change.flush(body);
      await fixture.whenStable();
      http.expectOne(`${DOC}/sharing`).flush(after);
      await fixture.whenStable();
      return change.request.body as unknown;
    },
  };
}

describe('DocumentSharingComponent', () => {
  afterEach(() => TestBed.inject(HttpTestingController).verify());

  it('lists people and groups, what each may do, and the guests of the workspace', async () => {
    const view = await render(
      testSharing({
        shares: [
          testShare(),
          testShare({ id: 's2', source: 'Link', user: { id: 'u2', name: 'Dee' }, isMember: true }),
        ],
        groups: [testGroupShare({ access: 'Comment' })],
        guests: { count: 2, limit: 5 },
      })
    );

    const dialog = view.q('share-dialog')!;
    expect(dialog.textContent).toContain('Share “Roadmap”');
    expect(dialog.textContent).toContain('Everyone in Acme can read this document.');
    expect(dialog.textContent).toContain('2 guests of 5 in this workspace.');
    const [bea, dee, team] = view.entries();
    expect(bea.textContent).toContain('Guest');
    expect(bea.querySelector('select')!.value).toBe('View');
    // Who opened the link has the link's level.
    expect(dee.textContent).toContain('opened the link');
    expect(dee.querySelector('select')).toBeNull();
    expect(team.textContent).toContain('Group, 3 people');
    expect(team.querySelector('select')!.value).toBe('Comment');

    view.button('Done').click();
    expect(view.fixture.componentInstance.closed).toHaveBeenCalled();
  });

  it('finds people and groups, and shares with them at the level chosen', async () => {
    const view = await render();
    const found = await view.find('client');
    expect(found.map((o) => o.textContent.trim())).toEqual([
      expect.stringContaining('Guest'),
      expect.stringContaining('Viewer, can view'),
      expect.stringContaining('Group, 3 people'),
    ]);
    found[2].click();
    expect(await view.answer('POST', `${DOC}/group-shares`)).toEqual({
      groupId: 'g1',
      access: 'View',
    });
    expect(view.said()).toBe('Shared with Client team.');

    (await view.find('cy outside'))[0].click();
    expect(await view.answer('POST', `${DOC}/shares`)).toEqual({ userId: 'u-cy', access: 'View' });

    // A Viewer reads it already, so View would give nothing.
    (await view.find('viewer'))[1].click();
    expect(await view.answer('POST', `${DOC}/shares`)).toEqual({
      userId: 'u-vi',
      access: 'Comment',
    });
    expect(view.said()).toContain('(Can comment): they can already view it');
  });

  it('invites an address nobody here has, and shows the link to pass on when no email went out', async () => {
    const url = 'https://arxtic.example/invited/d1';
    const invitation = {
      id: 'i1',
      address: 'new@example.com',
      access: 'Comment',
      expiresAt: '2026-12-05T10:00:00Z',
    } as const;
    const invited = testSharing({ invitations: [invitation] });
    const view = await render();
    expect(await view.find('new person', true)).toHaveLength(0);

    view.choose('Access for the person you add', 'Comment');
    const [offer] = await view.find('new@example.com', true);
    expect(offer.textContent).toContain('Invite by email');
    offer.click();
    expect(
      await view.answer('POST', `${DOC}/invitations`, invited, { ...invitation, url, sent: true })
    ).toEqual({ address: 'new@example.com', access: 'Comment' });
    expect(view.said()).toContain('Invitation sent to new@example.com.');
    const [entry] = view.entries();
    expect(entry.textContent).toContain('new@example.com');
    expect(entry.textContent).toContain('Invited, until Dec 5, 2026');
    expect(entry.querySelector('select')).toBeNull();

    (await view.find('new@example.com', true))[0].click();
    await view.answer('POST', `${DOC}/invitations`, invited, { ...invitation, url, sent: false });
    expect(
      Array.from(view.element.querySelectorAll('input')).some((field) => field.value === url)
    ).toBe(true);

    view.entries()[0].querySelector('button')!.click();
    await view.fixture.whenStable();
    expect(view.element.querySelector('[role="alertdialog"]')!.textContent).toContain(
      'The invitation to new@example.com stops working.'
    );
    await view.confirm('Remove');
    await view.answer('DELETE', `${WS}/document-invitations/i1`);
    expect(view.entries()).toHaveLength(0);
  });

  it('restricts a document of a Team to the people added, whose members can then also get Edit', async () => {
    const member = testShare({ id: 's2', user: { id: 'u-vi', name: 'Vi' }, isMember: true });
    const shares = [testShare(), member];
    const view = await render(testSharing({ shares }));
    const levels = (of: string) =>
      Array.from(view.element.querySelectorAll(`select[aria-label="${of}"] option`)).map((o) =>
        o.textContent.trim()
      );
    const forAnyone = ['Can view', 'Can comment', 'Can suggest'];
    expect(levels('Access for Vi')).toEqual(forAnyone);

    const restricted = testSharing({ restricted: true, shares, link: testLink() });
    view.choose('Who can open it', 'restricted');
    expect(await view.answer('PUT', `${DOC}/restricted`, restricted)).toEqual({ restricted: true });
    expect(levels('Access for Vi')).toEqual([...forAnyone, 'Can edit']);
    expect(levels('Access for Bea Guest')).toEqual(forAnyone);
    expect(levels('Access with the link')).toEqual(forAnyone);
    view.choose('Access for the person you add', 'Edit');
    (await view.find('cy outside'))[0].click();
    expect(await view.answer('POST', `${DOC}/shares`, restricted)).toEqual({
      userId: 'u-cy',
      access: 'Suggest',
    });
    expect(view.said()).toContain('(Can suggest): only people in Acme can edit.');
    const dialog = view.q('share-dialog')!;
    expect(dialog.textContent).toContain(
      'Only the people and groups added here, and the Owners and Admins of Acme'
    );
    expect(dialog.textContent).toContain('Live sections in other documents');
    expect(view.fixture.componentInstance.restricted).toBe(true);

    view.choose('Who can open it', 'workspace');
    expect(await view.answer('PUT', `${DOC}/restricted`)).toEqual({ restricted: false });
    TestBed.resetTestingModule();

    // Nobody else is in a Personal workspace.
    const personal = await render(testSharing(), { workspace: { kind: 'Personal' } });
    expect(personal.q('share-audience')).toBeNull();
  });

  it('changes and removes the share of a person and of a group', async () => {
    const view = await render(testSharing({ shares: [testShare()], groups: [testGroupShare()] }));
    const same = testSharing({ shares: [testShare()], groups: [testGroupShare()] });

    view.choose('Access for Bea Guest', 'Comment');
    expect(await view.answer('PUT', `${WS}/document-shares/s1`, same)).toEqual({
      access: 'Comment',
    });
    view.choose('Access for Client team', 'Comment');
    expect(await view.answer('PUT', `${WS}/document-group-shares/gs1`, same)).toEqual({
      access: 'Comment',
    });

    view.button('Remove Bea Guest').click();
    await view.confirm('Remove');
    await view.answer('DELETE', `${WS}/document-shares/s1`, same);
    view.button('Remove Client team').click();
    await view.fixture.whenStable();
    expect(view.element.querySelector('[role="alertdialog"]')!.textContent).toContain(
      'Their own shares stay.'
    );
    await view.confirm('Remove');
    await view.answer('DELETE', `${WS}/document-group-shares/gs1`);
  });

  it('turns the link on, changes it, makes a new one and turns it off', async () => {
    const view = await render();
    const on = testSharing({ link: testLink() });

    view.button('Turn on link').click();
    expect(await view.answer('PUT', `${DOC}/link`, on)).toEqual({
      access: 'View',
      expiresAt: null,
    });
    expect(view.q<HTMLInputElement>('link-value')!.value).toBe('https://arxtic.example/l/tok123');
    expect(view.q('share-link')!.textContent).toContain('2 people opened it');

    view.choose('Access with the link', 'Comment');
    expect(await view.answer('PUT', `${DOC}/link`, on)).toEqual({
      access: 'Comment',
      expiresAt: null,
    });
    view.button('Make a new link').click();
    await view.confirm('Make a new link');
    expect(await view.answer('PUT', `${DOC}/link`, on)).toEqual({
      access: 'View',
      expiresAt: null,
      rotate: true,
    });
    view.button('Turn off link').click();
    await view.confirm('Turn off link');
    await view.answer('DELETE', `${DOC}/link`);
  });

  it('publishes without the sources, shows them on request, and asks before it unpublishes', async () => {
    const view = await render();
    const published = testSharing({ publicPage: testPublicPage() });

    view.q('public-publish')!.click();
    expect(await view.answer('PUT', `${DOC}/public-page`, published)).toEqual({
      showCitations: false,
      showWaiting: false,
    });
    expect(view.said()).toBe('Published to the web.');
    expect(view.q<HTMLInputElement>('public-value')!.value).toBe('https://arxtic.example/p/pub456');

    const citations = () => view.q<HTMLInputElement>('public-citations')!;
    citations().click();
    expect(await view.answer('PUT', `${DOC}/public-page`, published)).toEqual({
      showCitations: true,
      showWaiting: false,
      expiresAt: null,
    });
    view.q('public-waiting')!.click();
    expect(await view.answer('PUT', `${DOC}/public-page`, published)).toEqual({
      showCitations: false,
      showWaiting: true,
      expiresAt: null,
    });

    // Refused: the box shows what the server has.
    citations().checked = false;
    citations().click();
    view.http
      .expectOne({ method: 'PUT', url: `${DOC}/public-page` })
      .flush({}, { status: 500, statusText: 'Server Error' });
    await view.fixture.whenStable();
    expect(citations().checked).toBe(false);

    view.q('public-unpublish')!.click();
    await view.confirm('Unpublish');
    await view.answer('DELETE', `${DOC}/public-page`);
    expect(view.q('public-off')!.textContent).toContain('check the title');
  });

  it('says when a public page is not in the plan, not theirs to publish, or can not be shown', async () => {
    const free = await render(testSharing(), {
      workspace: { entitlements: { tier: 'free', features: [], limits: {}, included: true } },
    });
    expect(free.q('public-not-in-plan')).not.toBeNull();
    TestBed.resetTestingModule();

    const member = await render(testSharing({ canPublish: false }));
    expect(member.q('public-publish')).toBeNull();
    expect(member.q('share-public')!.textContent).toContain('Only Owners and Admins publish.');
    TestBed.resetTestingModule();

    const hidden = await render(testSharing({ pageHidden: true }));
    expect(hidden.q('hidden-notice')!.textContent).toContain('Nobody can open a public page');
    expect(hidden.q('public-publish')).toBeNull();
    TestBed.resetTestingModule();

    const lost = await render(testSharing({ publicPage: testPublicPage({ url: null }) }));
    expect(lost.q('public-url-unreadable')).not.toBeNull();
    TestBed.resetTestingModule();

    const off = await render(testSharing(), { features: { publicPages: false } });
    expect(off.q('share-public')).toBeNull();
  });
});
