# Inbound email corpus

Raw RFC 822 messages for `InboundEmailCorpusTests` (CONTRACTS C40.3; WAVE6-PLAN IE "done when"), written by hand to
the RFCs (5322, 2045–2047, 2231). Every message is addressed to `abcdefghijklmnopqrst@in.example.org`, the address
template `{token}@in.example.org` with the token `abcdefghijklmnopqrst`. Nothing here is real mail.

| File | What it checks |
|---|---|
| `01-plain-text.eml` | A plain text message |
| `02-html-only.eml` | HTML only: converted to Markdown, links kept |
| `03-alternative.eml` | `multipart/alternative`: the text part wins |
| `04-nested-multiparts.eml` | mixed > related > alternative; an inline image isn't an attachment; a text attachment is |
| `05-encoded-words.eml` | RFC 2047 subject (UTF-8 B, ISO-8859-1 Q) and display name; quoted-printable body |
| `06-charset-lie.eml` | A body that says UTF-8 but is Latin-1, and an attachment in a charset nobody knows |
| `07-hostile-html.eml` | Scripts, styles, event handlers, comments, `javascript:`/`data:`/`vbscript:` links, a form, frames, objects, SVG: none survives |
| `08-tracking-pixels.eml` | Tracking pixels, remote images, backgrounds, pictures, video, stylesheets: none survives, nothing is fetched |
| `09-attachment-zip.eml`, `10-attachment-exe.eml` | Listed by name, type and size only |
| `11-attachment-pdf.eml` | A PDF attachment read through the document parser |
| `12-attachments-text.eml` | `.txt`, `.md` and a Latin-1 `.csv` read as text |
| `13-forwarded.eml` | A forwarded message (`message/rfc822`) read as an attachment |
| `14-reply-quote.eml` | A reply quote is kept |
| `15-no-message-id.eml` | No Message-ID: the body's hash dedupes |
| `16-spam-flag.eml` | SpamAssassin's verdict: dropped |
| `17-no-date.eml` | No `Date`: the time received |
| `18-address-as-name.eml` | A display name that is an address isn't kept; a subject with a line break is one line |
| `19-control-characters.eml` | NUL and other control characters are removed |
| `20-many-attachments.eml` | Seven attachments: the first five are kept |
| `21-delivered-to.eml` | The address only in `Delivered-To` and `X-Original-To` (a Bcc), in another case |
| `22-path-names.eml` | An attachment name with a path keeps only the file name |

Built in the tests rather than kept here: a message 1 byte over 10 MiB (413), one with 200 MIME parts, MIME nested
deeper than the parser allows, an attachment over `MaxAttachmentBytes`, and HTML too deep for the extractor.
