// The frontend nginx's routes for public pages and MCP (CONTRACTS C21, C27), through the app's port; no browser page:
// - `/p/<token>` is the app shell with X-Robots-Tag noindex, Referrer-Policy no-referrer and Cache-Control no-cache,
//   plus the usual security headers (CSP, nosniff, frame options), whatever the token;
// - `/mcp` and `/.well-known/oauth-protected-resource` reach the backend (its 404 until MCP exists), never the app shell;
// - files with a hash in their name are cached for a year, but never a missing one: it is a 404, not the app shell;
// - `/api/public/…` reaches the backend, and nginx limits it per client address: a burst past 60 gets 429 before the API
//   is asked. It runs last here, and nginx's 5 a second refill the burst before public-pages.spec.ts.
// - the API and the app read a path in any case, so nginx's rules hold for one in any case too.
import { expect, test } from '@playwright/test';
import { APP } from '../../lib/env.ts';

for (const page of ['p', 'P']) {
  test(`/${page}/<token> is the app shell, never indexed, cached or referred`, async ({ request }) => {
    const res = await request.get(`${APP}/${page}/${'A'.repeat(43)}`);
    expect(res.status()).toBe(200);
    expect(await res.text()).toContain('<app-root');
    const h = res.headers();
    expect(h['x-robots-tag']).toBe('noindex, nofollow');
    expect(h['referrer-policy']).toBe('no-referrer');
    expect(h['cache-control']).toBe('no-cache');
    expect(h['content-security-policy']).toContain("script-src 'self'");
    expect(h['x-content-type-options']).toBe('nosniff');
    expect(h['x-frame-options']).toBe('SAMEORIGIN');
    // Exactly one Referrer-Policy (nginx would otherwise send the app's default as well).
    expect(res.headersArray().filter((x) => x.name.toLowerCase() === 'referrer-policy')).toHaveLength(1);
    // The rest of the app keeps its own policy.
    expect((await request.get(`${APP}/w/x`)).headers()['referrer-policy']).toBe('strict-origin');
  });
}

test('files with a hash in their name are cached for a year, and a missing one is a 404 that nothing keeps', async ({ request }) => {
  const shell = await (await request.get(APP)).text();
  const main = shell.match(/main-[\w-]{8}\.js/)?.[0] ?? '';
  const chunk = (await (await request.get(`${APP}/${main}`)).text()).match(/chunk-[\w-]{8}\.js/)?.[0] ?? '';
  for (const file of [main, chunk, shell.match(/styles-[\w-]{8}\.css/)?.[0] ?? '']) {
    const res = await request.get(`${APP}/${file}`);
    expect(res.status(), file).toBe(200);
    expect(res.headers()['cache-control'], file).toBe('public, max-age=31536000, immutable');
  }
  for (const file of ['chunk-aB3_x-9Z.js', 'styles-ABCD1234.css']) {
    const res = await request.get(`${APP}/${file}`);
    expect(res.status(), file).toBe(404);
    expect(res.headers()['cache-control'], file).toBeUndefined();
    expect(await res.text(), file).not.toContain('<app-root');
  }
});

test('/mcp and /.well-known/oauth-protected-resource go to the backend, not the app shell', async ({ request }) => {
  for (const path of ['/mcp', '/.well-known/oauth-protected-resource', '/.well-known/oauth-protected-resource/mcp']) {
    const res = await request.get(`${APP}${path}`);
    expect(await res.text(), path).not.toContain('<app-root');
  }
});

test('/api/public/ is limited per client address by nginx (429 past the burst)', async ({ request }) => {
  for (const path of ['public', 'Public'])
    expect((await request.post(`${APP}/api/${path}/${'B'.repeat(43)}`, { data: 'x'.repeat(3000) })).status(), path).toBe(413);

  const statuses: Record<string, number[]> = { public: [], Public: [] };
  await Promise.all(
    Array.from({ length: 90 }, async (_, i) => {
      const path = i % 2 ? 'public' : 'Public';
      statuses[path].push((await request.get(`${APP}/api/${path}/${'B'.repeat(43)}`)).status());
    })
  );
  for (const [path, answers] of Object.entries(statuses)) {
    expect(answers, path).toContain(429);
    // What got through is the API's answer for an unknown token.
    expect(answers.filter((s) => s !== 429).every((s) => s === 404), path).toBe(true);
  }
});
