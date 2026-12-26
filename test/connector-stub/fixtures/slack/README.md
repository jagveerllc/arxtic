# Slack fixtures

Written, not recorded (CONTRACTS C41.4): each file follows Slack's published Web API and Events API reference as of
December 2026. Nothing here comes from a real workspace; the tokens are stub values and the IDs are made up.

| File | Answer to | Reference page |
|---|---|---|
| `auth-test.json` | `auth.test` with a bot token: `team_id`, `team`, `url`, the bot's `user_id` and `bot_id` | <https://docs.slack.dev/reference/methods/auth.test> |
| `conversations-list.json` | `conversations.list?types=public_channel,private_channel&exclude_archived=true` | <https://docs.slack.dev/reference/methods/conversations.list> |
| `conversations-history.json` | `conversations.history`, newest first: a person's message in every mrkdwn form the connector converts (marks, a link, a mention, a channel, `<!here>`, an escape), a bot message, a file share, a channel join, a thread broadcast, a thread's parent, an edited message | <https://docs.slack.dev/reference/methods/conversations.history>, <https://docs.slack.dev/messaging/formatting-message-text> |
| `conversations-replies.json` | `conversations.replies?ts=<parent>`: the parent first, then its replies (one also broadcast) | <https://docs.slack.dev/reference/methods/conversations.replies> |
| `users-info.json`, `users-info-no-display-name.json` | `users.info`: a profile with a display name, and one without (the real name stands in). Both hold an email address the connector never reads | <https://docs.slack.dev/reference/methods/users.info> |
| `oauth-v2-access.json` | `oauth.v2.access` for a bot install, with token rotation on (`expires_in`, `refresh_token`); scopes comma-separated | <https://docs.slack.dev/reference/methods/oauth.v2.access> |
| `auth-revoke.json` | `auth.revoke` | <https://docs.slack.dev/reference/methods/auth.revoke> |
| `error-*.json` | `{ok: false, error}` (HTTP 200) for `invalid_auth`, `not_in_channel`, `channel_not_found`, `missing_scope` and `ratelimited` | each method's Errors table |
| `event-message.json` | An Events API `event_callback` with a `message` event | <https://docs.slack.dev/apis/events-api/>, <https://docs.slack.dev/reference/events/message> |
| `event-url-verification.json` | The Events API's `url_verification` | <https://docs.slack.dev/reference/events/url_verification> |

Requests to the Events endpoint are signed as <https://docs.slack.dev/authentication/verifying-requests-from-slack>
describes: `X-Slack-Signature: v0=<hex HMAC-SHA256(signing secret, "v0:<X-Slack-Request-Timestamp>:<body>")>`.

The messages' `ts` values are early January 2026. The stub moves them so the newest is an hour before it starts (a
source reads only the last days), keeping their spacing; the backend tests set their clock to the same days instead.

Slack's 2025 change for apps distributed outside the Marketplace (`conversations.history` and `conversations.replies`
at 1 request a minute, 15 messages each) doesn't apply to internal apps, which is what the docs ask self-hosters to
create.
