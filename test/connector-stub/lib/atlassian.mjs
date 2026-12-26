// @ts-check
// How an Atlassian site signs its callers in (CONTRACTS C39.1), for `jira` and `confluence`.

/**
 * Whether the request has the account's token: Basic `email:token` on Cloud (the state's `email` and `token`), Bearer
 * with a personal access token on Data Center (its `pat`).
 * @param {import('../server.mjs').Context} ctx
 * @param {boolean} cloud
 */
export function signedIn(ctx, cloud) {
  if (!cloud) return ctx.auth?.scheme.toLowerCase() === 'bearer' && ctx.auth.credentials === ctx.state.pat;
  if (ctx.auth?.scheme.toLowerCase() !== 'basic') return false;
  return Buffer.from(ctx.auth.credentials, 'base64').toString('utf8') === `${ctx.state.email}:${ctx.state.token}`;
}
