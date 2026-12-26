// @ts-check
// The `mail` provider (CONTRACTS C40.6): no API of its own. It builds a message and posts it to Arxtic's inbound email
// route in one of the formats a server can be set to, as the mail provider would:
//
//   POST /_mail/send {to, from, fromName?, cc?, subject, text?, html?, attachments?: [{name, type, base64}],
//                     messageId?, date?, headers?: {name: value}, format, deliver: {url?, secret | signingKey,
//                     timestamp?, token?}}
//     format postmark   Postmark's inbound JSON (fixtures/mail/postmark-inbound.json), with Basic auth whose password is
//                       `secret`
//     format mailgun    a route's forward() form (fixtures/mail/mailgun-forward.json): urlencoded, or multipart with
//                       `attachment-1`… when there are attachments; signed with `signingKey`
//     format mime       the raw RFC 822 message as message/rfc822, with `Authorization: Bearer <secret>`
//   It posts to `deliver.url`, else ARXTIC_HOOK_BASE/api/hooks/email, and answers 201 {format, messageId, delivered}.
//
// `ses` isn't here: SNS signs with Amazon's certificate from sns.<region>.amazonaws.com, which a stub can't serve, so
// the backend tests cover it (fixtures/mail/ses/). Determinism (C41.3), with two exceptions: Mailgun's `timestamp` is
// the real time and its `token` random, because Arxtic refuses a timestamp more than 5 minutes off and uses each token
// once (for a day, across stub restarts). A test can pass its own `timestamp` and `token` to replay or go stale.
import { randomBytes } from 'node:crypto';
import { hmacSha256Hex } from '../lib/signing.mjs';

const FORMATS = ['postmark', 'mailgun', 'mime'];

/**
 * @typedef {{ name: string, type: string, base64: string }} Attachment
 * @typedef {{ to: string, from: string, fromName?: string, cc?: string, subject: string, text?: string, html?: string,
 *   attachments?: Attachment[], messageId: string, date: string, headers?: Record<string, string> }} Mail
 */

/** RFC 2047 for a header value that isn't plain ASCII. @param {string} value */
function encodedWord(value) {
  return /^[\x20-\x7e]*$/.test(value) ? value : `=?UTF-8?B?${Buffer.from(value, 'utf8').toString('base64')}?=`;
}

/** @param {string | undefined} name @param {string} address */
function mailbox(name, address) {
  if (!name) return address;
  const word = encodedWord(name);
  return word === name ? `"${name.replace(/["\\]/g, '')}" <${address}>` : `${word} <${address}>`;
}

/** Base64 in 76-character lines. @param {Buffer} bytes */
function base64Lines(bytes) {
  return (bytes.toString('base64').match(/.{1,76}/g) ?? []).join('\r\n');
}

/**
 * A MIME entity: its own headers (Content-Type first) and its body.
 * @typedef {{ headers: string[], body: string }} Entity
 */

/** A leaf with base64 content. @param {string} type @param {Buffer} bytes @param {string} [disposition] @returns {Entity} */
function leaf(type, bytes, disposition) {
  return { headers: [`Content-Type: ${type}`, 'Content-Transfer-Encoding: base64', ...(disposition ? [`Content-Disposition: ${disposition}`] : [])],
    body: base64Lines(bytes) };
}

/** @param {string} subtype @param {Entity[]} parts @param {string} boundary @returns {Entity} */
function multipart(subtype, parts, boundary) {
  return { headers: [`Content-Type: multipart/${subtype}; boundary="${boundary}"`],
    body: `${parts.map((p) => `--${boundary}\r\n${p.headers.join('\r\n')}\r\n\r\n${p.body}`).join('\r\n')}\r\n--${boundary}--` };
}

/** The raw RFC 822 message. @param {Mail} mail */
export function buildMime(mail) {
  /** @type {Entity[]} */
  const bodies = [];
  if (mail.text !== undefined) bodies.push(leaf('text/plain; charset=utf-8', Buffer.from(mail.text, 'utf8')));
  if (mail.html !== undefined) bodies.push(leaf('text/html; charset=utf-8', Buffer.from(mail.html, 'utf8')));
  let content = bodies.length === 0 ? leaf('text/plain; charset=utf-8', Buffer.alloc(0))
    : bodies.length === 1 ? /** @type {Entity} */ (bodies[0]) : multipart('alternative', bodies, 'alt-boundary-1');
  const files = mail.attachments ?? [];
  if (files.length > 0) {
    content = multipart('mixed', [content, ...files.map((f) => leaf(f.type, Buffer.from(f.base64, 'base64'),
      `attachment; filename="${f.name.replace(/"/g, '')}"`))], 'mixed-boundary-1');
  }
  const headers = [
    `From: ${mailbox(mail.fromName, mail.from)}`,
    `To: ${mail.to}`,
    ...(mail.cc ? [`Cc: ${mail.cc}`] : []),
    `Subject: ${encodedWord(mail.subject)}`,
    `Date: ${mail.date}`,
    `Message-ID: <${mail.messageId}>`,
    'MIME-Version: 1.0',
    ...Object.entries(mail.headers ?? {}).map(([name, value]) => `${name}: ${value}`),
    ...content.headers,
  ];
  return `${headers.join('\r\n')}\r\n\r\n${content.body}\r\n`;
}

/** Postmark's inbound JSON. @param {Mail} mail */
export function buildPostmark(mail) {
  const full = (/** @type {string | undefined} */ list) =>
    (list ? list.split(',').map((a) => a.trim()).filter(Boolean) : []).map((email) => ({ Email: email, Name: '', MailboxHash: '' }));
  const headers = [
    { Name: 'X-Spam-Status', Value: 'No' },
    { Name: 'Message-ID', Value: `<${mail.messageId}>` },
    ...Object.entries(mail.headers ?? {}).map(([Name, Value]) => ({ Name, Value })),
  ];
  return {
    FromName: mail.fromName ?? '',
    MessageStream: 'inbound',
    From: mail.from,
    FromFull: { Email: mail.from, Name: mail.fromName ?? '', MailboxHash: '' },
    To: mail.to,
    ToFull: full(mail.to),
    Cc: mail.cc ?? '',
    CcFull: full(mail.cc),
    Bcc: '',
    BccFull: [],
    OriginalRecipient: mail.to.split(',')[0]?.trim() ?? '',
    Subject: mail.subject,
    MessageID: mail.messageId.replace(/[^A-Za-z0-9-]/g, '-'),
    ReplyTo: mail.from,
    MailboxHash: '',
    Date: mail.date,
    TextBody: mail.text ?? '',
    HtmlBody: mail.html ?? '',
    StrippedTextReply: '',
    Tag: '',
    // The custom headers win over the defaults, as a later header would (X-Spam-Status: Yes).
    Headers: headers.filter((h, i) => !headers.slice(i + 1).some((later) => later.Name.toLowerCase() === h.Name.toLowerCase())),
    Attachments: (mail.attachments ?? []).map((a) => ({ Name: a.name, Content: a.base64, ContentType: a.type,
      ContentLength: Buffer.from(a.base64, 'base64').length })),
  };
}

/**
 * A Mailgun forward()'s text fields, signed. @param {Mail} mail @param {string} signingKey
 * @param {{ timestamp?: string, token?: string }} [signature]
 */
export function buildMailgunFields(mail, signingKey, signature = {}) {
  const timestamp = signature.timestamp ?? String(Math.floor(Date.now() / 1000));
  const token = signature.token ?? randomBytes(25).toString('hex');
  const headers = [['From', mailbox(mail.fromName, mail.from)], ['To', mail.to], ...(mail.cc ? [['Cc', mail.cc]] : []),
    ['Subject', mail.subject], ['Date', mail.date], ['Message-Id', `<${mail.messageId}>`], ['Mime-Version', '1.0'],
    ['X-Mailgun-Sflag', 'No'], ...Object.entries(mail.headers ?? {})];
  return {
    recipient: mail.to,
    sender: mail.from,
    from: mailbox(mail.fromName, mail.from),
    subject: mail.subject,
    'body-plain': mail.text ?? '',
    'stripped-text': mail.text ?? '',
    'stripped-signature': '',
    'body-html': mail.html ?? '',
    'stripped-html': mail.html ?? '',
    'attachment-count': String((mail.attachments ?? []).length),
    timestamp,
    token,
    signature: hmacSha256Hex(signingKey, timestamp + token),
    // Later headers win, as in the message (X-Mailgun-Sflag: Yes).
    'message-headers': JSON.stringify(headers.filter((h, i) =>
      !headers.slice(i + 1).some((later) => String(later[0]).toLowerCase() === String(h[0]).toLowerCase()))),
    'content-id-map': '{}',
  };
}

/** The form as Mailgun posts it: multipart with files, else urlencoded. @param {Record<string, string>} fields @param {Attachment[]} files */
export function mailgunBody(fields, files) {
  if (files.length === 0)
    return { type: 'application/x-www-form-urlencoded', body: new URLSearchParams(fields).toString() };
  const boundary = 'mailgun-form-boundary-1';
  /** @type {Buffer[]} */
  const chunks = [];
  for (const [name, value] of Object.entries(fields))
    chunks.push(Buffer.from(`--${boundary}\r\nContent-Disposition: form-data; name="${name}"\r\n\r\n${value}\r\n`, 'utf8'));
  files.forEach((file, i) => {
    chunks.push(Buffer.from(`--${boundary}\r\nContent-Disposition: form-data; name="attachment-${i + 1}"; ` +
      `filename="${file.name.replace(/"/g, '')}"\r\nContent-Type: ${file.type}\r\n\r\n`, 'utf8'));
    chunks.push(Buffer.from(file.base64, 'base64'), Buffer.from('\r\n', 'utf8'));
  });
  chunks.push(Buffer.from(`--${boundary}--\r\n`, 'utf8'));
  return { type: `multipart/form-data; boundary=${boundary}`, body: Buffer.concat(chunks) };
}

/** @type {import('../server.mjs').Provider} */
export default {
  name: 'mail',

  handle() {
    return false;
  },

  async control(ctx) {
    if (`${ctx.method} ${ctx.path}` !== 'POST /send') return false;
    const input = ctx.json() ?? {};
    const { to, from, subject, format, deliver } = input;
    if (typeof to !== 'string' || typeof from !== 'string' || typeof subject !== 'string')
      return ctx.send(400, { error: 'Give to, from and subject.' });
    if (!FORMATS.includes(format))
      return ctx.send(400, { error: `format is one of ${FORMATS.join(', ')} (ses is covered by the backend tests).` });
    const key = format === 'mailgun' ? deliver?.signingKey : deliver?.secret;
    if (typeof key !== 'string') return ctx.send(400, { error: format === 'mailgun' ? 'deliver.signingKey is required.' : 'deliver.secret is required.' });
    const attachments = Array.isArray(input.attachments) ? input.attachments : [];
    if (!attachments.every((/** @type {any} */ a) => typeof a?.name === 'string' && typeof a?.type === 'string' && typeof a?.base64 === 'string'))
      return ctx.send(400, { error: 'Each attachment is {name, type, base64}.' });

    /** @type {Mail} */
    const mail = {
      to, from, subject, attachments,
      fromName: typeof input.fromName === 'string' ? input.fromName : undefined,
      cc: typeof input.cc === 'string' ? input.cc : undefined,
      text: typeof input.text === 'string' ? input.text : undefined,
      html: typeof input.html === 'string' ? input.html : undefined,
      messageId: typeof input.messageId === 'string' ? input.messageId : `${ctx.clock.nextId('mail-')}@connector-stub`,
      date: typeof input.date === 'string' ? input.date : new Date(ctx.clock.nextMs()).toUTCString().replace('GMT', '+0000'),
      headers: input.headers && typeof input.headers === 'object' ? input.headers : undefined,
    };

    /** @type {Record<string, string>} */
    let headers;
    /** @type {string | Buffer} */
    let body;
    if (format === 'postmark') {
      headers = { 'Content-Type': 'application/json', Authorization: `Basic ${Buffer.from(`postmark:${key}`, 'utf8').toString('base64')}` };
      body = JSON.stringify(buildPostmark(mail));
    } else if (format === 'mailgun') {
      const form = mailgunBody(buildMailgunFields(mail, key, { timestamp: deliver.timestamp, token: deliver.token }), attachments);
      headers = { 'Content-Type': form.type };
      body = form.body;
    } else {
      headers = { 'Content-Type': 'message/rfc822', Authorization: `Bearer ${key}` };
      body = buildMime(mail);
    }
    const delivered = await ctx.deliver({ url: deliver.url, path: '/api/hooks/email', headers, body });
    return ctx.send(201, { format, messageId: mail.messageId, delivered });
  },
};
