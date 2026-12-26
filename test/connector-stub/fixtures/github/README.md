# Fixtures: github

Written from GitHub's published REST API reference, API version `2022-11-28` (the `X-GitHub-Api-Version` Arxtic
sends), cut to the fields Arxtic reads plus a few for realism. Nothing here is recorded from a real account. The stub's
`github` provider answers in these shapes, and `github.test.mjs` checks that it does.

| File | Answer to | Reference |
|---|---|---|
| `repository.json` | `GET /repos/{owner}/{repo}` | Repositories, "Get a repository" (https://docs.github.com/en/rest/repos/repos#get-a-repository) |
| `contents-file.json`, `contents-directory.json` | `GET /repos/{owner}/{repo}/contents/{path}` | Repository contents, "Get repository content" (https://docs.github.com/en/rest/repos/contents#get-repository-content) |
| `releases.json` | `GET /repos/{owner}/{repo}/releases` | Releases, "List releases" (https://docs.github.com/en/rest/releases/releases#list-releases) |
| `tree.json` | `GET /repos/{owner}/{repo}/git/trees/{tree_sha}?recursive=1` | Git trees, "Get a tree" (https://docs.github.com/en/rest/git/trees#get-a-tree) |
| `user-installations.json` | `GET /user/installations` | Apps, "List app installations accessible to the user access token" (https://docs.github.com/en/rest/apps/installations#list-app-installations-accessible-to-the-user-access-token) |
| `user.json` | `GET /user` (with the user token) | Users, "Get the authenticated user" (https://docs.github.com/en/rest/users/users#get-the-authenticated-user) |
| `installation-repositories.json` | `GET /user/installations/{installation_id}/repositories` | Apps, "List repositories accessible to the user access token" (https://docs.github.com/en/rest/apps/installations#list-repositories-accessible-to-the-user-access-token) |
| `installation.json` | `GET /app/installations/{installation_id}` (with the App's JWT) | Apps, "Get an installation for the authenticated app" (https://docs.github.com/en/rest/apps/apps#get-an-installation-for-the-authenticated-app) |
| `installation-token.json` | `POST /app/installations/{installation_id}/access_tokens` | Apps, "Create an installation access token for an app" (https://docs.github.com/en/rest/apps/apps#create-an-installation-access-token-for-an-app) |
| `oauth-token.json` | `POST https://github.com/login/oauth/access_token` | "Generating a user access token for a GitHub App" (https://docs.github.com/en/apps/creating-github-apps/authenticating-with-a-github-app/generating-a-user-access-token-for-a-github-app) |
| `push-event.json`, `release-event.json`, `installation-event.json`, `ping-event.json` | Webhook deliveries | "Webhook events and payloads": push, release, installation, ping (https://docs.github.com/en/webhooks/webhook-events-and-payloads) |

The branch head SHA (`GET /repos/{owner}/{repo}/commits/{ref}` with `Accept: application/vnd.github.sha`) is plain
text, so it has no fixture. Deliveries carry `X-GitHub-Event`, `X-GitHub-Delivery` (a GUID) and
`X-Hub-Signature-256: sha256=<hex HMAC-SHA256 of the body>` ("Validating webhook deliveries",
https://docs.github.com/en/webhooks/using-webhooks/validating-webhook-deliveries).
