# Fixtures: linear

Written from Linear's published developer documentation and GraphQL schema (CONTRACTS C41.4), not recorded from a real
workspace. The organization, people and issues are made up.

| File | What | Reference |
|---|---|---|
| `viewer.json` | The answer to `query ArxticViewer { viewer { id organization { id name } } }`, which checks an API key or an OAuth token and names the account | [GraphQL API](https://linear.app/developers/graphql); the `viewer` and `Organization` types of the [schema](https://github.com/linear/linear/blob/master/packages/sdk/src/schema.graphql) |
| `issues.json` | The answer to `ArxticIssues`: `issues(filter: $filter, first: $first, orderBy: updatedAt) { nodes { identifier title url state { name } assignee { name } priority createdAt updatedAt description } }`. `priority` is 0 (none) to 4 (low); `description` is Markdown | [Filtering](https://linear.app/developers/filtering) and [Pagination](https://linear.app/developers/pagination); the `Issue` and `IssueFilter` types of the schema |
| `error-authentication.json` | A refused API key or token: `errors[].extensions.code` `AUTHENTICATION_ERROR` | [GraphQL API](https://linear.app/developers/graphql), errors |
| `error-ratelimited.json` | A rate-limited request: HTTP 429, `Retry-After` in seconds, and `errors[].extensions.code` `RATELIMITED` | [Rate limiting](https://linear.app/developers/rate-limiting): also `X-RateLimit-Requests-Reset`, the window's reset in UTC epoch milliseconds |
| `webhook-issue-update.json` | The body of an Issue `update` webhook | [Webhooks](https://linear.app/developers/webhooks): `Linear-Signature` (hex HMAC-SHA256 of the raw body, keyed by the webhook's signing secret), `Linear-Delivery` (a UUID per delivery), `Linear-Event`, and `webhookTimestamp` (epoch milliseconds) to be checked within a minute |

Notes:

- The filter Arxtic builds (and the stub accepts): `team: {key: {eqIgnoreCase}}`, `state: {name: {in}}`,
  `labels: {some: {name: {in}}}`, `project: {name: {eqIgnoreCase}}` and `assignee: {isMe: {eq: true}}`, per
  `IssueFilter`. The owner's check against a real workspace confirms these.
- OAuth follows [OAuth 2.0 authentication](https://linear.app/developers/oauth-2-0-authentication): authorize at
  `https://linear.app/oauth/authorize` (PKCE, comma-separated scopes; Arxtic asks for `read`), token and refresh at
  `https://api.linear.app/oauth/token` (`scope` is a space-separated string, or a list for apps made before December
  2023), revocation at `https://api.linear.app/oauth/revoke` with the `token` form field. An API key is sent as
  `Authorization: <key>`, an OAuth token as `Bearer`.
- Times are before the stub's clock base (2026-01-01), so issues the stub creates sort as the newest.
