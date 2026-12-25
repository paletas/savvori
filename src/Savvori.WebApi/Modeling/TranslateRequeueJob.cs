using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Quartz;
using Savvori.Shared;

namespace Savvori.WebApi.Modeling;

/// <summary>
/// Daily: gives a limited number of old Translate dead letters a new set of attempts. Off unless
/// <c>Model:Requeue:TranslateDailyLimit</c> and <c>DeadBefore</c> are set. Holds back while jobs are still
/// dead-lettering or the translate queue is already that long.
/// </summary>
[DisallowConcurrentExecution]
public sealed class TranslateRequeueJob(
    IOptions<ModelOptions> options, IServiceScopeFactory scopes, ModelTelemetry telemetry, TimeProvider time,
    ILogger<TranslateRequeueJob> logger) : IJob
{
    public async ValueTask Execute(IJobExecutionContext context, CancellationToken cancellationToken)
    {
        var requeue = options.Value.Requeue;
        if (!options.Value.Enabled || requeue.TranslateDailyLimit <= 0 || requeue.DeadBefore is not { } deadBefore) return;
        // Configuration binding turns "...Z" into local time; the table holds UTC.
        if (deadBefore.Kind == DateTimeKind.Local) deadBefore = deadBefore.ToUniversalTime();

        var ct = context.CancellationToken;
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SavvoriDbContext>();
        var translate = db.ModelJobs.Where(j => j.Type == ModelJobType.Translate);

        var since = time.GetUtcNow().UtcDateTime.AddHours(-24);
        var recent = await translate.CountAsync(j => j.Status == ModelJobStatus.DeadLetter && j.UpdatedAt >= since, ct);
        if (recent > requeue.MaxRecentDeadLetters)
        {
            logger.LogWarning("translate requeue skipped: recent dead letters ({Recent} in 24 h)", recent);
            Count("skipped-recent", 1);
            return;
        }
        if (await translate.CountAsync(j => j.Status == ModelJobStatus.Pending, ct) >= requeue.TranslateDailyLimit)
        {
            logger.LogInformation("translate requeue skipped: backlog");
            Count("skipped-backlog", 1);
            return;
        }

        var requeued = await scope.ServiceProvider.GetRequiredService<ModelJobQueue>()
            .RequeueDeadLettersAsync(ModelJobType.Translate, deadBefore, requeue.TranslateDailyLimit, ct);
        var left = await translate.CountAsync(j => j.Status == ModelJobStatus.DeadLetter && j.UpdatedAt < deadBefore, ct);
        logger.LogInformation("translate requeue: {Requeued} requeued, {Left} left", requeued, left);
        if (requeued > 0) Count("requeued", requeued);
        else Count("none-left", 1);
    }

    private void Count(string outcome, int value) =>
        telemetry.Requeue.Add(value, new KeyValuePair<string, object?>("outcome", outcome));
}
