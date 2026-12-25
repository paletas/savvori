namespace Savvori.WebApi.Modeling;

/// <summary>Configuration for the remote model backends (gateway + OpenRouter, "Model" section). Everything defaults to off/safe.</summary>
public sealed class ModelOptions
{
    public const string SectionName = "Model";

    /// <summary>Master feature flag. When false no model call is ever made and the drain job does nothing.</summary>
    public bool Enabled { get; set; }
    /// <summary>The FreeLLMAPI gateway: embeddings, category judge, translator.</summary>
    public GatewayOptions Gateway { get; set; } = new();
    /// <summary>OpenRouter: the pair judge.</summary>
    public OpenRouterOptions OpenRouter { get; set; } = new();
    /// <summary>Embedding model id on the gateway.</summary>
    public string EmbeddingModel { get; set; } = "bge-m3";
    /// <summary>Category-judge model id on the gateway.</summary>
    public string CategoryModel { get; set; } = "mistral-small-3.1-24b";
    /// <summary>Translator model id on the gateway.</summary>
    public string TranslatorModel { get; set; } = "mistral-small-3.1-24b";
    /// <summary>Pair-judge model id on OpenRouter.</summary>
    public string PairJudgeModel { get; set; } = "typesafe/jev-1.13";
    public int ConnectTimeoutSeconds { get; set; } = 5;
    public int RequestTimeoutSeconds { get; set; } = 60;
    /// <summary>Texts per embedding request, and jobs claimed per drain run.</summary>
    public int BatchSize { get; set; } = 32;
    public int MaxConcurrency { get; set; } = 2;
    public BreakerOptions Breaker { get; set; } = new();
    public QueueOptions Queue { get; set; } = new();
    public ScanOptions Scan { get; set; } = new();
    public CandidateOptions Candidates { get; set; } = new();
    public ComputeOptions Compute { get; set; } = new();
    public MatchingOptions Matching { get; set; } = new();
    public CategoryOptions Categories { get; set; } = new();
    public AliasOptions Aliases { get; set; } = new();
    public RequeueOptions Requeue { get; set; } = new();

    public sealed class BreakerOptions
    {
        public int FailureThreshold { get; set; } = 5;
        public int CooldownSeconds { get; set; } = 300;
    }

    public sealed class QueueOptions
    {
        public int PollSeconds { get; set; } = 60;
        public int MaxAttempts { get; set; } = 8;
        public int BaseDelaySeconds { get; set; } = 30;
        public int MaxDelaySeconds { get; set; } = 3600;
        /// <summary>Shortest deferral after a 429, in seconds; Retry-After is a lower bound and this is the floor under it.</summary>
        public int ThrottleFloorSeconds { get; set; } = 30;
        public int LeaseSeconds { get; set; } = 600;
        /// <summary>Upper bound on claim-process cycles per drain run, so one run cannot go on forever.</summary>
        public int MaxBatchesPerRun { get; set; } = 50;
    }

    public sealed class ScanOptions
    {
        /// <summary>Quartz cron for finding products that need (re-)embedding.</summary>
        public string Cron { get; set; } = "0 15 * * * ?";
    }

    public sealed class AliasOptions
    {
        /// <summary>Quartz cron for finding products that need search aliases (needs no model call).</summary>
        public string Cron { get; set; } = "0 40 * * * ?";
        /// <summary>Products per translator request.</summary>
        public int ProductsPerRequest { get; set; } = 8;
        /// <summary>Cap on jobs queued per scan, so one run over a big catalogue cannot flood the model.</summary>
        public int MaxJobsPerScan { get; set; } = 50;
        /// <summary>Cap on translate jobs the scan queues per UTC day (requeued jobs not counted), so a released backlog cannot use up the daily Cloudflare cap.</summary>
        public int MaxJobsPerDay { get; set; } = 200;
        /// <summary>max_tokens of a request to the primary translator model.</summary>
        public int MaxTokens { get; set; } = 2048;
        /// <summary>Gateway model id used while the primary is in cap cooldown; empty = none (jobs wait for the reset).</summary>
        public string FallbackModel { get; set; } = "";
        public int FallbackMaxTokens { get; set; } = 1500;
        public int FallbackMaxRequestsPerMinute { get; set; } = 1;
        public int FallbackMaxRequestsPerDay { get; set; } = 15;
    }

    public sealed class RequeueOptions
    {
        /// <summary>Old Translate dead letters requeued per day; 0 = off.</summary>
        public int TranslateDailyLimit { get; set; }
        /// <summary>Only jobs that died before this (UTC) are requeued; unset = off.</summary>
        public DateTime? DeadBefore { get; set; }
        /// <summary>Quartz cron for the requeue.</summary>
        public string Cron { get; set; } = "0 10 0 * * ?";
        /// <summary>With more Translate dead letters than this in the last 24 hours, the day is skipped.</summary>
        public int MaxRecentDeadLetters { get; set; } = 5;
    }

    public sealed class CategoryOptions
    {
        public string Cron { get; set; } = "0 0 4 * * ?";
        /// <summary>Nearest labelled neighbours per listing.</summary>
        public int K { get; set; } = 7;
        /// <summary>A prediction at or above this similarity-weighted vote share counts as confident (a whole store category is proposed only at this level). Nothing is assigned by the model on its own.</summary>
        public double AutoAssignConfidence { get; set; } = 0.85;
        /// <summary>From here up to the confident level goes to the review queue; lower stays uncategorised.</summary>
        public double ReviewMinConfidence { get; set; } = 0.5;
        /// <summary>Neighbours less similar than this do not vote.</summary>
        public double MinNeighbourCosine { get; set; } = 0.5;
        /// <summary>A raw store-category string is decided as a whole only with at least this many uncategorised products.</summary>
        public int MinStringSupport { get; set; } = 5;
    }

    public sealed class MatchingOptions
    {
        public string Cron { get; set; } = "0 45 3 * * ?";
        /// <summary>Tier B (confident): suggested for one-click bulk apply at or above this cosine when both sizes are known. The model never links anything by itself.</summary>
        public double AcceptCosineSizeKnown { get; set; } = 0.90;
        /// <summary>Tier B (confident) at or above this cosine when a size is unknown.</summary>
        public double AcceptCosineSizeUnknown { get; set; } = 0.95;
        /// <summary>Tier C: ask the judge from this cosine up (size known) to the accept threshold.</summary>
        public double JudgeLowerSizeKnown { get; set; } = 0.80;
        public double JudgeLowerSizeUnknown { get; set; } = 0.85;
        /// <summary>Below the judge band, pairs from this cosine up go to the review queue; lower ones just stay proposals.</summary>
        public double ReviewMinCosine { get; set; } = 0.70;
        /// <summary>Tier B (confident) needs the brand check to have positively passed (Ok), not merely "unknown".</summary>
        public bool AutoAcceptRequiresBrandOk { get; set; } = true;
        /// <summary>Cap on judge requests queued per matching run, so the first run cannot flood the model.</summary>
        public int MaxJudgeJobsPerRun { get; set; } = 1000;
        /// <summary>Jev "same" score (noul) at or above this counts as a yes.</summary>
        public double PairJudgeThreshold { get; set; } = 0.5;
    }

    public sealed class CandidateOptions
    {
        /// <summary>Quartz cron for candidate-pair generation (needs no model call, only stored embeddings).</summary>
        public string Cron { get; set; } = "0 30 3 * * ?";
        public double MinCosine { get; set; } = 0.6;
        public int TopK { get; set; } = 8;
        /// <summary>Relative size difference allowed when both sizes are known.</summary>
        public double SizeTolerance { get; set; } = 0.02;
    }

    public sealed class ComputeOptions
    {
        /// <summary>Dedicated threads for the CPU-heavy cosine loops; 0 = half the CPUs, at least 1.</summary>
        public int MaxParallelism { get; set; }
        /// <summary>Rows whose neighbours are searched before they are filtered and released (candidate generation).</summary>
        public int BlockSize { get; set; } = 512;
        /// <summary>Rows written per chunk when candidates are saved.</summary>
        public int SaveBatchSize { get; set; } = 500;
        /// <summary>The thread count actually used: <see cref="MaxParallelism"/>, or half the CPUs (at least 1) when 0.</summary>
        public int EffectiveParallelism => MaxParallelism > 0 ? MaxParallelism : Math.Max(1, Environment.ProcessorCount / 2);
    }
}
