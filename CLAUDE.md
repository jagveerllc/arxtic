# CLAUDE.md

Guidance for coding agents working in this repository.

Arxtic is a collaborative document editor in which parts of a document keep themselves current. A **live section**
reads sources or other sections; when they change, the worker asks the AI model for a block patch, checks it, and the
collab service applies it as a tracked suggestion with citations (or directly, with guardrails). It runs next to
**Accounts**, which holds people, workspaces, roles, plans, usage and email. AGPL-3.0-only.

| Before changing | Read |
|---|---|
| what the product does | [docs/ARXTIC.md](docs/ARXTIC.md) and the guides it lists: [writing](docs/writing.md), [live sections](docs/live-sections.md), [sharing](docs/sharing.md) |
| anything two parts share (doc-core, collab API, jobs, prompts, the public API) | the section of [docs/CONTRACTS.md](docs/CONTRACTS.md), and change it with the code |
| workspaces, the claim, plans, usage, problem types | [docs/workspaces.md](docs/workspaces.md) |
| a setting | [docs/configuration.md](docs/configuration.md) |
| end-to-end scenarios | [test/e2e/README.md](test/e2e/README.md) |
| translations, releases | [CONTRIBUTING.md](CONTRIBUTING.md) |

## Layout

```text
backend/            .NET 10: Arxtic.Api (minimal APIs), Application (MediatR handlers with their validators), Domain,
                    Infrastructure (EF Core, AI client, connectors), Tests
spa/arxtic/         Angular 22 (standalone components, signals, Tailwind 4); the editor is features/editor/
packages/doc-core/  @arxtic/doc-core: document schema, Markdown, projections, patches, the Yjs bridge
collab/             Collab service (Node 22, Hocuspocus): /collab WebSockets, document state, versions, internal API
templates/          Built-in document templates, embedded in the backend
eval/               The AI evals and their fixtures
test/               e2e/ (Playwright and the stub control plane), stub-model/, connector-stub/
docker/, charts/arxtic/, cloudbuild/    images, the Helm chart (ci/ has its checks), CI and releases
```

## Commands

From the repository root. `python3 -I cloudbuild/packages.py` first: it logs npm in to the private registry of the
shared packages for an hour and fills `backend/vendor/`.

```bash
./test.sh                                                  # every unit test suite
docker compose up -d --wait postgres                       # localhost:5432, for database-backed tests
ARXTIC_TEST_POSTGRES="Host=localhost;Port=5432;Username=arxtic;Password=arxtic" dotnet test backend/Arxtic.slnx
(cd packages/doc-core && npm ci && npm run lint && npm run typecheck && npm test && npm run build)
npm run doc-core:sync                                      # in collab/ and spa/arxtic/, after changing doc-core
(cd collab && npm ci && npm run lint && npm run typecheck && npm test)
(cd spa/arxtic && npm ci && npm run lint && npm run typecheck && npm run i18n:check && npm test -- --watch=false && npm run build)
dotnet run --project eval/Arxtic.Eval -- --provider stub   # also --suite assistant and --suite answers
backend/scripts/add-migration.sh <Name>                    # then backend/scripts/check-migrations.sh
charts/arxtic/ci/template-assertions.sh                    # after any chart change
make -C ../accounts/dev up DEV_APP=arxtic                  # develop on the host (CONTRIBUTING.md, "Development setup")
```

## How it fits together

- One backend image is the API (`App:Role=api`) or the worker (`worker`: jobs and scheduled sweeps). One PostgreSQL
  database, eleven DbContexts migrated in the order of `AddArxticDatabase`; EF owns the collab service's tables too.
- **The .NET side never parses Yjs.** The collab service holds open documents and makes every server-side change to one
  through its internal API (port 8081, never routed from outside). It writes `document_projections`, which the API and
  worker read.
- **doc-core is the only code that reads or writes documents.** Never use `editor.markdown.parse` or
  `editor.getMarkdown()`.
- Jobs are rows of `UpdateJobs` (`IJobHandler`), sweeps are `IScheduledSweep`. Section runs have no tools and can only
  change their own section.
- Content belongs to a workspace: `/api/workspaces/{slug}/...`. Handlers check access with `WorkspaceAccess`,
  `ProjectAccess`, `DocumentAccess` or `LiveSectionAccess`; another workspace's resource is not found. Guests use
  `/api/shared/...` only.
- The web app has no build-time settings: it loads `GET /api/config` first.

## Rules

- **Accounts is required.** Don't add a way to run without it, or anything it owns: teams, members, invitations, plans,
  billing, email, profiles, reports.
- **Shared code** is in the shared packages' repository: design, Angular and .NET packages, and the originals of the
  build scripts, lint rules, chart templates and image digests that are copied here. Change it there. Its `CLAUDE.md`
  and `docs/standards.md` say what belongs there and how to upgrade.
- **No hosted values here**: project IDs, domains, prices, plan IDs, secrets. `.env` and
  `config/appsettings.extra.json` are never committed. Only the README's links to the running app, TRADEMARKS.md, NOTICE
  and `Links:Source` name the company or its addresses.
- **Everything optional is off by default** and never needed at startup; a provider chosen without its required
  settings stops startup.
- **A new setting** needs a typed options class validated on start, a safe default, a line in `docs/configuration.md`
  and one in `values.schema.json`: the chart passes `config.<section>.<name>` as `<Section>:<Name>`. A secret also needs
  a row in `arxtic.secretKeys` (`_helpers.tpl`), `values.yaml` and `.env.example`. The app checks its settings; the
  chart checks only what the app can't see, such as a missing Secret key, memory or routes.
- **Backend:** commands and queries are `sealed record`s with their handler and validator in the same file; DTOs are
  `sealed record`s in the endpoint file; entities have private setters. Create and update return the entity, deletes
  204. Enums are strings. Errors that clients branch on are `ProblemException`s with a stable `type`, listed in
  `docs/workspaces.md`.
- **Untrusted text:** sources, documents, uploads and anything a tool returns. In prompts it goes inside CDATA; never
  render it as HTML. Source URLs are fetched only through the outbound guard, and an uploaded zip only through
  `ArchiveZip`.
- **Text matching** uses `TextNormalization.WhitespaceClass` on both sides, never `\s`.
- **Web app:** `@if`/`@for`, `AuthService` rather than a provider SDK. Hide AI when `WorkspaceService.aiAvailable()` is
  false and editing when `canEdit()` is. The error interceptor shows API errors, so an `error:` handler only resets its
  own state. Words go through `$localize`, read after startup.
- **Accessibility:** name a control by its visible text, keep text at `text-fg-3` or stronger, scroll with
  `scrollBehavior()`, and give a state shown only by colour a `forced-colors:` rule. Add a new page or dialog to
  `test/e2e/specs/app/a11y.spec.ts`.
- **Editor:** no paid Tiptap extensions. Viewers see the accepted view.
- **CSP** is strict (`script-src 'self'`); new origins go through the `CSP_*` variables.
- **MCP:** a new tool needs a review before it joins `Mcp/ConnectorTools.cs`.
- **Docs:** each page of `docs/` starts with `title` and a quoted `description`, has no `# Title`, and is imported by
  the product site (all but CONTRACTS, DECISIONS and FOLLOW-UPS). A change people notice gets a line in CHANGELOG.md.
- **CI** is `cloudbuild/ci.yaml`: a new check runs under `cb_check` and is named in the last step's `cb_verify_ci`. The
  other files in `cloudbuild/` are copies, but for `images.txt`.
