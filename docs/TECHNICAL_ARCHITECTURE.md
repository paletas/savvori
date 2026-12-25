# Technical Architecture: Savvori MVP

## Overview
Savvori is an ASP.NET Core minimal API (.NET 10) that helps users find the cheapest way to fill their grocery shopping lists by comparing prices across major Portuguese supermarket chains. The MVP supports shopping lists (single-user, no authentication), automatic price discovery via web scraping, location-based store lookup, and shopping list optimization.

## High-Level Architecture
- **Web API:** ASP.NET Core minimal API with no authentication (intended for a trusted single-user network). Exposes all business logic as REST endpoints. Uses Quartz.NET for background scraping jobs (twice daily).
- **Data Storage:** SQLite (via Entity Framework Core). Database file defaults to `data/savvori.db` (`ConnectionStrings:savvori`); migrations are applied at startup. `decimal` properties are mapped to REAL so ordering/aggregates work in SQLite.
- **Product Data:** Populated via dedicated per-store web scrapers, normalised and upserted by a shared processor.
- **Location Services:** Portuguese postal code resolution via geoapi.pt; Haversine distance for nearby store lookup.
- **Testing:** xUnit (`tests/Savvori.Web.Tests`).
- **Orchestration/Development:** .NET Aspire 13.x for local development. Run with `aspire run` from the repo root. The AppHost (`Savvori.AppHost`) starts the Web API and Web App. OpenTelemetry, health checks, and service discovery are provided by `Savvori.ServiceDefaults`.
- **HTTP Resilience:** `Microsoft.Extensions.Http.Resilience` (replaces deprecated `Polly.Extensions.Http`) wired via `ServiceDefaults` for all HttpClients.

## Key Components

### 1. Access Model
- There are no user accounts and no authentication. All endpoints and pages (including admin) are open, so deploy only on a trusted network or behind a reverse proxy that provides its own access control.

### 2. Shopping Lists
- ShoppingList entity: id, name, created/updated timestamps
- ShoppingListItem entity: id, shoppingListId, productId, quantity
- CRUD endpoints for shopping lists and items (Web API)

### 3. Product Catalog & Price Discovery
- Product entity: id, name, brand, category, normalizedName, size, unit
- Store entity: id, chainSlug, name, latitude, longitude
- ProductPrice entity: id, productId, storeId, price, lastUpdated
- Product catalog is populated/updated by background scraping jobs (Quartz.NET, twice daily)
- Modular scraper design for easy addition of new store connectors
- Price history retained per product/store combination

### 4. Web App (Frontend)
- **Framework:** Razor Pages (`src/Savvori.WebApp`), .NET 10
- **Styling:** TailwindCSS v4 + DaisyUI v5. CSS built from `wwwroot/css/input.css` via `npm run build:css` (MSBuild target runs automatically before every build; skipped in CI via `$(CI) != 'true'`). Generated `site.css` is git-ignored.
- **Interactivity:** HTMX v2.0.4 (CDN) for in-page dynamic updates. No full-page reloads for search/filtering. Key patterns:
  - Product search: `hx-get="/Products?handler=Search"` with 400 ms debounce → HTML fragment
  - Shopping list product search: `hx-get="/ShoppingLists/Detail?…&handler=SearchProducts"` → rows fragment with IAntiforgery token
  - Admin scraping dashboard: `hx-trigger="every 30s"` auto-refresh via `_ScrapingStatusTable` partial
- **API communication:** `SavvoriApiClient` typed HttpClient (registered via DI). Wraps all 28+ Web API endpoints. Base address resolved from Aspire service discovery keys (`services:webapi:https:0` / `services:webapi:http:0`); falls back to `http://localhost:5000`. All methods handle exceptions gracefully (log + return null/empty).
- **Pages implemented:**

| Section | Pages |
|---------|-------|
| Public | Home (`/`), Products browse + detail, Categories (tree + products), Stores (postal code search) |
| Shopping lists | Index (create/rename/delete), Detail (item management, product search), Optimize (results + comparison matrix) |
| Admin | Dashboard, Scraping jobs (status grid + per-chain detail + manual trigger) |

- **Admin area:** Lives under `Pages/Admin/` with its own `_AdminLayout.cshtml` (DaisyUI drawer sidebar). Not access-restricted (no authentication).
- **Service defaults:** `builder.AddServiceDefaults()` + `app.MapDefaultEndpoints()` wired in for OpenTelemetry, health checks, and resilience. `AddStandardResilienceHandler()` applied to the `SavvoriApiClient` HttpClient.

### 5. Scraper Infrastructure
- `IStoreScraper` interface — contract for all store-specific scrapers
- `BaseHttpScraper` — shared HTTP client with Polly v8 retry policy and AngleSharp HTML parsing
- `ScraperResultProcessor` — normalises raw scraper output and upserts products/prices into the database
- `StoreScrapeJob` — Quartz.NET job that runs all registered scrapers; scheduled twice daily
- Live progress: scrapers call `BaseHttpScraper.ReportProgress`/`ReportKeyDone` (throttled); `StoreScrapeJob` persists snapshots and a keep-alive heartbeat (`Scraping:HeartbeatSeconds`, default 15) through short separate scopes (`ScrapeProgressWriter`). `GET /api/admin/scraping/status` adds `progress` for Running jobs (total, `totalIsEstimate` when taken from the last healthy run, ETA from average rate, `stalled` when the heartbeat is older than `Scraping:StalledAfterSeconds`, default 60). Progress columns are nulled when the run ends.

**Store scrapers:**

| Chain | Technology | Notes |
|-------|-----------|-------|
| Continente | SFCC HTML tiles | Categories from the sitemap, second-level pages of every section except `marcas` (a section's "todos" page when it has one, grocery sections first), see Continente discovery below; `.product-tile` paging stepped by the tiles actually served, `destaques` excluded, coverage checked per listing |
| Pingo Doce | SFCC `Search-Show?cgid=…&format=ajax` HTML | Sections come from the category sitemap (27 sections, minus `as-nossas-marcas` and `promocoes`) with section ids read from the site menu (one extra page); no hard-coded id list |
| Auchan | SFCC + `data-gtm` JSON attribute | "All products" root listing paged by `start=` only (24 per page, about 57,562 items); coverage checked against the declared total; 6 h wall-clock limit |
| Lidl | JSON search API (`/q/api/search`) | Empty query lists the whole assortment (food and non-food), paged by `offset`/`fetchsize` until `numFound` via `PagingGuard`; keeps every item with a price; base price parsed from `1 kg = 2,95` text. Strict `Accept: application/json` returns 406 |

**Continente discovery:** categories come from the sitemap (`sitemap_index.xml`, the `categor*` sitemap without `refinement`). Every top-level section is walked except `marcas` (brand pages repeat products): second-level category pages, or only the section's "todos" page where it has one; grocery sections (`supermercado`, `bebe`, `animais`, `beleza`) go first. Pages are HTML (`/<path>/?start=N&sz=48&srule=Continente`, `.product-tile`). There is no fixed category list and no fallback list: a discovery failure ends the run as Failed and nothing is marked stale. Sitemap capture of 2026-10-26 (2134 URLs): supermercado 641, cultura-e-lazer 370, casa-e-jardim 358, marcas 263, animais 111, oportunidades 84, beleza 82, bebe 78, destaques 71, negocios 45, presentes 10, folhetos-pesquisa 6, novidades 3, garrafeira 3, brinquedos-e-jogos 3, and 1 each for verao, sugestoes-continente, singles-day, mercearia, cyber-monday, black-friday.

#### Request spacing and stop rules
Requests go one at a time, at least 2 s apart (`BaseHttpScraper.RequestSpacing`). The first 403, 429 or bot challenge stops the run at once, with no retry, and the run ends Degraded.

#### Coverage and discovery failure
Coverage is checked per listing (a category or the root listing), counting only non-overlapping listings: a listing nested inside another counted listing is not added again. A listing that returns under 80% of its declared total gets an advisory warning naming the worst listings (not every one); it changes no status on its own. A run in which every outcome found zero products (no listing returned products) is Degraded. A category-discovery failure (Continente, Pingo Doce) ends the run as Failed, uses no fallback list, and marks nothing stale.

#### Loop detection and bounds
Paging is guarded by `PagingGuard` instead of page caps, and it counts raw tiles/items served by the page, not the products kept after filtering. Where the site declares a total, a category ends at an empty page or when the served count reaches the total; a short page alone does not end it, because the next page may still hold items. Where the site declares no total, a category ends at an empty page. It ends early, with a warning and a `StopReason`, when a page repeats the previous page, a page brings nothing new, the site ignores the offset, or paging runs past the declared total plus one page (past 500 pages where no total is declared). Continente advances `start=` by the number of tiles the page actually served (35 per page with `sz=48`), not by the requested size, so no tile is skipped. Continente's `destaques` section is excluded from discovery (it repeats products from other sections). The limits are a temporary backstop that a normal run never reaches: request ceiling Lidl 15, Pingo Doce 2,000, Continente 8,000, Auchan 7,200; wall clock Continente 8 h, Auchan 6 h, all other chains 4 h. They are to be tuned to 1.5x the measured beta run after the first clean run. Any loop or bound trip adds a warning and skips stale marking for the whole run.

#### Accepted robots.txt risk
Continente and Pingo Doce robots.txt disallow query-string category URLs (see Site structure below), and they offer no other way to list a category. The scrapers keep polite paging of those category pages: serial, at least 2 s between requests, and a stop on the first 403, 429 or challenge. The risk that the site blocks the scraper's IP is accepted (decision 2026-10-27); stopping on the first block limits it. Lidl uses an endpoint robots.txt allows, and Auchan uses only the allowed `start=` URLs (its `pesquisa?q=` search is disallowed and is not used).

**Site structure (probe 2026-10-26):** Continente: robots.txt disallows query-string URLs (`/*?start=`, `/*?sz`, `/*?srule=`, `*q=*`, `/*?cgid`), no Crawl-delay; the category sitemap has 2134 `<loc>`, the product sitemap index lists 6 parts (part 1 has 20000 `<loc>`, the others were not fetched); category pages show totals such as supermercado 24146, mercearia 5435, limpeza 2055, animais/todos 2227, beleza/rosto 405, bebe/alimentacao 236, and cultura-e-lazer 33273. Lidl: robots.txt does not disallow `/q/api/search`; the empty query reports numFound 218 (Mercearia e Frescos 130, the rest non-food), the product sitemap has 487 `<loc>` including non-orderable pages. Auchan: robots.txt disallows `/pesquisa?q=*` (the scraper's `/pt/pesquisa?q=` does not match it literally); `pesquisa?cgid=root` reports 57,562 results at 24 per page, the two product sitemaps hold 34366 + 29413 = 63779 `<loc>`, the category sitemap 8688, alimentacao shows 9,033, and an empty or wildcard search returns no results. Pingo Doce: robots.txt disallows `/*?cgid=*`, `/*?start=*`, `/*?sz=*` and `Search-ShowAjax`; the product sitemaps hold 11448 + 4711 = 16159 `<loc>`, the category sitemap (sitemap_2) 547, and no totals are available from allowed URLs.

**Scrape health:** each run's per-target outcomes (`ScrapeOutcome`) are persisted in `ScrapingRunOutcomes` (pruned) and judged by the pure `ScrapeHealthEvaluator`. The verdict is binary on structure: `Failed`, `Redirected`, `Blocked`, `NoTiles` or `MissingFields` outcomes, a failed canary or a failed category discovery make the run `Degraded`; a `Recovered` outcome or an added warning makes it `CompletedWithWarnings`; otherwise `Completed`. A product-count drop is advisory only (`DropRatio` is recorded, `LowCountOnly_IsCompleted`). `Failed` is reserved for a job that threw. Before scraping, each scraper runs a canary (`ProbeAsync`); a failed canary skips the scrape and the run is `Degraded`. Failed targets get one end-of-run re-attempt (`ReattemptAsync`). `BaseHttpScraper` retries are bounded (`MaxRetryAttempts = 3`) and cover `HttpRequestException`, 5xx/408, empty 200 bodies and per-attempt 30 s timeouts (`TimeoutRejectedException`, e.g. a stalled response body); every retry goes through the same spacing and request-ceiling accounting, and the canary uses this same path (no canary-specific retry). The scraper HTTP clients enable gzip/deflate/brotli decompression (`SocketsHttpHandler.AutomaticDecompression`), so `Accept-Encoding` is sent and large category pages (~3.4 MB uncompressed) transfer compressed. The scraper detects redirects and bot challenges.

**Outcome details.**

- A `ContentPage` outcome (a category URL that serves a landing/campaign page with no product list, or a vendor page with no listing; Continente's counterless empty pages and Pingo Doce's seasonal sections with an empty first page and no site total) is expected, is not retried by `ReattemptAsync` and does not make a run Degraded on its own; a run in which every outcome found zero products does.
- Health reasons stored on the job are bounded: the first 10 reasons, then "and N more", capped at 1,000 characters.
- Each `ScrapingRunOutcomes` row carries a `StopReason` (why paging ended: empty page, total reached, a loop or a bound, or why the target failed or the run halted; at most 300 characters), shown as the "Stop reason" column on the admin scraping detail page; it is blank where there is nothing to report.
- `PreviousHealthyCount` (on the job) is the scraped product count (`ProductsScraped`) of the last healthy run of that chain (`Completed` or `CompletedWithWarnings`); it is the baseline for the advisory `DropRatio` and is not the size of the catalogue (inactive and not-yet-stale products are not in it).
- The robots.txt and polite-paging risk above applies to the longer Continente and Auchan runs: the wall-clock limits keep one run bounded, and the first 403/429 still stops it.

Stale handling is gated by health: products unseen after a healthy run are deactivated only after the grace window (3 days, Lidl 14, `ScrapingChainConfig.EffectiveGraceDays`); a Degraded run does not start grace and deactivates nothing. `POST /api/admin/scraping/reactivate-recent` backfills products inside the window.

Telemetry (`ScrapingTelemetry`, `ScrapingTelemetrySampler`): gauges `savvori.scraping.run.health`, `savvori.scraping.drop_ratio`, `savvori.scraping.last_run_age_hours`, `savvori.scraping.stale_skipped.consecutive`; counters include `savvori.scraping.stale_marking.skipped`, `products.deactivated`, `http.responses`, `discovery.fallback`, `canary.failed` and `blocked`. The HomeLab Grafana alert rules (group `savvori`: degraded, failed, missed, stale-skipped-repeat, deactivation-spike, blocked) are committed in HomeLab only, not yet applied.

Chains dropped from `Scraping:Chains` are pruned at startup by `StoreChainSeeder`: deleted if they have no data, otherwise deactivated. Minipreço (domain gone), Intermarché (DataDome bot protection) and Mercadona (no Portuguese online shop) were removed on this basis.

### 6. Product Normalization
- `ProductNormalizer` class responsible for:
  - Size/unit extraction (e.g., `1L`, `500g`, `6x1.5L`)
  - Text normalization: lowercase, strip diacritics/accents
  - Brand extraction from product name

### 6a. Category Taxonomy & Product Matching
- `CategoryTaxonomy` / `CategorySeeder` define and seed a canonical category tree, independent of each store's own category labels.
- `CategoryMapper.MapToSlug(rawCategory)` maps a scraped/raw category string to a canonical category slug.
- `ProductMatcher` links a scraped `StoreProduct` to a canonical `Product` in tiers: Tier 1 by EAN, Tier 2 by brand + normalized name + size/unit; unmatched products are flagged (`MatchStatus.Unmatched`/`Failed`) rather than auto-created.
- `MappingAdminController` (`/api/admin/mapping/*`) exposes mapping statistics, uncategorized products, unmapped category strings, and store-product match status, plus repair actions: `backfill-categories` (re-runs `CategoryMapper` over uncategorized products), `rematch` (re-runs Tier 1/2 matching over unmatched/failed store products), and manual per-item category/canonical-product assignment.
- Web App: `Pages/Admin/Mapping/Index.cshtml` provides an admin UI over this same API for reviewing and repairing mappings.

### 6b. Remote Model Backend (feature-flagged, off by default)

Optional model-assisted matching/categorisation runs against a remote, unreliable server (the FreeLLMAPI gateway and OpenRouter, see below). Design rules: the model is only ever called from background jobs; scraping, pages, optimisation and admin actions never depend on it; deterministic matching stays first.

- `Modeling/` in `Savvori.WebApi`: `IEmbeddingClient` / `IPairJudge` (tasks per backend: embeddings (`bge-m3`), category predictions and search-alias translation (both `mistral-small-3.1-24b`) go through the FreeLLMAPI gateway; the pair judge is Jev, `typesafe/jev-1.13`, on OpenRouter `api/alpha/decisions`: its "same" score `noul` at or above `Matching:PairJudgeThreshold` (default 0.5) is a yes, below is a no, and `IPairJudge` returns a `PairJudgement` with the raw score), configured under `Model:*` (base URL, model names, timeouts, breaker and queue settings). `Model:Enabled` defaults to `false`.
- `ModelCircuitBreaker`: opens after N consecutive transport failures, refuses calls during a cool-down, then lets one probe through. There is one per backend (`ModelBreakers`: Gateway, OpenRouter), so an outage of one does not stop the other; the `savvori.model.breaker.open` gauge has a `backend` tag. A 429 leaves the breaker unchanged (and frees a half-open probe slot). All clients are wrapped by it (`BreakerEmbeddingClient`, `BreakerPairJudge`). Malformed responses do not count as outages.
- `ModelJobs` table + `ModelQueueDrainJob` (Quartz, every `Model:Queue:PollSeconds`): idempotent durable queue, exponential backoff with jitter, dead-letter after `MaxAttempts`. While the breaker is open, jobs are deferred without consuming attempts, so an outage never dead-letters healthy work. While a backend's breaker is open the drain job only probes that backend (Gateway `GET models` through the shared throttle, OpenRouter `GET /api/v1/key`) and skips only the job types that run on it. A 429 defers the job without spending an attempt or tripping the breaker (Quota: until the reset, up to 31 days; Routing/Proxy: `Retry-After` with a `Model:Queue:ThrottleFloorSeconds` floor of 30 s, jitter and doubling per consecutive deferral, capped at 1 h) and stops that backend for the rest of the run.
- `ModelCalls` table + `IModelCallRecorder`: one row per model HTTP attempt (backend, task, model, status, HTTP status, latency, items, tokens, cost; never bodies), pruned after 90 days at most once per 24 h at drain start. Jev cost comes from the reply's `usage.cost`; the gateway has none (recorded as 0). Telemetry: `savvori.model.calls|call.duration|tokens|cost|throttled|deferred` with tags `backend`, `task`, `model`, `status` (`deferred`: `backend`, `kind`). The model status endpoint reports `Breakers[]`, the three task models, `SpendTodayUsd`, `Spend30dUsd` and `SpendByTask`. Details: `docs/MODEL_MATCHING_PLAN.md`.
- The model HTTP client opts out of the ServiceDefaults standard resilience handler (retries belong to the queue; timeouts to `Model:ConnectTimeoutSeconds` / `RequestTimeoutSeconds`).
- Stored embeddings (Phase 2) must record model name, digest, dimension and input-text hash; `EmbeddingFreshness.IsStale` decides when to recompute.
- Embeddings (Phase 2): `StoreProductEmbeddings` holds one float32 vector per StoreProduct with model name, digest, dimension, input-text hash and `EmbeddedAt`. `EmbeddingScanJob` (hourly) queues idempotent `Embed` jobs for missing/stale products; `EmbedJobHandler` embeds them in batches. Stale = model name/digest or exact input text changed; a dead-lettered job is not re-queued by the scan.
- `EmbeddingIndex`: in-memory brute-force index over active products, refreshed incrementally; only vectors of one model identity (the newest embedded) are served, so vectors from different models are never compared. The nightly jobs and the admin runs hold a lease (`EmbeddingIndex.Acquire()`); after the last run ends the index is dropped and the memory compacted, and the next run reloads it in full (about 434 MiB stays free for the API in between). The watermark advances only after a complete load, so an interrupted load is read again.
- `MatchCandidates` (Phase 2): unapplied proposals for cross-chain pairs. `CandidateGenerationJob` (nightly, needs no model call) takes each product's top-K neighbours from other chains above `Model:Candidates:MinCosine`, then applies hard filters (size within tolerance and same unit class when both known; brand conflict rejected; unknown size/brand kept and flagged) and skips pairs already on one canonical. Nothing is linked or merged.
- Tiered matching (Phase 3): Tier A (EAN, exact brand+name+size+unit) is unchanged and needs no model. `MatchingService` (nightly `MatchingJob`, or "Run matching now") evaluates stored candidates: Tier B marks pairs as confident suggestions by cosine (0.90 sizes known / 0.95 size unknown, brand check must be Ok); Tier C queues `Judge` jobs for the band below (0.80 / 0.85), and a judge "yes" is only a suggestion and the raw `JudgeScore` is stored on the candidate; a failed or timed-out judge call is "no decision" and is retried, and once the job dead-letters the pair goes to the review queue with no verdict or score; Tier D (uncertain, judge "no"/"unclear") goes to the review queue. Nothing runs while the flag is off or the breaker is not closed. The run never links anything: every merge is a human action through `MatchApplier` (accept, or bulk apply, which passes `guardVariants` so `VariantGuard` can refuse different variants).
- `MatchApplier` links products safely and reversibly: it never merges canonicals that both have active prices from the same chain or carry different EANs unless a human forces it, never moves manually matched products for a job, redirects shopping list items to the surviving canonical, deletes the retired canonical only after snapshotting it in `MatchMerges`, and can undo (recreates the canonical, restores products, list items and statuses, and rejects the pair). Rejected and "different variant" pairs are stored and never proposed again; candidate regeneration never deletes decided pairs. Method labels on store products: `embedding-cosine`, `embedding-judge`, `manual-review`.
- Category classifier (Phase 4): `CategoryClassifier` (nightly `CategoryClassifierJob`, or "Run classifier now") predicts categories for products that have NONE by k-NN (k=7, similarity-weighted vote) over stored embeddings of categorised products; existing labels are never touched and the classifier never learns from its own decisions. Confidence >= 0.85 is a confident suggestion, 0.5 to 0.85 goes to the review queue, lower stays uncategorised; nothing is assigned by the run itself. Raw store-category strings (for example `alimentacao`) are proposed as a whole when at least `MinStringSupport` uncategorised products carry them and agreement reaches the confident level; once you accept the proposal ("Apply to all") the decision is cached in `CategoryStringDecisions` and reused for new products, and heterogeneous strings are marked Mixed so products are decided one by one. Every decision is a `CategorySuggestions` row (method, confidence, model, digest, timestamp, previous category) and is undoable. It decides nothing while the flag is off or the breaker is not closed, so the rule-based `CategoryMapper` stays the degraded-mode path. The taxonomy v2 migration itself is NOT done: see `docs/TAXONOMY_V2.md`.
- Taxonomy v2 (`Scraping/TaxonomyV2*.cs`, `TaxonomyMigrationService`): explicit, reversible admin action. `GET /api/admin/taxonomy/plan` is a dry run; `POST /apply` seeds the 12 aisles / 87 categories as new rows with English slugs (v1 rows untouched), relabels products through the approved v1->v2 mapping (deterministic keyword rules; anything unmatched is left uncategorised for the classifier), keeps `Product.LegacyCategoryId`, and backfills tags (`ProductTags`: bio, sem-lactose, sem-gluten, vegan, sem-acucar; rules only, never the model); `POST /revert` restores v1 labels but keeps labels you set by hand. Category names are localised: `ProductCategory.Name` is pt-PT and `ProductCategoryTranslations` holds English; the API resolves `?lang=` or `Accept-Language` (pt/en, fallback pt), and the web app forwards the browser language. Once active, `/api/categories` shows the v2 tree and the scraper translates the rule-based mapper's v1 slug to a v2 category using the product name. Tags for new products are added after each scrape.
- Bulk review (`BulkOperations.cs`): you never have to click through the queues. Admin > Match review / Category suggestions have a "Bulk apply" tab: pick a threshold, spot-check a random sample (client-side tally, not saved), then apply every eligible item as ONE background run (`BulkBatches`; one bulk run at a time; a restart marks an unfinished run failed) and undo the whole run in one step. Matches: only the confident cosine tier (`embedding-cosine`, brand confirmed, no safety note) is eligible; judge answers never are. Categories: per-product predictions at or above the threshold, never overwriting an existing category. An undone run puts items back in the queue (nothing is rejected). `Model:Matching:AutoApplyJudgeYes` (default false) keeps a judge "yes" in the review queue even when dry run is off.
- Observability: `GET /api/admin/model/status` and a panel on Admin/Mapping. Plan and later phases: `docs/MODEL_MATCHING_PLAN.md`.
- Compute threads and diagnostics: the two cosine loops (candidate generation, category classifier) run on dedicated background threads (`BoundedParallel`, threads named `savvori-model-compute-<n>`), never on the request thread pool, so the API keeps answering during the nightly jobs. `Model:Compute:MaxParallelism` caps them (default half the CPUs, at least 1), `Model:Compute:BlockSize` (default 512) is how many rows of neighbours are held at once, and `Model:Compute:SaveBatchSize` (default 500) is the candidate save chunk (all chunks in one transaction). `Diagnostics:SlowRequestMs` (default 2000) sets the slow-request warning and `Diagnostics:HeartbeatSeconds` (default 60) the heartbeat interval. Three log lines show what the runtime was doing: `Model job {Job} started` / `finished in {DurationMs} ms` / `failed after {DurationMs} ms` (`ModelRunTracker`, the five tracked jobs), `Embedding index released: {Entries} entries, working set A -> B MB, heap A -> B MB, compaction N ms` and `Embedding index kept: {Users} other run(s) still using it` (`EmbeddingIndex`, after each run), `Runtime heartbeat: pool queue ..., GC pause ..., heap ..., working set ..., active jobs ...` (`ModelRuntimeHeartbeat`, own thread, only while a tracked job runs) and `Slow request {Method} {Path} answered {StatusCode} in {DurationMs} ms` (`SlowRequestLoggingMiddleware`, path only).

### Daily cap fallback

Cloudflare's free allowance is a daily neuron cap that resets at 00:00 UTC. The translator recognises both ways the gateway reports it and can use a second model until the reset.

- **Cap signals.** A call too large for what is left of the cap is HTTP 400 with `code` `provider_rejected_request` and a message naming the `neuron budget`; `ModelHttp` turns it into a Quota throttle until 00:02 UTC (other 400s are unchanged). A used-up cap is a 429 with `Retry-After`.
- **Cooldown.** `FallbackProductTranslator` puts the primary model in cooldown until the next 00:02 UTC after a Quota throttle, and for the `Retry-After` (never past 00:02 UTC) after another throttle of 10 minutes or more. The cooldown is in memory, so a restart costs one primary call.
- **Fallback.** While cooling, translation uses `Model:Aliases:FallbackModel` (empty by default: jobs wait for the reset). `ProductSearchAlias.ModelName` records which model answered. The category judge gets the cap mapping and no fallback.
- **Pacing.** `FallbackPacer` caps the fallback at `FallbackMaxRequestsPerMinute` in any 60 s and `FallbackMaxRequestsPerDay` per UTC day; the day count is read from `ModelCalls` after a restart. Cap, cooldown and pacing refusals are throttles: the job is deferred and no attempt is counted.
- **Requeue.** `TranslateRequeueJob` (Quartz, `Model:Requeue:Cron`, default 00:10) gives up to `TranslateDailyLimit` Translate dead letters that died before `DeadBefore` a new set of attempts, oldest first. It is off while either is unset. It skips the day with more than `MaxRecentDeadLetters` (5) new dead letters in 24 h, or with that many translate jobs already pending as the daily limit. Counter `savvori.model.requeue`, tag `outcome` (`requeued`, `skipped-recent`, `skipped-backlog`, `none-left`).
- **Environment names.** `Model__Aliases__FallbackModel`, `Model__Aliases__FallbackMaxTokens` (1500), `Model__Aliases__FallbackMaxRequestsPerMinute` (1), `Model__Aliases__FallbackMaxRequestsPerDay` (15), `Model__Aliases__MaxTokens` (2048, primary), `Model__Aliases__MaxJobsPerScan` (50), `Model__Aliases__MaxJobsPerDay` (200), `Model__Requeue__TranslateDailyLimit` (0), `Model__Requeue__DeadBefore`. The pair judge's queueing has the same cap-before-skip pattern as the old alias scan; it is not fixed.

Alias scan order: the scan queues renamed (already translated) products first, then the newest listings first, and skips a product whose job for the same input is waiting, running or dead-lettered before it counts towards `MaxJobsPerScan`. `MaxJobsPerDay` bounds the translate jobs it creates per UTC day (requeued jobs not counted). Until 1.2.1 the cap was applied first, in table order, so dead-lettered products filled the head of the list and in 2026-12 the scan all but stopped queueing.

Resume after a throttle: the drain job hands the translator a group of jobs that takes several calls, and each answered call is stored at once. A job whose product already has a model row with the job's input hash in every language a person has not written is completed without a call, so a group stopped part-way by a throttle, or by a crash between storing and completing, sends only the products still missing. The primary cools down until 00:02 UTC after a Quota throttle and only for the `Retry-After` (never past 00:02 UTC) after a long rate limit; a fallback whose day is used up also waits until 00:02 UTC.

Fallback failure: a failing fallback defers the job, so it costs no attempt, no dead letter and no breaker failure. A rejected request (a 4xx other than 429) or an unusable answer turns the fallback off until 00:02 UTC and jobs wait for the primary; an unavailable fallback (timeout, 5xx, 404) turns it off for 10 minutes. Errors from the primary are handled as without a fallback.

Strict schema: every object in the translator's answer schema has `additionalProperties: false` and requires every property; the schema is not part of the alias input hash, so changing it re-translates nothing.

### 7. Location Services
- `ILocationService` / `GeoApiLocationService`
- Integrates with [geoapi.pt](https://geo.iotech.pt) (free, no auth): `GET https://geo.iotech.pt/cp/{postalCode}?json=1`
- Coordinate results cached with `IMemoryCache` (TTL: 24 h)
- Haversine formula used to compute distance between user coordinates and store locations
- Default search radius: 15 km (configurable)

### 8. Price Optimization Engine
- `IShoppingOptimizer` / `ShoppingOptimizer`
- Four optimization modes:
  - **`cheapest-total`** — splits the list across stores to minimize total spend
  - **`cheapest-store`** — finds the single best store for the entire list
  - **`balanced`** — balances cost savings vs. trip convenience; switches to cheapest-total only when savings exceed a configurable threshold (default: €2.00, passed via `?threshold=`)
  - **`compare`** — returns a full price matrix (all stores × all items) for user-side comparison
- Per-item alternative product suggestions: sorted by price ascending, up to 3 shown

## API Endpoints


### Products
- `GET /api/products?search=&category=&page=` – Search/browse product catalog. Language-agnostic and relevance-ordered (`Services/ProductSearchQuery.cs`, `Services/SearchGlossary.cs`): the folded query is split into words (longest glossary phrase first), words are ANDed, and each glossary word is ORed with its EN/PT equivalents ("rice" = "arroz"), matched as whole words on the name and alias text; other words match as substrings. Order is name-starts-with, then word match, then the rest, then name and id (stable paging); it is all in SQL. Also matches brand and `ProductSearchAliases.SearchText` (accent-free per-language keywords; the term is folded with `ProductNormalizer.Normalize` for that comparison). No model call on the request path.
- `GET /api/products/{id}` – Product details with prices across all stores
- `GET /api/products/{id}/aliases` – Per-language search names (pt, en, es, fr) with source (`model`/`manual`); `PUT …/aliases/{language}` `{keywords}` stores a manual correction; `DELETE …/aliases/{language}` resets it (the model regenerates on the next scan)
- `GET /api/products/{id}/alternatives` – Alternative product suggestions (up to 3, sorted by price ascending)
- `GET /api/products/{id}/pricehistory` – Historical price data

### Stores & Locations
- `GET /api/stores` – List all store chains
- `GET /api/stores/{chainSlug}/locations` – Physical locations for a store chain
- `GET /api/stores/nearby?postalCode=&radiusKm=` – Stores near a Portuguese postal code (default radius: 15 km)
- `GET /api/stores/geocode?postalCode=` – Resolve Portuguese postal code to coordinates via geoapi.pt

### Categories
- `GET /api/categories` – Full category tree
- `GET /api/categories/{idOrSlug}/products` – Products in a category

### Shopping Lists
- `GET /api/shoppinglists` – List user's shopping lists
- `POST /api/shoppinglists` – Create shopping list
- `PUT /api/shoppinglists/{id}` – Update shopping list
- `DELETE /api/shoppinglists/{id}` – Delete shopping list
- `POST /api/shoppinglists/{id}/items` – Add item to list
- `DELETE /api/shoppinglists/{id}/items/{itemId}` – Remove item
- `GET /api/shoppinglists/{id}/optimize?mode={mode}&threshold=2.00` – Optimize list (modes: `cheapest-total`, `cheapest-store`, `balanced`, `compare`)

### Admin — Scraping
- `GET /api/admin/scraping/status` – Current status of all scraping jobs
- `POST /api/admin/scraping/trigger/{chainSlug}` – Manually trigger a scrape for a store chain
- `POST /api/admin/scraping/reactivate-recent?apply=false|true` – Re-activate products last scraped within each chain's grace window (dry run unless `apply=true`)
- The Scraping pages show `Warnings` and `Degraded` run badges; the Admin home page shows a "Scraping degraded" banner for chains whose last run is Degraded.

### Admin — Match Review
- `GET /api/admin/matching/bulk/preview?minCosine=&sample=` | `POST .../bulk/apply?minCosine=` (202, background) | `GET .../bulk/batches` | `POST .../bulk/batches/{id}/undo`; the same four under `/api/admin/categorisation/bulk/...` with `minConfidence`.
- `GET /api/admin/matching/summary` — candidates by status, applied by method, products priced by 2+ chains.
- `GET /api/admin/matching/review?filter=all|suggested|blocked|judge|applied&sort=default|score&page=` — side-by-side listings (image, size, price) with cosine, flags, judge verdict and raw `JudgeScore` (`sort=score` lists scored pairs first, highest first), safety warning.
- `POST /api/admin/matching/candidates/{id}/accept?force=` | `reject` | `different-variant` | `undo` — human decisions (always win).
- `POST /api/admin/matching/run` — evaluate stored candidates now; makes no model call.

### Admin — Category Suggestions
- `GET /api/admin/categorisation/summary` | `review?filter=suggested|applied` | `strings` — counts, review queue, whole-string proposals.
- `POST /api/admin/categorisation/suggestions/{id}/accept|reject|undo`, `POST .../strings/{id}/accept|reject`, `POST .../run`.

### Admin — Taxonomy v2
- Taxonomy v2 is applied at startup on a database that has never had it (`Program.cs`; a revert is not re-applied on restart) and the seed rules are re-run on products with no category at every start. API: `GET /api/admin/taxonomy/plan` (dry run) | `POST /api/admin/taxonomy/revert` | `POST /api/admin/taxonomy/reseed` | `POST /api/admin/taxonomy/backfill-tags` | `POST /api/admin/taxonomy/apply` (only after a revert). No admin page.

### Admin — Model Backend
- `GET /api/admin/model/status` — per-backend breaker state (gateway, openrouter), the task models, spend (today, last 30 days, per task), last success/error, queue depth, oldest pending job, dead-lettered and stale-embedding counts (never calls the model).
- `POST /api/admin/model/requeue-dead-letters` — gives dead-lettered jobs a fresh attempt budget.

### Admin — Category & Product Mapping
- `GET /api/admin/mapping/stats` – Aggregate category/match statistics
- `GET /api/admin/mapping/uncategorized-products?page=&pageSize=` – Canonical products with no category
- `GET /api/admin/mapping/unmapped-categories` – Distinct raw category strings with no canonical mapping, with a suggested slug
- `GET /api/admin/mapping/store-products?status=&chainSlug=&page=&pageSize=` – Store products filtered by match status/chain
- `POST /api/admin/mapping/backfill-categories` – Re-run `CategoryMapper` over uncategorized products
- `POST /api/admin/mapping/rematch?chainSlug=` – Re-run Tier 1/2 matching over unmatched/failed store products
- `GET /api/admin/mapping/match-report` – Cross-store matching baseline (totals, histogram, multi-chain canonicals, no-size/EAN counts, by match method)
- `POST /api/admin/mapping/recompute-sizes?chainSlug=&dryRun=` – Re-derive size/unit for existing store products from stored names + latest unit price
- `PUT /api/admin/mapping/products/{id}/category` – Manually assign a category to a product
- `PUT /api/admin/mapping/store-products/{id}/canonical` – Manually link a store product to a canonical product

## Security & Privacy
- No authentication: every API endpoint and page is open. Run only on a trusted network or behind a reverse proxy that enforces access control.
- No personal data is stored.

## Extensibility
- New stores can be added by implementing `IStoreScraper` and registering it with DI
- Product and price models are store-agnostic
- Optimization modes are pluggable via `IShoppingOptimizer`

## Testing

- **Test projects:** `tests/Savvori.Api.Tests` (integration tests against `Savvori.WebApi` via `WebApplicationFactory`), `tests/Savvori.Web.Tests` (unit tests covering `Savvori.WebApi` and `Savvori.WebApp`), `tests/Savvori.E2E.Tests` (end-to-end tests against `Savvori.WebApp`). All three use xUnit v3 (`xunit.v3` 4.x) running on Microsoft.Testing.Platform, NSubstitute v6, EF Core InMemory (unit tests) and shared in-memory SQLite (API integration tests).
- **Coverage areas:** scraper correctness (per-chain), price normaliser, category mapping/matching, shopping optimizer (all 4 modes), location service, `SavvoriApiClient`, admin mapping/scraping endpoints, full web app page flows (shopping lists, admin).
- **Scrape health tests** (`tests/Savvori.Web.Tests`): `ScrapeHealthEvaluatorTests`, `StaleGraceTests`, `StoreScrapeJobTests`, `BaseHttpScraperRetryTests`, `CanaryTests`, `ReattemptTests`, `ContinenteDiscoveryTests`, `ScrapingTelemetryTests`, and `Modeling/CandidateInactiveTests`.
- **Total tests:** ~390 across the three projects, all passing except `LiveScraperTests` (in `Savvori.Web.Tests`), which make real HTTP calls to live grocery-store websites and are expected to be slow/flaky independent of code changes.
- **Running tests:** `dotnet test Savvori.sln` runs all three projects via the unified `dotnet test` MTP mode (enabled by the `test.runner` section in `global.json` — required because `xunit.v3` 4.x no longer supports the legacy VSTest bridge on .NET 10 SDK+). Run a single project with `dotnet test tests/<Project>/<Project>.csproj`, or a single test with `--filter "FullyQualifiedName~ClassName.MethodName"`.
- **Dependency note:** `Quartz` is pinned to the 3.x line (not 4.0) because `Quartz.Extensions.Hosting` has no 4.x-compatible release yet; bumping `Quartz` alone without `Quartz.Extensions.Hosting` breaks the `IJob.Execute` contract and `AddQuartzHostedService` resolution.

## Open Questions / Decisions
- [x] Which DBMS to use? → SQLite (single-user homelab deployment; previously PostgreSQL)
- [x] Authentication? → None (single-user homelab deployment; previously JWT + cookies)
- [x] How to schedule and run background jobs? → Quartz.NET jobs in Web API
- [x] Will the MVP have a web frontend? → Yes, Razor Pages web app (implemented — TailwindCSS v4, DaisyUI v5, HTMX)
- [x] How to orchestrate/deploy? → .NET Aspire for local/dev; container images published to GHCR for the homelab (see *Container images*)
- [x] How does the WebApp talk to the WebApi? → Typed `SavvoriApiClient` HttpClient with Aspire service discovery

---

This document describes the technical architecture for the Savvori project. Update as implementation progresses.

## Container images & CI/CD

`.github/workflows/build.yml` runs the tests (excluding `Category=Live`) and builds two images, `ghcr.io/paletas/savvori-webapi` and `ghcr.io/paletas/savvori-webapp` (`Dockerfile.webapi`, `Dockerfile.webapp`):

| Branch | Tags |
|---|---|
| `develop` | `beta`, `beta-<sha>` |
| `main` | `latest`, `sha-<sha>` |
| manual dispatch | `branch-<name>`, `branch-<name>-<sha>` |

Pull requests build the images without pushing.

**Data safety.** The SQLite database is never inside an image. `savvori-webapi` reads `ConnectionStrings__savvori=Data Source=/data/savvori.db`; mount a host folder or volume at `/data`. Beta and production must use different data folders. On startup, if migrations are pending against an existing database, `DatabaseBackup` writes a consistent `VACUUM INTO` snapshot to `/data/backups/` (last 10 kept) before migrating.

**Runtime config.** `savvori-webapp` finds the API via `services__webapi__http__0=http://<api-host>:8080`. TLS is expected to be terminated by a reverse proxy: forwarded headers are honoured and HTTPS redirection is disabled in the image (`HttpsRedirection__Enabled=false`).
