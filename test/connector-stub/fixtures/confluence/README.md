# Fixtures: confluence

Written from Atlassian's published references (CONTRACTS C41.4), not recorded from a real site. The names, numbers,
account IDs and addresses are made up; `your-team.atlassian.net` is a placeholder. Cloud (`<site>/wiki/rest/api`) and
Data Center (`<site>/rest/api`) answer alike for what Arxtic reads.

| File | What | Reference |
|---|---|---|
| `search.json` | `GET /content/search?cql=…&expand=body.view,history`: a page, then the two pages below it | [Search content by CQL](https://developer.atlassian.com/cloud/confluence/rest/v1/api-group-content/#api-wiki-rest-api-content-search-get) |
| `user-current.json` | `GET /user/current` | [Get current user](https://developer.atlassian.com/cloud/confluence/rest/v1/api-group-users/#api-wiki-rest-api-user-current-get) |
| `user-anonymous.json` | The same for nobody: a token the site doesn't know, where anyone may read | The same page |
