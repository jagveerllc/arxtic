import { readStartLink } from './start-link';

describe('readStartLink', () => {
  it('reads a page, a feed and a repository, with or without https://', () => {
    expect(readStartLink(' www.acme.example/pricing/ ')).toEqual({
      templateKey: 'web-page',
      title: 'acme.example: pricing',
      inputs: {
        page: { connector: 'WebPage', config: { url: 'https://www.acme.example/pricing/' } },
      },
    });
    expect(readStartLink('https://acme.example')?.title).toBe('acme.example');
    expect(readStartLink('http://wiki:8080/plans')?.title).toBe('wiki: plans');
    expect(readStartLink('https://acme.example/blog/feed/')?.inputs).toEqual({
      page: { connector: 'Rss', config: { feedUrl: 'https://acme.example/blog/feed/' } },
    });
    const repository = { connector: 'GitHub', config: { owner: 'acme', repo: 'rocket' } };
    expect(readStartLink('https://github.com/acme/rocket.git')).toEqual({
      templateKey: 'repository-guide',
      title: 'rocket',
      inputs: { readme: repository, tree: repository, commits: repository },
    });
    expect(readStartLink('https://github.com/acme/rocket/issues')?.templateKey).toBe('web-page');
  });

  it("refuses what isn't an address on the web", () => {
    for (const text of [
      '',
      'pricing',
      'our pricing page',
      'ftp://acme.example',
      'mailto:a@b.example',
    ])
      expect(readStartLink(text)).toBeNull();
  });
});
