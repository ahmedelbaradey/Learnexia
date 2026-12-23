using FluentAssertions;
using FluentValidation.TestHelper;
using Learnexia.Modules.Ai.Application.Abstractions;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Application.Features.AdminBatch.Commands.TriggerPreWarm;
using Learnexia.Modules.Ai.Application.Features.AdminBatch.Commands.TriggerQuestions;
using Learnexia.Modules.Ai.Application.Features.AdminBatch.Dtos;
using Learnexia.Modules.Ai.Application.Features.AdminBatch.Queries.GetJob;
using Learnexia.Modules.Ai.Application.Features.AdminBatch.Queries.GetJobs;
using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Kernel.Abstractions;
using Learnexia.Shared.Kernel.Responses;
using Microsoft.Extensions.Localization;
using Moq;
using Resources;
using System.Net;
using Xunit;

namespace Modules.Ai.UnitTests;

/// <summary>P3-15 BE-11: admin trigger/status handlers + bounded-scope validators (counts-only reads).</summary>
public sealed class AdminAiBatchHandlerTests
{
    private static Mock<IStringLocalizer<SharedResources>> Localizer()
    {
        var mock = new Mock<IStringLocalizer<SharedResources>>();
        mock.Setup(l => l[It.IsAny<string>()]).Returns<string>(key => new LocalizedString(key, key));
        return mock;
    }

    private static Mock<IAiBatchAdminService> Admin(bool enabled)
    {
        var m = new Mock<IAiBatchAdminService>();
        m.SetupGet(a => a.IsEnabled).Returns(enabled);
        m.Setup(a => a.EnqueuePreWarm(It.IsAny<AiBatchRunScope>())).Returns("hf-1");
        m.Setup(a => a.EnqueueQuestionGeneration(It.IsAny<AiBatchRunScope>())).Returns("hf-2");
        return m;
    }

    private static Mock<ICurrentUserService> User(int? id = 7)
    {
        var m = new Mock<ICurrentUserService>();
        m.SetupGet(u => u.UserId).Returns(id);
        return m;
    }

    [Fact]
    public async Task PreWarm_Disabled_ReturnsLocalized400_AndEnqueuesNothing()
    {
        var admin = Admin(false);
        var sut = new TriggerAiBatchPreWarmCommandHandler(admin.Object, User().Object, new Mock<ILoggerManager>().Object, Localizer().Object);

        var r = await sut.Handle(new TriggerAiBatchPreWarmCommand(), default);

        r.Successed.Should().BeFalse();
        r.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        r.Message.Should().Be(SharedResourcesKey.AiBatchDisabled);
        admin.Verify(a => a.EnqueuePreWarm(It.IsAny<AiBatchRunScope>()), Times.Never);
    }

    [Fact]
    public async Task PreWarm_Enabled_EnqueuesBoundedScope_WithAdminSourceAndUserId()
    {
        var admin = Admin(true);
        var sut = new TriggerAiBatchPreWarmCommandHandler(admin.Object, User(7).Object, new Mock<ILoggerManager>().Object, Localizer().Object);

        var r = await sut.Handle(new TriggerAiBatchPreWarmCommand { SubjectCode = 1, GradeId = 4, Language = TutorLanguage.En }, default);

        r.Successed.Should().BeTrue();
        r.Data!.BackgroundJobId.Should().Be("hf-1");
        r.Data.JobKind.Should().Be(AiBatchJobKind.CachePreWarm);
        admin.Verify(a => a.EnqueuePreWarm(It.Is<AiBatchRunScope>(s =>
            s.SubjectCode == 1 && s.GradeId == 4 && s.Language == TutorLanguage.En &&
            s.Source == AiBatchTriggerSource.Admin && s.TriggeredByUserId == 7)), Times.Once);
    }

    [Fact]
    public async Task Questions_Enabled_PassesQuestionsPerSkill_Disabled_Refuses()
    {
        var admin = Admin(true);
        var on = new TriggerAiBatchQuestionsCommandHandler(admin.Object, User().Object, new Mock<ILoggerManager>().Object, Localizer().Object);
        var r = await on.Handle(new TriggerAiBatchQuestionsCommand { QuestionsPerSkill = 4 }, default);
        r.Data!.JobKind.Should().Be(AiBatchJobKind.QuestionGeneration);
        admin.Verify(a => a.EnqueueQuestionGeneration(It.Is<AiBatchRunScope>(s => s.QuestionsPerSkill == 4)), Times.Once);

        var off = new TriggerAiBatchQuestionsCommandHandler(Admin(false).Object, User().Object, new Mock<ILoggerManager>().Object, Localizer().Object);
        (await off.Handle(new TriggerAiBatchQuestionsCommand(), default)).StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task Trigger_ServiceThrowing_IsServerError_NotAnException()
    {
        var admin = Admin(true);
        admin.Setup(a => a.EnqueuePreWarm(It.IsAny<AiBatchRunScope>())).Throws(new InvalidOperationException("hangfire down"));
        var sut = new TriggerAiBatchPreWarmCommandHandler(admin.Object, User().Object, new Mock<ILoggerManager>().Object, Localizer().Object);

        (await sut.Handle(new TriggerAiBatchPreWarmCommand(), default)).StatusCode.Should().Be(HttpStatusCode.InternalServerError);
    }

    [Theory]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(3, true)]
    [InlineData(4, false)]
    public void PreWarmValidator_SubjectCodeBounded0To3(int subject, bool valid)
    {
        var v = new TriggerAiBatchPreWarmCommandValidator(Localizer().Object);
        var result = v.TestValidate(new TriggerAiBatchPreWarmCommand { SubjectCode = subject });
        (result.IsValid).Should().Be(valid);
    }

    [Fact]
    public void Validators_RejectBadGradeLanguageAndQuestionsPerSkillOverCap()
    {
        var pre = new TriggerAiBatchPreWarmCommandValidator(Localizer().Object);
        pre.TestValidate(new TriggerAiBatchPreWarmCommand { GradeId = 0 }).IsValid.Should().BeFalse();
        pre.TestValidate(new TriggerAiBatchPreWarmCommand { Language = (TutorLanguage)99 }).IsValid.Should().BeFalse();
        pre.TestValidate(new TriggerAiBatchPreWarmCommand()).IsValid.Should().BeTrue();   // null = all, still bounded by caps/guard

        var q = new TriggerAiBatchQuestionsCommandValidator(Localizer().Object);
        q.TestValidate(new TriggerAiBatchQuestionsCommand { QuestionsPerSkill = AiBatchLimits.MaxQuestionsPerSkill }).IsValid.Should().BeTrue();
        q.TestValidate(new TriggerAiBatchQuestionsCommand { QuestionsPerSkill = AiBatchLimits.MaxQuestionsPerSkill + 1 }).IsValid.Should().BeFalse();
        q.TestValidate(new TriggerAiBatchQuestionsCommand { QuestionsPerSkill = 0 }).IsValid.Should().BeFalse();
    }

    private static AiBatchJobDto Dto(long id = 1) => new(
        id, AiBatchJobKind.CachePreWarm, AiBatchJobStatus.Completed, "m", 2, 2, 0, 0, 0, 2, 0, 0, 0.1m, 0.05m,
        "Admin", 7, DateTime.UtcNow, DateTime.UtcNow, DateTime.UtcNow, DateTime.UtcNow, 3, null);

    [Fact]
    public async Task GetJobs_ClampsPaging_AndReturnsCountsOnly()
    {
        var admin = Admin(true);
        admin.Setup(a => a.GetJobsAsync(1, 100, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(PaginatedResult<AiBatchJobDto>.Success(new List<AiBatchJobDto> { Dto() }, 1, 1, 100));
        var sut = new GetAiBatchJobsQueryHandler(admin.Object, new Mock<ILoggerManager>().Object, Localizer().Object);

        var r = await sut.Handle(new GetAiBatchJobsQuery { PageNumber = -5, PageSize = 5000 }, default);

        r.Successed.Should().BeTrue();
        r.Data!.Data.Should().ContainSingle();
        admin.Verify(a => a.GetJobsAsync(1, 100, null, It.IsAny<CancellationToken>()), Times.Once);
        typeof(AiBatchJobDto).GetProperties().Select(p => p.Name).Should()
            .NotContain(n => n.Contains("Payload") || n.Contains("Prompt") || n.Contains("Content") || n.Contains("Items") || n.Contains("Scope"));
    }

    [Fact]
    public async Task GetJob_UnknownId_Is404Localized_KnownIdReturnsDto()
    {
        var admin = Admin(true);
        admin.Setup(a => a.GetJobAsync(5, It.IsAny<CancellationToken>())).ReturnsAsync(Dto(5));
        admin.Setup(a => a.GetJobAsync(6, It.IsAny<CancellationToken>())).ReturnsAsync((AiBatchJobDto?)null);
        var sut = new GetAiBatchJobQueryHandler(admin.Object, new Mock<ILoggerManager>().Object, Localizer().Object);

        (await sut.Handle(new GetAiBatchJobQuery(5), default)).Data!.Id.Should().Be(5);
        var missing = await sut.Handle(new GetAiBatchJobQuery(6), default);
        missing.StatusCode.Should().Be(HttpStatusCode.NotFound);
        missing.Message.Should().Be(SharedResourcesKey.AiBatchJobNotFound);
    }

    [Fact]
    public void LocalizedKeys_ExistInBothCultures()
    {
        // Every new key must have a value in BOTH resx files (added together in the same change).
        var dir = FindResourcesDir();
        var keys = typeof(SharedResourcesKey).GetFields()
            .Where(f => f.Name.StartsWith("AiBatch", StringComparison.Ordinal)).Select(f => (string)f.GetRawConstantValue()!).ToList();
        keys.Should().NotBeEmpty();

        foreach (var file in new[] { "SharedResources.en-US.resx", "SharedResources.ar-EG.resx" })
        {
            var xml = System.Xml.Linq.XDocument.Load(Path.Combine(dir, file));
            var map = xml.Descendants("data").GroupBy(d => (string)d.Attribute("name")!).ToDictionary(g => g.Key, g => (string?)g.Last().Element("value"));
            foreach (var k in keys)
            {
                map.Should().ContainKey(k, $"{file} must define {k}");
                map[k].Should().NotBeNullOrWhiteSpace($"{file}:{k}");
            }
        }
    }

    private static string FindResourcesDir()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "src", "Shared", "Learnexia.Shared.Resources");
            if (Directory.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        throw new DirectoryNotFoundException("Learnexia.Shared.Resources not found");
    }
}
