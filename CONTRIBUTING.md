# Contributing to Arxtic

Thanks for your interest in Arxtic. Bug reports, fixes, documentation and
features are all welcome. By participating you agree to the
[Code of Conduct](CODE_OF_CONDUCT.md).

## Reporting issues

- **Bugs**: open an issue with the version (`/api/config` shows it), how you
  run Arxtic (compose, Helm), what you did, what you expected and what
  happened. Logs help.
- **Security problems**: don't open an issue; see [SECURITY.md](SECURITY.md).
- **Features**: open an issue to discuss larger changes before you build them.

## Development setup

Use the .NET 10 SDK, Node.js 22 (22.22.3 or newer in the 22.x line) and
Docker with Compose v2.

The shared `@jagveer/*` and `Jagveer.Platform.*` packages come from a private registry
until they are published. Run `python3 -I cloudbuild/packages.py` in a fresh checkout
and again when its npm login has expired (an hour). The top of the script lists the
settings it needs. To build the images with Compose, also set `NPMRC="$HOME/.npmrc"`.

Arxtic runs with Accounts, so development uses Accounts' development stack: with
its checkout next to this one, everything but Arxtic runs in containers and
Arxtic runs on your machine with hot reload. Run each `host-` command in a
terminal of its own.

```bash
(cd packages/doc-core && npm ci && npm run build)   # the collab service and the web app install a packed copy
make -C ../accounts/dev up DEV_APP=arxtic
make -C ../accounts/dev seed                        # people, a team and plans to sign in with
make -C ../accounts/dev host-collab DEV_APP=arxtic  # /collab, and its internal API
make -C ../accounts/dev host-api DEV_APP=arxtic     # the API and the worker
make -C ../accounts/dev host-spa DEV_APP=arxtic     # the web app; it proxies /api and /collab
```

The collab service reports ready once the API has migrated the database.
Without the collab service the API still starts, but documents can't be created
or opened (502 `collab-unavailable`).
After changing `packages/doc-core`, run `npm run build` there and then
`npm run doc-core:sync` in `collab/` and `spa/arxtic/`
([packages/doc-core/README.md](packages/doc-core/README.md)).

Useful commands:

| Task | Command |
|---|---|
| Main test suites | `./test.sh` (backend, frontend, collab service, stub model) |
| Backend tests | `cd backend && dotnet test` |
| Frontend lint / tests / build | `cd spa/arxtic && npm run lint && npm run format:check && npm run i18n:check && npm test -- --watch=false && npm run build` |
| doc-core lint / typecheck / tests | `cd packages/doc-core && npm run lint && npm run typecheck && npm test` |
| Collab lint / typecheck / tests | `cd collab && npm run lint && npm run typecheck && npm test` (build doc-core first; with `ARXTIC_TEST_POSTGRES` set it also runs its integration tests) |
| Connector stub tests | `cd test/connector-stub && npm test` |
| Stub model tests | `cd test/stub-model && npm test` |
| End-to-end tests | against a compose stack: [test/e2e/README.md](test/e2e/README.md) |
| AI patch eval | `dotnet run --project eval/Arxtic.Eval -- --provider stub` ([eval/README.md](eval/README.md)) |
| Assistant eval | `dotnet run --project eval/Arxtic.Eval -- --suite assistant --provider stub` ([eval/README.md](eval/README.md)) |
| Workspace answers eval | `dotnet run --project eval/Arxtic.Eval -- --suite answers --provider stub --enforce --fail-on-error` ([eval/README.md](eval/README.md)) |
| Database-backed tests | `ARXTIC_TEST_POSTGRES="Host=localhost;Port=5432;Username=arxtic;Password=arxtic" dotnet test` in `backend/` (needs a user that may create databases) |
| The full selector fuzz | `ARXTIC_FUZZ_SELECTORS=1000000 dotnet test --filter WebPageSelectorFuzzTests` in `backend/` (the default run tries 100,000 selectors; this tries the full million with the same seed) |
| Add a migration | `backend/scripts/add-migration.sh <Name>` (adds it to every DbContext whose model changed) |
| Check for missing migrations | `backend/scripts/check-migrations.sh` |
| Chart checks | see below |
| Compose smoke test | `scripts/compose-smoke.sh`, with the end-to-end stack running |

The chart checks need Helm and kubeconform. From the repository root:

```bash
for f in charts/arxtic/ci/*-values.yaml; do
  helm lint charts/arxtic --strict --values charts/arxtic/ci/base.yaml --values "$f"
  helm template arxtic charts/arxtic --namespace arxtic --values charts/arxtic/ci/base.yaml --values "$f" |
    kubeconform -strict -summary -kubernetes-version 1.33.0 -schema-location default \
      -schema-location 'https://raw.githubusercontent.com/datreeio/CRDs-catalog/3eb90d47aba8d61919d4419dd38301536e32a94b/{{.Group}}/{{.ResourceKind}}_{{.ResourceAPIVersion}}.json'
done
charts/arxtic/ci/template-assertions.sh
```

## Translations

The web app's own words are translated at runtime with Angular's `$localize` (`@angular/localize`): `src/main.ts`
picks the language and loads its catalog before the app starts (`startLanguage`), so a marked string anywhere
comes out translated. To translate text:

- In a template, mark it with `i18n` (`<h2 i18n>Starred</h2>`, `<ng-container i18n>` for text without its own
  element) and its attributes with `i18n-aria-label`, `i18n-title` or `i18n-placeholder`. Give a short word a
  meaning, which ends in `|`, when other languages have two words for it (`i18n="a document's review|"`).
- Put `&ngsp;` between two pieces that are marked apart, or the space between them is lost. It also gets lost right
  after a block's `}`: put it inside the block.
- A label with a value in it is a property: `[attr.aria-label]="text.showChanges(title)"`, with the words in the class.
  Angular drops `aria-label="Changes in {{ title }}"` once it is translated.
- In TypeScript, use `` $localize`Saved.` ``, with named placeholders: `` $localize`${n}:count: changes waiting` ``.
  A constant of a module can hold one, because the app is imported after the translations are loaded; `src/main.ts` and
  what it imports itself can't. Plurals are separate strings (`1 change waiting`, `{$count} changes waiting`).
- Run `npm run i18n:extract` in `spa/arxtic` (it rewrites `src/locale/messages.json`, the English source), add the
  new IDs to `src/locale/messages.de.json`, `messages.es.json` and `messages.fr.json`, then `npm run i18n:check`
  (CI runs it): it fails on an outdated source, a missing or stale translation, or a changed placeholder.
- The words of the shared packages come translated with them. The check says when a catalog has one of those.

Keep translations in the host's sources. Propose changes to shared sign-in, toasts, dialogs and switchers in
the shared packages' repository. Preserve document content, user-entered text and server messages.

## Pull requests

1. Fork and create a branch from `main`.
2. Keep the change focused. Add or update tests for behaviour you change.
3. Make sure `./test.sh` passes and, for packaging changes, the chart and
   compose checks above.
4. Update the docs (`docs/configuration.md` for new settings,
   `docs/CONTRACTS.md` when an interface between the parts changes).
5. Open a pull request describing what changed and why. CI runs on pushes to
   `main`, not on pull requests, so run the checks above yourself first.

Style: the backend follows the existing Clean Architecture layout and .NET
conventions; the frontend, the collab service and doc-core use the
repository's ESLint settings (`npm run lint`), and the frontend also Prettier
(`npm run format`). [CLAUDE.md](CLAUDE.md) lists the conventions in more
detail.

### Commit messages

We encourage, but don't require, [Conventional Commits](https://www.conventionalcommits.org/)
(`feat: ...`, `fix: ...`, `docs: ...`, `chore: ...`). Release notes are written
by hand in [CHANGELOG.md](CHANGELOG.md): add a line there for a change people
running Arxtic will notice.

## CI and releases

CI and publishing run on [Google Cloud Build](https://cloud.google.com/build),
from the configs in [`cloudbuild/`](cloudbuild/). The build triggers supply the
registry (`_REGISTRY`); the configs name none. Every image and chart goes to
that registry, which is private for now. `images.txt` lists the images.
`ci.yaml` is this repository's own. The other files there are copies whose
originals are in the shared packages' repository, as is the table of image
digests: a tool there brings updates of both. NuGet libraries are updated
together with the shared packages, npm libraries by Dependabot.

| Config | Runs on | Does |
|---|---|---|
| `cloudbuild/ci.yaml` | every push to `main` | what the table above runs, the images, and the end-to-end stack from them with `scripts/compose-smoke.sh` and every browser test (about 45 minutes in all). Also ShellCheck, yamllint and a scan of the whole history for secrets; reviewed findings that are none go to `.gitleaks.toml` |
| `cloudbuild/publish.yaml` | every push to `main` | the images, tagged `sha-<commit>` (the 7-character short sha) and reporting version `0.0.0-main.sha-<commit>` (the `sha-` prefix keeps it valid SemVer when the sha is all digits); it advances the `main` tag only while that commit is still the branch head |
| `cloudbuild/release.yaml` | a tag `vX.Y.Z` or `vX.Y.Z-<pre-release>` on `main` | the release (below) |

Every commit runs all checks. The final `ci-verified` step requires every
mandatory job to succeed. Only image publication skips superseded pushes.
There are no pull request builds. To try a
config before pushing, submit it by hand from the repository root with the
values its trigger would pass:

```bash
gcloud builds submit --config=cloudbuild/ci.yaml --substitutions=_TEST_COMMIT=$(git rev-parse HEAD) .
```

For hosted releases, use the deployment's reviewed tagging process. Select a commit on `main` with a successful `ci-verified`
result and a matching changelog entry. Use a new version, including an
optional pre-release suffix such as `-rc.1`.

Independent publishers with their own trigger can tag the tested commit
directly. This bypasses hosted approval. Set `VERSION` without a leading
`v` and `COMMIT` to the verified full SHA.

```bash
(
  set -eu
  tag="v${VERSION:?set VERSION}"
  git fetch origin main --tags
  git merge-base --is-ancestor "${COMMIT:?set COMMIT}" origin/main
  git show "$COMMIT:CHANGELOG.md" | grep -F "## $VERSION ("
  git tag "$tag" "$COMMIT"
  git push origin "refs/tags/$tag"
)
```

The release build checks SemVer, membership on `main` and CI verification
for the tagged commit. It publishes these artifacts with one version.

- the `arxtic-backend`, `arxtic-frontend` and `arxtic-collab` images
  (`<registry>/images/arxtic-<component>`) for `linux/amd64`,
- the Helm chart `oci://<registry>/charts/arxtic` (chart `version` and
  `appVersion` both set to the tag).

Final versions also update the `X.Y` and `latest` image tags. Pre-releases
(`-rc.N`, `-beta.N`) only publish their exact version. There is no GitHub
Release: the notes are the version's section in [CHANGELOG.md](CHANGELOG.md).
Versions follow [Semantic Versioning](https://semver.org/).

## License

By contributing, you agree that your contributions are licensed under the
[AGPL-3.0-only](LICENSE), the license of this project (see [NOTICE](NOTICE)).
