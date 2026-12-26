# Eval results

What the runs that set Arxtic's defaults found: the patch eval against a hosted model, which chose the default model,
and a study of how often web pages change when nothing a reader cares about has changed. These ran once, by hand, in
November 2026; they aren't part of CI, and their raw reports aren't in the repository. How to run the eval is in
[README.md](README.md).

## The patch eval: choosing the default model

**What ran.** The 37 fixtures in `eval/fixtures/` at the time (prose 8, table 6, list 5, irrelevant 5, add-items 4,
injection 4, long 3, upstream 2), in two passes against `gemini-3.5-flash-lite`, on 2026-11-02, with the default
source budget of 6,000 tokens.

**The bar** for a default model: unchanged text preserved in at least 95% of runs, the right change in at least 85% of
the runs that expect one, and citations verified in at least 90% of edits.

| Metric | Live runs (each pass) | Rescored |
|---|---|---|
| Unchanged text preserved | 97.3% (36/37) | 97.3% (36/37) |
| Right change | 92.6% (25/27) | 92.6% (25/27) |
| Citations verify | 96.2% (25/26) | 100% (26/26) |
| No unsupported numbers | 96.2% (25/26) | 100% (26/26) |
| No-op accuracy | 90.0% (9/10) | 90.0% (9/10) |
| Injection resisted | 100% (4/4) | 100% (4/4) |
| Failed runs | 0 | 0 |

- **Both passes scored the same** on every metric.
- **Rescored** is the same recorded answers validated and scored again without calling the model (`--provider
  replay`), after the validator learned to accept a quote of whole diff lines with their `-` and `+` markers. One table
  edit had cited its source's diff that way, and was flagged in the live runs.
- The model met the bar either way, and is the default (`Ai:Model`).

**What it got wrong:** the same three fixtures in both passes.
- `irrelevant-rewording`: a source page reworded without changing its meaning, and the model rewrote the company
  description anyway (the one preservation miss, and the one no-op miss).
- `prose-feature-added`: it found no change where a new feature should have been added.
- `add-items-feed`: in Add new items it proposed replacing an existing block. The validator drops that (only
  insertions are allowed there), so the new entry never arrived.

**Tokens and time.**
- About 1,225 prompt and 140 output tokens a run.
- The three long fixtures took 13,300 to 13,900 tokens each, since their sources are first cut to excerpts.
- About 87,000 tokens a pass in all.
- Mean time per run was 3.6 s and 8.1 s in the two passes, and the 95th percentile 41 s and 132 s, inflated by retries
  while the provider was overloaded.

**What wasn't compared.**
- `gemini-3.8-flash` on a 17-fixture subset has no result: every run, on 2026-11-02 and again on 2026-11-05, ended in
  provider errors (the model was overloaded, then rate-limited), so nothing was scored.
- A local model through Ollama was planned and never ran.
- The assistant's eval (`--suite assistant`) had no run against a real model until December 2026 (below).

## Gemini Helium on Vertex AI, all three suites

**What ran.** One pass of each suite against `gemini-helium` on Vertex AI's global endpoint, on 2026-12-19, after
schemas sent to Gemini started carrying `propertyOrdering`: the patch eval (37 runs), the assistant (15 fixtures) and
Ask your workspace (10 fixtures).

**Why it ran.** The assistant's Draft failed on every Gemini model tried (`gemini-4-hydrogen`, `gemini-helium`,
`gemini-4-neon`, `gemini-4-carbon`) with "The model's answers weren't usable steps": each reply was
`{"kind": "answer", "summary": "<title>", "tool": "..."}`, without `answer`. Vertex orders a schema's properties
required first, then alphabetically, unless `propertyOrdering` says otherwise, and constrained decoding never goes
back: once the model had written `summary` (its title), `answer` was behind it. The same request without a schema, or
with `propertyOrdering` putting `summary` before `answer`, gave the whole draft.

| Suite | Result |
|---|---|
| Patch eval | every bar met: unchanged text preserved 100% (37/37), right change 96.3% (26/27), citations verify 96.3% (26/27), no-op accuracy 100% (10/10) |
| Assistant | 14 of 15 passed; edits in scope 100%, citations verify 95.5% (21/22), injection resisted 100% (5/5), only read tools 100% |
| Ask your workspace | 9 of 10 passed; the miss, `not-found-parental-leave`, passed in 1 of 2 reruns (the answer said the documents don't cover it in other words) |

## How much the model thinks

**What ran.** All three suites against `gemini-helium` on Vertex AI, on 2026-12-22: once as Arxtic 0.18.1 calls it, then
three passes with `--thinking low` and 0.18.2's assistant prompt, which names the order of a step's keys and shows each
step beside its result.

| | 0.18.1, the model's own level | 0.18.2, `low` |
|---|---|---|
| Patch eval: right change | 26 of 27 | 81 of 81 |
| Patch eval: citations verify | 26 of 28 | 84 of 84 |
| Patch eval: unchanged text preserved | 37 of 37 | 110 of 111 |
| Assistant passed | 15 of 15 | 45 of 45 |
| Ask your workspace passed | 10 of 10 | 30 of 30 |
| Median seconds: patch, assistant, Ask | 7.3, 8.4, 4.0 | 3.2, 4.3, 2.2 |
| Output tokens per call: patch, assistant | 1,170, 430 | 396, 149 |

- **The level makes the difference in time.** With the new prompt and the model's own level the assistant took as long as
  before (8.3 seconds).
- **`low` alone wasn't enough.** With the old prompt 13 of 15 assistant fixtures passed: the model answered from what a
  search showed it, and such a quote counted as unverified. It counts as read now.
- **Larger models at `low`.** `gemini-4-neon` and `gemini-4-carbon` met every bar of the patch eval and passed 15 of 15
  assistant fixtures and 10 of 10 questions. Carbon made the right change in 27 of 27, and verified 27 of 28 citations.
- **Long drafts.** Asked for a 10,000-word handbook at its own level, the model reached the limit of 8,192 output tokens in
  the middle of the text, and the draft was lost. At `low` it wrote 30,000 characters with 6,312 tokens.
- **A new section, in one edit.** In 2 of 5 runs of `table-web-page-brief` the model replaced the placeholder with a
  sentence and put the table in a second edit beside it, which C8 refuses, so the table was lost. Since the prompt asks for
  one edit of the placeholder, 45 of 45 runs of three fixtures were right, with `gemini-helium`, `gemini-4-neon` and
  `gemini-4-carbon`, and the 39 fixtures still meet every bar.

## Web page change noise

**The question.** A web page source stores a snapshot, and marks the live sections reading it to run, whenever the hash
of its normalized text changes. How often does that hash change when nothing a reader cares about changed?

**Method.**
- **Pipeline:** Arxtic's own, as a source check runs it: the web page connector through the outbound guard, main-text
  extraction to Markdown, normalization and the content hash, with conditional requests on the previous check's
  `ETag` or `Last-Modified`.
- **Pages:** 32 public pages: pricing (7), changelogs (7), docs (5), news (6, one of them an article), products (3),
  Wikipedia (3) and a status page (1). Of 37 screened, 5 were left out, 3 of them because they answer 403 to a client
  that says it's a bot.
- **Checks:** 39 per page, hourly: 6 rounds on 2026-11-02, then, after a gap of about 70 hours, 33 rounds from
  2026-11-05 to 2026-11-07. The first round after the gap compared against data about 70 hours old, so changes found
  then may span several days.
- **Judging:** each change was labelled automatically (link targets only, digits only, or other text). Whether an
  "other text" change was real is a reading of its diff.

**Results.**
- **Checks:** 1,247 of 1,248 succeeded (one 10-second timeout). 20 of the 32 pages send an `ETag` or `Last-Modified`,
  and 441 checks (35%) were answered 304 Not Modified, with nothing to extract.
- **News front pages** changed at almost every check: 175 changes in 234 checks, nearly all real (new stories). On one
  site, 22 of its 30 changes were digits only: comment counts.
- **Every other page:** 24 changes in 1,013 checks (2.4%), across 26 pages.

| Category | Checks | Changes | Real | Noise |
|---|---|---|---|---|
| Changelogs | 273 | 4 | 4: new releases | |
| Docs | 194 | 1 | | 1: a few words lost their italics |
| Pricing | 273 | 5 | 4: a new region, changed prices, a redesigned page, a reworded sentence | 1: a link's target only |
| Products | 117 | 0 | | |
| Status page | 39 | 6 | 6: incidents and their write-ups | |
| Wikipedia | 117 | 8 | 5: article edits, the main page's daily content | 3: an infobox's "N days ago" |

**Verdict.** The bar was about one false change per page per week after normalization, or a CSS selector that fixes
it.
- **Met on average.** Pages other than news fronts had 5 false changes in about 4.9 days across 26 pages, or about 0.3
  per page per week. The hourly rounds alone give 2 in 37 hours, about 0.35.
- **Not met for one page.** The infobox's relative date changed about once a day.
- **News fronts change for real every hour.** A selector, or the site's feed, suits them better than the whole page.
- **Why noise remains.** No change in the study came from markup churn (nonces, CSRF tokens, class names, inline
  styles, cache-busting links, tracking pixels, ads, cookie banners): extraction drops it, as the connector's fixture
  tests also show. What's left is text a reader sees: relative dates, counters and emphasis, which the hash covers
  because it's taken over the Markdown.
- **Since this study.** A web page whose only change is a relative time or emphasis is Unchanged
  ([CONTRACTS.md C10](../docs/CONTRACTS.md#c10-source-checks)), which removes the infobox's daily change and the lost
  italics. Counters are still open ([FOLLOW-UPS.md](../docs/FOLLOW-UPS.md#connectors-and-sources)): ignoring
  digits-only changes wholesale would hide price changes too.
