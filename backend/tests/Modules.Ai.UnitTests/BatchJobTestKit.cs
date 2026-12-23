using Learnexia.Modules.Ai.Application.Abstractions;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Application.Options;
using Learnexia.Modules.Ai.Application.PromptBuilder;
using Learnexia.Modules.Ai.Application.Services;
using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Modules.Ai.Infrastructure.Jobs;
using Learnexia.Modules.Ai.Infrastructure.Persistence;
using Learnexia.Modules.Ai.Infrastructure.Services;
using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Contracts.Learning;
using Learnexia.Shared.Kernel.Abstractions;
using Learnexia.Shared.Kernel.Settings;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Modules.Ai.UnitTests.Fakes;
using Moq;

namespace Modules.Ai.UnitTests;

/// <summary>
/// P3-15 Batch 3 test wiring: real store (EF InMemory), real guard/router/prompt builders, the test-only fake gateway
/// and fake draft writer, and Moq for the safety layer / cache / curriculum / usage recorder. The InMemory provider
/// cannot prove xmin or the partial unique index (BE-7a covers those against Postgres).
/// </summary>
internal sealed class BatchJobKit
{
    public const string ModelId = "claude-sonnet-4-6";

    public AiBatchOptions Options { get; }
    public AiDbContext Db { get; }
    public AiBatchJobStore Store { get; }
    public AiBatchGuard Guard { get; }
    public DeterministicFakeAiBatchGateway Gateway { get; } = new();
    public FakeAiQuestionDraftWriter Writer { get; } = new();
    public Mock<ISafetyLayer> Safety { get; } = new();
    public Mock<IAiResponseCache> Cache { get; } = new();
    public Mock<ICurriculumContextQuery> Curriculum { get; } = new();
    public Mock<IAiUsageRecorder> Usage { get; } = new();
    public Mock<IPublisher> Publisher { get; } = new();
    public Mock<ILoggerManager> Logger { get; } = new();
    public Mock<IKnowledgeNodeReader> Nodes { get; } = new();
    public Mock<IGlobalSettingsProvider> Settings { get; } = new();
    public AiCachePreWarmJob PreWarm { get; }
    public AiQuestionBatchJob Questions { get; }
    public AiBatchPollJob Poll { get; }

    public BatchJobKit(
        Action<AiBatchOptions>? tweak = null,
        bool withApiKey = true,
        bool withPrice = true,
        bool registerWriter = true,
        IAiBatchGateway? pollGateway = null,
        Action<ModelConfig>? configurePrice = null)
    {
        Options = new AiBatchOptions { Enabled = true };
        tweak?.Invoke(Options);

        Db = new AiDbContext(new DbContextOptionsBuilder<AiDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options);
        Store = new AiBatchJobStore(Db);

        var gatewayOptions = new AiGatewayOptions();
        if (withPrice)
        {
            var price = new ModelConfig { Provider = "Claude", ModelId = ModelId, InputPricePerMillion = 3m, OutputPricePerMillion = 15m };
            configurePrice?.Invoke(price);
            gatewayOptions.Models[ModelId] = price;
        }

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Ai:Providers:Claude:ApiKey"] = withApiKey ? "test-key" : "" })
            .Build();

        Guard = new AiBatchGuard(
            Microsoft.Extensions.Options.Options.Create(Options),
            Microsoft.Extensions.Options.Options.Create(gatewayOptions),
            new AiModelRouter(Microsoft.Extensions.Options.Options.Create(gatewayOptions)),
            Store, config);

        Safety.Setup(s => s.ScreenAsync(It.IsAny<string>(), It.IsAny<TutorLanguage>(), It.IsAny<AiTaskKind>(),
                It.IsAny<IReadOnlyList<CurriculumContextChunk>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string c, TutorLanguage _, AiTaskKind _, IReadOnlyList<CurriculumContextChunk>? _, CancellationToken _) =>
                new SafeAiResult(true, c, SafetyVerdict.Allowed, Array.Empty<CheckResult>(), 0.9m));

        Cache.Setup(c => c.GetExistingKeysAsync(It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HashSet<string>() as IReadOnlySet<string>);
        Cache.Setup(c => c.TryInsertIfAbsentAsync(It.IsAny<AiCacheWriteEntry>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(AiCacheInsertResult.Inserted);

        Curriculum.Setup(c => c.GetChunksAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<CurriculumContextChunk> { new("c1", "Adding fractions with like denominators.") } as IReadOnlyList<CurriculumContextChunk>);

        Nodes.Setup(n => n.GetNodesForSubjectAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Array.Empty<KnowledgeNodeSummaryDto>() as IReadOnlyList<KnowledgeNodeSummaryDto>);

        var settings = Settings;
        settings.Setup(s => s.GetInt(It.IsAny<string>(), It.IsAny<int>())).Returns<string, int>((_, d) => d);
        settings.Setup(s => s.GetDecimal(It.IsAny<string>(), It.IsAny<decimal>())).Returns<string, decimal>((_, d) => d);

        var services = new ServiceCollection();
        if (registerWriter) services.AddSingleton<IAiQuestionDraftWriter>(Writer);
        var provider = services.BuildServiceProvider();

        var promptBuilder = new Learnexia.Modules.Ai.Application.PromptBuilder.PromptBuilder(new TemplateSelector());

        PreWarm = new AiCachePreWarmJob(
            Gateway, Safety.Object, Cache.Object, Store, Guard, Curriculum.Object, promptBuilder, settings.Object, Nodes.Object, Logger.Object);

        Questions = new AiQuestionBatchJob(
            Gateway, Safety.Object, Store, Guard, Curriculum.Object, new QuestionGenerationPromptBuilder(),
            Publisher.Object, Nodes.Object, provider, Microsoft.Extensions.Options.Options.Create(Options), Logger.Object);

        Poll = new AiBatchPollJob(
            pollGateway ?? Gateway, Store, Guard, PreWarm, Questions, Usage.Object,
            Microsoft.Extensions.Options.Options.Create(Options), Logger.Object);
    }

    public static AiPreWarmTarget PracticeTarget(int skillId = 42, int variation = 0, TutorLanguage lang = TutorLanguage.Ar, int gradeNumber = 4) =>
        new(AiBatchItemKind.Practice, skillId, GradeId: 7, gradeNumber, SubjectCode: 0, lang, variation);

    public static AiQuestionTarget QuestionTarget(
        int skillId = 42, int slot = 0, AiDraftQuestionType type = AiDraftQuestionType.Mcq, TutorLanguage lang = TutorLanguage.En) =>
        new(skillId, GradeId: 7, GradeNumber: 4, SubjectCode: 0, lang, type, slot);

    /// <summary>Makes a job claimable again by moving its last-polled stamp into the past (the claim interval is time-based).</summary>
    public async Task MakeClaimableAsync(long jobId)
    {
        var job = await Db.AiBatchJobs.SingleAsync(j => j.Id == jobId);
        job.LastPolledAtUtc = DateTime.UtcNow.AddHours(-1);
        await Db.SaveChangesAsync(0);
        Db.Entry(job).State = EntityState.Detached;
    }
}
