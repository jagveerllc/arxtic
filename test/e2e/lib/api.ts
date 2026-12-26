// The Arxtic API as one person (CONTRACTS C12), for setting up and checking what the browser does.
import { randomBytes } from 'node:crypto';
import { accounts, type Role } from './accounts.ts';
import { APP } from './env.ts';

export type Result<T = unknown> = { status: number; json: T; text: string; headers: Headers };

export type Workspace = { id: string; slug: string; name: string; kind: 'Personal' | 'Team'; role: string; externalId: string };
export type Project = { id: string; name: string };
export type UserRef = { id: string; name: string };
export type DocumentDetail = {
  id: string;
  projectId: string;
  title: string;
  brief: string | null;
  access: 'View' | 'Comment' | 'Suggest' | 'Edit';
  restricted: boolean;
  deletedAt: string | null;
  lastEditedBy: UserRef | null;
  liveSectionCount: number;
  changesWaiting: number;
  staleSections: number;
  templateKey: string | null;
};
export type Version = { id: string; number: number; reason: string; name: string | null; suggestionId: string | null };
export type FileRef = { id: string; url: string; name: string; contentType: string; size: number };
type SearchHit = { documentId: string; projectId: string; title: string; snippetHtml: string; updatedAt: string };

/** One person's API client. A token is reused for a minute. */
export class Api {
  private accessToken = '';
  private fetchedAt = 0;

  readonly username: string;

  constructor(username: string) {
    this.username = username;
  }

  /** An access token of theirs, at most a minute old. */
  async token(): Promise<string> {
    if (Date.now() - this.fetchedAt > 60_000) {
      this.accessToken = (await accounts<{ access_token: string }>('POST', `/people/${this.username}/tokens`)).access_token;
      this.fetchedAt = Date.now();
    }
    return this.accessToken;
  }

  /** Any request under /api; never throws on an HTTP error. */
  async call<T = unknown>(method: string, path: string, body?: unknown | FormData): Promise<Result<T>> {
    const headers: Record<string, string> = { Authorization: `Bearer ${await this.token()}` };
    let payload: string | FormData | undefined;
    if (body instanceof FormData) payload = body;
    else if (body !== undefined) {
      headers['Content-Type'] = 'application/json';
      payload = JSON.stringify(body);
    }
    const res = await fetch(`${APP}/api${path}`, { method, headers, body: payload, redirect: 'manual' });
    const text = await res.text();
    let json: unknown = null;
    try {
      json = JSON.parse(text);
    } catch {
      /* not JSON */
    }
    return { status: res.status, json: json as T, text, headers: res.headers };
  }

  /** A request that must succeed (2xx); returns the JSON body. */
  async ok<T = unknown>(method: string, path: string, body?: unknown | FormData): Promise<T> {
    const r = await this.call<T>(method, path, body);
    if (r.status < 200 || r.status >= 300) throw new Error(`${this.username}: ${method} ${path} → ${r.status} ${r.text.slice(0, 500)}`);
    return r.json;
  }

  get = <T = unknown>(path: string) => this.ok<T>('GET', path);
  post = <T = unknown>(path: string, body?: unknown) => this.ok<T>('POST', path, body);
  put = <T = unknown>(path: string, body?: unknown) => this.ok<T>('PUT', path, body);

  /** What a search of the workspace finds; `filters` as `GET search` takes them. */
  search = async (slug: string, q: string, filters: Record<string, string> = {}) =>
    (await this.get<{ hits: SearchHit[] }>(`/workspaces/${slug}/search?${new URLSearchParams({ q, ...filters })}`)).hits;

  /** Makes the person, `<Username> E2e` with a Personal workspace, unless an earlier run did. */
  async provision(): Promise<void> {
    const name = `${this.username[0]!.toUpperCase()}${this.username.slice(1)} E2e`;
    await accounts('POST', '/people', { username: this.username, name, email: `${this.username}@example.com` });
    await this.sync();
  }

  workspaces = () => this.get<Workspace[]>('/workspaces');

  async personal(): Promise<Workspace> {
    return (await this.workspaces()).find((w) => w.kind === 'Personal')!;
  }

  /**
   * Signs in again, so the app reads the workspaces the person has now. In the next second: tokens are dated in whole
   * seconds, and one from before, such as an open page's, dated in the same second would count as no older.
   */
  async sync(): Promise<Workspace[]> {
    await new Promise((resolve) => setTimeout(resolve, 1000 - (Date.now() % 1000)));
    this.fetchedAt = 0;
    return this.workspaces();
  }

  /** A new Team this person owns. */
  async createTeam(name: string): Promise<Workspace> {
    const slug = `${name.toLowerCase().replace(/[^a-z0-9]+/g, '-').slice(0, 30)}-${randomBytes(4).toString('hex')}`;
    await accounts('POST', '/teams', { name, slug, owner: this.username });
    return this.workspace(slug);
  }

  /** One of this person's workspaces, with a new token. */
  async workspace(slug: string): Promise<Workspace> {
    const found = (await this.sync()).find((w) => w.slug === slug);
    if (!found) throw new Error(`${this.username} has no workspace ${slug}`);
    return found;
  }

  /** The named project in a workspace, created when it's missing (projects are limited per workspace). */
  async project(slug: string, name: string): Promise<Project> {
    const projects = await this.get<Project[]>(`/workspaces/${slug}/projects`);
    return projects.find((p) => p.name === name) ?? this.post<Project>(`/workspaces/${slug}/projects`, { name });
  }

  createDocument = (slug: string, projectId: string, title: string, markdown?: string) =>
    this.post<DocumentDetail>(`/workspaces/${slug}/documents`, {
      projectId,
      title,
      ...(markdown === undefined ? {} : { content: { markdown } }),
    });

  document = (slug: string, id: string) => this.get<DocumentDetail>(`/workspaces/${slug}/documents/${id}`);

  /** The document's Markdown as the collab service has it (the live state when loaded). */
  async markdown(slug: string, id: string): Promise<string> {
    const r = await this.call('GET', `/workspaces/${slug}/documents/${id}/export?format=md`);
    if (r.status !== 200) throw new Error(`export ${id}: ${r.status} ${r.text}`);
    return r.text;
  }

  versions = (slug: string, id: string) => this.get<Version[]>(`/workspaces/${slug}/documents/${id}/versions`);

  /** Adds someone to a Team of this person's, or changes their role there. */
  async setMember(slug: string, member: Api, role: Role): Promise<void> {
    const { externalId } = await this.workspace(slug);
    await accounts('PUT', `/workspaces/${externalId}/members/${member.username}`, { role });
    await member.sync();
  }

  /** Takes someone out of a Team. */
  async removeMember(slug: string, member: Api): Promise<void> {
    const { externalId } = await this.workspace(slug);
    await accounts('DELETE', `/workspaces/${externalId}/members/${member.username}`);
    await member.sync();
  }

  /** The person's own user ID: they are the only member of their Personal workspace. */
  async userId(): Promise<string> {
    const { members } = await this.get<{ members: { userId: string }[] }>(`/workspaces/${(await this.personal()).slug}`);
    return members[0]!.userId;
  }
}

/** A multipart form with one file. */
export function fileForm(file: { name: string; type: string; body: Buffer | string }, fields: Record<string, string> = {}): FormData {
  const form = new FormData();
  for (const [k, v] of Object.entries(fields)) form.append(k, v);
  form.append('file', new Blob([typeof file.body === 'string' ? file.body : new Uint8Array(file.body)], { type: file.type }), file.name);
  return form;
}
