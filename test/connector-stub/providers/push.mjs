// @ts-check
// The `push` provider: the service of a browser's maker, which takes encrypted notifications for a device (RFC 8030).
//
//   POST /push/<device>       201 for a message in aes128gcm with the app's signature (VAPID), 400 otherwise. Nobody can read
//                             it: the call log says that one came.

/** @type {import('../server.mjs').Provider} */
export default {
  name: 'push',

  handle(ctx) {
    if (ctx.method !== 'POST' || !/^\/[\w-]+$/.test(ctx.path)) return false;
    const takes = ctx.auth?.scheme === 'vapid' && ctx.req.headers['content-encoding'] === 'aes128gcm' && ctx.body.length > 0;
    return ctx.send(takes ? 201 : 400);
  },
};
