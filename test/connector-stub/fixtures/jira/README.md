# Fixtures: jira

Written from Atlassian's published references (CONTRACTS C41.4), not recorded from a real site. The names, keys,
account IDs and addresses are made up; `your-team.atlassian.net` and `jira.example.org` are placeholders.

| File | What | Reference |
|---|---|---|
| `search-jql.json` | Jira Cloud's answer to `POST /rest/api/3/search/jql` (the enhanced search, `SearchAndReconcileResults`: `issues` and `isLast`), asked for `summary`, `status`, `assignee`, `priority`, `updated`, `created`, `description` and `labels`. Descriptions are Atlassian Document Format | REST API v3, Issue search: [Search for issues using JQL enhanced search (POST)](https://developer.atlassian.com/cloud/jira/platform/rest/v3/api-group-issue-search/#api-rest-api-3-search-jql-post); [Atlassian Document Format](https://developer.atlassian.com/cloud/jira/platform/apis/document/structure/) |
| `search-datacenter.json` | Jira Data Center's answer to `POST /rest/api/2/search` (`expand`, `startAt`, `maxResults`, `total`, `issues`), the same issues; descriptions are wiki markup strings, users have `name` and `key` | Jira Data Center REST API 2 (9.x and 10.x): [Search for issues using JQL (POST)](https://docs.atlassian.com/software/jira/docs/api/REST/latest/#api/2/search-searchUsingSearchRequest) |
| `myself-cloud.json` | `GET /rest/api/3/myself` on Cloud | REST API v3, Myself: [Get current user](https://developer.atlassian.com/cloud/jira/platform/rest/v3/api-group-myself/#api-rest-api-3-myself-get) |
| `myself-datacenter.json` | `GET /rest/api/2/myself` on Data Center | Jira Data Center REST API 2: [myself](https://docs.atlassian.com/software/jira/docs/api/REST/latest/#api/2/myself-getUser) |
| `error-400.json` | A search refused for its JQL (`errorMessages`, `errors`, `warningMessages`) | The 400 of the search references above |
| `webhook-issue-updated.json` | The body of a `jira:issue_updated` webhook | [Webhooks](https://developer.atlassian.com/cloud/jira/platform/webhooks/): the payload, `X-Hub-Signature: sha256=<hex HMAC-SHA256>` over the raw body with the webhook's secret, and `X-Atlassian-Webhook-Identifier`, the same on every retry of one delivery |

Notes:

- Times are as Jira writes them, `2025-12-05T10:00:00.000+0000` (an offset without a colon), and before the stub's
  clock base (2026-01-01), so issues the stub creates sort as the newest.
- Arxtic always asks for `summary`, `status`, `assignee`, `priority`, `updated`, `created` and `description`, then any
  other field a source's `fields` names. `labels` here stands for such an extra field.
- The enhanced search pages with `nextPageToken`; Arxtic reads one page of at most 100 issues, so the fixture has none.
