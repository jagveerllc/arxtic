# Notion fixtures

Written, not recorded (CONTRACTS C41.4): each file follows Notion's published API reference for
**`Notion-Version: 2026-12-01`**, the version Arxtic pins (`Sources:Notion:Version`, default in
`NotionOptions.DefaultVersion`). Nothing here comes from a real workspace, and the tokens are stub values.

| File | Answer to | Reference page |
|---|---|---|
| `users-me.json` | `GET /v1/users/me` with an internal integration's token: a bot user whose `bot` has `workspace_id` and `workspace_name` | <https://developers.notion.com/reference/get-self> |
| `page.json` | `GET /v1/pages/{page_id}`: a workspace-level page with its `title` property | <https://developers.notion.com/reference/retrieve-a-page> |
| `block-children.json` | `GET /v1/blocks/{page_id}/children?page_size=100`: one block of each type the connector reads (headings 1–4, paragraph with every annotation, a link, a page mention and an inline equation, to-dos, lists, toggle, quote, callout, code, divider, table, child page and database, bookmark, image, equation, an empty paragraph) | <https://developers.notion.com/reference/get-block-children>, <https://developers.notion.com/reference/block>, <https://developers.notion.com/reference/rich-text> |
| `block-children-nested.json` | The same route for the blocks above that have children, keyed by block ID: a list item's nested item, the toggle's paragraph and the table's `table_row`s | as above |
| `database.json` | `GET /v1/databases/{database_id}`: its `data_sources` (`id`, `name`) | <https://developers.notion.com/reference/database-retrieve> |
| `data-source.json` | `GET /v1/data_sources/{data_source_id}`: the `properties` schema (title, status, people, date, select, multi-select, number, checkbox, URL, unique ID, button) | <https://developers.notion.com/reference/retrieve-a-data-source> |
| `data-source-query.json` | `POST /v1/data_sources/{data_source_id}/query?filter_properties=…` with the title and seven more properties, so on 2026-12-01 each row holds only those | <https://developers.notion.com/reference/query-a-data-source>, <https://developers.notion.com/reference/page-property-values> |
| `token.json` | `POST /v1/oauth/token` (HTTP Basic client authentication, JSON body): no `expires_in`, a `refresh_token` | <https://developers.notion.com/reference/create-a-token> |
| `error-*.json` | Notion's error object (`object: "error"`, `status`, `code`, `message`) for 400 `validation_error`, 401 `unauthorized`, 404 `object_not_found` and 429 `rate_limited` | <https://developers.notion.com/reference/status-codes> |

What the 2026-12-01 version changes for Arxtic (from the upgrade guides for 2025-09-03, 2026-03-11 and 2026-12-01):

- A database is read through its data source: `GET /v1/databases/{id}` lists `data_sources`, and the query is
  `POST /v1/data_sources/{id}/query`.
- A query returns only the title property unless `filter_properties` names the others (names or IDs).
- `archived` is `in_trash`; the `transcription` block is `meeting_notes`; a person without a name has `name: null`.

Times are in 2025, before the stub's deterministic clock (2026-01-01 onwards), so a stub edit is always the newest.
Fields the connector doesn't read (`created_by`, `icon`, `cover` and similar) are kept where the reference shows them,
so the stub's answers look like Notion's. The owner's manual check against a real workspace can re-record them.
