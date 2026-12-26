// @ts-check
// The `channels` provider (CONTRACTS C47): a place for a project's channel to post to, as Slack's incoming webhooks or a
// server of somebody's own that takes signed posts would be. It keeps every post, so a test reads back what Arxtic sent.
//
//   POST /channels/in/<name>     takes any body and answers 200 `ok`, as Slack's incoming webhooks do. Keeps
//                                {seq, name, at, headers, body} in the state's `posts`: headers are the request's
//                                Content-Type, User-Agent and webhook-* headers, body the raw text. /_fail makes it
//                                answer otherwise (410 for an archived Slack channel, 429 with Retry-After, a 500)
//   GET  /_channels/posts?name=  the posts to one name (every name without it), oldest first
//
// Nothing here checks a signature: the test does, with the secret Arxtic showed it.

const KEPT_HEADERS = ['content-type', 'user-agent'];
const MAX_POSTS = 500;

/** @type {import('../server.mjs').Provider} */
export default {
  name: 'channels',

  initialState: () => ({ posts: [] }),

  handle(ctx) {
    const route = /^\/in\/([A-Za-z0-9_-]{1,100})$/.exec(ctx.path);
    if (!route || ctx.method !== 'POST') return false;
    /** @type {Record<string, string>} */
    const headers = {};
    for (const [name, value] of Object.entries(ctx.req.headers)) {
      if (typeof value === 'string' && (KEPT_HEADERS.includes(name) || name.startsWith('webhook-'))) headers[name] = value;
    }
    const posts = ctx.state.posts ?? [];
    posts.push({ seq: posts.length + 1, name: route[1], at: ctx.clock.nextIso(), headers, body: ctx.body.toString('utf8') });
    ctx.state.posts = posts.slice(-MAX_POSTS);
    return ctx.text(200, 'ok');
  },

  control(ctx) {
    if (`${ctx.method} ${ctx.path}` !== 'GET /posts') return false;
    const name = ctx.query.get('name');
    const posts = /** @type {{ name: string }[]} */ (ctx.state.posts ?? []);
    return ctx.send(200, name ? posts.filter((p) => p.name === name) : posts);
  },
};
