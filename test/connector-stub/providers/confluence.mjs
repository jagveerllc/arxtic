// @ts-check
// The `confluence` provider (CONTRACTS C39.3): a Confluence site at /confluence (the e2e site URL is
// http://connector-stub:8080/confluence), with Cloud's REST API under /wiki/rest/api and Data Center's under /rest/api.
//
//   GET  …/user/current         the account, for Basic email:token (Cloud) or Bearer <personal access token> (Data Center)
//   GET  …/content/search       ?cql=&limit=: `id=<n>`, or `ancestor=<n> and type=page order by created desc`
//   POST /_confluence/page {id?, title?, html?, below?}
//                               changes a page, or creates one (below another page)
//
// Every answer is shaped like fixtures/confluence/ (confluence.test.mjs checks).
import { signedIn } from '../lib/atlassian.mjs';
import { fixture } from '../lib/fixtures.mjs';

/** @type {import('../server.mjs').Provider} */
export default {
  name: 'confluence',

  initialState: () => {
    const pages = fixture('confluence', 'search.json').results;
    return {
      email: 'stub@example.org',
      token: 'stub-confluence-token',
      pat: 'stub-confluence-pat',
      pages,
      /** Each page's parent. */
      parents: Object.fromEntries(pages.slice(1).map((/** @type {any} */ page) => [page.id, pages[0].id])),
    };
  },

  async handle(ctx) {
    const api = /^(\/wiki)?\/rest\/api(\/.*)$/.exec(ctx.path);
    if (!api || ctx.method !== 'GET') return false;
    if (!signedIn(ctx, Boolean(api[1]))) return ctx.send(401, { statusCode: 401, message: 'Unauthorized' });
    if (api[2] === '/user/current') return ctx.send(200, fixture('confluence', 'user-current.json'));
    if (api[2] !== '/content/search') return false;

    const { pages, parents } = ctx.state;
    const [, field, id] = /^(id|ancestor)=(\d+)(?: and type=page order by created desc)?$/.exec(ctx.query.get('cql') ?? '') ?? [];
    if (!field) return ctx.send(400, { statusCode: 400, message: `Could not parse cql : ${ctx.query.get('cql')}` });
    const under = (/** @type {string | undefined} */ page) => {
      for (let parent = parents[page ?? '']; parent; parent = parents[parent]) if (parent === id) return true;
      return false;
    };
    const found = pages
      .filter((/** @type {any} */ page) => (field === 'id' ? page.id === id : under(page.id)))
      .sort((/** @type {any} */ a, /** @type {any} */ b) => Date.parse(b.history.createdDate) - Date.parse(a.history.createdDate));
    const limit = Math.min(Number(ctx.query.get('limit') ?? 25) || 25, 50);
    const answer = fixture('confluence', 'search.json');
    const next = found.length > limit ? { next: `/rest/api/content/search?limit=${limit}&start=${limit}` } : {};
    return ctx.send(200, { ...answer, results: found.slice(0, limit), limit, size: Math.min(found.length, limit), _links: { ...answer._links, ...next } });
  },

  async control(ctx) {
    if (`${ctx.method} ${ctx.path}` !== 'POST /page') return false;
    const input = ctx.json() ?? {};
    const { pages, parents } = ctx.state;
    let page = pages.find((/** @type {any} */ p) => p.id === String(input.id));
    if (!page) {
      page = structuredClone(pages[0]);
      page.id = String(input.id ?? 99000 + pages.length);
      page.history.createdDate = new Date(ctx.clock.nextMs()).toISOString();
      if (input.below) parents[page.id] = String(input.below);
      pages.push(page);
    }
    if (typeof input.title === 'string') page.title = input.title;
    if (typeof input.html === 'string') page.body.view.value = input.html;
    return ctx.send(200, { id: page.id });
  },
};
