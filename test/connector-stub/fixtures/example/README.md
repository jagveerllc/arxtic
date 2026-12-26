# Fixtures: example

The `example` provider is the template for the real ones. It follows no published API, so these fixtures describe
only themselves:

- `items.json`: the answer to `GET /example/api/items` (`{version, items: [{id, title, text, updatedAt}]}`).
- `me.json`: the answer to `GET /example/api/me`.
- `pages.json`: the web pages `GET /example/pages/<name>` serves, by name.

A real provider's README names the API version and the reference pages each fixture follows (CONTRACTS C41.4), for
example "Drive API v3, `files.get` (https://developers.google.com/drive/api/reference/rest/v3/files/get)". Nothing
here is recorded from a real account.
