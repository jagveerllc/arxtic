# Fixtures: mail

The inbound email formats (CONTRACTS C40.2, C40.6), written from each provider's published reference. Nothing here is
recorded from a real account, and the SES certificate is a throwaway test certificate, not Amazon's. The stub's `mail`
provider posts in these shapes, and `mail.test.mjs` checks that it does; the backend tests read the same files.

| File | What | Reference |
|---|---|---|
| `postmark-inbound.json` | Postmark's inbound webhook body (POSTed as JSON; Basic auth comes from the webhook URL's credentials) | Postmark, "Inbound webhook" (https://postmarkapp.com/developer/webhooks/inbound-webhook): the top-level fields, `FromFull`/`ToFull`/`CcFull`/`BccFull`, `Headers` (`Name`, `Value`; SpamAssassin's `X-Spam-Status`), `Attachments` (`Name`, `Content` base64, `ContentType`, `ContentLength`) |
| `mailgun-forward.json` | The text fields a Mailgun route's `forward()` posts (urlencoded, or multipart/form-data with `attachment-1`… files when there are attachments). `signature` is a placeholder; tests sign their own | Mailgun, "Receiving messages via HTTP through a forward() action" (https://documentation.mailgun.com/docs/mailgun/user-manual/receive-forward-store/receive-http) and "Securing webhooks" (hex HMAC-SHA256 of `timestamp` + `token` with the HTTP webhook signing key) |
| `ses/*.json`, `ses/signing-cert.crt` | SNS messages carrying SES's receiving notification (SignatureVersion 2), and the test certificate that signed them | SNS, "Verifying the signatures of Amazon SNS messages" and the Java servlet example's string to sign; SES, "Contents of notifications for Amazon SES email receiving" and its examples. Made by `ses/generate.mjs` (openssl and Node's crypto, independently of the backend's code); the private key isn't kept |

Postmark and Mailgun count only an HTTP 200 as delivered (Postmark retries anything else but 403; Mailgun anything but
406), so Arxtic's route answers accepted deliveries with an empty 200. Each message's `Message-ID` is its header's
(Postmark's own `MessageID` only when the message has none; Mailgun's is inside `message-headers`).
