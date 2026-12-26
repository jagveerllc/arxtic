import { bodyParts, fromBody, mentionLabel, toBody } from './comment-body';
import { mentionQuery } from './comment-composer';

const ADA = '0b5b0d6e-1f3c-4a8e-9d6a-2a1c3f4e5d6f';
const DOC = '1c6c1e7f-2a4d-4b9f-8e7b-3b2d4a5f6e70';

describe('bodyParts (C19.6)', () => {
  it('keeps plain text as text, nothing read as HTML', () => {
    expect(bodyParts('<b>hi</b> & <script>x</script>')).toEqual([
      { kind: 'text', text: '<b>hi</b> & <script>x</script>' },
    ]);
  });

  it('links http(s) URLs, leaving the punctuation after them as text', () => {
    expect(bodyParts('See https://example.com/a?b=1, then (http://x.test/y).')).toEqual([
      { kind: 'text', text: 'See ' },
      { kind: 'link', text: 'https://example.com/a?b=1', href: 'https://example.com/a?b=1' },
      { kind: 'text', text: ', then (' },
      { kind: 'link', text: 'http://x.test/y', href: 'http://x.test/y' },
      { kind: 'text', text: ').' },
    ]);
    expect(bodyParts('A wiki https://en.wikipedia.org/wiki/Foo_(bar) link')[1]).toEqual({
      kind: 'link',
      text: 'https://en.wikipedia.org/wiki/Foo_(bar)',
      href: 'https://en.wikipedia.org/wiki/Foo_(bar)',
    });
  });

  it('never links another scheme', () => {
    expect(bodyParts('javascript:alert(1) data:text/html,x ftp://x')).toEqual([
      { kind: 'text', text: 'javascript:alert(1) data:text/html,x ftp://x' },
    ]);
  });

  it('shows C2 mentions as their label, cut to 100 characters', () => {
    expect(
      bodyParts(`Ask @[Ada Lovelace](arxtic-user:${ADA}) about @[Pricing](arxtic-document:${DOC}).`)
    ).toEqual([
      { kind: 'text', text: 'Ask ' },
      { kind: 'mention', mention: 'user', id: ADA, label: 'Ada Lovelace' },
      { kind: 'text', text: ' about ' },
      { kind: 'mention', mention: 'document', id: DOC, label: 'Pricing' },
      { kind: 'text', text: '.' },
    ]);
    const long = 'x'.repeat(150);
    expect(bodyParts(`@[${long}](arxtic-user:${ADA})`)[0]).toMatchObject({
      label: 'x'.repeat(100),
    });
  });

  it('leaves a malformed mention as text', () => {
    expect(bodyParts('@[Ada](arxtic-user:not-a-uuid)')).toEqual([
      { kind: 'text', text: '@[Ada](arxtic-user:not-a-uuid)' },
    ]);
  });
});

describe('toBody and fromBody', () => {
  it('sends each picked @Name as a mention, the longer name first', () => {
    const picked = [
      { id: ADA, label: 'Ada' },
      { id: DOC, label: 'Ada Lovelace' },
    ];
    expect(toBody('Thanks @Ada Lovelace and @Ada, and @Adam.', picked)).toBe(
      `Thanks @[Ada Lovelace](arxtic-user:${DOC}) and @[Ada](arxtic-user:${ADA}), and @Adam.`
    );
    expect(toBody('No one here', [])).toBe('No one here');
  });

  it('reads a body back for editing, with its people picked', () => {
    const { text, picked } = fromBody(
      `Hi @[Ada](arxtic-user:${ADA}), see @[Plan](arxtic-document:${DOC}).`
    );
    expect(text).toBe(`Hi @Ada, see @[Plan](arxtic-document:${DOC}).`);
    expect(picked).toEqual([{ id: ADA, label: 'Ada' }]);
    expect(toBody(text, picked)).toBe(
      `Hi @[Ada](arxtic-user:${ADA}), see @[Plan](arxtic-document:${DOC}).`
    );
  });

  it('makes a name safe for the mention syntax', () => {
    expect(mentionLabel('Ada [admin]\nL')).toBe('Ada admin L');
    expect(mentionLabel('  ')).toBe('Someone');
  });
});

describe('mentionQuery', () => {
  it('finds an @ at the start or after a space, up to the caret', () => {
    expect(mentionQuery('@ad', 3)).toEqual({ start: 0, query: 'ad' });
    expect(mentionQuery('Hi @Ad', 6)).toEqual({ start: 3, query: 'Ad' });
    expect(mentionQuery('Hi @', 4)).toEqual({ start: 3, query: '' });
    expect(mentionQuery('mail a@b', 8)).toBeNull();
    expect(mentionQuery('Hi @Ada and more', 16)).toBeNull();
  });
});
