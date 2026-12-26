import type { TemplateSlotInput } from '@/api/sections';

/** What a pasted link becomes: a template with its sources filled in, and the document's title. */
export interface StartLink {
  templateKey: string;
  title: string;
  /** None for a sample, which brings its own. */
  inputs?: Record<string, TemplateSlotInput>;
}

const FEED = /(\.(rss|atom|xml)|\/(feed|rss|atom))$/i;

/**
 * Reads a link someone pasted, with or without `https://`: a GitHub repository gets the repository guide, and a feed
 * or any other page the web page brief. Null when it isn't an address on the web (a word without `https://` isn't).
 */
export function readStartLink(text: string): StartLink | null {
  const typed = text.trim();
  const full = /^[a-z][a-z\d+.-]*:\/\//i.test(typed);
  let url: URL;
  try {
    url = new URL(full ? typed : `https://${typed}`);
  } catch {
    return null;
  }
  // A name before the host is an email address, or a password that would be kept in the source's settings.
  if (!/^https?:$/.test(url.protocol) || url.username) return null;
  if (!full && !url.hostname.includes('.')) return null;

  const host = url.hostname.replace(/^www\./, '');
  const path = url.pathname.split('/').filter((part) => part);
  if (host === 'github.com' && path.length === 2) {
    const [owner, repo] = [path[0], path[1].replace(/\.git$/, '')];
    const repository: TemplateSlotInput = { connector: 'GitHub', config: { owner, repo } };
    return {
      templateKey: 'repository-guide',
      title: repo,
      inputs: { readme: repository, tree: repository, commits: repository },
    };
  }

  const page: TemplateSlotInput = FEED.test(url.pathname.replace(/\/$/, ''))
    ? { connector: 'Rss', config: { feedUrl: url.href } }
    : { connector: 'WebPage', config: { url: url.href } };
  return { templateKey: 'web-page', title: [host, ...path.slice(-1)].join(': '), inputs: { page } };
}
