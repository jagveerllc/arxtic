// Live sections (CONTRACTS C11, C12, C14) and the stub model's call log (C15), for the live-section
// scenarios.
import { expect } from '@playwright/test';
import { word } from '../../stub-model/server.mjs';
import type { Api, DocumentDetail } from './api.ts';
import { STUB_MODEL } from './env.ts';
import { psql } from './stack.ts';

export type SectionMode = 'KeepCurrent' | 'AddItems' | 'Watch';
export type SectionState =
  | 'UpToDate' | 'KeptAsWritten' | 'UpdateDue' | 'WaitingOnInput' | 'ChangesWaiting' | 'Stale' | 'CannotCheck' | 'NotFilled' | 'Running' | 'Failing';
export type LiveSection = {
  id: string;
  documentId: string;
  title: string;
  mode: SectionMode;
  changes: 'AskFirst' | 'ApplyAutomatically';
  rhythm: { kind: 'OnChange' | 'Daily' | 'Weekly'; time?: string; weekday?: string; timezone: string };
  status: 'Active' | 'Paused' | 'Detached';
  state: SectionState;
  stateReason: string | null;
  pendingSuggestionIds: string[];
  inputs: { kind: 'Source' | 'Section'; sourceId?: string; sectionId?: string; name: string; enabled: boolean }[];
};
export type Citation = { sourceId: string | null; sectionId: string | null; name: string; quote: string; verified: boolean };
export type SuggestionEdit = { block: string; op: string; verdict: 'Ok' | 'Flagged'; reasons: string[]; citations: Citation[]; status: string };
export type Suggestion = {
  id: string;
  documentId: string;
  sectionId: string | null;
  author: { kind: string; name: string };
  summary: string;
  status: 'Pending' | 'Accepted' | 'Rejected' | 'PartiallyAccepted' | 'Superseded' | 'Orphaned';
  edits: SuggestionEdit[];
  /** The document blocks holding the suggestion's changes; per-block accept and reject take these. */
  blocks: string[];
};
export type SectionRun = { id: string; sectionId: string; trigger: string; status: string; tokens: number; suggestionId: string | null; error: string | null };
export type StubCall = { seq: number; schema: string | null; section: string | null; n: number | null; prompt: string; content: string };

/** The stub model's calls (C15), optionally only one section's or one schema's, after `since`. */
export async function stubCalls(filter: { section?: string; schema?: string; since?: number } = {}): Promise<StubCall[]> {
  const query = new URLSearchParams();
  if (filter.section) query.set('section', filter.section);
  if (filter.schema) query.set('schema', filter.schema);
  if (filter.since) query.set('since', String(filter.since));
  return (await (await fetch(`${STUB_MODEL}/_calls?${query}`)).json()) as StubCall[];
}

export const lastStubSeq = async () => (await stubCalls()).at(-1)?.seq ?? 0;

export const sections = (api: Api, slug: string, documentId: string) => api.get<LiveSection[]>(`/workspaces/${slug}/documents/${documentId}/sections`);

export const section = (api: Api, slug: string, sectionId: string) => api.get<LiveSection>(`/workspaces/${slug}/sections/${sectionId}`);

export const suggestions = (api: Api, slug: string, documentId: string, status?: Suggestion['status']) =>
  api.get<Suggestion[]>(`/workspaces/${slug}/documents/${documentId}/suggestions${status ? `?status=${status}` : ''}`);

/** Waits for the section's pending suggestion (a run's result) and returns it. */
export async function pendingSuggestion(api: Api, slug: string, documentId: string, sectionId: string, timeout = 90_000): Promise<Suggestion> {
  let found: Suggestion | undefined;
  await expect
    .poll(
      async () => {
        // A run stores its suggestion before collab applies the patch, and records the blocks from collab's answer:
        // until then it is listed with no blocks.
        found = (await suggestions(api, slug, documentId, 'Pending')).find((s) => s.sectionId === sectionId && s.blocks.length > 0);
        return !!found;
      },
      { timeout, intervals: [500, 1000, 2000] }
    )
    .toBe(true);
  return found!;
}

/** Waits until the section is in `state`. */
export async function sectionState(api: Api, slug: string, sectionId: string, state: SectionState, timeout = 60_000): Promise<LiveSection> {
  let latest: LiveSection | undefined;
  await expect
    .poll(async () => (latest = await section(api, slug, sectionId)).state, { timeout, intervals: [500, 1000, 2000] })
    .toBe(state);
  return latest!;
}

/** The stub's replacement Markdown for a Keep current section's n-th call (C15). */
export const stubMarkdown = (n: number) => `Updated by the stub model, run ${word(n)}.`;

/** The stub's new item for an Add new items section's n-th call (C15). */
export const stubItem = (n: number) => `- Stub item ${word(n)}`;

/**
 * A stub edit as the backend sees it (C15): digit-free and citing s1's first line, so it verifies as Ok — a replace
 * of the first block in a Keep current section, an insert_after the last block in an Add new items one.
 */
export function expectStubEdit(edit: SuggestionEdit, quote: string, op: 'replace' | 'insert_after' = 'replace'): void {
  expect(edit).toMatchObject({ op, verdict: 'Ok', reasons: [] });
  expect(edit.citations).toEqual([expect.objectContaining({ quote, verified: true })]);
}

type JsonNode = { type: string; attrs?: Record<string, unknown>; content?: JsonNode[] };

/** The document's top-level block ids, in order, from its first version's content. */
export async function blockIds(api: Api, slug: string, doc: DocumentDetail): Promise<string[]> {
  const [version] = await api.versions(slug, doc.id);
  const content = await api.get<{ content: JsonNode }>(`/workspaces/${slug}/documents/${doc.id}/versions/${version!.id}`);
  return (content.content.content ?? []).map((b) => b.attrs?.['id'] as string);
}

/**
 * Adds Pending entries for an Add new items section, as a source check of a feed would (the live_section_items table).
 * Only RSS and GitHub sources have items, and the outbound guard never fetches from the test network, so the suite
 * writes them directly; everything after that (the prompt's entry list, the patch, the suggestion) is the real path.
 */
export function seedItems(sectionId: string, sourceId: string, titles: string[]): void {
  if (![sectionId, sourceId].every((id) => /^[0-9a-f-]{36}$/.test(id))) throw new Error('seedItems takes ids');
  const rows = titles
    .map((title, i) => {
      const safe = title.replace(/'/g, "''");
      return `('${sectionId}', 'e2e:${i}:${safe}', '${sourceId}', '${safe}', 'https://example.invalid/${i}', now() - interval '${titles.length - i} minutes', 'Pending', now())`;
    })
    .join(', ');
  psql(`insert into live_section_items (section_id, item_key, source_id, title, url, published_at, state, first_seen_at) values ${rows}`);
}

export type JobEvent = { event: string; data: { message: string | null; runId: string | null; suggestionId: string | null } };

/**
 * A job's progress events (C11, `GET /api/jobs/{id}/stream`), read until the stream closes at the job's end. A job
 * that already ended gives its last event alone.
 */
export async function jobEvents(api: Api, jobId: string): Promise<JobEvent[]> {
  const r = await api.call('GET', `/jobs/${jobId}/stream`);
  if (r.status !== 200) throw new Error(`stream ${jobId}: ${r.status} ${r.text}`);
  return r.text
    .split('\n\n')
    .map((chunk) => ({
      event: /^event: (.*)$/m.exec(chunk)?.[1] ?? '',
      data: /^data: (.*)$/m.exec(chunk)?.[1] ?? '',
    }))
    .filter((e) => e.event && e.event !== 'end')
    .map((e) => ({ event: e.event, data: JSON.parse(e.data) as JobEvent['data'] }));
}
