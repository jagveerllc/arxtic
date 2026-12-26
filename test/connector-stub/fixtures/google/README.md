# Fixtures: google

Written from Google's published API reference, not recorded: nothing in this wave comes from a real account
(CONTRACTS C41.4). The stub's `google` provider serves these shapes, and `google.test.mjs` checks that its answers
have the same keys and types; the backend tests read the same files (`Connectors/Fixtures/google/`). The owner's
manual check against a real Google account may re-record them.

| File | Answer to | Reference |
|---|---|---|
| `token.json` | `POST https://oauth2.googleapis.com/token` (code exchange) | OAuth 2.0 for Web Server Applications, "Step 5: Exchange authorization code for refresh and access tokens" (https://developers.google.com/identity/protocols/oauth2/web-server#exchange-authorization-code) |
| `about.json` | Drive API v3 `about.get` with `fields=user(displayName,permissionId)` | https://developers.google.com/drive/api/reference/rest/v3/about/get and `User` (https://developers.google.com/drive/api/reference/rest/v3/User) |
| `file.json` | Drive API v3 `files.get` with `fields=id,name,mimeType,version,trashed,size` (a Google Doc has no `size`) | https://developers.google.com/drive/api/reference/rest/v3/files/get and the `File` resource (https://developers.google.com/drive/api/reference/rest/v3/files#File): `version` and `size` are int64 written as strings |
| `spreadsheet.json` | Sheets API v4 `spreadsheets.get` with `fields=sheets.properties` | https://developers.google.com/sheets/api/reference/rest/v4/spreadsheets/get and `SheetProperties` (https://developers.google.com/sheets/api/reference/rest/v4/spreadsheets/sheets#SheetProperties) |
| `values.json` | Sheets API v4 `spreadsheets.values.get` (`majorDimension=ROWS`, `valueRenderOption=FORMATTED_VALUE`) | https://developers.google.com/sheets/api/reference/rest/v4/spreadsheets.values/get and `ValueRange` (https://developers.google.com/sheets/api/reference/rest/v4/spreadsheets.values#ValueRange) |
| `error-404.json`, `error-401.json`, `error-403-rate-limit.json` | Drive's error answers: a file that is gone or not shared (`notFound`), a refused token (`authError`), a per-user rate limit (`userRateLimitExceeded`, which Drive may send as 403 instead of 429) | "Resolve errors" (https://developers.google.com/drive/api/guides/handle-errors) |
| `sheets-error-400.json` | Sheets' answer to a range it can't parse (`INVALID_ARGUMENT`) | https://cloud.google.com/apis/design/errors |
| `files.json` | Not an answer: the stub's default Drive (C36.6's state, `PUT /_state/google`) | — |

Exports (`files.export`, https://developers.google.com/drive/api/reference/rest/v3/files/export) answer the file's
bytes in the asked type: `text/markdown` and `text/plain` for a Doc, `text/plain` for Slides, and
`application/vnd.openxmlformats-officedocument.wordprocessingml.document` for the Google Docs import. Downloads
(`alt=media`, https://developers.google.com/drive/api/guides/manage-downloads) answer a file's bytes and honour a
`Range` header with 206.

The Sheets API is on its own host (`https://sheets.googleapis.com/v4/…`), so its base URL is a setting of its own,
`Sources:Google:SheetsApiBaseUrl`; the stub serves it under `/google/api/sheets/v4/…`.
