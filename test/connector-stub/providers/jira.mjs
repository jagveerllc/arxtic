// @ts-check
// The `jira` provider (CONTRACTS C39.1): a Jira site at /jira (the e2e site URL is http://connector-stub:8080/jira),
// with both Cloud's REST API 3 and Data Center's REST API 2.
//
//   GET  /jira/rest/api/3/myself        the account, for Basic email:token (the state's `email` and `token`)
//   POST /jira/rest/api/3/search/jql    the enhanced search: {jql, maxResults, fields} → {issues, isLast}
//   GET  /jira/rest/api/2/myself        the account, for Bearer <personal access token> (the state's `pat`)
//   POST /jira/rest/api/2/search        {jql, startAt, maxResults, fields} → {expand, startAt, maxResults, total, issues},
//                                       descriptions as wiki text rather than Atlassian Document Format
//   POST /_jira/issue {key?, project?, summary?, status?, assignee?, priority?, description?, labels?,
//                      deliver?: {url?, hookId?, secret, repeat?}}
//                                       creates an issue (no key, or an unknown one) or updates one, with a new
//                                       `updated` time; with `deliver`, posts Jira's webhook (jira:issue_created or
//                                       jira:issue_updated) to url, else ARXTIC_HOOK_BASE/api/hooks/s/<hookId>, signed
//                                       with the test's secret as Jira signs it (X-Hub-Signature: sha256=<hex>), with an
//                                       X-Atlassian-Webhook-Identifier; `repeat` (1 to 3) sends the same delivery again
//
// JQL: the stub understands `project`, `status`, `key` and `labels` with =, !=, in and not in, `assignee is EMPTY`
// and `assignee is not EMPTY`, joined by AND, and an ORDER BY on updated, created or key. Anything else is Jira's 400
// (errorMessages), as is a JQL field that doesn't exist. As in Jira, `fields` naming a field no issue has is ignored.
// Every answer is shaped like fixtures/jira/ (jira.test.mjs checks).
import { createHash } from 'node:crypto';
import { signedIn } from '../lib/atlassian.mjs';
import { fixture } from '../lib/fixtures.mjs';
import { hubSignature } from '../lib/signing.mjs';

/** The site's stand-in address in `self` links. */
const SELF = 'https://your-team.atlassian.net';

/** @param {number} ms */
const jiraTime = (ms) => new Date(ms).toISOString().replace('Z', '+0000');

/** @param {number} status @param {string} message */
const jiraError = (status, message) => ({ status, body: { errorMessages: [message], errors: {} } });

/**
 * A JQL value: a quoted string, or a bare word.
 * @param {string} text
 */
function unquote(text) {
  const t = text.trim();
  return (t.startsWith('"') && t.endsWith('"')) || (t.startsWith("'") && t.endsWith("'")) ? t.slice(1, -1) : t;
}

/**
 * A predicate for one JQL clause, or an error.
 * @param {string} clause
 * @returns {{ test: (issue: any) => boolean } | { error: string }}
 */
function parseClause(clause) {
  const empty = /^assignee\s+is\s+(not\s+)?empty$/i.exec(clause);
  if (empty) return { test: (issue) => (issue.fields.assignee == null) !== Boolean(empty[1]) };
  const match = /^(\w+)\s*(=|!=|not\s+in|in)\s*(.+)$/i.exec(clause);
  if (!match) return { error: `Error in the JQL Query: the stub doesn't understand '${clause}'.` };
  const field = /** @type {string} */ (match[1]).toLowerCase();
  const op = /** @type {string} */ (match[2]).toLowerCase().replace(/\s+/, ' ');
  const raw = /** @type {string} */ (match[3]).trim();
  /** @type {string[]} */
  let values;
  if (op === 'in' || op === 'not in') {
    if (!raw.startsWith('(') || !raw.endsWith(')')) return { error: `Error in the JQL Query: expected a list after '${op}'.` };
    values = raw.slice(1, -1).split(',').map(unquote);
  } else values = [unquote(raw)];
  const lowered = values.map((v) => v.toLowerCase());
  /** @type {(issue: any) => string[]} */
  let read;
  if (field === 'project') read = (issue) => [String(issue.key).split('-')[0] ?? ''];
  else if (field === 'status') read = (issue) => [issue.fields.status?.name ?? ''];
  else if (field === 'key') read = (issue) => [issue.key];
  else if (field === 'labels') read = (issue) => issue.fields.labels ?? [];
  else return { error: `Field '${field}' does not exist or you do not have permission to view it.` };
  const has = (/** @type {any} */ issue) => read(issue).some((v) => lowered.includes(String(v).toLowerCase()));
  return { test: op === '=' || op === 'in' ? has : (issue) => !has(issue) };
}

/**
 * The issues `jql` selects, in its order, or Jira's 400.
 * @param {any[]} issues
 * @param {string} jql
 */
function search(issues, jql) {
  const [where = '', orderBy] = jql.split(/\s+order\s+by\s+/i);
  /** @type {((issue: any) => boolean)[]} */
  const tests = [];
  for (const clause of where.trim() ? where.trim().split(/\s+and\s+/i) : []) {
    const parsed = parseClause(clause.trim());
    if ('error' in parsed) return jiraError(400, parsed.error);
    tests.push(parsed.test);
  }
  const selected = issues.filter((issue) => tests.every((test) => test(issue)));
  if (orderBy) {
    const order = /^(updated|created|key)(\s+(asc|desc))?$/i.exec(orderBy.trim());
    if (!order) return jiraError(400, `Error in the JQL Query: the stub can't order by '${orderBy.trim()}'.`);
    const field = /** @type {string} */ (order[1]).toLowerCase();
    const sign = (order[3] ?? 'asc').toLowerCase() === 'desc' ? -1 : 1;
    const value = (/** @type {any} */ issue) =>
      field === 'key' ? Number(String(issue.key).split('-')[1]) : Date.parse(String(issue.fields[field]).replace('+0000', 'Z'));
    selected.sort((a, b) => sign * (value(a) - value(b)));
  }
  return { status: 200, issues: selected };
}

/**
 * Atlassian Document Format as Data Center's wiki text, for API 2.
 * @param {any} node
 * @returns {string}
 */
function wiki(node) {
  if (!node || typeof node !== 'object') return '';
  const inline = (/** @type {any} */ n) => (n.content ?? []).map((/** @type {any} */ c) => (c.type === 'text' ? c.text : c.type === 'mention' ? `[~${c.attrs?.text ?? ''}]` : inline(c))).join('');
  /** @type {string[]} */
  const blocks = [];
  for (const block of node.content ?? []) {
    if (block.type === 'heading') blocks.push(`h${block.attrs?.level ?? 1}. ${inline(block)}`);
    else if (block.type === 'bulletList') blocks.push((block.content ?? []).map((/** @type {any} */ item) => `* ${inline(item)}`).join('\n'));
    else blocks.push(inline(block));
  }
  return blocks.join('\n\n');
}

/**
 * Plain text as Atlassian Document Format: one paragraph per blank-line-separated block.
 * @param {string} text
 */
function adf(text) {
  return {
    type: 'doc',
    version: 1,
    content: text.split(/\n\s*\n/).filter(Boolean).map((p) => ({ type: 'paragraph', content: [{ type: 'text', text: p }] })),
  };
}

/**
 * An issue as the search answers it: only the fields asked for (every field when none are named).
 * @param {any} issue
 * @param {unknown} fields
 * @param {'2' | '3'} version
 */
function present(issue, fields, version) {
  const wanted = Array.isArray(fields) && fields.length > 0 ? fields.map(String) : Object.keys(issue.fields);
  /** @type {Record<string, unknown>} */
  const out = {};
  for (const name of wanted) if (name in issue.fields) out[name] = issue.fields[name];
  const base = version === '3' ? SELF : 'https://jira.example.org';
  if (version === '2') {
    if ('description' in out) out.description = issue.fields.description ? wiki(issue.fields.description) : null;
    if (out.assignee) out.assignee = dataCenterUser(/** @type {any} */ (out.assignee), base);
  }
  return {
    expand: version === '3'
      ? 'renderedFields,names,schema,operations,editmeta,changelog,versionedRepresentations'
      : 'operations,versionedRepresentations,editmeta,changelog,renderedFields',
    id: issue.id,
    self: `${base}/rest/api/${version}/issue/${issue.id}`,
    key: issue.key,
    fields: out,
  };
}

/**
 * A Cloud user as Data Center describes one.
 * @param {any} user
 * @param {string} base
 */
function dataCenterUser(user, base) {
  const name = String(user.displayName ?? 'user').split(' ')[0]?.toLowerCase() ?? 'user';
  const key = `JIRAUSER${parseInt(createHash('sha256').update(String(user.accountId ?? name)).digest('hex').slice(0, 6), 16) % 100000}`;
  return {
    self: `${base}/rest/api/2/user?username=${name}`,
    name,
    key,
    emailAddress: `${name}@example.org`,
    avatarUrls: Object.fromEntries(['48x48', '24x24', '16x16', '32x32'].map((s) => [s, `${base}/secure/useravatar?size=${s}&ownerId=${key}`])),
    displayName: user.displayName,
    active: true,
    timeZone: user.timeZone ?? 'UTC',
  };
}

/**
 * A Cloud user for a display name.
 * @param {string} displayName
 */
function cloudUser(displayName) {
  const accountId = createHash('sha256').update(displayName).digest('hex').slice(0, 24);
  return {
    self: `${SELF}/rest/api/3/user?accountId=${accountId}`,
    accountId,
    avatarUrls: Object.fromEntries(['48x48', '24x24', '16x16', '32x32'].map((s) => [s, `https://avatar-management.example.org/${accountId}/${s.split('x')[0]}`])),
    displayName,
    active: true,
    timeZone: 'UTC',
    accountType: 'atlassian',
  };
}

/** @type {import('../server.mjs').Provider} */
export default {
  name: 'jira',

  initialState: () => ({
    email: 'stub@example.org',
    token: 'stub-jira-token',
    pat: 'stub-jira-pat',
    myself: { '3': fixture('jira', 'myself-cloud.json'), '2': fixture('jira', 'myself-datacenter.json') },
    issues: fixture('jira', 'search-jql.json').issues,
  }),

  async handle(ctx) {
    const api = /^\/rest\/api\/(2|3)(\/.*)$/.exec(ctx.path);
    if (!api) return false;
    const version = /** @type {'2' | '3'} */ (api[1]);
    const route = `${ctx.method} ${api[2]}`;
    if (!signedIn(ctx, version === '3'))
      return ctx.send(401, { errorMessages: ['You are not authenticated. Authentication required to perform this operation.'], errors: {} });

    if (route === 'GET /myself') return ctx.send(200, ctx.state.myself?.[version] ?? {});
    if ((version === '3' && route === 'POST /search/jql') || (version === '2' && route === 'POST /search')) {
      /** @type {any} */
      let request;
      try {
        request = ctx.json() ?? {};
      } catch {
        return ctx.send(400, { errorMessages: ['The request body is not JSON.'], errors: {} });
      }
      if (typeof request.jql !== 'string') return ctx.send(400, { errorMessages: ['jql is required.'], errors: {} });
      const found = search(ctx.state.issues ?? [], request.jql);
      if (found.status !== 200) return ctx.send(found.status, 'body' in found ? found.body : {});
      const maxResults = Math.min(Math.max(Number(request.maxResults ?? 50) || 50, 1), 5000);
      const startAt = version === '2' ? Math.max(Number(request.startAt ?? 0) || 0, 0) : 0;
      const all = /** @type {any[]} */ ('issues' in found ? found.issues : []);
      const page = all.slice(startAt, startAt + maxResults).map((issue) => present(issue, request.fields, version));
      if (version === '3') return ctx.send(200, { issues: page, isLast: startAt + maxResults >= all.length });
      return ctx.send(200, { expand: 'schema,names', startAt, maxResults, total: all.length, issues: page });
    }
    return false;
  },

  async control(ctx) {
    if (`${ctx.method} ${ctx.path}` !== 'POST /issue') return false;
    const input = ctx.json() ?? {};
    const issues = /** @type {any[]} */ (ctx.state.issues ??= []);
    const existing = typeof input.key === 'string' ? issues.find((i) => i.key === input.key) : undefined;
    const now = jiraTime(ctx.clock.nextMs());

    /** @type {any} */
    let issue = existing;
    if (!issue) {
      const project = typeof input.project === 'string' ? input.project : String(input.key ?? 'ENG-0').split('-')[0];
      const numbers = issues.filter((i) => String(i.key).startsWith(`${project}-`)).map((i) => Number(String(i.key).split('-')[1]) || 0);
      const key = typeof input.key === 'string' ? input.key : `${project}-${Math.max(0, ...numbers) + 1}`;
      const id = String(20000 + Number(ctx.clock.nextId('jira-issue-').slice('jira-issue-'.length)));
      issue = {
        expand: 'renderedFields,names,schema,operations,editmeta,changelog,versionedRepresentations',
        id,
        self: `${SELF}/rest/api/3/issue/${id}`,
        key,
        fields: {
          summary: '',
          status: issues.map((i) => i.fields.status).find((st) => st?.name === 'To Do') ?? issues[0]?.fields.status ?? null,
          assignee: null,
          priority: issues.map((i) => i.fields.priority).find((p) => p?.name === 'Medium') ?? issues[0]?.fields.priority ?? null,
          updated: now, created: now, description: null, labels: [],
        },
      };
      issues.unshift(issue);
    }
    const f = issue.fields;
    if (typeof input.summary === 'string') f.summary = input.summary;
    if (typeof input.status === 'string') {
      const known = issues.map((i) => i.fields.status).find((s) => s?.name === input.status);
      f.status = known ?? { ...(f.status ?? {}), name: input.status, id: ctx.clock.nextId('status-') };
    }
    if (input.assignee !== undefined) f.assignee = input.assignee === null ? null : cloudUser(String(input.assignee));
    if (typeof input.priority === 'string') {
      const known = issues.map((i) => i.fields.priority).find((p) => p?.name === input.priority);
      f.priority = known ?? { ...(f.priority ?? {}), name: input.priority, id: ctx.clock.nextId('priority-') };
    }
    if (input.description !== undefined) f.description = input.description === null ? null : adf(String(input.description));
    if (Array.isArray(input.labels)) f.labels = input.labels.map(String);
    f.updated = now;
    // The most recently updated first, as a search ordered by updated shows them.
    issues.splice(issues.indexOf(issue), 1);
    issues.unshift(issue);

    const result = { issue: { key: issue.key, id: issue.id, updated: now } };
    const deliver = input.deliver;
    if (!deliver) return ctx.send(existing ? 200 : 201, result);
    if (typeof deliver.secret !== 'string' || (!deliver.url && !deliver.hookId))
      return ctx.send(400, { error: 'A delivery needs a secret, and a url or a hookId.' });
    const body = JSON.stringify({
      timestamp: Date.parse(now.replace('+0000', 'Z')),
      webhookEvent: existing ? 'jira:issue_updated' : 'jira:issue_created',
      issue_event_type_name: existing ? 'issue_generic' : 'issue_created',
      user: { self: `${SELF}/rest/api/2/user?accountId=stub`, accountId: 'stub', displayName: 'Stub', active: true, accountType: 'atlassian' },
      issue: { id: issue.id, self: `${SELF}/rest/api/2/${issue.id}`, key: issue.key, fields: { summary: f.summary, status: f.status } },
    });
    const headers = {
      'Content-Type': 'application/json',
      'X-Hub-Signature': hubSignature(deliver.secret, body),
      'X-Atlassian-Webhook-Identifier': ctx.clock.nextId('jira-delivery-'),
    };
    const repeat = Math.min(Math.max(Number(deliver.repeat ?? 1) || 1, 1), 3);
    const delivered = [];
    for (let i = 0; i < repeat; i++)
      delivered.push(await ctx.deliver({ url: deliver.url, path: `/api/hooks/s/${deliver.hookId}`, headers, body }));
    return ctx.send(existing ? 200 : 201, { ...result, delivered: delivered[0], deliveries: delivered });
  },
};
