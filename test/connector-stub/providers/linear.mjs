// @ts-check
// The `linear` provider (CONTRACTS C39.2): Linear's GraphQL API and OAuth at /linear (Sources:Linear:ApiBaseUrl is
// http://connector-stub:8080/linear in the e2e stack).
//
//   POST /linear/graphql             GraphQL, dispatching on the operation's name (operationName, else the query's):
//                                    ArxticViewer (the account's organization) and ArxticIssues (issues(filter, first,
//                                    orderBy: updatedAt)). An API key comes bare (`Authorization: <key>`, the state's
//                                    `apiKey`), an OAuth token as Bearer. Anything else is Linear's error shape
//   GET  /linear/oauth/authorize     OAuth with PKCE, in the browser (client stub-linear-client)
//   POST /linear/oauth/token         authorization_code and refresh_token (client secret stub-linear-secret)
//   POST /linear/oauth/revoke        forgets the token
//   POST /_linear/issue {identifier?, title?, state?, assignee?, priority?, team?, project?, labels?, description?,
//                        deliver?: {url?, hookId?, secret, repeat?, ageSeconds?}}
//                                    creates an issue (no identifier, or an unknown one) or updates one, with a new
//                                    updatedAt; with `deliver`, posts Linear's webhook to url, else
//                                    ARXTIC_HOOK_BASE/api/hooks/s/<hookId>, signed with the test's secret as Linear
//                                    signs it (Linear-Signature: <hex>), with a Linear-Delivery ID and a
//                                    webhookTimestamp of now (real time, as the 60-second check needs) less
//                                    `ageSeconds`; `repeat` (1 to 3) sends the same delivery again
//
// Filters: the IssueFilter keys Arxtic builds (team.key, state.name, labels.some.name, project.name, assignee.isMe)
// with eq, eqIgnoreCase and in; any other key or comparator is a GRAPHQL_VALIDATION_FAILED error, so the stub and the
// connector can't drift apart. Answers are shaped like fixtures/linear/ (linear.test.mjs checks).
import { fixture } from '../lib/fixtures.mjs';
import { hmacSha256Hex } from '../lib/signing.mjs';

export const CLIENT_ID = 'stub-linear-client';
export const CLIENT_SECRET = 'stub-linear-secret';

/** @type {import('../lib/oauth.mjs').OAuthConfig} */
const oauthConfig = { clientId: CLIENT_ID, clientSecret: CLIENT_SECRET, pkce: true };

/** What an issue answers: the fields of the ArxticIssues query. */
const NODE_FIELDS = ['identifier', 'title', 'url', 'state', 'assignee', 'priority', 'createdAt', 'updatedAt', 'description'];

/**
 * Linear's GraphQL error, with its code in `extensions`.
 * @param {string} code
 * @param {string} message
 */
const graphQlError = (code, message) => ({
  errors: [{ message, extensions: { code, type: code.toLowerCase().replaceAll('_', ' '), userError: true, userPresentableMessage: message } }],
});

/** @param {import('../server.mjs').Context} ctx */
function authorized(ctx) {
  if (ctx.oauth.bearer(ctx)) return true;
  return ctx.auth?.scheme === '' && ctx.auth.credentials === ctx.state.apiKey;
}

/**
 * A predicate for a string comparator (`eq`, `eqIgnoreCase`, `in`), or an error.
 * @param {any} comparator
 * @param {string} path
 * @returns {((value: string | null | undefined) => boolean) | string}
 */
function compare(comparator, path) {
  if (!comparator || typeof comparator !== 'object') return `${path} must be a comparator.`;
  /** @type {((value: string | null | undefined) => boolean)[]} */
  const tests = [];
  for (const [op, operand] of Object.entries(comparator)) {
    if (op === 'eq' && typeof operand === 'string') tests.push((v) => v === operand);
    else if (op === 'eqIgnoreCase' && typeof operand === 'string') tests.push((v) => (v ?? '').toLowerCase() === operand.toLowerCase());
    else if (op === 'in' && Array.isArray(operand)) tests.push((v) => operand.includes(v));
    else return `${path}.${op} isn't a comparator the stub knows.`;
  }
  return (v) => tests.every((t) => t(v));
}

/**
 * A predicate for Arxtic's IssueFilter, or an error for anything else.
 * @param {any} filter
 * @param {string} me
 * @returns {((issue: any) => boolean) | string}
 */
function parseFilter(filter, me) {
  if (filter == null) return () => true;
  if (typeof filter !== 'object') return 'filter must be an IssueFilter.';
  /** @type {((issue: any) => boolean)[]} */
  const tests = [];
  for (const [key, value] of Object.entries(filter)) {
    /** @type {any} */
    const v = value;
    if (key === 'team' && v && Object.keys(v).join() === 'key') {
      const test = compare(v.key, 'team.key');
      if (typeof test === 'string') return test;
      tests.push((issue) => test(issue.team));
    } else if (key === 'state' && v && Object.keys(v).join() === 'name') {
      const test = compare(v.name, 'state.name');
      if (typeof test === 'string') return test;
      tests.push((issue) => test(issue.state?.name));
    } else if (key === 'labels' && v && Object.keys(v).join() === 'some' && v.some && Object.keys(v.some).join() === 'name') {
      const test = compare(v.some.name, 'labels.some.name');
      if (typeof test === 'string') return test;
      tests.push((issue) => (issue.labels ?? []).some((/** @type {string} */ l) => test(l)));
    } else if (key === 'project' && v && Object.keys(v).join() === 'name') {
      const test = compare(v.name, 'project.name');
      if (typeof test === 'string') return test;
      tests.push((issue) => test(issue.project));
    } else if (key === 'assignee' && v && Object.keys(v).join() === 'isMe' && v.isMe && typeof v.isMe.eq === 'boolean') {
      const mine = v.isMe.eq;
      tests.push((issue) => (issue.assignee?.name === me) === mine);
    } else return `IssueFilter.${key} isn't a filter the stub knows.`;
  }
  return (issue) => tests.every((t) => t(issue));
}

/**
 * An issue as the query answers it.
 * @param {any} issue
 */
function node(issue) {
  return Object.fromEntries(NODE_FIELDS.map((field) => [field, issue[field] ?? null]));
}

/** @type {import('../server.mjs').Provider} */
export default {
  name: 'linear',

  initialState: () => {
    const extra = /** @type {Record<string, { team: string, labels: string[], project: string | null }>} */ ({
      'ENG-12': { team: 'ENG', labels: ['customer'], project: 'Q4 launch' },
      'ENG-11': { team: 'ENG', labels: [], project: null },
      'ENG-10': { team: 'ENG', labels: [], project: 'Q4 launch' },
    });
    return {
      apiKey: 'lin_api_stub',
      me: 'Mia Krystof',
      viewer: fixture('linear', 'viewer.json').data.viewer,
      issues: fixture('linear', 'issues.json').data.issues.nodes.map((/** @type {any} */ issue) => ({ ...issue, ...extra[issue.identifier] })),
    };
  },

  async handle(ctx) {
    const route = `${ctx.method} ${ctx.path}`;
    if (route === 'GET /oauth/authorize') return ctx.oauth.authorize(ctx, oauthConfig);
    if (route === 'POST /oauth/token') return ctx.oauth.token(ctx, oauthConfig);
    if (route === 'POST /oauth/revoke') return ctx.oauth.revoke(ctx);
    if (route !== 'POST /graphql') return false;

    if (!authorized(ctx))
      return ctx.send(401, { ...graphQlError('AUTHENTICATION_ERROR', 'Authentication required, not authenticated'), data: null });
    /** @type {any} */
    let request;
    try {
      request = ctx.json() ?? {};
    } catch {
      return ctx.send(400, graphQlError('GRAPHQL_PARSE_FAILED', 'The body is not JSON.'));
    }
    const operation = typeof request.operationName === 'string' && request.operationName
      ? request.operationName
      : /^\s*query\s+(\w+)/.exec(String(request.query ?? ''))?.[1];

    if (operation === 'ArxticViewer') return ctx.send(200, { data: { viewer: ctx.state.viewer } });
    if (operation === 'ArxticIssues') {
      const variables = request.variables ?? {};
      const test = parseFilter(variables.filter, ctx.state.me);
      if (typeof test === 'string') return ctx.send(400, graphQlError('GRAPHQL_VALIDATION_FAILED', test));
      const first = Math.min(Math.max(Number(variables.first ?? 50) || 50, 1), 250);
      const nodes = (ctx.state.issues ?? [])
        .filter(test)
        .sort((/** @type {any} */ a, /** @type {any} */ b) => Date.parse(b.updatedAt) - Date.parse(a.updatedAt))
        .slice(0, first)
        .map(node);
      return ctx.send(200, { data: { issues: { nodes } } });
    }
    return ctx.send(400, graphQlError('GRAPHQL_VALIDATION_FAILED', `Unknown operation ${operation ?? '(none)'}.`));
  },

  async control(ctx) {
    if (`${ctx.method} ${ctx.path}` !== 'POST /issue') return false;
    const input = ctx.json() ?? {};
    const issues = /** @type {any[]} */ (ctx.state.issues ??= []);
    const existing = typeof input.identifier === 'string' ? issues.find((i) => i.identifier === input.identifier) : undefined;
    const now = ctx.clock.nextIso();

    /** @type {any} */
    let issue = existing;
    if (!issue) {
      const team = typeof input.team === 'string' ? input.team : 'ENG';
      const numbers = issues.filter((i) => i.team === team).map((i) => Number(String(i.identifier).split('-')[1]) || 0);
      const identifier = typeof input.identifier === 'string' ? input.identifier : `${team}-${Math.max(0, ...numbers) + 1}`;
      issue = {
        identifier, title: '', url: `https://linear.app/acme/issue/${identifier}`, state: { name: 'Todo' }, assignee: null, priority: 0,
        createdAt: now, updatedAt: now, description: null, team, labels: [], project: null,
      };
      issues.unshift(issue);
    }
    if (typeof input.title === 'string') issue.title = input.title;
    if (typeof input.state === 'string') issue.state = { name: input.state };
    if (input.assignee !== undefined) issue.assignee = input.assignee === null ? null : { name: String(input.assignee) };
    if (Number.isInteger(input.priority) && input.priority >= 0 && input.priority <= 4) issue.priority = input.priority;
    if (typeof input.project === 'string' || input.project === null) issue.project = input.project;
    if (Array.isArray(input.labels)) issue.labels = input.labels.map(String);
    if (input.description !== undefined) issue.description = input.description === null ? null : String(input.description);
    issue.updatedAt = now;

    const result = { issue: { identifier: issue.identifier, updatedAt: now } };
    const deliver = input.deliver;
    if (!deliver) return ctx.send(existing ? 200 : 201, result);
    if (typeof deliver.secret !== 'string' || (!deliver.url && !deliver.hookId))
      return ctx.send(400, { error: 'A delivery needs a secret, and a url or a hookId.' });

    const sentAt = Date.now() - 1000 * Math.max(Number(deliver.ageSeconds ?? 0) || 0, 0);
    const deliveryNumber = ctx.clock.nextId('linear-delivery-').slice('linear-delivery-'.length);
    const body = JSON.stringify({
      action: existing ? 'update' : 'create',
      actor: { id: ctx.state.viewer?.id ?? 'stub-user', type: 'user', name: ctx.state.me },
      createdAt: now,
      data: { identifier: issue.identifier, title: issue.title, priority: issue.priority, updatedAt: now },
      url: issue.url,
      type: 'Issue',
      organizationId: ctx.state.viewer?.organization?.id ?? 'stub-organization',
      webhookTimestamp: sentAt,
      webhookId: 'stub-webhook-1',
    });
    const headers = {
      'Content-Type': 'application/json; charset=utf-8',
      'User-Agent': 'Linear-Webhook',
      'Linear-Event': 'Issue',
      'Linear-Delivery': `00000000-0000-4000-8000-${deliveryNumber.padStart(12, '0')}`,
      'Linear-Timestamp': String(sentAt),
      'Linear-Signature': hmacSha256Hex(deliver.secret, body),
    };
    const repeat = Math.min(Math.max(Number(deliver.repeat ?? 1) || 1, 1), 3);
    const delivered = [];
    for (let i = 0; i < repeat; i++)
      delivered.push(await ctx.deliver({ url: deliver.url, path: `/api/hooks/s/${deliver.hookId}`, headers, body }));
    return ctx.send(existing ? 200 : 201, { ...result, delivered: delivered[0], deliveries: delivered });
  },
};
