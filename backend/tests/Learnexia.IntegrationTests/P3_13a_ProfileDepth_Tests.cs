using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Learnexia.Modules.Learning.Application.Services;
using Learnexia.Modules.Learning.Domain.Entities;
using Learnexia.Modules.Learning.Domain.Enums;
using Learnexia.Modules.Learning.Domain.Services;
using Learnexia.Modules.Learning.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Learnexia.IntegrationTests;

/// <summary>
/// P3-13a integration tests: persistence / mastery trajectory / time-of-day are derived from seeded
/// attempt history, persisted to the new jsonb columns, round-trip through GetProfile, survive the
/// update path (second recompute) and do NOT leak into GET /api/Learning/Profile (still 5 keys).
///
/// Attempts are seeded directly (controlled Attempt.StartedAt) because the HTTP flow stamps "now".
/// RecomputeProfile is fail-soft (logs, never throws), so every assertion checks non-null explicitly.
/// </summary>
[Collection("IntegrationTests")]
public sealed class P3_13a_ProfileDepth_Tests : IAsyncLifetime
{
    private const string RegisterParentUrl  = "api/Users/Authentication/Register-Parent";
    private const string SignInUrl           = "api/Users/Authentication/Sign-In";
    private const string AddChildUrl         = "api/Parent/Add-Child";
    private const string ProfileUrl          = "api/Learning/Profile";
    private const string ValidChildPassword  = "Child@Pass1";

    private readonly LearnexiaWebAppFactory _factory;
    private readonly HttpClient _client;

    public P3_13a_ProfileDepth_Tests(LearnexiaWebAppFactory factory)
    {
        _factory = factory;
        _client  = factory.CreateClient();
    }

    public async Task InitializeAsync() => await _factory.ApplyMigrationsAndSeedAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private static string UniqueEmail(string tag = "")
        => $"p313a_{tag}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}_{Guid.NewGuid():N}@test.local";

    /// <summary>Case-insensitive JSON property lookup — handles camelCase and PascalCase envelopes.</summary>
    private static bool TryProp(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value)) return true;
        var pascal = char.ToUpperInvariant(name[0]) + name[1..];
        if (element.TryGetProperty(pascal, out value)) return true;
        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }

    private static async Task<(HttpResponseMessage Response, JsonElement Root, string Body)>
        SendAsync(HttpClient client, HttpMethod method, string url, object? body = null, string? bearerToken = null)
    {
        var request = new HttpRequestMessage(method, url);
        if (body is not null)
            request.Content = new StringContent(
                JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (bearerToken is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearerToken);

        var response = await client.SendAsync(request);
        var bodyStr  = await response.Content.ReadAsStringAsync();
        JsonElement root = default;
        if (!string.IsNullOrWhiteSpace(bodyStr))
        {
            try { root = JsonDocument.Parse(bodyStr).RootElement; }
            catch { /* non-JSON body — root remains default */ }
        }
        return (response, root, bodyStr);
    }

    private async Task<string> SignInAndGetTokenAsync(string userName, string password)
    {
        var (resp, root, body) = await SendAsync(_client, HttpMethod.Post, SignInUrl,
            new { UserName = userName, Password = password });
        resp.StatusCode.Should().Be(HttpStatusCode.OK,
            "sign-in must succeed; body: {0}", body);
        TryProp(root, "data", out var data).Should().BeTrue("body: {0}", body);
        TryProp(data, "accessToken", out var token).Should().BeTrue("body: {0}", body);
        return token.GetString()!;
    }

    private async Task<(string Token, int StudentId)> CreateStudentViaParentFlowAsync(string tag = "")
    {
        var parentEmail = UniqueEmail($"parent_{tag}");
        var (regResp, regRoot, regBody) = await SendAsync(_client, HttpMethod.Post, RegisterParentUrl,
            new { Email = parentEmail, Password = "Str0ng@Pass", AcceptedTerms = true });
        ((int)regResp.StatusCode).Should().BeOneOf(new[] { 200, 201 },
            $"parent registration must succeed; body: {regBody}");
        TryProp(regRoot, "data", out var regData).Should().BeTrue("body: {0}", regBody);
        TryProp(regData, "accessToken", out var parentTokProp).Should().BeTrue("body: {0}", regBody);
        var parentToken = parentTokProp.GetString()!;

        var childEmail = UniqueEmail($"child_{tag}");
        var (addResp, addRoot, addBody) = await SendAsync(_client, HttpMethod.Post, AddChildUrl,
            new
            {
                FullName         = "Test Student P313a",
                Email            = childEmail,
                Password         = ValidChildPassword,
                Grade            = 3,
                Language         = "ar",
                Country          = "EG",
                LearningLanguage = "ar",
            },
            parentToken);
        ((int)addResp.StatusCode).Should().BeOneOf(new[] { 200, 201 },
            $"Add-Child must succeed; body: {addBody}");
        TryProp(addRoot, "data", out var addData).Should().BeTrue("body: {0}", addBody);
        TryProp(addData, "id", out var idProp).Should().BeTrue("body: {0}", addBody);
        var childId = idProp.GetInt32();

        var studentToken = await SignInAndGetTokenAsync(childEmail, ValidChildPassword);
        return (studentToken, childId);
    }

    // -------------------------------------------------------------------------
    // Seeding (fresh Grade per call to avoid the Subjects unique-index collision)
    // -------------------------------------------------------------------------

    private async Task<(int LessonId, int SkillId, List<int> QuestionIds)> SeedCurriculumAsync(string tag)
    {
        using var scope = _factory.Services.CreateScope();
        var db  = scope.ServiceProvider.GetRequiredService<LearningDbContext>();
        var now = DateTime.UtcNow;

        var grade = new Grade { Number = 55, DisplayName = $"P313a_G_{tag}_{Guid.NewGuid():N}", CreatedAt = now, CreatedBy = 0 };
        await db.Grades.AddAsync(grade);
        await db.SaveChangesAsync();

        var subject = new Subject { Name = $"P313a_S_{tag}_{Guid.NewGuid():N}", GradeId = grade.Id, CreatedAt = now, CreatedBy = 0 };
        await db.Subjects.AddAsync(subject);
        await db.SaveChangesAsync();

        var unit = new Unit { Name = $"P313a_U_{tag}_{Guid.NewGuid():N}", SequenceOrder = 1, SubjectId = subject.Id, CreatedAt = now, CreatedBy = 0 };
        await db.Units.AddAsync(unit);
        await db.SaveChangesAsync();

        var concept = new Concept { Name = $"P313a_C_{tag}_{Guid.NewGuid():N}", DifficultyLevel = DifficultyLevel.Easy, SubjectId = subject.Id, CreatedAt = now, CreatedBy = 0 };
        await db.Concepts.AddAsync(concept);
        await db.SaveChangesAsync();

        var skill = new Skill { Name = $"P313a_Sk_{tag}_{Guid.NewGuid():N}", MasteryThreshold = 80, EstimatedTimeMinutes = 10, ConceptId = concept.Id, CreatedAt = now, CreatedBy = 0 };
        await db.Skills.AddAsync(skill);
        await db.SaveChangesAsync();

        var lesson = new Lesson
        {
            Name = $"P313a_L_{tag}_{Guid.NewGuid():N}", Difficulty = DifficultyLevel.Easy, SequenceOrder = 1, IsLocked = false,
            UnitId = unit.Id, SkillId = skill.Id, IsActive = true, LifecycleState = LifecycleState.Published, CreatedAt = now, CreatedBy = 0,
        };
        await db.Lessons.AddAsync(lesson);
        await db.SaveChangesAsync();

        var qids = new List<int>();
        for (var i = 1; i <= 2; i++)
        {
            var q = new QuizQuestion
            {
                LessonId = lesson.Id, SkillId = skill.Id, QuestionType = QuestionType.MCQ,
                QuestionText = $"P313a_Q{i}_{Guid.NewGuid():N}?", Options = "[\"A\",\"B\",\"C\",\"D\"]", CorrectAnswer = "\"A\"",
                Difficulty = DifficultyLevel.Easy, GeneratedBy = GeneratedBy.Curated, IsActive = true,
                LifecycleState = LifecycleState.Published, CreatedAt = now, CreatedBy = 0,
            };
            await db.QuizQuestions.AddAsync(q);
            await db.SaveChangesAsync();
            qids.Add(q.Id);
        }

        return (lesson.Id, skill.Id, qids);
    }

    /// <summary>
    /// Seeds <paramref name="count"/> completed attempts (2 answers each). Attempt n starts at
    /// 2026-07-(n) 09:00 UTC = 12:00 Africa/Cairo (DST) → Afternoon (UTC hour 9 would be Morning).
    /// correctPerAttempt[n] = number of correct answers (0..2) in attempt n.
    /// </summary>
    private async Task SeedAttemptsAsync(int studentId, int lessonId, List<int> qids, int firstDay, int[] correctPerAttempt)
    {
        using var scope = _factory.Services.CreateScope();
        var db  = scope.ServiceProvider.GetRequiredService<LearningDbContext>();
        var now = DateTime.UtcNow;

        for (var n = 0; n < correctPerAttempt.Length; n++)
        {
            var start = new DateTime(2026, 7, firstDay + n, 9, 0, 0, DateTimeKind.Utc);
            var attempt = new Attempt
            {
                StudentId = studentId, LessonId = lessonId, Status = AttemptStatus.Completed,
                StartedAt = start, CompletedAt = start.AddMinutes(5), CreatedAt = now, CreatedBy = 0,
            };
            await db.Attempts.AddAsync(attempt);
            await db.SaveChangesAsync();

            for (var k = 0; k < 2; k++)
            {
                await db.StudentAnswers.AddAsync(new StudentAnswer
                {
                    AttemptId = attempt.Id, QuestionId = qids[k], AnswerPayload = "\"A\"",
                    IsCorrect = k < correctPerAttempt[n], TimeSpentSeconds = 30, HintUsed = false,
                    CreatedAt = now, CreatedBy = 0,
                });
            }
            await db.SaveChangesAsync();
        }
    }

    private async Task RecomputeAsync(int studentId)
    {
        using var scope = _factory.Services.CreateScope();
        var svc = scope.ServiceProvider.GetRequiredService<IStudentProfileService>();
        var db  = scope.ServiceProvider.GetRequiredService<LearningDbContext>();
        await svc.RecomputeProfile(studentId);
        await db.SaveChangesAsync(); // RecomputeProfile only stages; the job/UoW commits
    }

    private async Task<DerivedProfile> GetDerivedAsync(int studentId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IStudentProfileService>().GetProfile(studentId);
    }

    [Fact(DisplayName = "P313a-I01 Seeded history → all three depth dimensions non-null, persisted, survive reload, update path and second recompute; API keeps 5 keys")]
    public async Task SeededHistory_AllDimensionsPopulated_RoundTrip_UpdatePath_ApiUnchanged()
    {
        var (token, studentId) = await CreateStudentViaParentFlowAsync("i01");
        var (lessonId, skillId, qids) = await SeedCurriculumAsync("i01");

        // Phase 1: 4 attempts = 8 answers (< cold-start threshold 10). Recompute creates the row with no depth data.
        await SeedAttemptsAsync(studentId, lessonId, qids, firstDay: 1, new[] { 1, 1, 1, 1 });
        await RecomputeAsync(studentId);

        var cold = await GetDerivedAsync(studentId);
        cold.DataPointCount.Should().Be(0);
        cold.Persistence.Should().BeNull();
        cold.MasteryTrajectories.Should().BeEmpty();
        cold.TimeOfDay.Should().BeNull();

        // Phase 2: 8 more attempts (24 answers total). Accuracy rises in the last 5 attempts.
        // This exercises the UPDATE branch of UpsertStudentLearningProfileAsync (row already exists).
        await SeedAttemptsAsync(studentId, lessonId, qids, firstDay: 5, new[] { 1, 1, 1, 0, 0, 1, 1, 2 });
        await RecomputeAsync(studentId);

        var profile = await GetDerivedAsync(studentId);
        profile.DataPointCount.Should().Be(24);

        // Persistence: wrong in attempts 1..11, each followed by the same skill → retried (non-null guard).
        profile.Persistence.Should().NotBeNull("persistence must be derived and persisted via the update branch");
        profile.Persistence!.ResolvedWrongEpisodes.Should().BeGreaterThanOrEqualTo(3);
        profile.Persistence.Score.Should().BeInRange(0.0, 1.0);

        // Trajectory: single skill, last 5 attempts (0, 0, 0.5, 0.5, 1.0) → Improving.
        profile.MasteryTrajectories.Should().NotBeEmpty();
        var traj = profile.MasteryTrajectories.Single(t => t.SkillId == skillId);
        traj.PointCount.Should().Be(5);
        traj.Direction.Should().Be(TrajectoryDirection.Improving);

        // Time-of-day: all 24 answers at 09:00 UTC → 12:00 Cairo (July DST) → Afternoon, not Morning.
        profile.TimeOfDay.Should().NotBeNull();
        profile.TimeOfDay!.MostActiveBand.Should().Be(TimeBand.Afternoon);

        // Persisted row has the three columns populated.
        using (var scope = _factory.Services.CreateScope())
        {
            var db  = scope.ServiceProvider.GetRequiredService<LearningDbContext>();
            var row = await db.StudentLearningProfiles.AsNoTracking().FirstAsync(p => p.StudentId == studentId);
            row.PersistenceSignal.Should().NotBeNullOrWhiteSpace();
            row.MasteryTrajectory.Should().NotBeNullOrWhiteSpace();
            row.TimeOfDaySignal.Should().NotBeNullOrWhiteSpace();
        }

        // Second recompute (idempotent): same values, still non-null.
        await RecomputeAsync(studentId);
        var again = await GetDerivedAsync(studentId);
        again.Persistence.Should().BeEquivalentTo(profile.Persistence);
        again.MasteryTrajectories.Should().BeEquivalentTo(profile.MasteryTrajectories);
        again.TimeOfDay.Should().BeEquivalentTo(profile.TimeOfDay);

        // API contract unchanged: exactly the 5 existing keys, nothing of the new dimensions.
        var (resp, root, body) = await SendAsync(_client, HttpMethod.Get, ProfileUrl, null, token);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, "body: {0}", body);
        TryProp(root, "data", out var data).Should().BeTrue("body: {0}", body);
        data.EnumerateObject().Select(p => p.Name.ToLowerInvariant()).Should().BeEquivalentTo(new[]
        {
            "questiontypeaffinity", "recurringerrorskillids", "attentionspanminutes",
            "preferredexplanationstyle", "datapointcount",
        });
    }

    [Fact(DisplayName = "P313a-I02 Malformed jsonb in the depth columns reads as null/empty and never throws")]
    public async Task MalformedDepthJsonb_ReadsAsEmpty_NeverThrows()
    {
        var (_, studentId) = await CreateStudentViaParentFlowAsync("i02");

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LearningDbContext>();
            await db.StudentLearningProfiles.AddAsync(new StudentLearningProfile
            {
                StudentId = studentId,
                DataPointCount = 30,
                PersistenceSignal = "{\"score\":\"not-a-number\"}",
                MasteryTrajectory = "[1,2,3]",
                TimeOfDaySignal   = "{\"mostActiveBand\":\"NotABand\"}",
                CreatedAt = DateTime.UtcNow, CreatedBy = 0,
            });
            await db.SaveChangesAsync();
        }

        var profile = await GetDerivedAsync(studentId);
        profile.Persistence.Should().BeNull();
        profile.MasteryTrajectories.Should().BeEmpty();
        profile.TimeOfDay.Should().BeNull();
        profile.DataPointCount.Should().Be(30);
    }

    [Theory(DisplayName = "P313a-I03 Valid-but-incomplete depth jsonb ({}, integer enums, null items) reads as null/empty")]
    [InlineData("{}", "[null]", "{}")]
    [InlineData("{\"score\":0.9,\"band\":2,\"retryAfterWrongRate\":1,\"hintRate\":0,\"resolvedWrongEpisodes\":3}",
                "[{\"skillId\":1,\"slopePerAttempt\":0.5,\"direction\":1,\"pointCount\":3,\"firstAccuracy\":0,\"lastAccuracy\":1}]",
                "{\"mostActiveBand\":0,\"bestAccuracyBand\":null,\"accuracyByBand\":{\"Morning\":0.5},\"qualifyingBandCount\":1}")]
    [InlineData("{\"score\":0.9,\"band\":\"High\",\"retryAfterWrongRate\":1,\"hintRate\":0,\"resolvedWrongEpisodes\":0}",
                "[null,{\"skillId\":1,\"slopePerAttempt\":5,\"direction\":\"Improving\",\"pointCount\":3,\"firstAccuracy\":0,\"lastAccuracy\":1}]",
                "{\"mostActiveBand\":\"Morning\",\"bestAccuracyBand\":null,\"accuracyByBand\":null,\"qualifyingBandCount\":1}")]
    public async Task IncompleteDepthJsonb_ReadsAsEmpty(string persistence, string trajectory, string timeOfDay)
    {
        var (_, studentId) = await CreateStudentViaParentFlowAsync("i03");

        using (var scope = _factory.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<LearningDbContext>();
            await db.StudentLearningProfiles.AddAsync(new StudentLearningProfile
            {
                StudentId = studentId, DataPointCount = 30,
                PersistenceSignal = persistence, MasteryTrajectory = trajectory, TimeOfDaySignal = timeOfDay,
                CreatedAt = DateTime.UtcNow, CreatedBy = 0,
            });
            await db.SaveChangesAsync();
        }

        var profile = await GetDerivedAsync(studentId);
        profile.Persistence.Should().BeNull();
        profile.MasteryTrajectories.Should().BeEmpty();
        profile.TimeOfDay.Should().BeNull();
    }

    [Fact(DisplayName = "P313a-I04 Null/empty time-of-day zone id falls back to UTC and the profile still recomputes")]
    public async Task NullZoneId_FallsBackToUtc_ProfileStillRecomputes()
    {
        var (_, studentId) = await CreateStudentViaParentFlowAsync("i04");
        var (lessonId, _, qids) = await SeedCurriculumAsync("i04");
        await SeedAttemptsAsync(studentId, lessonId, qids, firstDay: 1, new[] { 1, 1, 1, 1, 1, 1, 1, 1, 1, 1 });

        using (var scope = _factory.Services.CreateScope())
        {
            var opts = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Options.IOptions<StudentProfileOptions>>().Value;
            var original = opts.TimeOfDayTimeZoneId;
            opts.TimeOfDayTimeZoneId = null!;
            try
            {
                var svc = scope.ServiceProvider.GetRequiredService<IStudentProfileService>();
                var db  = scope.ServiceProvider.GetRequiredService<LearningDbContext>();
                await svc.RecomputeProfile(studentId);
                await db.SaveChangesAsync();
            }
            finally { opts.TimeOfDayTimeZoneId = original; }
        }

        var profile = await GetDerivedAsync(studentId);
        profile.DataPointCount.Should().Be(20, "the recompute must not be skipped by a null zone id");
        // UTC fallback: 09:00 UTC → Morning (Cairo would be Afternoon).
        profile.TimeOfDay.Should().NotBeNull();
        profile.TimeOfDay!.MostActiveBand.Should().Be(TimeBand.Morning);
    }
}
