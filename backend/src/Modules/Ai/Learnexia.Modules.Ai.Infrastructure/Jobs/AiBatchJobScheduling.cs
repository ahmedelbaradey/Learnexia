using Hangfire;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Application.Options;
using Learnexia.Shared.Kernel.Abstractions;

namespace Learnexia.Modules.Ai.Infrastructure.Jobs;

/// <summary>
/// Registers the P3-15 recurring jobs (BE-6c). A job is scheduled ONLY when <c>Ai:Batch:Enabled</c> is true AND its
/// cron is non-empty; otherwise any previous registration is removed, so turning the feature off (or clearing a cron)
/// takes effect on the next startup. Fixed ids — Hangfire dedupes by id, so redeploys never double-register.
/// A bad cron is logged and skipped: it must never crash host startup.
/// </summary>
public static class AiBatchJobScheduling
{
    public const string PreWarmJobId     = "AiBatch-PreWarm";
    public const string QuestionGenJobId = "AiBatch-QuestionGen";
    public const string PollJobId        = "AiBatch-Poll";

    public static void Apply(IRecurringJobManager recurring, AiBatchOptions options, ILoggerManager logger)
    {
        var utc = new RecurringJobOptions { TimeZone = TimeZoneInfo.Utc };

        Schedule(recurring, logger, PreWarmJobId, options.Enabled, options.PreWarmCron,
            cron => recurring.AddOrUpdate<AiCachePreWarmJob>(
                PreWarmJobId, job => job.RunAsync(new AiBatchRunScope(), CancellationToken.None), cron, utc));

        Schedule(recurring, logger, QuestionGenJobId, options.Enabled, options.QuestionGenCron,
            cron => recurring.AddOrUpdate<AiQuestionBatchJob>(
                QuestionGenJobId, job => job.RunAsync(new AiBatchRunScope(), CancellationToken.None), cron, utc));

        Schedule(recurring, logger, PollJobId, options.Enabled, options.PollCron,
            cron => recurring.AddOrUpdate<AiBatchPollJob>(
                PollJobId, job => job.RunAsync(CancellationToken.None), cron, utc));
    }

    private static void Schedule(
        IRecurringJobManager recurring, ILoggerManager logger, string id, bool enabled, string? cron, Action<string> add)
    {
        try
        {
            if (enabled && !string.IsNullOrWhiteSpace(cron))
            {
                add(cron);
                logger.LogInfo($"P3-15 AiBatch: recurring job '{id}' scheduled.");
            }
            else
            {
                recurring.RemoveIfExists(id);
            }
        }
        catch (Exception ex)
        {
            logger.LogError(ex, $"P3-15 AiBatch: could not schedule recurring job '{id}' (invalid cron?); skipped.");
        }
    }
}
