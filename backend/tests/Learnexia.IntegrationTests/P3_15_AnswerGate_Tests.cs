// ReSharper disable InconsistentNaming
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Learnexia.Modules.Learning.Domain.Entities;
using Learnexia.Modules.Learning.Domain.Enums;
using Learnexia.Modules.Learning.Infrastructure.Persistence;
using Learnexia.Modules.Learning.Infrastructure.Persistence.Seed;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Learnexia.IntegrationTests;

/// <summary>
/// P3-15 security L-5: an answer may only be submitted for a question a student could legitimately be served
/// (Published + Active). An unreviewed AI Draft in the same lesson must be rejected (404) and must never leak its key.
/// </summary>
[Collection("IntegrationTests")]
public sealed class P3_15_AnswerGate_Tests : IAsyncLifetime
{
    private const string SecretKey = "TOPSECRETANSWERKEY";
    private readonly LearnexiaWebAppFactory _factory;
    private readonly HttpClient _client;
    private int _lessonId;

    public P3_15_AnswerGate_Tests(LearnexiaWebAppFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    public async Task InitializeAsync()
    {
        await _factory.ApplyMigrationsAndSeedAsync();
        using var scope = _factory.Services.CreateScope();
        await LearningSeeder.SeedAsync(scope.ServiceProvider);
        var db = scope.ServiceProvider.GetRequiredService<LearningDbContext>();
        _lessonId = (await db.Lessons.AsNoTracking().FirstAsync(l => l.Name == "Introduction to Counting (G1)")).Id;
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private static async Task<(HttpResponseMessage Resp, JsonElement Root, string Body)> Send(
        HttpClient c, HttpMethod m, string url, object? body = null, string? token = null)
    {
        var req = new HttpRequestMessage(m, url);
        if (body is not null) req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (token is not null) req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var resp = await c.SendAsync(req);
        var s = await resp.Content.ReadAsStringAsync();
        JsonElement root = default;
        if (!string.IsNullOrWhiteSpace(s)) try { root = JsonDocument.Parse(s).RootElement; } catch { }
        return (resp, root, s);
    }

    private static JsonElement P(JsonElement e, string name)
    {
        foreach (var prop in e.EnumerateObject())
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase)) return prop.Value;
        throw new KeyNotFoundException(name);
    }

    private async Task<string> StudentTokenAsync()
    {
        var tag = Guid.NewGuid().ToString("N");
        var parentEmail = $"p315gate_par_{tag}@test.local";
        var (r, root, b) = await Send(_client, HttpMethod.Post, "api/Users/Authentication/Register-Parent",
            new { Email = parentEmail, Password = "Str0ng@Pass", AcceptedTerms = true });
        ((int)r.StatusCode).Should().BeOneOf(new[] { 200, 201 }, b);
        var parentToken = P(P(root, "data"), "accessToken").GetString()!;

        var childEmail = $"p315gate_ch_{tag}@test.local";
        var (a, _, ab) = await Send(_client, HttpMethod.Post, "api/Parent/Add-Child",
            new { FullName = "TC Gate", Email = childEmail, Password = "Child@Pass1", Grade = 1, Language = "ar", Country = "EG", LearningLanguage = "en" },
            parentToken);
        ((int)a.StatusCode).Should().BeOneOf(new[] { 200, 201 }, ab);

        var (s, sroot, sb) = await Send(_client, HttpMethod.Post, "api/Users/Authentication/Sign-In",
            new { UserName = childEmail, Password = "Child@Pass1" });
        s.StatusCode.Should().Be(HttpStatusCode.OK, sb);
        return P(P(sroot, "data"), "accessToken").GetString()!;
    }

    private async Task<int> StartAttempt(string token)
    {
        var (r, root, b) = await Send(_client, HttpMethod.Post, $"api/Learning/Quizzes/{_lessonId}/Attempt", null, token);
        r.StatusCode.Should().Be(HttpStatusCode.OK, b);
        return P(P(root, "data"), "attemptId").GetInt32();
    }

    private Task<(HttpResponseMessage Resp, JsonElement Root, string Body)> Submit(string token, int attemptId, int questionId) =>
        Send(_client, HttpMethod.Post, $"api/Learning/Quizzes/{attemptId}/Answers",
            new { QuestionId = questionId, AnswerPayload = "\"wrong\"", TimeSpentSeconds = 5, HintUsed = false }, token);

    private async Task<int> InsertQuestionAsync(LifecycleState state, bool active)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LearningDbContext>();
        var q = new QuizQuestion
        {
            LessonId = _lessonId, QuestionType = QuestionType.FillInBlank, QuestionText = "gate test __",
            Options = "[]", CorrectAnswer = $"\"{SecretKey}\"", Difficulty = DifficultyLevel.Easy,
            GeneratedBy = GeneratedBy.AI, SequenceOrder = 99, IsActive = active, LifecycleState = state,
        };
        db.QuizQuestions.Add(q);
        await db.SaveChangesAsync(0);
        return q.Id;
    }

    [Fact(DisplayName = "L-5: answering an unreviewed AI Draft in the same lesson -> 404, answer key never returned")]
    public async Task DraftQuestion_NotAnswerable_NoKeyLeak()
    {
        var token = await StudentTokenAsync();
        var attemptId = await StartAttempt(token);
        var draftId = await InsertQuestionAsync(LifecycleState.Draft, active: true);

        var (resp, _, body) = await Submit(token, attemptId, draftId);
        resp.StatusCode.Should().Be(HttpStatusCode.NotFound, body);
        body.Should().NotContain(SecretKey);

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<LearningDbContext>();
        (await db.StudentAnswers.AnyAsync(a => a.AttemptId == attemptId && a.QuestionId == draftId)).Should().BeFalse();
    }

    [Fact(DisplayName = "L-5: an inactive Published question is not answerable")]
    public async Task InactiveQuestion_NotAnswerable()
    {
        var token = await StudentTokenAsync();
        var attemptId = await StartAttempt(token);
        var id = await InsertQuestionAsync(LifecycleState.Published, active: false);
        var (resp, _, body) = await Submit(token, attemptId, id);
        resp.StatusCode.Should().Be(HttpStatusCode.NotFound, body);
        body.Should().NotContain(SecretKey);
    }

    [Fact(DisplayName = "L-5: a Published + Active question is still answerable (key returned only when wrong, as before)")]
    public async Task PublishedActiveQuestion_StillAnswerable()
    {
        var token = await StudentTokenAsync();
        var attemptId = await StartAttempt(token);
        var id = await InsertQuestionAsync(LifecycleState.Published, active: true);
        var (resp, _, body) = await Submit(token, attemptId, id);
        resp.StatusCode.Should().Be(HttpStatusCode.OK, body);
    }
}
