// @ts-check
// Writes the `ses` fixtures (CONTRACTS C40.2, C40.6): SNS messages signed exactly as SNS signs them (SignatureVersion 2,
// SHA256withRSA over the string its documentation gives), by a throwaway test certificate. Independent of the backend's
// own SnsMessage code, so the backend tests check that code against this one. The private key is never written down;
// the certificate (public, PEM) is `signing-cert.crt`, since the repository ignores *.pem.
//
//   node test/connector-stub/fixtures/mail/ses/generate.mjs     (needs openssl on PATH)
//
// References: https://docs.aws.amazon.com/sns/latest/dg/sns-verify-signature-of-message.html,
// https://docs.aws.amazon.com/sns/latest/dg/sns-example-code-endpoint-java-servlet.html (the string to sign),
// https://docs.aws.amazon.com/ses/latest/dg/receiving-email-notifications-contents.html (SES's notification).
import { execFileSync } from 'node:child_process';
import { createSign } from 'node:crypto';
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from 'node:fs';
import { tmpdir } from 'node:os';
import { dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const here = dirname(fileURLToPath(import.meta.url));
const scratch = mkdtempSync(join(tmpdir(), 'arxtic-ses-fixtures-'));
try {
  const key = join(scratch, 'key.pem');
  const cert = join(here, 'signing-cert.crt');
  execFileSync('openssl', ['req', '-x509', '-newkey', 'rsa:2048', '-nodes', '-keyout', key, '-out', cert, '-days', '36500',
    '-subj', '/CN=sns.us-east-1.amazonaws.com (Arxtic test certificate)'], { stdio: 'ignore' });
  const privateKey = readFileSync(key, 'utf8');

  const topic = 'arn:aws:sns:us-east-1:123456789012:arxtic-inbound';
  const certUrl = 'https://sns.us-east-1.amazonaws.com/SimpleNotificationService-0000000000000000000000000000000a.pem';
  // Now, to the second: the certificate is valid from now on, so a message can't be older than it.
  const timestamp = new Date(Math.floor(Date.now() / 1000) * 1000).toISOString();

  /** The string SNS signs, field by field, as AWS's example builds it. @param {Record<string, string>} m */
  function stringToSign(m) {
    const fields = m.Type === 'Notification'
      ? ['Message', 'MessageId', ...(m.Subject === undefined ? [] : ['Subject']), 'Timestamp', 'TopicArn', 'Type']
      : ['Message', 'MessageId', 'SubscribeURL', 'Timestamp', 'Token', 'TopicArn', 'Type'];
    return fields.map((name) => `${name}\n${m[name]}\n`).join('');
  }

  /** @param {Record<string, string>} m */
  function sign(m) {
    const signer = createSign('RSA-SHA256');
    signer.update(stringToSign(m), 'utf8');
    return { ...m, SignatureVersion: '2', Signature: signer.sign(privateKey, 'base64'), SigningCertURL: certUrl,
      UnsubscribeURL: `https://sns.us-east-1.amazonaws.com/?Action=Unsubscribe&SubscriptionArn=${topic}:0000` };
  }

  const raw = [
    'From: "Ada Lovelace" <ada@example.org>',
    'To: abcdefghijklmnopqrst@in.example.org',
    'Subject: Quarterly numbers',
    `Date: ${new Date(timestamp).toUTCString().replace('GMT', '+0000')}`,
    'Message-ID: <ses-fixture-1@example.org>',
    'MIME-Version: 1.0',
    'Content-Type: text/plain; charset=UTF-8',
    '',
    'Revenue grew 12% this quarter.',
    '',
  ].join('\r\n');

  /** SES's notification of an SNS action (receiving-email-notifications-examples). @param {object} [overrides] */
  function notification(overrides = {}) {
    return {
      notificationType: 'Received',
      receipt: {
        timestamp: timestamp, processingTimeMillis: 222, recipients: ['abcdefghijklmnopqrst@in.example.org'],
        spamVerdict: { status: 'PASS' }, virusVerdict: { status: 'PASS' }, spfVerdict: { status: 'PASS' },
        dkimVerdict: { status: 'PASS' }, dmarcVerdict: { status: 'GRAY' }, action: { type: 'SNS', topicArn: topic },
      },
      mail: {
        timestamp: timestamp, source: 'ada@example.org', messageId: 'd6iitobk75ur44p8kdnnp7g2n800',
        destination: ['abcdefghijklmnopqrst@in.example.org'], headersTruncated: false, headers: [],
        commonHeaders: { from: ['ada@example.org'], to: ['abcdefghijklmnopqrst@in.example.org'], subject: 'Quarterly numbers' },
      },
      content: raw,
      ...overrides,
    };
  }

  const write = (/** @type {string} */ name, /** @type {object} */ value) =>
    writeFileSync(join(here, name), `${JSON.stringify(value, null, 2)}\n`);

  write('notification.json', sign({
    Type: 'Notification', MessageId: '22b80b92-fdea-4c2c-8f9d-bdfb0c7bf324', TopicArn: topic,
    Subject: 'Amazon SES Email Receipt Notification', Message: JSON.stringify(notification()), Timestamp: timestamp,
  }));
  write('notification-no-subject.json', sign({
    Type: 'Notification', MessageId: '22b80b92-fdea-4c2c-8f9d-bdfb0c7bf325', TopicArn: topic,
    Message: JSON.stringify(notification()), Timestamp: timestamp,
  }));
  const base64 = notification({ content: Buffer.from(raw, 'utf8').toString('base64') });
  base64.receipt.action = { type: 'SNS', topicArn: topic, encoding: 'BASE64' };
  write('notification-base64.json', sign({
    Type: 'Notification', MessageId: '22b80b92-fdea-4c2c-8f9d-bdfb0c7bf326', TopicArn: topic,
    Message: JSON.stringify(base64), Timestamp: timestamp,
  }));
  const spam = notification();
  spam.receipt.spamVerdict = { status: 'FAIL' };
  write('notification-spam.json', sign({
    Type: 'Notification', MessageId: '22b80b92-fdea-4c2c-8f9d-bdfb0c7bf327', TopicArn: topic,
    Message: JSON.stringify(spam), Timestamp: timestamp,
  }));
  write('subscription-confirmation.json', sign({
    Type: 'SubscriptionConfirmation', MessageId: '165545c9-2a5c-472c-8df2-7ff2be2b3b1b', TopicArn: topic,
    Token: '2336412f37fb687f5d51e6e241d09c805a5a57b30d712f794cc5f6a988666d92768dd60a747ba6f3beb71854e285d6ad02428b09ceece29417f1f02d609c582afbacc99c583a916b9981dd2728f4ae6fdb82efd087cc3b7849e05798d2d2785c03b0879594eeac82c01f235d0e717736',
    Message: `You have chosen to subscribe to the topic ${topic}.\nTo confirm the subscription, visit the SubscribeURL included in this message.`,
    SubscribeURL: `https://sns.us-east-1.amazonaws.com/?Action=ConfirmSubscription&TopicArn=${topic}&Token=2336412f37fb`,
    Timestamp: timestamp,
  }));
} finally {
  rmSync(scratch, { recursive: true, force: true });
}
