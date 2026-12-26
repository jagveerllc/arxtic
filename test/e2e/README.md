# End-to-end tests

Scenarios that drive the real stack (nginx, the API, the worker, the collab service, PostgreSQL) in headless Chromium.
`compose.e2e.yaml` adds what the app needs around it: the shared packages' stand-in for Accounts
(`@jagveer/platform/test-accounts`: sign-in, workspaces, plans, usage), the stub model ([`../stub-model`](../stub-model/server.mjs), CONTRACTS C15) as the AI
provider and the connector stub ([`../connector-stub`](../connector-stub/server.mjs), C41) as every source provider.
Nothing reaches a real provider.

CI lints and typechecks every scenario, runs both stubs' unit tests, and runs every scenario on the images it built,
Firefox, WebKit and the connection lifetime included. So does a release, which needs that build to have passed. On a
failure Cloud Build uploads that run's screenshots to `$_CI_REPORTS/$BUILD_ID/screenshots/` when the reports bucket is
configured; traces and browser state stay local.

## Run it

From the repository root, with Docker and Node.js 22.22.3+ (22.x) or 24.15+ (24.x). Every name and port below is the suite's default; pick
others if they're taken.

```bash
# 1. The tools, once: the web app's packages (the stand-in for Accounts is in them), the test packages and Playwright's
#    Chromium. packages.py logs npm in to the shared packages' registry for an hour.
python3 -I cloudbuild/packages.py && export NPMRC="$HOME/.npmrc"
(cd spa/arxtic && npm ci)
(cd test/e2e && npm ci && npx playwright install chromium)

# 2. The stack, built from this checkout (minutes with a warm Docker cache; a cold build takes longer).
export HTTP_PORT=17880 POSTGRES_PORT=17881 COMPOSE_PROJECT_NAME=arxtic-e2e
export COMPOSE_FILE=compose.yaml:test/e2e/compose.e2e.yaml
# The GitHub App's private key, made here and never committed: with it, compose.e2e.yaml sets the App's six settings
# and the connector stub checks the App's JWTs. Keep it for every later `up` of the same stack.
export GITHUB_APP_PRIVATE_KEY="$(openssl genrsa 2048 2>/dev/null)"
docker compose up -d --build --wait --wait-timeout 600

# 3. The scenarios (about twenty minutes), then Firefox and WebKit (once: npx playwright install firefox webkit).
(cd test/e2e && npm test && npm run test:browsers)

# 4. The collab connection lifetime: the collab service alone recreated with compose.lifetime.yaml (connections close
#    after 15 s), the lifetime scenario, then the collab service put back.
COMPOSE_FILE="${COMPOSE_FILE}:test/e2e/compose.lifetime.yaml" docker compose up -d --wait collab
(cd test/e2e && npm run test:lifetime)
docker compose up -d --wait

# 5. Tear everything down (volumes included).
docker compose down -v
```

Use the braces in `"${COMPOSE_FILE}:…"`; zsh reads `$COMPOSE_FILE:t` as a modifier. One scenario:
`npx playwright test -g "carets"`. The report of the last run: `npx playwright show-report`. Another e2e stack on the
same machine uses the same `arxtic-e2e-*:local` image names, and every `up --build` rebuilds them: give yours other names
with one more compose file on `COMPOSE_FILE` that sets `image:`.

### Environment

| Variable | Default | |
|---|---|---|
| `APP` | `http://localhost:17880` | the app (the frontend's nginx) |
| `ACCOUNTS` | `http://localhost:17882` | the stand-in for Accounts |
| `STUB_MODEL` | `http://localhost:17884` | the stub model |
| `CONNECTOR_STUB` | `http://localhost:17886` | the connector stub's control API (`/_calls`, `/_state`, `/_fail`, …) and the authorize and install pages browsers open |
| `COMPOSE_PROJECT_NAME` | `arxtic-e2e` | its containers, for `docker exec` (stored projections) and `docker stop`/`start` (the collab restart) |
| `E2E_OUT` | `test-results/screenshots/` | screenshots |
| `E2E_RUN` | a random suffix | names this run's teams and documents |
| `CHROME` | Playwright's Chromium | a Chrome executable to use instead |

## Writing a scenario

Each spec in `specs/` starts with a comment that says what it covers and which users it has; `lib/` holds what they
share.

- **People and workspaces.** Everything about people goes through the stand-in for Accounts (`lib/accounts.ts`, its
  `/test` API): `Api.provision` makes a person, `createTeam`, `setMember` and `removeMember` change workspaces. A change
  arrives with the person's next token, as in production. Workspaces have 2 projects and 12 live sections
  (`compose.e2e.yaml`).
- **Own names.** Each scenario makes its own team and carries the run's suffix (`E2E_RUN`), so it can run again on the
  same stack; `down -v` starts over.
- **One worker, one stack.** A file's browser sessions are closed when the next file signs someone in: every page holds
  a `/collab` WebSocket from the same address, and nginx allows 50 per address.
- **Accessibility.** `app/a11y` runs axe on every page and state; add a new page or dialog to it.
- **Add new items** entries come from feed items (RSS and GitHub), and the outbound guard never fetches from the test
  network, so `seedItems` (`lib/live.ts`) writes the section's Pending entries straight into `live_section_items`; from
  there the run, the prompt's entry list, the stub's patch and the suggestion are the real path.
- **Connectors.** Reset only your own provider at the stub (`POST /_reset {provider}`), and never `github`: the backend
  caches each GitHub App installation token for up to an hour, and a reset forgets the tokens the stub issued.
  `githubInstall` (`lib/connectors.ts`) points the stub's install page at the stack instead. A hook's check starts no
  sooner than 10 s after the source's last one: wait with `untilCheckable` before showing that a delivery asks for nothing.
- **The connection lifetime** needs `Collab:MaxConnectionMinutes` far below its hour, which would close every other
  scenario's connections too, so it has its own project and overlay (step 4).

## The stub model

`test/stub-model/server.mjs` answers OpenAI-compatible `POST /v1/chat/completions` for the model `e2e-arxtic`
(other models get 404 `model_not_found`) and parses the section prompt markup of CONTRACTS C9. It mirrors the eval's
in-process stub (`eval/Arxtic.Eval`, `StubAiClient`).

- **`block_patch`** (any `json_schema` other than `source_excerpts`): one edit, digit-free, with the section read as
  C8's `SectionLayout` reads it:
  - **The title heading.** The title is the prompt's `Section: ` line (`&amp;`, `&lt;`, `&gt;` unescaped). Block 0
    is the title when it's a heading whose plain text equals the title, whitespace collapsed, case-insensitively, as
    C8's `SectionLayout` compares the projection's block text: the heading's Markdown without its leading `#`s,
    emphasis, strikethrough, highlight and code delimiters, `<u>` tags, link and image syntax (their text kept) and
    backslash escapes, then C2-normalized. So `## **Pricing**` is the title `Pricing`.
  - **Keep current:** a `replace` of the first content block after a title heading, preferring a placeholder
    paragraph (`_Arxtic fills this in._`, `*Arxtic fills this in.*` or empty), with
    `Updated by the stub model, run <word>.`. A section holding only its title heading gets that inserted after it.
    So a template section (`[title heading, placeholder]`) keeps its heading and has its placeholder filled, and a
    heading that isn't the title is content like any other (its replace is structural, held by two blocks).
  - **Add new items:** an `insert_after` of the last block with `- Stub item <word>`.
  - **The citation** quotes the first whole line of the `s1` source text, looked for only after `</section>`, cut at
    a word boundary to 8–200 characters.

  `<word>` is a letter counter (`aa`, `ab`, … `zz`, `baa`, …) of the patch calls for that section id, so every run's
  text differs, and concurrent runs of other sections never change a section's text.
- **`source_excerpts`**: `{"excerpts": "<the first line of the source>"}` (a string).
- **`assistant_step`** (the assistant, C28.6): stateless, read from the prompt's markup outside CDATA. Without a
  `read_document` tool result yet, it asks for `read_document`; then, by the request's mode: `ask` answers "Answered by
  the stub model.", `refine` replaces the first selected block with "Refined by the stub model.", `draft` answers
  "Drafted by the stub model." titled "Stub draft", `suggest_sections` proposes one section on the first block read
  outside live sections, and `check` answers "Checked by the stub model." with an edit replacing the first block read
  outside live sections and headings by "Corrected by the stub model.". Answers cite the first whole line of `s1`'s
  text, else of the first block read.
- Anything else: plain text, `Stub reply #<n>.`
- Usage is always 1,000 prompt and 200 completion tokens.
- `GET /_calls` lists every call (`seq`, `schema`, `section`, `n`, `prompt`, `content`), filtered with `?schema=`,
  `?section=` and `?since=<seq>`. `GET /health` is the health check.
- It listens on `STUB_HOST` (default `127.0.0.1`: `/_calls` holds prompts with document and source text) and `PORT`
  (8080). It isn't `HOST`, which shells may export with the machine's name. `compose.e2e.yaml` sets
  `STUB_HOST=0.0.0.0` inside the container and publishes it on loopback only.

What the backend makes of it: the edit is allowed for the mode, its citation verifies (C8 rule 1) and it carries no
figure, so its verdict is `Ok`. Ask first shows it as a suggestion. Apply automatically applies it directly when the
words it replaces are under `LiveSections:AutoDeleteThreshold` (0.4) of the section's (a placeholder counts for
nothing); otherwise it's a LargeDeletion and the whole patch becomes a suggestion, each edit flagged
`LargeDeletion`. Both cases are in `app/live-sections`. Without an `s1` (a section that reads only other sections)
it has no citation and is `Flagged` (`NoCitation`). A Watch section never calls it. The eval's in-process stub
(`eval/Arxtic.Eval`, `StubAiClient`) follows the same rules; over the eval fixtures the two give identical verdicts,
citations and scores.

```bash
cd test/stub-model && npm test               # unit tests, no install needed
PORT=17884 node test/stub-model/server.mjs   # on its own, on 127.0.0.1
```

`fixtures/*.prompt.txt` are prompts the backend's prompt builder wrote (the eval's `--print-prompt`), so the tests
parse the real markup. To check the stub against the backend's own client and validator:

```bash
PORT=17884 node test/stub-model/server.mjs &
ARXTIC_EVAL_API_KEY=unused dotnet run --project eval/Arxtic.Eval -- --provider openai \
  --base-url http://127.0.0.1:17884/v1 --model e2e-arxtic --out "$TMPDIR/stub-eval" --fail-on-error
```
