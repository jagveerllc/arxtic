// Google Drive and Docs (CONTRACTS C36, C33.5, C41) through the connector stub: compose.e2e.yaml points
// Sources:Google (the API, Sheets, OAuth and the browser's sign-in) at it, and it sets App__SigningSecret,
// which credentials are encrypted with. The backend's tests in Arxtic.Tests/Connectors/Google/ and the stub's own cover
// the same behaviour.
//
// Users: gail (Owner of a new team), hugh (a Member there), iris (a Viewer there).
//
// Timing: a check asked for within Sources:Hooks:MinSecondsBetweenChecks (10 s in the e2e stack) of the source's last
// one waits until then (C32 rule 5), so the polls after a second check allow 90 s.
//
//   1. Choose: authorize, the stub's sign-in and picker (PKCE, offline access, consent, drive.file), and the callback
//      stores "Google (Ada Stub)" with the two files. No answer holds a token.
//   2. A Doc's first fill: a Drive source is read as Markdown (Drive's text/markdown export); a Keep current section
//      reading it gets a first-fill suggestion citing the Doc, and the model saw the Doc's text.
//   3. An edit that becomes a suggestion: an unchanged Doc's check reads only the metadata (same version); an edit in
//      Google (/_google/edit) bumps the version, a check (Check now) reads the new text, and the section suggests from it.
//   4. A Sheet with a tab and an A1 range is read as a table, that range only.
//   5. Import from Google Docs: the Doc exported as a Word file becomes a document titled after it; a Viewer, a project
//      it wasn't chosen for and a Sheet are refused.
import { expect, test } from '@playwright/test';
import { Api } from '../../lib/api.ts';
import { pickInDrive } from '../../lib/connectors.ts';
import { CONNECTOR_STUB, RUN } from '../../lib/env.ts';
import { blockIds, lastStubSeq, pendingSuggestion, sectionState, stubCalls, type LiveSection } from '../../lib/live.ts';
import { psql } from '../../lib/stack.ts';

test.describe.configure({ mode: 'serial' });


const DOC = '1docTravel0123456789';
const SHEET = '1sheetPlans0123456789';
const DOC_MIME = 'application/vnd.google-apps.document';
const SHEET_MIME = 'application/vnd.google-apps.spreadsheet';

type Credential = { provider: string; kind: string; label: string; status: string; connectedBy: { name: string } | null };
type Call = { seq: number; provider: string; method: string; path: string; query: Record<string, string>; status: number };

const gail = new Api('gail');
const hugh = new Api('hugh');
const iris = new Api('iris');
let team = '';
let projectId = '';
let docSourceId = '';
let documentId = '';
let section: LiveSection;

const stub = (path: string, body?: unknown, method = body === undefined ? 'GET' : 'POST') =>
  fetch(`${CONNECTOR_STUB}${path}`, {
    method,
    headers: { 'Content-Type': 'application/json' },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
const calls = async (since = 0) => (await (await stub(`/_calls?provider=google&since=${since}`)).json()) as Call[];
const lastCall = async () => (await calls()).at(-1)?.seq ?? 0;
/** A source's latest good snapshot, as the worker stored it. */
const snapshot = (sourceId: string) =>
  psql(`select coalesce(etag, '') || E'\\n' || text from source_snapshots where source_id = '${sourceId}' and status = 'Succeeded' order by fetched_at desc limit 1`);
const check = (sourceId: string) => hugh.post(`/workspaces/${team}/projects/${projectId}/sources/${sourceId}/check`);

test.beforeAll(async () => {
  await gail.provision();
  await hugh.provision();
  await iris.provision();
  team = (await gail.createTeam(`Drive ${RUN}`)).slug;
  await gail.setMember(team, hugh, 'member');
  await gail.setMember(team, iris, 'viewer');
  projectId = (await gail.project(team, 'Drive E2E')).id;
  await stub('/_reset', { provider: 'google' });
  // C36.6's state: a Doc and a Sheet with two sheets.
  const state = await stub(
    '/_state/google',
    {
      files: [
        {
          id: DOC, name: 'Travel policy', mimeType: DOC_MIME, version: '1',
          content: '# Travel policy\n\nBook flights at least two weeks ahead.\n\nHotels: up to the city rate.',
        },
        {
          id: SHEET, name: 'Plans', mimeType: SHEET_MIME, version: '1',
          sheets: [
            { title: 'Prices', sheetId: 0, rows: [['Plan', 'Price'], ['Starter', '$10'], ['Pro', '$20']] },
            { title: 'Plans, 2027', sheetId: 7, rows: [['Plan', 'Price', 'Notes'], ['Starter', '$12', 'monthly'], ['Pro', '$24', 'yearly, or "monthly"'], ['Team', '$40', '']] },
          ],
        },
      ],
    },
    'PUT',
  );
  expect(state.status).toBe(200);
});

test('1. choosing files in Google Drive stores the account, with only those files', async () => {
  const { picker, landed } = await pickInDrive(hugh, projectId, [DOC, SHEET]);
  expect(`${picker.origin}${picker.pathname}`).toBe(`${CONNECTOR_STUB}/google/accounts/o/oauth2/v2/auth`);
  expect(Object.fromEntries(['access_type', 'prompt', 'code_challenge_method', 'scope', 'trigger_onepick'].map((k) => [k, picker.searchParams.get(k)]))).toEqual({
    access_type: 'offline',
    prompt: 'consent',
    code_challenge_method: 'S256',
    scope: 'https://www.googleapis.com/auth/drive.file',
    trigger_onepick: 'true',
  });
  expect(Object.fromEntries(landed.searchParams)).toEqual({ connector: 'google', result: 'connected' });

  const [google] = await iris.get<Credential[]>(`/workspaces/${team}/projects/${projectId}/credentials`);
  expect(google).toMatchObject({ provider: 'google', kind: 'OAuth', label: 'Google (Ada Stub)', status: 'Active', connectedBy: { name: expect.stringMatching(/^Hugh\b/) } });
  // The stub's token calls: one code exchange, then the account, and never a token in the call log.
  const log = JSON.stringify(await calls());
  expect(log).toContain('/google/oauth/token');
  expect(log).toContain('/google/api/drive/v3/about');
  expect(log).not.toMatch(/stub-google-(access|refresh)-/);
});

test('2. a Doc fills a Keep current section: read as Markdown, cited, and the model saw it', async () => {
  const before = await lastCall();
  docSourceId = (
    await hugh.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
      connectorType: 'GoogleDrive',
      name: 'Travel policy',
      connectionConfig: JSON.stringify({ file: DOC, name: 'Travel policy' }),
      checkInterval: 'Manual',
    })
  ).id;
  await check(docSourceId);
  await expect.poll(() => snapshot(docSourceId), { timeout: 90_000 }).toContain('Book flights at least two weeks ahead.');
  expect(snapshot(docSourceId).split('\n')[0]).toBe('drive:1');
  const read = (await calls(before)).map((c) => `${c.method} ${c.path}`);
  expect(read).toContain(`GET /google/api/drive/v3/files/${DOC}`);
  expect(read).toContain(`GET /google/api/drive/v3/files/${DOC}/export`);

  const doc = await hugh.createDocument(team, projectId, `Travel ${RUN}`, '# Travel\n\nNothing here yet.');
  documentId = doc.id;
  const ids = await blockIds(hugh, team, doc);
  const since = await lastStubSeq();
  section = await hugh.post<LiveSection>(`/workspaces/${team}/documents/${doc.id}/sections`, {
    title: 'Travel rules',
    instruction: 'Summarize the travel policy.',
    mode: 'KeepCurrent',
    inputs: [{ kind: 'Source', sourceId: docSourceId }],
    placement: { wrapBlocks: [ids[1]] },
  });
  const first = await pendingSuggestion(hugh, team, doc.id, section.id);
  expect(first.edits[0]?.citations).toEqual([expect.objectContaining({ name: 'Travel policy', verified: true })]);
  const [call] = await stubCalls({ section: section.id, since });
  expect(call?.prompt).toContain('Book flights at least two weeks ahead.');
  await hugh.post(`/workspaces/${team}/suggestions/${first.id}/accept`, {});
  await sectionState(hugh, team, section.id, 'UpToDate');
});

test('3. an unchanged Doc reads only its metadata; an edit in Google becomes a suggestion', async () => {
  let before = await lastCall();
  await check(docSourceId);
  await expect.poll(async () => (await calls(before)).filter((c) => c.path === `/google/api/drive/v3/files/${DOC}`).length, { timeout: 90_000 }).toBe(1);
  expect((await calls(before)).map((c) => c.path), 'the same version: no export').not.toContain(`/google/api/drive/v3/files/${DOC}/export`);

  const edited = await (
    await stub('/_google/edit', { id: DOC, content: '# Travel policy\n\nBook flights at least three weeks ahead.\n\nHotels: up to the city rate.' })
  ).json();
  expect(edited.version).toBe('2');
  before = await lastCall();
  const since = await lastStubSeq();
  await check(docSourceId);

  await expect.poll(() => snapshot(docSourceId), { timeout: 90_000 }).toContain('three weeks ahead');
  expect(snapshot(docSourceId).split('\n')[0]).toBe('drive:2');
  expect((await calls(before)).map((c) => c.path)).toContain(`/google/api/drive/v3/files/${DOC}/export`);
  const next = await pendingSuggestion(hugh, team, documentId, section.id);
  expect(next.edits[0]?.citations).toEqual([expect.objectContaining({ name: 'Travel policy', verified: true })]);
  const [call] = await stubCalls({ section: section.id, since });
  expect(call?.prompt).toContain('three weeks ahead');
});

test('4. a Sheet range is read as a table, that range only', async () => {
  const before = await lastCall();
  const sheetSource = await hugh.post<{ id: string }>(`/workspaces/${team}/projects/${projectId}/sources`, {
    connectorType: 'GoogleDrive',
    name: 'Plans 2027',
    connectionConfig: JSON.stringify({ file: SHEET, name: 'Plans', sheet: 'Plans, 2027', range: 'A1:C3' }),
    checkInterval: 'Manual',
  });
  await check(sheetSource.id);

  await expect.poll(() => snapshot(sheetSource.id), { timeout: 90_000 }).toContain('| Plan | Price | Notes |');
  expect(snapshot(sheetSource.id)).toBe('drive:1\n| Plan | Price | Notes |\n| --- | --- | --- |\n| Starter | $12 | monthly |\n| Pro | $24 | yearly, or "monthly" |');
  const values = (await calls(before)).filter((c) => c.path.startsWith(`/google/api/sheets/v4/spreadsheets/${SHEET}/values/`));
  expect(values).toHaveLength(1);
  expect(decodeURIComponent(values[0]!.path)).toBe(`/google/api/sheets/v4/spreadsheets/${SHEET}/values/'Plans, 2027'!A1:C3`);
});

test('5. importing a Google Doc creates a document titled after it; a Viewer and a file nobody chose are refused', async () => {
  const before = await lastCall();
  const imported = await hugh.call<{ id: string; title: string; warnings: string[] }>('POST', `/workspaces/${team}/documents/import-google`, {
    projectId,
    file: DOC,
  });
  expect(imported.status).toBe(201);
  expect(imported.json.title).toBe('Travel policy');
  expect(await hugh.markdown(team, imported.json.id)).toContain('three weeks ahead');
  expect((await calls(before)).some((c) => c.path === `/google/api/drive/v3/files/${DOC}/export`)).toBe(true);

  expect((await iris.call('POST', `/workspaces/${team}/documents/import-google`, { projectId, file: DOC })).status).toBe(403);
  // Chosen for this project only.
  const other = (await gail.project(team, 'Other E2E')).id;
  const missing = await hugh.call<{ type: string }>('POST', `/workspaces/${team}/documents/import-google`, { projectId: other, file: DOC });
  expect(missing.status).toBe(422);
  expect(missing.json.type).toBe('google-file-unavailable');
  const sheet = await hugh.call<{ type: string }>('POST', `/workspaces/${team}/documents/import-google`, { projectId, file: SHEET });
  expect(sheet.status).toBe(415);
});
