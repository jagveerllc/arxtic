import { TestBed } from '@angular/core/testing';
import type { Peer } from './collab/collab-session';
import { PresenceComponent, initials, peerRoles } from './presence';

const peer = (overrides: Partial<Peer>): Peer => ({
  clientId: 1,
  id: 'u1',
  name: 'Ada Lovelace',
  color: '#d1242f',
  readOnly: false,
  guest: false,
  ...overrides,
});

function render(peers: Peer[]) {
  TestBed.configureTestingModule({ imports: [PresenceComponent] });
  const fixture = TestBed.createComponent(PresenceComponent);
  fixture.componentRef.setInput('peers', peers);
  fixture.detectChanges();
  return fixture.nativeElement as HTMLElement;
}

describe('PresenceComponent', () => {
  afterEach(() => TestBed.resetTestingModule());

  it('shows editors, readers and guests, each said in words too (C17)', () => {
    const element = render([
      peer({ id: 'u1', name: 'Ada Lovelace' }),
      peer({ id: 'u2', name: 'Pete Reader', readOnly: true }),
      peer({ id: 'u3', name: 'Gil Guest', readOnly: true, guest: true }),
    ]);
    const [ada, pete, gil] = Array.from(element.querySelectorAll<HTMLElement>('.editor-avatar'));
    expect(ada!.title).toBe('Ada Lovelace');
    expect(ada!.classList).not.toContain('is-viewer');
    expect(pete!.title).toBe('Pete Reader (viewing)');
    expect(pete!.classList).toContain('is-viewer');
    expect(pete!.querySelector('[data-testid="presence-guest"]')).toBeNull();
    expect(gil!.title).toBe('Gil Guest (guest, viewing)');
    expect(gil!.classList).toContain('is-guest');
    expect(gil!.querySelector('[data-testid="presence-guest"]')!.getAttribute('aria-hidden')).toBe(
      'true'
    );
    expect(element.querySelector('[data-testid="presence"]')!.textContent).toContain(
      'Gil Guest, guest, viewing'
    );
    expect(element.querySelector('[data-testid="presence"]')!.getAttribute('aria-label')).toBe(
      '3 other people here'
    );
  });

  it('folds everyone past four into a count, naming them in its title', () => {
    const element = render(
      ['A a', 'B b', 'C c', 'D d', 'E e', 'F f'].map((name, i) =>
        peer({ id: `u${i}`, name, guest: i === 5 })
      )
    );
    const more = element.querySelector<HTMLElement>('.editor-avatar-more')!;
    expect(more.textContent).toContain('+2');
    expect(more.title).toBe('E e, F f (guest)');
  });

  it('shows nothing when nobody else is here', () => {
    expect(render([]).querySelector('[data-testid="presence"]')).toBeNull();
  });
});

describe('initials and peerRoles', () => {
  it('takes the first letters of the first and last words', () => {
    expect(initials('Grace Brewster Hopper')).toBe('GH');
    expect(initials('  ')).toBe('?');
  });

  it('names guests first, then reading', () => {
    expect(peerRoles({ guest: true, readOnly: true })).toEqual(['guest', 'viewing']);
    expect(peerRoles({ guest: false, readOnly: false })).toEqual([]);
  });
});
