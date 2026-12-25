# Model-assisted matching and categorisation: plan

> Historical note: everything from "Principles" down to the 2026-09 addenda was written when the model host was Ollama (`OllamaEmbeddingClient`, `OllamaPairJudge`, `/api/embed`, `/api/chat`). That code was removed on 2026-10-25; those sections are kept as the record of what was measured and why. The current design is the section below.

Status: **approved. Phases 1, 2 and 3 implemented; Phase 4: taxonomy v2 approved and implemented (explicit admin apply/revert, not yet applied to your database); the classifier is implemented and ships in dry run.**

## Current state (2026-10-25)

- Backends and tasks: the FreeLLMAPI gateway serves embeddings (`bge-m3`), category predictions and search-alias translation (`mistral-small-3.1-24b` for category and translator); the cross-chain pair judge is Jev 1.13 (`typesafe/jev-1.13`) on OpenRouter (`POST api/alpha/decisions`), a yes when `noul >= 0.5`, and the score is stored on the candidate.
- Breakers and probes: one circuit breaker per backend (gateway, openrouter); while one is open, the drain job only probes that backend and skips only the job types that run on it.
- 429: deferred via `Retry-After` without spending an attempt or opening the breaker.
- Spend and telemetry: every HTTP attempt is a `ModelCalls` row (tokens, cost, no bodies; 90-day prune); `savvori.model.*` metrics; `GET /api/admin/model/status` and Admin/Mapping show breakers and spend.
- No fallback host: when a backend is down, jobs wait and the deterministic behaviour applies.
- Evidence: the 2026-10 addenda "Gateway trials 2026-10", "Jev pair judge, score and dead-letter review", "breaker and probe per backend, Retry-After deferral" and "ModelCalls, spend and metrics" at the end of this file.

## Principles (from the brief)

- The model is remote and may be down. Every model-backed feature only adds to what the app does today.
- Only background jobs call the model. Scraping, product pages, optimisation and admin actions never do.
- Everything is behind `Model:Enabled` (default `false`). Thresholds, URLs, model names and timeouts are all configuration.
- Manual decisions always win, and model decisions are reversible and carry method, score, model id and timestamp.

## What exists today (relevant facts)

- `StoreProduct` (per chain) links to canonical `Product` via `CanonicalProductId`, with `MatchStatus`, `MatchMethod` and `MatchedAt`.
- `ProductMatcher` does EAN and brand+name+size+unit tiers. It stays untouched (Tier A).
- `ScraperResultProcessor` saves products and creates canonicals. Quartz runs `StoreScrapeJob` per chain.
- Admin/Mapping already shows stats, including `ByMatchMethod`. The API is `MappingAdminController` and the page uses `SavvoriApiClient`.
- Migrations are applied at startup after a DB backup, and there is a single `InitialCreate`.

## Cross-cutting design

**Configuration** (`Model` section, bound to `ModelOptions`):
- `Enabled=false`
- `BaseUrl`, `EmbeddingModel="bge-m3"`, `JudgeModel="qwen2.5:7b-instruct"`
- `ConnectTimeoutSeconds`, `RequestTimeoutSeconds`, `BatchSize`, `MaxConcurrency`
- `Breaker:FailureThreshold`, `Breaker:CooldownSeconds`
- `Queue:MaxAttempts`, `Queue:BaseDelaySeconds`, `Queue:MaxDelaySeconds`, `Queue:ThrottleFloorSeconds` (default 30, the floor under a 429's `Retry-After`)
- Later phases add the matching and classifier thresholds, with the defaults from the brief.

**Interfaces** (in `Savvori.WebApi/Modeling`):
- `IEmbeddingClient`: `EmbedAsync(IReadOnlyList<string>) -> EmbeddingResult { vectors, modelName, modelDigest, dimension }`, plus `PingAsync`.
- `IPairJudge`: `JudgeAsync(a, b) -> JudgeVerdict { Yes | No | Unclear }`. A transport failure throws `ModelUnavailableException` and is never mapped to `No`.
- `OllamaEmbeddingClient` uses `/api/embed`. `OllamaPairJudge` uses `/api/chat` with temperature 0 and no JSON mode, and parses a one-word answer defensively (anything that isn't clearly yes or no is `Unclear`). The digest comes from `/api/tags` (the model's entry), cached for 10 minutes.
- Both go through one typed `HttpClient` with a connect timeout (`SocketsHttpHandler.ConnectTimeout`) and a total timeout. They use no standard resilience handler: the retry lives in the queue, so there are no hidden retries and none are unbounded.

**Circuit breaker** (`ModelCircuitBreaker`; since the per-backend change there is one per backend in the `ModelBreakers` singleton, see the addendum below; hand-written and small, thread-safe):
- States are Closed, Open and HalfOpen. N consecutive failures or timeouts open it.
- While Open, no calls are made. After the cool-down, one probe (`PingAsync`) runs, and success closes it.
- It takes an injected `TimeProvider` so tests can advance time.
- It is in-memory. After a restart it starts Closed and reopens after N failures. That's acceptable for a single-instance deployment.

**Job queue** (DB table `ModelJobs`): one row per unit of work.
- Columns: `Id`, `Type` (`Embed`, later `Judge`), `SubjectId`, `PayloadHash`, `Status` (Pending, Running, Done, DeadLetter), `Attempts`, `NextAttemptAt`, `LastError`, `CreatedAt`, `UpdatedAt`.
- A unique index on (`Type`, `SubjectId`, `PayloadHash`) filtered to non-Done rows makes enqueue idempotent.
- The Quartz `ModelQueueDrainJob` runs every minute and does nothing when the flag is off or the breaker is Open. It claims a small batch of due jobs, calls the client with capped concurrency, and on failure sets `NextAttemptAt` with exponential backoff and jitter. After `MaxAttempts` a job goes to DeadLetter, and an admin can requeue it.
- Running jobs stuck longer than a lease timeout are reclaimed. This covers a restart mid-batch.

**Degraded mode**: nothing blocks. Products needing embeddings are `EmbeddingPending`, the scraper saves them as today, and nothing model-dependent is accepted.

## Phase 1: Foundation and observability

Deliverables:
1. `ModelOptions`, the two interfaces, the Ollama implementations, `ModelCircuitBreaker`, and DI registration behind the flag. The real clients are always registered but nothing invokes them with the flag off; only the drain job is gated, and it exits immediately.
2. `ModelJobs` table and `ModelQueueDrainJob`. In Phase 1 the only job type is `Embed`, and the handler is a stub that has no consumer yet (see the note below).
3. `IModelStatusService` (breaker state, last success, last error, queue depth, oldest pending job, stale embeddings count), exposed at `GET /api/admin/model/status` and as a panel on Admin/Mapping. The stale count is 0 until Phase 2 adds embeddings, but the query and its tests exist now.
4. Fakes in the test project: `FakeEmbeddingClient` (deterministic hash-based vectors) and `FlakyModelClient` (simulated timeouts, 5xx, slow responses, and "down for a while" driven by `TimeProvider`).
5. Tests:
   - Scraping succeeds and stores products when the client is down or throwing.
   - The breaker opens after N failures, stays open through the cool-down, and closes after a successful probe.
   - Stale embeddings are detected (model or text-hash change) using the metadata check that Phase 2 uses.
   - Queue idempotency, backoff, and dead-lettering.
   - Ollama response parsing, including messy judge answers.

**Migration for Phase 1 (to approve before I apply it).** It creates one new table, `ModelJobs`, with the columns above and two indexes. The first is the filtered unique index for idempotency. The second is on (`Status`, `NextAttemptAt`) for draining. It doesn't touch any existing table, so it is additive and reversible with `Down()`. Existing data is unaffected. The startup path already backs up the DB before migrating. I'll generate it, show you the SQL (`dotnet ef migrations script`) and apply it only after you agree. If you'd rather not migrate in Phase 1, the alternative is to move `ModelJobs` into Phase 2's migration. Then Phase 1 would have no durable queue, and I'd advise against that.

Note on the embedding metadata: I'm putting the `Embedding` entity in Phase 2, not Phase 1, so the Phase 1 migration stays small. The staleness check is written and unit-tested against an interface in Phase 1.

## Phase 2: Embeddings and candidates (outline; detailed after Phase 1 review)

- **Storage: per `StoreProduct`, not per canonical.** The embedding describes one chain's listing text (`"{brand} {name}"`, lower-cased, brand omitted if already in the name). A canonical can be merged, split or unmerged under manual decisions, and a canonical's vector would then need recomputing and would mix texts. Per-StoreProduct vectors are stable and match how candidates are generated (nearest neighbour from a *different chain*). Table `StoreProductEmbeddings`: `StoreProductId` (PK), `Vector` (float32 BLOB), `ModelName`, `ModelDigest`, `Dimension`, `InputTextHash`, `CreatedAt`. Rows are stale when the model name or digest differs from the current one, or the hash differs from the hash of the current text.
- Watch-out from Phase 1: a `ModelResponseException` (server answers with unusable output) counts as a breaker *success*, so a model that is loaded but broken keeps the breaker closed and would dead-letter the catalogue. Phase 2 should add an alarm (e.g. dead-letter rate in the status panel) or a separate response-failure counter.
- An `EmbeddingPending` state is derived rather than stored: a StoreProduct with no fresh embedding row and a pending queue job. This avoids a status column on the hot scraping table.
- The in-memory index is a lazy `float[]` matrix (~18k x 1024 x 4 B ≈ 75 MB), L2-normalised so cosine is a dot product. It is refreshed incrementally by `Version`/`CreatedAt`. Top-8 search is brute force, filtered to other chains, and ignores rows from other models.
- A post-scrape or nightly job enqueues embed jobs for new or changed products. It then generates candidates with the size and brand filters from the brief and stores them in `MatchCandidates` (pair, cosine, `SizeKnown`, `BrandCheck`, model id). It works on whatever is embedded, so a partial catalogue gives fewer but correct candidates.
- Migration: `StoreProductEmbeddings` and `MatchCandidates`, described before applying.

## Phase 3: Tiered matching and review queue (outline)

- Tier A is unchanged. Tier B auto-accepts by cosine at 0.90 / 0.95 when the brand check passes. Tier C asks the judge in the 0.80 / 0.85 to accept-threshold band, and a failed or timed-out call leaves the pair pending. Tier D is the review queue: side-by-side listings, images, size, price, and accept / reject / different-variant buttons. Rejections are stored permanently.
- Merging never combines two canonicals that both have prices from the same chain without explicit confirmation. Groups larger than 2 are handled by merging pairwise through this same check.
- Decisions store method, score, model id and timestamp, and are reversible (unmerge restores the original canonical). Manual decisions are never overwritten by a job.
- The match report on Admin/Mapping is split by method, and a dry-run mode writes proposals to the review queue only (default on for the first run).

## Phase 4: Categories (outline)

- The first deliverable is a taxonomy v2 document only (about 12 aisles, ~80 leaves, tags for Bio / sem lactose / sem glúten, a split of broad categories, and a mapping from every current category). I'll stop there for your approval and won't migrate until you agree.
- Then: reversible label migration (old category id kept), a kNN classifier (k=7, similarity-weighted, auto-assign at ≥0.85, review queue at 0.5–0.85), the existing `CategoryMapper` kept as the degraded-mode path, and store-category strings decided once and cached per string.

## Verification and caveats

- Every phase ends with `dotnet test Savvori.sln`, with `LiveScraperTests` reported separately as the known flake.
- I can't verify against your real Ollama or your 18k-product beta data from here. Phase 1 tests use fakes and fake HTTP handlers. The real-model numbers (precision, recall, before/after match report) can only come from a run on your beta, and I'll say so in each report.
- Threshold defaults were tuned on 180 hand-labelled pairs and must be re-checked against review-queue results.

## Decisions I'll make unless you object

- The circuit breaker state is in-memory only.
- No new NuGet packages. Polly is not used for model calls, because the queue owns retries.
- New code lives in `Savvori.WebApi/Modeling/`. The entities go in `Savvori.Shared`.
- Docs (`FUNCTIONAL_REQUIREMENTS.md`, `TECHNICAL_ARCHITECTURE.md`) are updated in each phase.

## Phase 1 report (historical: Ollama removed 2026-10-25)

Commit: `feat: model backend foundation (breaker, job queue, status) behind a feature flag`.

**Verified**
- `dotnet test Savvori.sln --filter "FullyQualifiedName!~LiveScraperTests"`: 407 passed, 0 failed. `LiveScraperTests` were excluded and not run.
- 63 of those are the new modelling tests: breaker open/close/probe, guarded clients, queue idempotency/backoff/dead-letter/lease reclaim, drain job with the model down and recovering, no dead-lettering during a long outage, Ollama request/response handling and verdict parsing, stale-embedding detection, status endpoint.
- Scraping completes and stores products (auto-matched as before) while the model is down and jobs are queued.
- The `AddModelJobs` migration applied cleanly to a throwaway SQLite file (not your database): `ModelJobs` plus both indexes created, both migrations recorded in `__EFMigrationsHistory`. It is applied to the real DB by the normal startup path, after the existing backup.

**Not verified**
- No real Ollama and none of your beta data. The `/api/embed`, `/api/tags` and `/api/chat` shapes are only exercised against stub handlers, so first contact with the real server is unvalidated (including whether the model name in `/api/tags` matches `Model:EmbeddingModel` exactly, with or without `:latest`).
- The Admin/Mapping panel was compiled but not viewed in a browser.

**Before/after match report:** unchanged by design. Phase 1 touches no matching or categorisation path, and all model features are off (`Model:Enabled=false`).

**Deviations from the approved plan**
- Real Ollama clients are always registered (nothing calls them with the flag off) instead of a no-op client; only the drain job is gated.
- Model digest is read from `/api/tags`, not `/api/show` (the plan text is corrected above).
- The build regenerated the tracked `wwwroot/css/site.css` (Tailwind picked up the new panel's classes), so it is in the commit even though `.gitignore` lists it; it was already tracked before this work.

**Threshold caveat:** the defaults planned for later phases (0.90 / 0.95 accept, 0.80 / 0.85 judge band, 0.85 category auto-assign) were tuned on a small hand-labelled sample and must be re-checked against review-queue results.

**To enable:** set `Model:Enabled=true` (and check `Model:BaseUrl`) in configuration.

## Phase 2 report

**What it does.** Embeddings are stored per StoreProduct (`StoreProductEmbeddings`, float32 blob plus model name, digest, dimension, input-text hash, `EmbeddedAt`). An hourly `EmbeddingScanJob` queues idempotent embed jobs for new, changed or stale products, and the drain job (now looping in batches, one model request per `Model:BatchSize` products) embeds them. A nightly `CandidateGenerationJob` builds `MatchCandidates` from stored vectors only, so it also runs while the model is down. Nothing is matched or merged yet: that is Phase 3.

**Rules as implemented (all configurable under `Model:Candidates`).** Top-8 neighbours per product from a different chain with cosine >= 0.6, then hard filters: both sizes known means same unit class (mass / volume / count) and within 2%, otherwise the pair is rejected; either size unknown keeps the pair and marks `SizeKnown=false`. Brands: equal or token-subset is Ok; different is rejected; one missing is Ok if the other brand appears in that listing's name, otherwise `Unknown`. Pairs already on the same canonical are skipped. Each candidate stores cosine, `SizeKnown`, `BrandCheck`, model name and digest.

**Migration `AddEmbeddingsAndCandidates`.** Adds two tables (`StoreProductEmbeddings`, `MatchCandidates`) and four indexes, no changes to existing tables. Applied to a throwaway SQLite file only, together with the two earlier migrations. It is applied to the real database at next startup, after the automatic backup.

**Design decisions worth knowing**
- Stored per StoreProduct, not per canonical (reasons under Phase 2 above).
- The index serves vectors of one identity only: the identity of the most recently embedded vector. After a model or digest change the index shrinks to the recomputed vectors and grows as re-embedding proceeds: fewer candidates, never mixed-model ones.
- An empty index leaves existing candidates untouched instead of wiping them.
- The Phase 1 watch-out is addressed: a response the model sends but that is unusable is now recorded as the breaker's last error (visible in the status panel) instead of being invisible.
- Outage handling from Phase 1 applies to embed jobs unchanged: they wait without using up attempts.

**Verified.** `dotnet test Savvori.sln --filter "FullyQualifiedName!~LiveScraperTests"`: 449 passed, 0 failed (LiveScraperTests not run). The new tests cover: pure size and brand rules; scan and drain storing embeddings with full provenance and batching (10 products, batch size 4, 3 requests); idempotent scanning; text change and digest change marking embeddings stale and recomputing; obsolete jobs; model down leaves products saved and jobs pending, then recovers; dead-lettered jobs not resurrected; inactive products skipped; candidate ordering, score and flags; same-chain and low-cosine exclusion; partially embedded catalogue giving fewer correct candidates; other-model vectors never compared; regeneration removing pairs that stopped qualifying; empty index; incremental index refresh and normalisation; top-K selection.

**Not verified**
- No real embeddings or beta data, so the numbers from the prototype (candidate counts, 862 auto-accept pairs, 2,634 borderline) are not reproduced here and this phase does not change the match report: no product is matched yet, so the before/after match report is identical.
- Speed of brute-force search at 18k x 1024 was not measured. It should be tolerable for a nightly job (it runs in parallel), but check the "Candidate generation" log line and duration on the beta.
- Memory of the index (~75 MB of vectors plus overhead) is an estimate.
- The status panel additions were compiled but not viewed in a browser.

**Threshold caveat.** The defaults (0.6 minimum, top-8, 2% size tolerance) came from a small hand-labelled sample and must be re-checked on real review-queue results.

## Phase 3 report (historical: Ollama removed 2026-10-25)

**What it does.** `MatchingService` (nightly, or "Run matching now" on Admin > Match review) evaluates stored candidates in tiers. Tier A (EAN, exact brand+name+size+unit) is unchanged. Tier B: cosine >= 0.90 (both sizes known) or >= 0.95 (a size unknown) and the brand check passed: auto-accept. Tier C: from 0.80 / 0.85 up to the accept threshold, and confident pairs whose brand is unknown: a `Judge` job is queued; only an explicit judge "yes" accepts. A failed, timed-out or malformed judge call is "no decision": the candidate stays pending and the queue retries, and it is never recorded as a "no". Tier D: everything else from `ReviewMinCosine` (0.70) up, plus judge "no"/"unclear" answers and merges blocked by a safety rule, goes to the review queue. Lower pairs stay unqueued proposals.

**Safety rules.** Two canonicals that both have active prices from the same chain, or carry different EANs, are never merged automatically ("probably different packs"); the reviewer sees the warning and must tick a confirmation. A model decision never moves a manually matched product, or any product in a canonical group that contains one. Human decisions mark both products manually matched so no later job changes them. Groups of three or more merge pairwise through the same checks. Shopping list items follow the surviving canonical.

**Reversibility.** Every applied merge is stored in `MatchMerges` with a snapshot of the retired canonical, the moved products (previous canonical, status, method) and the redirected list items. Undo restores all of it and rejects the pair. Every decision stores method (`embedding-cosine`, `embedding-judge`, `manual-review`), cosine, embedding model and digest, judge model and verdict, and timestamp. Rejected and "different variant" pairs are never proposed again, and candidate regeneration never deletes or overwrites decided pairs.

**Dry run.** `Model:Matching:DryRun` defaults to **true**: Tier B and judge "yes" results become suggestions in the review queue and nothing is linked. Turn it off in configuration for the first real run; suggestions that came from the judge are applied without asking the judge again.

**Degraded mode.** With the flag off, or the breaker not closed, a matching run decides nothing and queues nothing; existing matches and categories are untouched.

**Migration `AddMatchDecisions`.** Adds seven nullable/defaulted decision columns (status, method, suggestion, judge verdict, judge model, decided-at, note) and an index to `MatchCandidates` (the Phase 2 table, empty until the first candidate run), plus the new `MatchMerges` table and index. Nothing existing is altered. Applied to a throwaway SQLite file only; the real database gets it at next startup after the automatic backup.

**Verified.** `dotnet test Savvori.sln --filter "FullyQualifiedName!~LiveScraperTests"`: all pass (LiveScraperTests not run). New tests cover the tier thresholds (and that they are configurable), dry run, degraded mode, judge yes/no/unclear, judge failure and recovery, dry-run judge suggestion applied later without re-asking, idempotent runs, stale-digest candidates, same-chain and EAN blocks with human force, manual protection (product and group), transitive groups, shopping-list redirect, full undo, undo refusal, rejected pairs never re-proposed, regeneration keeping decisions, and the review API against real SQLite (listing, accept/force/undo, reject, different-variant, 404/409, run, mapping stats). The review page renders side by side with the warning and confirmation checkbox (against a mock API).

**Before/after match report.** Not measurable here: it needs your real embeddings. Expected shape from your prototype on the full data: 862 auto-accept pairs forming 647 groups over 1,478 products, and 2,634 borderline pairs for the judge or you. Products priced by 2+ chains is now shown on Admin > Mapping and Match review so you can watch the effect; today it is 1 on the beta.

**Not verified.** Nothing was run against a real Ollama or your data; the review page was not viewed in a browser; the size of the nightly matching run on 18k products is untested. Judge "no" answers are shown in the review queue (with the verdict) rather than hidden, because a 7B judge's recall is only about 52%.

**Threshold caveat.** All defaults (0.90 / 0.95 / 0.80 / 0.85 / 0.70) were tuned on a small hand-labelled sample and should be re-checked on review-queue results before switching off the dry run.

## Phase 4 report (historical: Ollama removed 2026-10-25)

**Taxonomy v2.** Proposed as a document only: `docs/TAXONOMY_V2.md` (12 aisles, 87 categories, Bio / sem lactose / sem glúten as tags, and a mapping from each of today's 32 assignable categories, marking which are 1:1 and which split and how). **Nothing has been migrated and no category was changed.** The migration steps (additive columns, `LegacyCategoryId` kept for reversal, dry-run report first) are described in the document and wait for your approval; the "points for you to decide" at its end need your answers first.

**Classifier (implemented, works with the categories that exist today).** k=7, similarity-weighted vote over stored embeddings of categorised products. Confidence >= 0.85 auto-assign, 0.5 to 0.85 review queue, lower uncategorised (all configurable under `Model:Categories`; `MinNeighbourCosine` 0.5 stops weak neighbours from voting). It only considers products with no category, never learns from its own decisions, and skips products whose suggestion you rejected. `Model:Categories:DryRun` defaults to **true**. It decides nothing while the flag is off or the breaker is not closed, so the existing rule-based `CategoryMapper` stays the degraded-mode path and the model step only adds to it.

**Store-category strings.** Raw strings such as a store's `alimentacao` are normalised and decided once as a whole when at least 5 uncategorised products carry them and the k-NN agreement reaches the auto-assign level; that decision is cached (`CategoryStringDecisions`) and reused for later products with the same string, without re-running the vote. A string whose products disagree (as a generic `alimentacao` will) is stored as Mixed and its products are decided one by one. In dry run a whole-string proposal is offered once as "Apply to all".

**Audit and reversal.** Every decision is a `CategorySuggestions` row: method (`embedding-knn`, `string-cache`, `manual-review`), confidence, embedding model and digest, timestamps, previous category. Undo restores the previous category and rejects the suggestion.

**Migration `AddCategorySuggestions`.** Adds two new tables (`CategorySuggestions`, `CategoryStringDecisions`) and their indexes. No existing table is altered.

**Verified.** `dotnet test Savvori.sln --filter "FullyQualifiedName!~LiveScraperTests"`: all pass (LiveScraperTests not run). New tests cover: vote arithmetic, feature off and degraded mode, assignment with provenance, dry run, existing categories untouched, far-away products staying uncategorised, mixed neighbourhoods not auto-assigned, configurable thresholds, not learning from its own decisions, rejected products not re-proposed, accept / undo / refusal after a manual categorisation, whole-string decisions cached and reused, mixed strings decided per product, small strings not decided as a whole, accepting a string, and the review API against real SQLite.

**Not verified.** The 86% / 95.5% / ~98% accuracy figures from the prototype are not reproduced here (no real embeddings or beta data). The classifier has never seen real categories. Speed of the k-NN pass on about 4,000 uncategorised x 14,000 categorised products was not measured. The pages were not viewed in a browser.

**Before / after.** No categories changed yet, so the uncategorised share (shown on Admin > Mapping) is unchanged. Expected after a real run: most of the 24% uncategorised products get a prediction, about three quarters of them at the auto-assign level. That is the prototype's estimate, not a measured result.

**Coverage note.** Two classifier tests (`MixedNeighbourhood_...`, `MixedStoreString_...`) set `MinNeighbourCosine` to 0 to exercise a mixed vote, so those two branches are covered only off-default. Real bge-m3 similarities between related grocery products should sit well above the default 0.5, so the default is probably right, but that is a judgement, not a measurement.

**Boot check (done).** The real WebApi was started on a fresh database with the flag on and an unreachable model: all five migrations applied through the normal startup path, all scheduled jobs registered without errors, the status/matching/categorisation endpoints answered, real connection-refused errors opened the breaker after the configured failures with jobs left pending (none dead-lettered), and the WebApp rendered Admin > Mapping (showing "Degraded mode"), Match review and Category suggestions with HTTP 200 against the live API. Not done: viewing the pages visually, and any run against a real Ollama.

**Threshold caveat.** 0.85 / 0.5 / k=7 were tuned on a small hand-labelled sample and must be re-checked on the review queue before turning the dry run off.

**What to do next (your decisions).**
1. Answer the open points in `docs/TAXONOMY_V2.md` and approve or change the taxonomy; then I implement the additive migration and the v1 to v2 mapping (dry-run report first).
2. Deploy dark (`Model:Enabled=false`), enable it against your Ollama, let embeddings fill, look at the match dry run and the category dry run, and only then switch off `Model:Matching:DryRun` / `Model:Categories:DryRun`.

## Taxonomy v2 migration report

**Decisions received.** Aisles as proposed (Queijos in Charcutaria e Queijos, Ovos in Laticínios e Ovos), all non-food leaves kept, tags bio / sem-lactose / sem-gluten / vegan / sem-acucar.

**Built.** Explicit admin actions (Admin > Taxonomy v2): a dry-run plan per v1 category, apply, revert, tag backfill. Apply seeds 12 aisles and 87 categories as new rows with English slugs (v1 rows untouched; names are localised pt-PT/en via `ProductCategoryTranslations`), relabels products through the approved mapping with deterministic keyword rules (whole-word, accent-insensitive; unmatched splits are left uncategorised for the classifier, never guessed), keeps `Product.LegacyCategoryId`, and adds tags. Once active the category API shows the v2 tree and the scraper translates the rule mapper's v1 slug to v2 by product name. A revert restores product labels and leaves labels you set by hand alone. The classifier no longer excludes taxonomy-made labels from training (only its own).

**Migration `AddTaxonomyV2`.** Adds two nullable columns to `Products` (`LegacyCategoryId`, `CategorySource`) and two tables (`ProductTags`, `TaxonomyMigrations`). Additive. The label migration itself is NOT run by the schema migration: it happens only when you press Apply.

**Verified.** All tests pass (LiveScraperTests not run): mapping completeness (every v1 category mapped, every target exists), about 40 keyword placement cases, tag rules, plan is a dry run, apply/idempotency, revert (including hand decisions and classifier labels), scraper retargeting before and after, and the whole plan/apply/revert cycle through the API on real SQLite. **Live check** on the running app with real Ollama and 24 seeded products: the plan placed 19 of 21 products by rule or 1:1, applied, the category API showed the 12 aisles, revert restored all 21 products and the v1 tree, no errors.

**Findings from the live run (please read).**
- The classifier can only predict categories that already contain products. The new gap categories (pet food, coffee, chocolate, snacks, sun care, ...) start empty, so with few labelled examples it gave two weak suggestions (confidence about 0.5, for example a dog food product suggested as "Aves") and left the rest uncategorised. That is the classifier behaving correctly (it did not auto-assign), but it means the gap aisles will stay empty until they get a few examples.
- Hand-made v1 labels cannot be told from rule-made ones, so rules place every product of a split category.
- After a revert, a label you set by hand on a v2-only category stays but that category is not shown in the (v1) tree.

**Not verified.** No run on your real catalogue: the plan numbers on your 18k products are unknown until you open Admin > Taxonomy v2. The keyword lists were written from general Portuguese grocery vocabulary and will misplace some products; check the plan counts and a sample after applying.

**Gap seeding (added after the live run).** The new v2 categories that did not exist in v1 (pet food, coffee, tea, chocolate, snacks, nuts, spreads, sugar, frozen extras, sun care, cosmetics, kitchenware, stationery and books, baby furniture, plant drinks, beer, wine, spirits, flour and baking, legumes, energy drinks, animal accessories) get their first examples from conservative whole-word name rules that apply only to products that have no category. At apply time they run for never-categorised products and for products a split left uncategorised, marked `taxonomy-seed`; a revert puts them back to uncategorised. After the migration the scraper applies the same rules to new uncategorised products. Ambiguous words are deliberately not enough on their own ("chocolate" alone, "cola", "sem açúcar"). The plan page shows the seed counts per category before you apply.

## Bulk review (added after validating on beta)

On beta's real data the review queues held about 7,750 match suggestions and 2,850 category suggestions. Nobody needs to click through them: most are low-value (the 0.70 to 0.80 band, judge "no"). The workflow is now: spot-check a random sample, apply everything above a threshold as one background run, undo the whole run if it looks wrong. Judge answers are never bulk-applied, and `Model:Matching:AutoApplyJudgeYes` (default false) also keeps a judge "yes" out of automatic application even with dry run off, because the judge said yes to own-brand vs branded pairs. Migration `AddBulkBatches`: one table plus a `BatchId` on `MatchMerges` and `CategorySuggestions`.

## Addendum: variant guard and identical-name tier (measured on beta, 2026-09-21)

**Measurements** (hand-labelled samples, not a benchmark): merges applied at cosine >= 0.90 were about 97-98% right; a
random 45 of the pending 0.85-0.90 pairs were about 60% right, 0.80-0.85 about 35-40%. Almost every error was a
different flavour or variant with an otherwise identical name ("Ananás" vs "Limão", chocolate 70% vs 85%, "light" vs
regular, "com sal" vs "sem sal").

**Change.** `VariantGuard` compares the words two names do not share (brand, size and filler words removed, crude
plural stem). Both sides having words of their own, or either side carrying a variant marker (light, zero, proteína,
infantil, ...), is a conflict. Automatic paths (bulk apply, nightly auto-accept, judge auto-apply) refuse conflicts and
leave the pair in the queue with the reason. Manual accepts are never affected.

Bulk apply gained an optional *identical names* tier (`exactFloor`, off by default): pairs below the cosine threshold
whose names are identical once brand, size and filler words are removed (about 270 pairs between 0.80 and 0.90 on beta,
about 96% right in a 45-pair sample). It is recorded with method `embedding-exact-name`, so it is separable and undoable
like any bulk run.

**What this does not fix.** One-sided extra words that are real variants and not in the marker list ("cálcio",
"baunilha", "cebola e alho") still pass; the unflagged remainder of the 0.85-0.90 band was about 80% right, so that band
is not bulk-applied. The word lists were tuned on this one data set.

## Addendum: the dry-run switch is gone (2026-09-22)

`Model:Matching:DryRun`, `Model:Categories:DryRun` and `Model:Matching:AutoApplyJudgeYes` were removed. Sections above that
describe them are history. The model now only ever suggests:

- The matching run sorts candidates into the review queue (confident suggestions, judge jobs, review band); it never links
  anything. A judge "yes" is a suggestion like any other.
- The classifier writes suggestions only. The one thing that categorises without a fresh click is a whole store category
  you already accepted ("Apply to all"), which then applies to new products carrying the same string.
- Applying is a person's action: accept or reject per item, bulk apply (undoable in one step), or accepting a whole store
  category. Bulk apply is the only automatic-path caller of `MatchApplier` and keeps `guardVariants`.

This keeps the brief's guarantee ("a dry run is used for the first run") by making the model permanently more
conservative than a dry run, instead of a switch someone can turn on. On the beta sample the category classifier was about
28% wrong even at confidence 1.00, which is why it is never given the authority to assign on its own.

## Addendum: raw store category on StoreProduct, and a category judge (2026-09-23) (historical: Ollama removed 2026-10-25)

**`StoreProduct.Category`.** The k-NN classifier only ever saw `"{brand} {name}"` as text, which produces
confident-but-wrong suggestions when a product's name shares a word with an unrelated category (a rice cooker
suggested into "Arroz", "congelado" confused with "Gelados"). The store's own raw category text for that listing
(e.g. "Congelados") is a strong disambiguator but was never actually persisted per listing — a `StoreCategoryId`
navigation looked like it should carry this but was dead code, unpopulated by anything outside migrations. Added a
real `StoreProduct.Category` string, filled from the scraper's own category text on every scrape (create and
update). It is **not** mixed into the shared embedding used for matching: matching's cosine thresholds were
calibrated on name-only text, and each chain names categories differently, so doing that needs its own measured
experiment first, not a hunch. It is available for the categorisation side, which is where it is used below.

**Category judge.** A new `ICategoryJudge` (mirrors `IPairJudge`: same breaker wrapping, same Ollama chat
transport, `qwen2.5:7b-instruct`) checks each category suggestion before `CategoryBulkService.RunApplyAsync`
assigns it — after the deterministic `CategoryGuard` word-list filter (kept as a free first pass; the judge only
runs on what the guard lets through). A verdict of anything other than "yes" holds the suggestion back with a
note instead of assigning it, exactly like a `CategoryGuard` hit; a transport failure or malformed response does
the same (judged per suggestion, not latched for the rest of a batch, so a transient blip only holds back the
items it actually hit).

The prompt is few-shot (12 hand-picked examples spanning literal-word collisions and legitimate variants/formats
that must not be rejected). Measured against real prod `CategorySuggestions` with the exact production request
shape (`/api/chat`, same system/user message split, same one-word parse), held out from the few-shot examples:

- 27/27 (100%) of real suggestions rejected by hand at 100% confidence were correctly flagged "no".
- 39/50 (78%) of a fresh random sample of already-accepted suggestions were correctly confirmed "yes"; several of
  the "misses" turned out to be the judge catching suggestions that were wrong despite being accepted by a human
  reviewer (e.g. "Caviar de Esturjão" suggested into "Queijos"), not the judge being wrong.
- On 50 fresh, unlabeled, high-confidence pending suggestions: 29 "yes" (would auto-apply), 21 "no" (would go to
  manual review). Hand-spot-checking all 29 "yes" verdicts found no apparent false accept. The "no" side leans
  over-cautious on some legitimate cases (children's/parenting books in particular) — safe (extra manual review,
  never a wrong assignment) but leaves some real wins on the table; a future prompt iteration could tighten this
  without touching the "yes" side's precision, which is the one that actually matters for safety.

This is deliberately additive to `CategoryGuard`, not a replacement: the guard is free and catches roughly half of
real bad suggestions (anything with a literal non-food/pet/appliance word) before ever calling the model, so only
the harder, guard-blind cases pay for an Ollama round trip.

**Bug caught by CI before this reached beta.** `CategoryBulkService` initially called the judge unconditionally,
so bulk apply made a live model call even with `Model:Enabled` off — inconsistent with every other model consumer
in the pipeline. The `Testing` environment has no `Model` section (`Enabled` defaults to false), so
`Savvori.Api.Tests`' end-to-end bulk-apply test should never have touched the network at all; it happened to pass
locally because the dev machine has a route to the real Ollama host and got a real "yes", but failed on GitHub's
runner (no route) with `ModelUnavailableException`, correctly held back, and broke the test's old assumption of
guard-only apply. Fixed by gating the judge call behind `options.Value.Enabled`, matching every other consumer.

**Validated on beta (2026-09-23).** Ran a real bulk apply at 0.95 confidence against beta's live queue (16
eligible): 5 applied, 11 held back (1 by `CategoryGuard`, 10 by the judge). All 5 applied suggestions were
correct on inspection. Of the 10 judge holds, about 6 were clear correct catches (two "Bebida Alpro Soja..."
suggested into "Sumos e Néctares", a Twix chocolate snack into "Bolachas Maria e Simples", a coffee drink into
"Leite", a biscuit brand into "Bolachas Maria e Simples" and another into "Manteiga e Margarinas"), and about 4
were the known over-cautious pattern on baby-related products confirmed here for the first time on real
suggestions rather than just spot-checks (two cots/beds and a playpen correctly belonging in "Puericultura e
Mobiliário Bebé", baby wipes correctly belonging in "Fraldas e Higiene Bebé" — all wrongly held back). Batch
undone afterward to leave beta's queue as found. No false accepts observed. Next: promote to prod through the
normal pipeline (DB snapshot first).

**Follow-up: targeted fix for the baby-product/book over-caution (2026-09-23, same day).** Added 5 more few-shot
examples (a children's bed, baby wipes, and three children's/parenting books) plus a guidance sentence calling
out that baby gear and children's books are genuinely their own category even when they read unlike a plain adult
product. Measured on a dedicated held-out sample of 17 real baby/book suggestions pulled from prod (cots, a
playpen, a baby-safety mirror, a toy, and several parenting/children's books): went from 11/17 (65%) before the
fix to 13/15 (87%, after excluding the 2 items now used as few-shot examples) after. Recall on the 27 known-bad
suggestions held at 100% throughout both rounds. The fresh 50-item accepted-suggestions sample shifted a little
in both directions between rounds (39-43 out of 50 depending on the exact prompt) — normal noise from a longer
prompt nudging a handful of unrelated borderline calls, not a regression in the metric that actually matters
(nothing in either round showed a false accept). Diminishing returns are visible at this point: further few-shot
tuning trades a small number of items against each other rather than producing clean wins, so this is a
reasonable stopping point for prompt-only tuning.

## Addendum: multilingual search aliases (2026-09-23) (historical: Ollama removed 2026-10-25)

Problem: search is substring-only over vendor names, so "rice" finds nothing when every vendor writes "arroz".

**What shipped.** A new `ProductSearchAlias` table (one row per product and language: pt, en, es, fr) holds a
generic name and up to 5 keywords, plus an accent-free `SearchText` that `GET /api/products?search=` matches
against. A new `ModelJobType.Translate` job (appended to the enum, ints persist) is queued hourly by
`AliasScanJob` (`Model:Aliases:Cron`, capped by `MaxJobsPerScan`) for products with an active listing whose
`hash(name, brand, category, PromptVersion)` has no model row. `TranslateJobHandler` sends product text only,
`ProductsPerRequest` (default 8) per Ollama chat request, with a JSON-schema `format` and temperature 0, using
`Model:JudgeModel`. It goes through the same breaker and durable queue as everything else; a bad shape throws
`ModelResponseException` (retried by the queue, not a breaker failure). Bump `AliasInputs.PromptVersion` when the
prompt changes to regenerate everything.

**Deliberate exception to "the model only suggests".** Aliases are applied without a person in the loop. This is
acceptable because they are search-only: they can add a result to a search but never change what a product is,
which listings are merged, or which category it is in, and the vendor name stays what is displayed. Every row records
`Source` (`model`/`manual`), `ModelName` and `InputHash` so a person can review or override later; a `manual` row is
never overwritten. People correct them on the product detail page ("Search names": edit the comma-separated words
per language and Save, or Reset) or through `PUT/DELETE /api/products/{id}/aliases/{language}`. A correction becomes
a `manual` row (empty keywords = deliberately none); Reset removes the row and marks the product's model rows out of
date so the next scan regenerates them. A product corrected in all four languages is skipped by the scan.

**Measured on real beta products (2026-09-23, `qwen2.5:7b-instruct`, exact production request shape, 45 products
from searches for arroz, leite, queijo, atum, cerveja, fralda, gelado ...).** Response shape was valid for all 45
(0 bad batches). pt/en generic terms were good (arroz->rice, atum->tuna, cerveja->beer, detergente de loiça->dish
soap, "Leite Solar" -> sunscreen, not milk). The first prompt let brands, ingredients and mixed-language words into
the lists and produced one wrong translation ("fraldas" -> fr "poussette"); prompt v2 (1-3 keywords, own language
only, no brands/flavours/ingredients) removed most of that noise. What remains: es/fr are weaker (invented words like
"diapèses", "almoedinha"), and ingredients still occasionally leak ("Champô Mel/Cerveja" -> "shampoo with beer",
"Bolo de Arroz" -> "rice"). Invented words match nothing, so they are harmless; ingredient leaks are the false-positive
class to watch, and the per-language correction on the product page exists for them. Further prompt tuning was not
pursued (diminishing returns, as with the category judge); the next lever would be a larger model.

**Measured on beta (2026-09-23).** After the first scan, 96 products were done within 2 minutes with 0 failures, 0
dead letters, 0 empty results and every job succeeding on the first attempt: about 95 products per minute (roughly
5,700 per hour) on the PC's GPU. The initial cap of 500 jobs per scan would have taken about 35 hours to cover the
17k-product catalogue, so `MaxJobsPerScan` now defaults to 2000 (50 since 1.2.1, with a daily limit; see TECHNICAL_ARCHITECTURE.md, Daily cap fallback) (about 20 minutes of model time per hourly scan,
whole catalogue in about 9 scans). End to end on beta: alias-only searches work ("lentils" finds "Lentilhas Verdes",
"vinegar" finds "Vinagre ..."), and a save/reset on the product page round-trips through the API.

**Known false positives.** A name that shares a word with a food can pick up that food's aliases ("Leite Solar"
may get "milk"), the same class as the category keyword collisions. For search that means an odd extra result, not
a wrong identity; the prompt tells the model to use the store category to avoid it. Not measured yet: run the job
on beta and review a sample before relying on it.

**Merges.** `MatchApplier` deletes the retired canonical `Product`, so its aliases cascade away; the survivor's
aliases are unaffected. Undo recreates the product and the next scan regenerates its aliases.

## Addendum: pair judge (matching) investigation, same day — no changes shipped (historical: Ollama removed 2026-10-25)

Tried to carry the category judge's win (few-shot prompting) over to `OllamaPairJudge`. Result: **no code change**,
because nothing tested beat the existing bare 3-line prompt. Recorded here so this ground isn't retested blind.

**First measurement was wrong, then corrected.** An initial test harness omitted the `Size` field from the pair
description, unlike production's `Describe(JudgeItem)` which sends `Name | Brand | Size | Chain`. That made the
judge look badly broken (42% recall on 60 real applied matches). Adding `Size` back and re-measuring on the same
data gave the true baseline: **75% recall** (45/60) on real applied matches, **81% precision** (29/36) on real
rejected/different-variant pairs — a solid, working judge, not a broken one. Lesson: always assemble the eval
harness from the exact production request-building code, not a hand-rebuilt approximation of it.

**Few-shot prompting was tried and measurably hurt matching**, unlike categories. Adding 6-7 hand-picked examples
(mirroring the category judge's approach) dropped recall to 60% for a marginal precision gain (81%→83%). Not
shipped. The category judge's problem was a genuinely under-specified prompt; the pair judge's apparent problem
was the missing-Size measurement bug above, not the prompt itself.

**`qwen3-vl:8b` as a stronger judge: ruled out.** It's a thinking model on this Ollama deployment, and neither
`"think": false` at the request root nor a short `num_predict` suppresses its internal reasoning — the `content`
field stays empty until the model finishes thinking (which routinely exceeds 400 tokens on this prompt), so short
`num_predict` truncates before any answer and gets parsed as Unclear. Confirmed the model can eventually produce a
clean one-word `content` (verified on a trivial arithmetic prompt at `num_predict: 300`), but at production prompt
length the 93-pair eval took 4m41s (~3s/call) and still landed almost entirely on Unclear. Not practical as a
per-pair judge without a template/API change on the Ollama side (check `/api/show` for template handling of
`think` before revisiting).

**Unit-price ratio: tested, does not cleanly separate matches from non-matches.** The hypothesis (own-brand vs.
branded pairs should show a large €/kg gap) doesn't hold up on real data: positives (real matches) range up to
2.31x (driven by promo pricing and pack-size/format differences, e.g. "Queijo de Ovelha Seia Amanteigado" at 22.18
vs 9.59), while negatives (real rejects) only reach 1.59x. The distributions overlap heavily (p75 1.33x positives
vs 1.49x negatives; p90 1.47x vs 1.59x). A ratio gate at any reasonable threshold would reject real matches at
roughly the same rate it catches real non-matches. Not built.

**Low-cosine review-queue band (0.70-0.85, ~80% of the 6,961-item NeedsReview backlog, never reaches the judge)
spot-checked by eye, not a hidden recall goldmine.** The pairs here are overwhelmingly genuinely different
products that share a brand or category word (e.g. "Azeite Virgem Extra Clássico" vs "...Seleção Azeitonas
Maduras", "Fermento em Pó" vs "Gelatina em Pó de Morango", both Royal-branded). Sitting unjudged in NeedsReview is
the correct outcome for most of this band, not a bug.

**Net conclusion:** the current `OllamaPairJudge` prompt, as shipped before this investigation, is already solid
(75%/81%) and nothing tested here beat it. No code changes were made to matching as a result of this session.

## Addendum: Gateway trials 2026-10 (FreeLLMAPI vs Ollama)

Question: can the FreeLLMAPI gateway replace or back up Ollama for Savvori's four model uses? Embeddings: yes,
replace. Pair judge: no. Category judge and translator: usable as a fallback, not a replacement. The trials ran on
eval sets rebuilt from a read-only copy of the prod DB, with the Ollama `qwen2.5:7b-instruct` re-run on the same
sets as the baseline. **No Savvori code or config changed**; this section only records the results.

| use | verdict | model(s) | key numbers |
|---|---|---|---|
| embeddings | replace | `bge-m3` (also `@cf/baai/bge-m3`, `BAAI/bge-m3`) | median cosine ~1.0, min 0.9999, top-8 overlap 0.9971 (300 texts) and 0.9911 (all 20,883); 0 of 195 threshold-band crossings; backfill 20,883/20,883, 0x 429, 0x 502, ~1,859 texts/min |
| pair judge | no | `llama-3.3-70b-fp8-fast` (best gateway candidate) | recall 0.733 vs Ollama 0.833; precision 0.880 vs 0.833; determinism 1.0000 |
| category judge | fallback | `llama-3.3-70b-fp8-fast`, `mistral-small-3.1-24b` | known-bad rejected 0.967 vs Ollama 0.933; accepted yes 0.96 vs 0.86; baby/books yes 0.941 vs 0.765 (llama) |
| translator | fallback | `mistral-small-3.1-24b` | strict json_schema 45/45, equal to Ollama; llama-3.3-70b 21/45; `auto:context-1m` 0/45 |

Rules applied literally: Replace = at least the Ollama re-run on every metric, determinism >= 98%, and for
embeddings the backfill finished. Fallback = within 5 percentage points, or for embeddings the equivalence trial
passed. Otherwise no. Caveats: the embeddings 98% clause rests on indirect evidence (no repeat-run determinism
trial was kept); category and translator determinism were not run, so neither is granted Replace. Never use `auto`
for embeddings (3072-d vectors) and never use `auto:context-1m` as a judge (pair determinism 0.2396).

**Saved eval sets** (seed 20261023; ids are GUID strings). The id lists live in the dev hub workspace
`savvori-gateway-trials` under `trials/sets/`, not in this repo, and the prod export is not kept.

- `embed300`: 300
- `pair_pos`: 60
- `pair_neg`: 36 (MatchCandidates Status 5, the only rejected status in prod)
- `cat_known_bad`: 30
- `cat_accepted`: 50
- `cat_babybooks`: 17
- `translator45`: 45

**Trial 7 proposal (ops), nothing changed on the gateway or in Savvori:**

- Give Savvori its own gateway key with caps, separate from the shared one (120 requests per window): about 60 per
  window for embeddings (the backfill ran ~58 requests/min at batch 32) and a small separate cap of about 20 for chat.
- Pin `bge-m3` for embeddings (or an explicit provider id), never `auto`. For chat pin an explicit model (e.g.
  `mistral-small-3.1-24b` for the translator), never `auto:context-1m`.
- Today the breaker opens after 5 failures with a 300 s cooldown and `Queue.MaxAttempts` is 8. 5xx and 404 map to
  `ModelUnavailableException` (breaker failure); 429 maps to `ModelResponseException`, which resets the breaker
  counter and spends one of the job's 8 attempts. `Retry-After` is not read anywhere.
- Read `Retry-After` on 429 and defer the job without spending an attempt and without opening the breaker; keep 502,
  timeouts and 404 as breaker failures.
- With free-tier models that return 429 for hours, use a capped fallback (Ollama first, gateway when the PC is off)
  to avoid burning attempts.

Outcome (2026-10-25): the verdicts above (fallback for category and translator, no for pair) were superseded: the migration shipped embeddings, category and translator on the gateway with `mistral-small-3.1-24b`, and the pair judge on Jev at .5, with no Ollama fallback. See hub `trials/REPORT.md`.

## Addendum: Jev pair judge, score and dead-letter review (2026-10-24)

The pair judge is now Jev (`typesafe/jev-1.13`) on OpenRouter, `POST api/alpha/decisions`, replacing the Ollama `/api/chat` judge (`OllamaClients.cs` is deleted). A "noul" question returns a probability in 0..1; at or above `Matching:PairJudgeThreshold` (default 0.5) is a yes, otherwise a no; Jev never answers "unclear". `IPairJudge.JudgeAsync` returns a `PairJudgement` (verdict, raw score, usage) and the raw score is stored in `MatchCandidates.JudgeScore` (migration `AddJudgeScore`). The review list returns it and can be sorted by it (`sort=score`). A judge job that dead-letters moves its pair to the review list with no verdict and no score (`Note` says the judge failed), instead of leaving it pending. `PairJudgement.Usage` (tokens, cost, resolved model, request id) is captured but not stored yet; it is the hook for the ModelCalls table.

## Addendum: breaker and probe per backend, Retry-After deferral

- One circuit breaker per backend (`ModelBreakers`: Gateway for Embed, Translate and the category judge; OpenRouter for the Jev pair judge and Judge jobs). An outage of one no longer stops the other. `MatchingService` and `CategoryClassifier` degrade on the Gateway breaker (they need stored gateway embeddings); the status endpoint still reports the Gateway breaker only.
- One probe per backend, run by the drain job while that backend's breaker is open: Gateway `GET models` (through the shared throttle, so it counts toward the per-IP limit), OpenRouter `GET /api/v1/key`. The drain job claims only job types whose backend breaker is closed; a backend that was open at the start of a run is probed and not drained in that same run.
- A 429 is a deferral, not a failure: the job goes back to Pending without spending an attempt and the breaker is untouched (a half-open probe slot is released via `ReleaseProbe`). Quota (`quota_exceeded`): wait `max(Retry-After, floor)`, up to 31 days, no jitter or progression. Routing and Proxy: `max(Retry-After, 30 s floor)` doubled per consecutive deferral of that job (in memory, `ThrottleTracker`), with up to 25% jitter, capped at `Queue:MaxDelaySeconds` (1 h), because the gateway's `retryAtMs` is only the soonest cooldown anywhere. A throttled backend stops for the rest of the run (its other claimed jobs are put back with the same wait); the other backend keeps draining.
- Telemetry: `savvori.model.breaker.open` carries a `backend` tag (`gateway`, `openrouter`).

## Addendum: ModelCalls, spend and metrics

- Table `ModelCalls` (migration `AddModelCalls`): one row per model HTTP attempt (a proxy-429 retry written as its own `Throttled` row, then the final result). Columns: `Id`, `At` (UTC), `Backend` (`gateway`|`openrouter`), `Task` (`embed`|`category`|`translate`|`pair`|`probe`), `Model` (the configured model, replaced by the resolved id when the reply carries one), `Status` (`Ok`|`Throttled`|`Unavailable`|`Error`), `HttpStatus`, `LatencyMs`, `Items` (embed: texts in the batch; translate: products; chat and pair: 1; probe: 0), `PromptTokens`, `CompletionTokens`, `CostUsd`. No request or response body is ever stored. The index on `At` serves the prune and the sums.
- Where the numbers come from: Jev's reply `usage.input_tokens`, `usage.output_tokens` and `usage.cost` (USD per request) and its resolved `model`; gateway chat replies `usage.prompt_tokens` / `completion_tokens`, embeddings `usage.prompt_tokens`. The gateway has no cost, so an Ok gateway call is recorded with cost 0. Status mapping: 2xx with a parsed body = Ok; 429 = Throttled; transport error, timeout, 5xx, 404 or a cut-off body = Unavailable; other 4xx, malformed JSON or an empty body = Error.
- `IModelCallRecorder` (singleton, writes through a fresh scope per row) never throws into the call: a failed write is logged at Warning and swallowed. Metrics are emitted before the write, so they do not depend on the database. Clients get a `ModelCallContext` (backend, task, model, items) and pass it to `ModelHttp`.
- Prune: rows older than 90 days are deleted at the start of the queue drain, at most once per 24 hours.
- Instruments (meter `Savvori.Model`, tags `backend`, `task`, `model`, `status` unless noted): `savvori.model.calls`, `savvori.model.call.duration` (ms), `savvori.model.tokens` (extra tag `kind` = `prompt`|`completion`), `savvori.model.cost` (USD, only when above zero), `savvori.model.throttled` (429s), and `savvori.model.deferred` (tags `backend`, `kind` = `quota`|`routing`|`proxy`; once per deferred job set in the drain).
- Status (`GET /api/admin/model/status`): `Breakers[]` (backend, state, failures, retry time, last error; the flat `BreakerState`... fields remain and describe the Gateway breaker), `CategoryModel`, `PairJudgeModel`, `TranslatorModel` (replacing `JudgeModel`), `EmbeddingModel`, `SpendTodayUsd`, `Spend30dUsd` and `SpendByTask[]` (task, today, 30 days, calls over 30 days; every row counts, probes and failed attempts included).
- Admin card (`Admin/Mapping`): one breaker badge per backend, a line with the four task models, and a "Model spend" block with today / last 30 days and a per-task table.
