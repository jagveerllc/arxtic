import { testSource } from '@/features/projects/testing';
import { displayUrl, sourceTarget } from './source-display';

describe('sourceTarget', () => {
  it('shows a web page or feed URL without credentials', () => {
    expect(
      sourceTarget(
        testSource({
          connectionConfig: JSON.stringify({
            url: 'https://ada:s3cret@acme.example/pricing?plan=pro',
          }),
        })
      )
    ).toBe('https://acme.example/pricing?plan=pro');
    expect(
      sourceTarget(
        testSource({
          connectorType: 'Rss',
          connectionConfig: JSON.stringify({ feedUrl: 'https://u:p@acme.example/feed.xml' }),
        })
      )
    ).toBe('https://acme.example/feed.xml');
  });

  it("shows only an API endpoint's origin and path, where keys can't be", () => {
    const api = testSource({
      connectorType: 'Api',
      connectionConfig: JSON.stringify({
        url: 'https://key:pw@api.example/v2/data?api_key=SECRET#frag',
        method: 'GET',
      }),
    });

    expect(sourceTarget(api)).toBe('https://api.example/v2/data');
  });

  it('names repositories and files, and nothing for notes', () => {
    expect(
      sourceTarget(
        testSource({
          connectorType: 'GitHub',
          connectionConfig: JSON.stringify({ owner: 'octocat', repo: 'hello' }),
        })
      )
    ).toBe('octocat/hello');
    expect(
      sourceTarget(
        testSource({
          connectorType: 'StaticDoc',
          connectionConfig: JSON.stringify({ fileName: 'a.pdf' }),
        })
      )
    ).toBe('a.pdf');
    expect(
      sourceTarget(
        testSource({ connectorType: 'Manual', connectionConfig: 'https://u:p@x.example' })
      )
    ).toBeNull();
    expect(
      sourceTarget(testSource({ connectorType: 'Api', connectionConfig: 'not json' }))
    ).toBeNull();
  });
});

describe('displayUrl', () => {
  it("drops what looks like credentials even when the browser can't parse the URL", () => {
    expect(displayUrl('https://user:pw@exa mple.com/x?token=1')).toBe(
      'https://exa mple.com/x?token=1'
    );
    expect(displayUrl('https://user:pw@exa mple.com/x?token=1', { pathOnly: true })).toBe(
      'https://exa mple.com/x'
    );
    expect(displayUrl('https://exa mple.com/a@b')).toBe('https://exa mple.com/a@b');
  });

  it('handles empty values and schemes without an origin', () => {
    expect(displayUrl(null)).toBeNull();
    expect(displayUrl('')).toBeNull();
    expect(displayUrl('file:///etc/hosts?x=1', { pathOnly: true })).toBe('file:/etc/hosts');
  });
});
