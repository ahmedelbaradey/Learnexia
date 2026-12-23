using Hangfire;
using Hangfire.Common;
using FluentAssertions;
using Learnexia.Modules.Ai.Application.Options;
using Learnexia.Modules.Ai.Infrastructure.Jobs;
using Learnexia.Shared.Kernel.Abstractions;
using Moq;
using Xunit;

namespace Modules.Ai.UnitTests;

/// <summary>P3-15 BE-6c: recurring jobs are registered ONLY when Ai:Batch:Enabled and the cron is non-empty.</summary>
public sealed class AiBatchSchedulingTests
{
    private static (Mock<IRecurringJobManager> Manager, List<string> Added, List<string> Removed) Run(AiBatchOptions options)
    {
        var added = new List<string>();
        var removed = new List<string>();
        var manager = new Mock<IRecurringJobManager>();
        manager.Setup(m => m.AddOrUpdate(It.IsAny<string>(), It.IsAny<Job>(), It.IsAny<string>(), It.IsAny<RecurringJobOptions>()))
            .Callback<string, Job, string, RecurringJobOptions>((id, _, _, _) => added.Add(id));
        manager.Setup(m => m.RemoveIfExists(It.IsAny<string>())).Callback<string>(id => removed.Add(id));

        AiBatchJobScheduling.Apply(manager.Object, options, new Mock<ILoggerManager>().Object);
        return (manager, added, removed);
    }

    [Fact]
    public void Disabled_RegistersNothing_AndRemovesAllThree()
    {
        var (_, added, removed) = Run(new AiBatchOptions { Enabled = false, PreWarmCron = "0 2 * * *", QuestionGenCron = "0 3 * * *" });

        added.Should().BeEmpty();
        removed.Should().BeEquivalentTo(AiBatchJobScheduling.PreWarmJobId, AiBatchJobScheduling.QuestionGenJobId, AiBatchJobScheduling.PollJobId);
    }

    [Fact]
    public void Enabled_WithEmptyGenerationCrons_SchedulesOnlyThePoller()
    {
        var (_, added, removed) = Run(new AiBatchOptions { Enabled = true });   // default PollCron, empty generation crons

        added.Should().Equal(AiBatchJobScheduling.PollJobId);
        removed.Should().BeEquivalentTo(AiBatchJobScheduling.PreWarmJobId, AiBatchJobScheduling.QuestionGenJobId);
    }

    [Fact]
    public void Enabled_WithAllCrons_SchedulesAllThree_UnderFixedIds()
    {
        var (_, added, removed) = Run(new AiBatchOptions { Enabled = true, PreWarmCron = "0 2 * * *", QuestionGenCron = "0 3 * * *" });

        added.Should().BeEquivalentTo("AiBatch-PreWarm", "AiBatch-QuestionGen", "AiBatch-Poll");
        removed.Should().BeEmpty();
    }

    [Fact]
    public void EnabledButBlankPollCron_DoesNotSchedulePoller()
    {
        var (_, added, _) = Run(new AiBatchOptions { Enabled = true, PollCron = "  " });
        added.Should().BeEmpty();
    }

    [Fact]
    public void ManagerThrowing_IsContained_HostStartupMustNotCrash()
    {
        var manager = new Mock<IRecurringJobManager>();
        manager.Setup(m => m.AddOrUpdate(It.IsAny<string>(), It.IsAny<Job>(), It.IsAny<string>(), It.IsAny<RecurringJobOptions>()))
            .Throws(new ArgumentException("bad cron"));

        var act = () => AiBatchJobScheduling.Apply(manager.Object, new AiBatchOptions { Enabled = true }, new Mock<ILoggerManager>().Object);

        act.Should().NotThrow();
    }
}
