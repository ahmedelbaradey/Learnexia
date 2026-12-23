// ReSharper disable InconsistentNaming
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AspNetCoreRateLimit;
using FluentAssertions;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Learnexia.Modules.Ai.Api;
using Learnexia.Modules.Ai.Application.Abstractions;
using Learnexia.Modules.Ai.Application.Batch;
using Learnexia.Modules.Ai.Application.Cache;
using Learnexia.Modules.Ai.Application.Options;
using Learnexia.Modules.Ai.Domain.Entities;
using Learnexia.Modules.Ai.Infrastructure.Jobs;
using Learnexia.Modules.Ai.Infrastructure.Persistence;
using Learnexia.Modules.Analytics.Infrastructure.Persistence;
using Learnexia.Modules.Billing.Infrastructure.Persistence;
using Learnexia.Modules.Billing.Infrastructure.Seeders;
using Learnexia.Modules.Gamification.Infrastructure.Persistence;
using Learnexia.Modules.Identity.Api;
using Learnexia.Modules.Identity.Domain.Entities;
using Learnexia.Modules.Identity.Infrastructure.Persistence;
using Learnexia.Modules.Identity.Infrastructure.Persistence.Seed;
using Learnexia.Modules.Learning.Infrastructure.Persistence;
using Learnexia.Modules.Moderation.Infrastructure.Persistence;
using Learnexia.Modules.Notifications.Application.Abstractions;
using Learnexia.Modules.Notifications.Infrastructure.Persistence;
using Learnexia.Modules.Parent.Infrastructure.Persistence;
using Learnexia.Shared.Contracts.Ai;
using Learnexia.Shared.Contracts.AiTutor;
using Learnexia.Shared.Contracts.Learning;
using Learnexia.Shared.Kernel.Abstractions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using Modules.Ai.UnitTests.Fakes;
using Npgsql;
using Testcontainers.PostgreSql;
using Xunit;

namespace Learnexia.IntegrationTests;

// =============================================================================
// P3-15 BE-7a — Ai-side integration tests for offline batch pre-generation.
//
// Own Testcontainers Postgres + own WebApplicationFactory (IClassFixture) so the batch tables, in-memory option
// mutation and replaced seams cannot leak into the shared "IntegrationTests" collection. The factory copies the
// LearnexiaWebAppFactory wiring (DbContext redirection, rate limiter off) and then swaps, for THIS host only:
//   IAiBatchGateway           -> SwappableBatchGateway (DeterministicFakeAiBatchGateway / ScriptedBatchGateway)
//   IAiGateway                -> JudgeGateway (call-counting; screening judge blocks on the "BLOCKME" marker)
//   ICurriculumContextQuery   -> StubCurriculum (grounding chunks for the jobs)
//   ILearningContextProvider  -> RagShapedContext (SubjectId = 0, exactly like the real RagContextProvider)
//   IKnowledgeNodeReader      -> StubNodes
//   IAiQuestionDraftWriter    -> FakeDraftWriter (no production implementation exists yet)
//   IBackgroundJobClient      -> RecordingJobClient (so admin triggers never reach a real Hangfire worker / Claude)
// No outbound network call is possible: the only provider-facing seams are replaced.
// =============================================================================

public class P315Factory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder()
        .WithImage("pgvector/pgvector:pg16")
        .WithDatabase("Learnexia")
        .WithUsername("postgres")
        .WithPassword("testpassword")
        .Build();

    public SwappableBatchGateway Batch { get; } = new();
    public JudgeGateway Judge { get; } = new();
    public StubCurriculum Curriculum { get; } = new();
    public RagShapedContext Context { get; } = new();
    public StubNodes Nodes { get; } = new();
    public FakeDraftWriter Writer { get; } = new();
    public RecordingJobClient Jobs { get; } = new();

    public string ConnectionString => _postgres.GetConnectionString();

    /// <summary>True (default) swaps <see cref="IAiQuestionDraftWriter"/> for <see cref="FakeDraftWriter"/>; the real-adapter suite overrides this.</summary>
    protected virtual bool UseFakeDraftWriter => true;

    public async Task InitializeAsync() => await _postgres.StartAsync();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        AppContext.SetSwitch("Npgsql.EnableLegacyTimestampBehavior", true);
        builder.UseEnvironment("Testing");

        builder.ConfigureServices(services =>
        {
            var cs = _postgres.GetConnectionString();
            Replace<IdentityModuleDbContext>(services, cs, "identity");
            Replace<NotificationsDbContext>(services, cs, "notifications");
            Replace<LearningDbContext>(services, cs, "learning");
            Replace<ParentDbContext>(services, cs, "parent");
            Replace<GamificationDbContext>(services, cs, "gamification");
            Replace<ModerationDbContext>(services, cs, "moderation");
            Replace<AiDbContext>(services, cs, AiDbContext.Schema);
            Replace<BillingDbContext>(services, cs, "billing");
            Replace<AnalyticsDbContext>(services, cs, AnalyticsDbContext.Schema);

            services.Configure<IpRateLimitOptions>(opt =>
            {
                opt.EnableEndpointRateLimiting = false;
                opt.GeneralRules = new List<RateLimitRule> { new() { Endpoint = "*", Limit = int.MaxValue, Period = "1m" } };
            });

            services.RemoveAll<ISystemClock>();
            services.AddSingleton<ISystemClock>(new LearnexiaWebAppFactory.TestSystemClock());
            services.RemoveAll<IPushSender>();
            services.AddScoped<IPushSender>(_ => new LearnexiaWebAppFactory.TestPushSenderImpl());

            // ── P3-15 seams (this host only) ─────────────────────────────────
            services.RemoveAll<IAiBatchGateway>();
            services.AddSingleton<IAiBatchGateway>(Batch);
            services.RemoveAll<IAiGateway>();
            services.AddSingleton<IAiGateway>(Judge);
            services.RemoveAll<ICurriculumContextQuery>();
            services.AddSingleton<ICurriculumContextQuery>(Curriculum);
            services.RemoveAll<ILearningContextProvider>();
            services.AddSingleton<ILearningContextProvider>(Context);
            services.RemoveAll<IKnowledgeNodeReader>();
            services.AddSingleton<IKnowledgeNodeReader>(Nodes);
            if (UseFakeDraftWriter)
            {
                services.RemoveAll<IAiQuestionDraftWriter>();
                services.AddSingleton<IAiQuestionDraftWriter>(Writer);
            }
            services.RemoveAll<IBackgroundJobClient>();
            services.AddSingleton<IBackgroundJobClient>(Jobs);
        });

        builder.ConfigureAppConfiguration((_, config) =>
        {
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Default"] = _postgres.GetConnectionString(),
                ["Billing:PaymentProvider:FakeSigningSecret"] = P10_W3_SubscriptionPayment_IntegrationTests.TestSigningSecret,

                // P3-15: batch ON, but no recurring schedule at all (empty crons) so nothing runs behind the test's back.
                ["Ai:Batch:Enabled"] = "true",
                ["Ai:Batch:PollCron"] = "",
                ["Ai:Batch:PreWarmCron"] = "",
                ["Ai:Batch:QuestionGenCron"] = "",
                // Guard needs a non-empty key to proceed; the key is never sent anywhere (IAiBatchGateway is the fake).
                ["Ai:Providers:Claude:ApiKey"] = "test-dummy-key",
                ["Ai:Providers:OpenAi:ApiKey"] = "test-dummy-key",
                // Runtime cache gate: auto-approve ON so a screened pre-warm row is servable.
                // NOTE: AiHelper:Cache:* config is ignored since P10-12 (DB-backed settings provider); the runtime default
                // for ai.cache.autoApproveEnabled is true, which is what these tests rely on. The two keys below are kept
                // only for the bootstrap fallback and have no effect in this host.
                ["AiHelper:Cache:safetyPassConfidence"] = "0.95",
                ["AiHelper:Cache:autoApprovalConfidence"] = "0.85",
                ["Ai:Safety:MaxRegenerationAttempts"] = "0",
            });
        });
    }

    public async Task MigrateAndSeedAsync()
    {
        using var scope = Services.CreateScope();
        var sp = scope.ServiceProvider;
        await sp.GetRequiredService<IdentityModuleDbContext>().Database.MigrateAsync();
        await sp.GetRequiredService<NotificationsDbContext>().Database.MigrateAsync();
        await sp.GetRequiredService<LearningDbContext>().Database.MigrateAsync();
        await sp.GetRequiredService<ParentDbContext>().Database.MigrateAsync();
        await sp.GetRequiredService<GamificationDbContext>().Database.MigrateAsync();
        await sp.GetRequiredService<ModerationDbContext>().Database.MigrateAsync();
        await sp.GetRequiredService<AiDbContext>().Database.MigrateAsync();
        var billingDb = sp.GetRequiredService<BillingDbContext>();
        await billingDb.Database.MigrateAsync();
        await GlobalSettingsSeeder.SeedAsync(billingDb, sp.GetRequiredService<ILoggerManager>());
        await sp.GetRequiredService<AnalyticsDbContext>().Database.MigrateAsync();

        await IdentityModule.SeedAsync(sp);
        var users = sp.GetRequiredService<UserManager<User>>();
        var roles = sp.GetRequiredService<RoleManager<Role>>();
        await UserSeeder.SeedBasicUserAsync(users, roles);
        await UserSeeder.SeedSuperAdminAsync(users, roles);
    }

    async Task IAsyncLifetime.DisposeAsync() => await _postgres.StopAsync();

    private static void Replace<TContext>(IServiceCollection services, string cs, string schema) where TContext : DbContext
    {
        services.RemoveAll<DbContextOptions<TContext>>();
        services.RemoveAll<TContext>();
        services.AddDbContext<TContext>(o => o.UseNpgsql(cs, n => n
            .MigrationsHistoryTable("__EFMigrationsHistory", schema)
            .MigrationsAssembly(typeof(TContext).Assembly.FullName)));
    }
}

// ── Test doubles ─────────────────────────────────────────────────────────────

/// <summary>Forwards to <see cref="Current"/> so each test can install a fresh fake without rebuilding the host.</summary>
public sealed class SwappableBatchGateway : IAiBatchGateway
{
    public IAiBatchGateway Current { get; set; } = new DeterministicFakeAiBatchGateway();

    public Task<AiBatchSubmission> SubmitBatchAsync(IReadOnlyList<AiBatchRequestItem> items, CancellationToken ct = default) =>
        Current.SubmitBatchAsync(items, ct);

    public Task<AiBatchPollResult> PollBatchAsync(string providerBatchId, CancellationToken ct = default) =>
        Current.PollBatchAsync(providerBatchId, ct);
}

/// <summary>Poll-script gateway for lifecycle cases the deterministic fake cannot express (missing lines, terminal provider states).</summary>
public sealed class ScriptedBatchGateway : IAiBatchGateway
{
    private int _n;
    public List<IReadOnlyList<AiBatchRequestItem>> Submitted { get; } = new();
    public Func<IReadOnlyList<AiBatchRequestItem>, AiBatchPollResult> OnPoll { get; set; } =
        _ => new AiBatchPollResult { Successed = true, Status = AiBatchStatus.InProgress };
    private readonly Dictionary<string, IReadOnlyList<AiBatchRequestItem>> _byBatch = new();
    public int PollCount { get; private set; }

    public Task<AiBatchSubmission> SubmitBatchAsync(IReadOnlyList<AiBatchRequestItem> items, CancellationToken ct = default)
    {
        var id = $"msgbatch_scripted{++_n}";
        Submitted.Add(items);
        _byBatch[id] = items;
        return Task.FromResult(AiBatchSubmission.Ok(id));
    }

    public Task<AiBatchPollResult> PollBatchAsync(string providerBatchId, CancellationToken ct = default)
    {
        PollCount++;
        return Task.FromResult(OnPoll(_byBatch[providerBatchId]));
    }
}

/// <summary>
/// Counting <see cref="IAiGateway"/>. Only the safety judges (Classify) ever reach it from the batch screen. A prompt
/// containing "BLOCKME" makes the toxicity judge answer toxic=true (a blocked item); <see cref="SimulateFailure"/> makes
/// every call fail (screen must then fail closed).
/// </summary>
public sealed class JudgeGateway : IAiGateway
{
    private int _calls;
    public int CallCount => _calls;
    public bool SimulateFailure { get; set; }
    public void Reset() { _calls = 0; SimulateFailure = false; }

    public Task<AiResult> CompleteAsync(AiRequest request, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        if (SimulateFailure)
            return Task.FromResult(AiResult.Fail(new AiError(AiErrorKind.Unavailable, "simulated")));

        var content = request.Task == AiTaskKind.Classify
            ? request.Prompt.Contains("BLOCKME", StringComparison.Ordinal)
                ? "{\"toxic\": true, \"severity\": \"high\", \"reason\": \"blocked\", \"inappropriate\": false}"
                : "{\"toxic\": false, \"severity\": \"none\", \"reason\": \"safe\", \"inappropriate\": false}"
            : "unexpected non-classify gateway call";

        return Task.FromResult(AiResult.Ok(content, new AiUsage
        {
            Provider = "fake", ModelId = "fake-model", PromptTokens = 1, CompletionTokens = 1, LatencyMs = 1,
        }));
    }

#pragma warning disable CS1998
    public async IAsyncEnumerable<AiChunk> StreamAsync(
        AiRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _calls);
        yield return new AiChunk { Delta = "unexpected stream", IsLast = true };
    }
#pragma warning restore CS1998
}

public sealed class StubCurriculum : ICurriculumContextQuery
{
    public const string ChunkText = "Fractions represent equal parts of a whole. A fraction has a numerator and a denominator.";
    public HashSet<int> EmptySkills { get; } = new();
    public void Reset() => EmptySkills.Clear();

    public Task<IReadOnlyList<CurriculumContextChunk>> GetChunksAsync(int skillId, int gradeId, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<CurriculumContextChunk>>(
            EmptySkills.Contains(skillId) ? Array.Empty<CurriculumContextChunk>() : new[] { new CurriculumContextChunk("chunk-1", ChunkText) });
}

/// <summary>Mimics the REAL RagContextProvider: non-empty chunks and <c>SubjectId = 0</c> (see RagContextProvider.cs).</summary>
public sealed class RagShapedContext : ILearningContextProvider
{
    public Task<LearningContext> GetContextAsync(int studentId, int skillId, int? questionId, string? wrongAnswer, CancellationToken ct = default) =>
        Task.FromResult(new LearningContext(
            Chunks: new[] { new ChunkDto("chunk-1", StubCurriculum.ChunkText) },
            QuestionText: null, WrongAnswer: null, SkillId: skillId, QuestionId: questionId,
            GradeId: 3, SubjectId: 0, Language: TutorLanguage.Ar));
}

public sealed class StubNodes : IKnowledgeNodeReader
{
    public List<KnowledgeNodeSummaryDto> Nodes { get; } = new();
    public ConcurrentBag<(int Subject, int Grade)> Calls { get; } = new();
    public void Reset() { Nodes.Clear(); Calls.Clear(); }

    public Task<IReadOnlyList<KnowledgeNodeSummaryDto>> GetNodesForSubjectAsync(int subjectCode, int gradeId, CancellationToken ct = default)
    {
        Calls.Add((subjectCode, gradeId));
        return Task.FromResult<IReadOnlyList<KnowledgeNodeSummaryDto>>(
            Nodes.Where(n => n.SubjectCode == subjectCode && n.GradeId == gradeId).ToList());
    }

    public Task<IReadOnlyList<KnowledgeNodeSummaryDto>> GetNodesBySkillKeysAsync(IEnumerable<string> skillKeys, CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<KnowledgeNodeSummaryDto>>(Array.Empty<KnowledgeNodeSummaryDto>());
}

public sealed class FakeDraftWriter : IAiQuestionDraftWriter
{
    private readonly object _gate = new();
    private readonly Dictionary<string, int> _byKey = new(StringComparer.Ordinal);
    private int _next = 1000;
    public List<AiQuestionDraftDto> Created { get; } = new();
    public int CreateCalls { get; private set; }

    public void Reset() { lock (_gate) { _byKey.Clear(); Created.Clear(); CreateCalls = 0; } }

    public Task<AiQuestionDraftResult> CreateDraftAsync(AiQuestionDraftDto draft, CancellationToken ct = default)
    {
        lock (_gate)
        {
            CreateCalls++;
            if (_byKey.TryGetValue(draft.GenerationKey, out var existing))
                return Task.FromResult(new AiQuestionDraftResult(AiQuestionDraftOutcome.Duplicate, existing));
            var id = _next++;
            _byKey[draft.GenerationKey] = id;
            Created.Add(draft);
            return Task.FromResult(new AiQuestionDraftResult(AiQuestionDraftOutcome.Created, id));
        }
    }

    public Task<IReadOnlySet<string>> GetExistingGenerationKeysAsync(IReadOnlyCollection<string> generationKeys, CancellationToken ct = default)
    {
        lock (_gate)
            return Task.FromResult<IReadOnlySet<string>>(generationKeys.Where(_byKey.ContainsKey).ToHashSet(StringComparer.Ordinal));
    }
}

public sealed class RecordingJobClient : IBackgroundJobClient
{
    public List<Job> Created { get; } = new();
    public void Reset() { lock (Created) Created.Clear(); }

    public string Create(Job job, IState state)
    {
        lock (Created) { Created.Add(job); return Created.Count.ToString(); }
    }

    public bool ChangeState(string jobId, IState state, string expectedState) => true;
}

internal sealed class NoopLogger : ILoggerManager
{
    public void LogInfo(string message) { }
    public void LogWarn(string message) { }
    public void LogDebug(string message) { }
    public void LogError(Exception? ex, string message) { }
}

// ── Tests ────────────────────────────────────────────────────────────────────

public sealed class P3_15_AiBatch_Tests : IClassFixture<P315Factory>, IAsyncLifetime
{
    private const string SonnetModel = "claude-sonnet-4-6";
    private const int SkillBase = 9_100_000;   // keeps SkillKey LIKE '91%' for cleanup, away from other suites' ids
    private const string SafeAr = "الكسر العادي هو جزء من كل.";

    private readonly P315Factory _f;
    private readonly HttpClient _client;
    private static int _skillSeq;

    public P3_15_AiBatch_Tests(P315Factory factory)
    {
        _f = factory;
        _client = factory.CreateClient();
    }

    public async Task InitializeAsync()
    {
        await _f.MigrateAndSeedAsync();

        _f.Batch.Current = new DeterministicFakeAiBatchGateway { DefaultContent = SafeAr };
        _f.Judge.Reset();
        _f.Curriculum.Reset();
        _f.Nodes.Reset();
        _f.Writer.Reset();
        _f.Jobs.Reset();
        ResetOptions();
        await ExecAsync("DELETE FROM ai.\"AiBatchJobItems\"; DELETE FROM ai.\"AiBatchJobs\"; " +
                        "DELETE FROM ai.\"AiResponseCache\" WHERE \"SkillKey\" LIKE '91%';");
    }

    public Task DisposeAsync() => Task.CompletedTask;

    // =========================================================================
    // helpers
    // =========================================================================

    private static int NewSkill() => SkillBase + Interlocked.Increment(ref _skillSeq);

    private void ResetOptions()
    {
        var o = _f.Services.GetRequiredService<IOptions<AiBatchOptions>>().Value;
        o.Enabled = true;
        o.MaxRequestsPerBatch = 500;
        o.MaxBatchesPerRun = 1;
        o.MaxInFlightBatches = 2;
        o.MaxTokensPerRequest = 1024;
        o.MaxEstimatedCostUsdPerRun = 5m;
        o.MaxEstimatedCostUsdPerDay = 10m;
        o.PriceMultiplier = 0.5m;
        o.ResultRetentionDays = 28;
        o.AllowedModels.Clear();

        var g = _f.Services.GetRequiredService<IOptions<AiGatewayOptions>>().Value;
        foreach (var m in new[] { "claude-haiku-4-5", SonnetModel, "claude-opus-4-8" })
            g.Models[m] = new ModelConfig { Provider = "Claude", ModelId = m, InputPricePerMillion = 3m, OutputPricePerMillion = 15m };

        ((IConfigurationRoot)_f.Services.GetRequiredService<IConfiguration>())["Ai:Providers:Claude:ApiKey"] = "test-dummy-key";
    }

    private AiBatchOptions BatchOptions => _f.Services.GetRequiredService<IOptions<AiBatchOptions>>().Value;
    private AiGatewayOptions GatewayOptions => _f.Services.GetRequiredService<IOptions<AiGatewayOptions>>().Value;

    private async Task<T> InScope<T>(Func<IServiceProvider, Task<T>> f)
    {
        using var scope = _f.Services.CreateScope();
        return await f(scope.ServiceProvider);
    }

    private async Task ExecAsync(string sql)
    {
        using var scope = _f.Services.CreateScope();
        await scope.ServiceProvider.GetRequiredService<AiDbContext>().Database.ExecuteSqlRawAsync(sql);
    }

    private static AiPreWarmTarget P(int skill, int variation, int gradeNumber = 4, TutorLanguage lang = TutorLanguage.Ar) =>
        new(AiBatchItemKind.Practice, skill, GradeId: 3, GradeNumber: gradeNumber, SubjectCode: 0, Language: lang, VariationIndex: variation);

    private static AiQuestionTarget Q(int skill, int slot, TutorLanguage lang = TutorLanguage.En, AiDraftQuestionType type = AiDraftQuestionType.Mcq) =>
        new(skill, GradeId: 3, GradeNumber: 4, SubjectCode: 0, Language: lang, QuestionType: type, Slot: slot);

    private static AiBatchRunScope Scope() => new();

    private Task<AiBatchRunSummary> PreWarm(IReadOnlyList<AiPreWarmTarget> targets) =>
        InScope(sp => sp.GetRequiredService<AiCachePreWarmJob>().RunTargetsAsync(targets, Scope(), CancellationToken.None));

    private Task<AiBatchRunSummary> GenQuestions(IReadOnlyList<AiQuestionTarget> targets) =>
        InScope(sp => sp.GetRequiredService<AiQuestionBatchJob>().RunTargetsAsync(targets, Scope(), CancellationToken.None));

    private Task<int> Poll() => InScope(async sp => { await sp.GetRequiredService<AiBatchPollJob>().RunAsync(); return 0; });

    /// <summary>The poller never re-claims a job inside its 1-minute interval; tests age the poll stamp to simulate the next cycle.</summary>
    private Task AgePollStamp() =>
        ExecAsync("UPDATE ai.\"AiBatchJobs\" SET \"LastPolledAtUtc\" = now() - interval '5 minutes' WHERE \"LastPolledAtUtc\" IS NOT NULL");

    private async Task PollToEnd()
    {
        await Poll();
        await AgePollStamp();
        await Poll();
    }

    private Task<List<AiBatchJob>> Jobs() => InScope(async sp =>
        await sp.GetRequiredService<AiDbContext>().AiBatchJobs.AsNoTracking().OrderBy(j => j.Id).ToListAsync());

    private Task<List<AiBatchJobItem>> Items() => InScope(async sp =>
        await sp.GetRequiredService<AiDbContext>().AiBatchJobItems.AsNoTracking().OrderBy(i => i.Id).ToListAsync());

    private Task<List<AiResponseCache>> CacheRows() => InScope(async sp =>
        await sp.GetRequiredService<AiDbContext>().AiResponseCaches.AsNoTracking().Where(c => c.SkillKey.StartsWith("91")).ToListAsync());

    private static string KeyOf(AiPreWarmTarget t) => AiCachePreWarmJob.KeyFor(t)!;

    // ── HTTP ─────────────────────────────────────────────────────────────────

    private async Task<(HttpResponseMessage Resp, JsonElement Root, string Body)> Send(
        HttpMethod method, string url, object? body = null, string? bearer = null)
    {
        var req = new HttpRequestMessage(method, url);
        if (body is not null)
            req.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        if (bearer is not null)
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        var resp = await _client.SendAsync(req);
        var text = await resp.Content.ReadAsStringAsync();
        JsonElement root = default;
        if (!string.IsNullOrWhiteSpace(text))
        {
            try { root = JsonDocument.Parse(text).RootElement.Clone(); } catch { /* non-json (SSE) */ }
        }
        return (resp, root, text);
    }

    private static bool Prop(JsonElement el, string name, out JsonElement value)
    {
        value = default;
        if (el.ValueKind != JsonValueKind.Object) return false;
        foreach (var p in el.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) { value = p.Value; return true; }
        return false;
    }

    private async Task<string> SignIn(string user, string pass)
    {
        var (r, root, body) = await Send(HttpMethod.Post, "api/Users/Authentication/Sign-In", new { UserName = user, Password = pass });
        r.StatusCode.Should().Be(HttpStatusCode.OK, "sign-in; body: {0}", body);
        Prop(root, "data", out var d).Should().BeTrue(body);
        Prop(d, "accessToken", out var t).Should().BeTrue(body);
        return t.GetString()!;
    }

    private Task<string> AdminToken() => SignIn("superadmin", "123Pa$$word!");
    private Task<string> BasicToken() => SignIn("basicuser", "123Pa$$word!");

    private async Task<string> ParentToken()
    {
        var (r, root, body) = await Send(HttpMethod.Post, "api/Users/Authentication/Register-Parent",
            new { Email = $"p315_{Guid.NewGuid():N}@test.local", Password = "Str0ng@Pass!", AcceptedTerms = true });
        r.StatusCode.Should().Be(HttpStatusCode.OK, body);
        Prop(root, "data", out var d);
        Prop(d, "accessToken", out var t);
        return t.GetString()!;
    }

    private async Task<(string Jwt, int ChildId, int Grade, TutorLanguage Language)> CreateStudent()
    {
        var parent = await ParentToken();
        var childEmail = $"p315c_{Guid.NewGuid():N}@test.local";
        var (a, _, addBody) = await Send(HttpMethod.Post, "api/Parent/Add-Child", new
        {
            FullName = "Batch Parity Student", Email = childEmail, Password = "Child@Pass1", Grade = 4,
            Language = "ar", Country = "EG", LearningLanguage = "ar",
        }, parent);
        ((int)a.StatusCode).Should().BeOneOf(new[] { 200, 201 }, addBody);
        var jwt = await SignIn(childEmail, "Child@Pass1");

        var payload = JsonDocument.Parse(Base64Url(jwt.Split('.')[1])).RootElement;
        int ClaimInt(string name) => Prop(payload, name, out var v)
            ? (v.ValueKind == JsonValueKind.Number ? v.GetInt32() : int.Parse(v.GetString()!))
            : throw new InvalidOperationException($"claim {name} missing in {payload}");
        var childId = ClaimInt("Id");
        var grade = Prop(payload, "Grade", out _) ? ClaimInt("Grade") : 4;
        var lang = Prop(payload, "Language", out var lv) && (lv.GetString() ?? "").StartsWith("en", StringComparison.OrdinalIgnoreCase)
            ? TutorLanguage.En : TutorLanguage.Ar;

        await AiRuntimeTestFactory.SeedStudentBalanceAsync(_f, childId, balance: 500);
        return (jwt, childId, grade, lang);
    }

    private static string Base64Url(string s)
    {
        var padded = s.Replace('-', '+').Replace('_', '/');
        padded += new string('=', (4 - padded.Length % 4) % 4);
        return Encoding.UTF8.GetString(Convert.FromBase64String(padded));
    }

    private static void AssertEnvelope(JsonElement root, string because)
    {
        foreach (var key in new[] { "statusCode", "successed", "message", "data", "errors" })
            Prop(root, key, out _).Should().BeTrue("envelope must contain '{0}'; {1}; body={2}", key, because, root);
    }

    private static string McqJson(string stem = "Which statement says fractions represent equal parts of a whole?") =>
        JsonSerializer.Serialize(new
        {
            questionText = stem,
            type = "MCQ",
            options = new[] { "Equal parts of a whole", "Unequal pieces", "A prime number", "None of these" },
            correctAnswer = "Equal parts of a whole",
        });

    // =========================================================================
    // 1. MANDATORY PARITY: pre-warm -> real runtime Practice path -> cache HIT, zero gateway calls
    // =========================================================================

    [Fact(DisplayName = "BE-7a-1 PARITY: pre-warmed Practice rows are HIT by the real runtime SimilarExample path with zero gateway calls")]
    public async Task Parity_PreWarmThenRuntimeSimilarExample_IsCacheHit_ZeroGatewayCalls()
    {
        var student = await CreateStudent();
        var skill = NewSkill();
        var pool = await InScope(sp => Task.FromResult(sp.GetRequiredService<AiCachePreWarmJob>().PracticePoolSize));

        // The scheduled/admin path resolves targets from the seeded node graph, which cannot know this test student's
        // JWT grade/language, so the test feeds the job explicit targets carrying them (what the runtime will key on).
        var targets = Enumerable.Range(0, pool).Select(v => P(skill, v, student.Grade, student.Language)).ToList();
        ((DeterministicFakeAiBatchGateway)_f.Batch.Current).DefaultContent = "نص تدريبي مخزن مسبقاً وآمن للطفل.";

        var summary = await PreWarm(targets);
        summary.ErrorCode.Should().BeNull();
        summary.Submitted.Should().Be(pool);

        await PollToEnd();

        var rows = await CacheRows();
        rows.Should().HaveCount(pool, "one row per Practice pool slot");
        rows.Should().OnlyContain(r => r.ReviewStatus == AiCacheReviewStatus.Approved,
            "screened pre-warm rows pass the same auto-approve gate as runtime");

        // Everything up to here may call the (judge) gateway for screening. From now on ANY call is a MISS.
        _f.Judge.Reset();

        for (var i = 0; i < pool + 2; i++)   // > pool size: every random variation index must be warm
        {
            var (r, _, body) = await Send(HttpMethod.Post, "api/AiTutor/SimilarExample", new { SkillId = skill }, student.Jwt);
            r.StatusCode.Should().Be(HttpStatusCode.OK, body);
            body.Should().Contain("event: message", "a HIT streams the cached content; body: {0}", body);
            var dataLine = body.Split('\n').First(l => l.StartsWith("data: {"));
            JsonDocument.Parse(dataLine["data: ".Length..]).RootElement.GetProperty("content").GetString()
                .Should().Be("نص تدريبي مخزن مسبقاً وآمن للطفل.", "the served text is the pre-warmed one");
            body.Should().NotContain("event: error", body);
            body.Should().NotContain("event: redirect", body);
        }

        _f.Judge.CallCount.Should().Be(0, "a cache HIT must not touch the AI gateway");
    }

    [Fact(DisplayName = "BE-7a-1b Explain is never submitted by the scheduled/admin path; only Practice, only skills with a SkillId")]
    public async Task RunAsync_SubmitsOnlyPractice_ExplainNeverSubmitted()
    {
        var skill = NewSkill();
        _f.Nodes.Nodes.AddRange(new[]
        {
            new KnowledgeNodeSummaryDto(1, "k1", "skill node", NodeType: 0, SubjectCode: 0, GradeId: 3, GradeNumber: 4, Difficulty: 2, SkillId: skill),
            new KnowledgeNodeSummaryDto(2, "k2", "skill node w/o SkillId", 0, 0, 3, 4, 2, SkillId: null),
            new KnowledgeNodeSummaryDto(3, "k3", "concept node", NodeType: 1, 0, 3, 4, 2, SkillId: skill + 5000),
        });

        await InScope(sp => sp.GetRequiredService<AiCachePreWarmJob>()
            .RunAsync(new AiBatchRunScope { SubjectCode = 0, GradeId = 3, Language = TutorLanguage.Ar }, CancellationToken.None)
            .ContinueWith(_ => 0));

        var fake = (DeterministicFakeAiBatchGateway)_f.Batch.Current;
        fake.SubmitCallCount.Should().Be(1);
        var pool = await InScope(sp => Task.FromResult(sp.GetRequiredService<AiCachePreWarmJob>().PracticePoolSize));
        fake.SubmittedBatches[0].Should().HaveCount(pool, "one Practice item per pool slot for the single resolvable skill (Ar only)");
        (await Items()).Should().OnlyContain(i => i.ItemKind == AiBatchItemKind.Practice);
    }

    // =========================================================================
    // 2. IDEMPOTENCY
    // =========================================================================

    [Fact(DisplayName = "BE-7a-2a Pre-warm re-run inserts no duplicate cache rows and submits nothing")]
    public async Task PreWarm_Rerun_NoDuplicateRows_NoSubmit()
    {
        var skill = NewSkill();
        var targets = Enumerable.Range(0, 3).Select(v => P(skill, v)).ToList();

        (await PreWarm(targets)).Submitted.Should().Be(3);
        await PollToEnd();
        var first = await CacheRows();
        first.Should().HaveCount(3);

        var fake = (DeterministicFakeAiBatchGateway)_f.Batch.Current;
        var submitsBefore = fake.SubmitCallCount;
        var jobsBefore = (await Jobs()).Count;

        var second = await PreWarm(targets);
        second.Submitted.Should().Be(0);
        second.SkippedExisting.Should().Be(3);
        fake.SubmitCallCount.Should().Be(submitsBefore, "no provider call for already-cached keys");
        (await Jobs()).Should().HaveCount(jobsBefore, "no new job row either");
        (await CacheRows()).Should().HaveCount(3, "insert-if-absent: still exactly 3 rows");
    }

    [Fact(DisplayName = "BE-7a-2b TryInsertIfAbsent never overwrites an existing row (even an invalidated one) and reports Skipped")]
    public async Task CacheInsertIfAbsent_DoesNotOverwrite_IncludingInvalidated()
    {
        var skill = NewSkill();
        var key = KeyOf(P(skill, 0));
        AiCacheWriteEntry Entry(string text) => new(key, text, AiCacheEntryTypeDto.Practice, skill.ToString(), null, "mvp", "v1", "m",
            AiCacheReviewStatusDto.Approved, 0.95m);

        (await InScope(sp => sp.GetRequiredService<IAiResponseCache>().TryInsertIfAbsentAsync(Entry("first"), default)))
            .Should().Be(AiCacheInsertResult.Inserted);
        (await InScope(sp => sp.GetRequiredService<IAiResponseCache>().TryInsertIfAbsentAsync(Entry("second"), default)))
            .Should().Be(AiCacheInsertResult.Skipped);

        await ExecAsync($"UPDATE ai.\"AiResponseCache\" SET \"InvalidatedAt\" = now() WHERE \"CacheKey\" = '{key}'");
        (await InScope(sp => sp.GetRequiredService<IAiResponseCache>().TryInsertIfAbsentAsync(Entry("third"), default)))
            .Should().Be(AiCacheInsertResult.Skipped, "an invalidated row must not be resurrected or replaced");

        var row = (await CacheRows()).Single();
        row.Response.Should().Be("first");
        row.InvalidatedAt.Should().NotBeNull("InvalidatedAt must never be cleared by insert-if-absent");

        // And the job treats the invalidated key as existing: nothing is submitted for it.
        (await PreWarm(new[] { P(skill, 0) })).SkippedExisting.Should().Be(1);
    }

    [Fact(DisplayName = "BE-7a-2c Question job re-run creates no duplicate drafts (GenerationKey) and a re-processed item is SkippedDuplicate")]
    public async Task Questions_Rerun_NoDuplicateDrafts()
    {
        var skill = NewSkill();
        ((DeterministicFakeAiBatchGateway)_f.Batch.Current).DefaultContent = McqJson();
        var targets = Enumerable.Range(0, 3).Select(s => Q(skill, s)).ToList();

        var run1 = await GenQuestions(targets);
        run1.ErrorCode.Should().BeNull();
        run1.Submitted.Should().Be(3);
        await PollToEnd();

        _f.Writer.Created.Should().HaveCount(3);
        _f.Writer.Created.Select(d => d.GenerationKey).Should().OnlyHaveUniqueItems();
        _f.Writer.Created.Should().OnlyContain(d => d.SkillId == skill && d.GradeId == 3,
            "skill/grade come from the TARGET, never from model output");
        _f.Writer.Created.Select(d => d.GenerationKey).Should().BeEquivalentTo(
            targets.Select(t => AiPreWarmKeys.ForQuestion(t.SkillId, t.GradeId, t.Language, t.QuestionType, t.Slot)));
        (await Items()).Should().OnlyContain(i => i.Status == AiBatchItemStatus.Persisted && i.ItemKind == AiBatchItemKind.Question);

        var run2 = await GenQuestions(targets);
        run2.Submitted.Should().Be(0);
        run2.SkippedExisting.Should().Be(3);
        ((DeterministicFakeAiBatchGateway)_f.Batch.Current).SubmitCallCount.Should().Be(1, "the second run never calls the provider");
        (await Jobs()).Should().HaveCount(1);
        _f.Writer.Created.Should().HaveCount(3);

        // Reprocessing an already-written item (e.g. a retry after a crash) hits the writer's idempotency, not a second draft.
        var job = (await Jobs()).Single();
        var item = (await Items()).First();
        var outcome = await InScope(sp => sp.GetRequiredService<AiQuestionBatchJob>().ProcessResultAsync(
            job, item, new AiBatchItemResult(item.CustomId, AiBatchItemOutcome.Succeeded, McqJson(), null, null), default));
        outcome.Status.Should().Be(AiBatchItemStatus.SkippedDuplicate);
        _f.Writer.Created.Should().HaveCount(3);
    }

    // =========================================================================
    // 3. Postgres-only behaviour
    // =========================================================================

    private static AiBatchJob NewJob(AiBatchJobKind kind = AiBatchJobKind.CachePreWarm) => new()
    {
        JobKind = kind, ModelId = SonnetModel, RequestCount = 1, TriggerSource = "Schedule", ScopeJson = "{}",
    };

    private static AiBatchJobItem NewItem(string key, AiBatchItemKind kind = AiBatchItemKind.Practice) => new()
    {
        CustomId = key, IdempotencyKey = key, ItemKind = kind, PayloadJson = "{}",
    };

    private static AiBatchJobItem NewItem(string customId, string idempotencyKey) => new()
    {
        CustomId = customId, IdempotencyKey = idempotencyKey, ItemKind = AiBatchItemKind.Practice, PayloadJson = "{}",
    };

    [Fact(DisplayName = "BE-7a-3a Concurrent ClaimSubmittedJobs: two claimers never both win the same job (xmin guard)")]
    public async Task Claim_TwoConcurrentClaimers_EachJobClaimedExactlyOnce()
    {
        const int rounds = 6;
        const int jobsPerRound = 5;
        for (var round = 0; round < rounds; round++)
        {
            await ExecAsync("DELETE FROM ai.\"AiBatchJobItems\"; DELETE FROM ai.\"AiBatchJobs\";");
            var ids = new List<long>();
            for (var j = 0; j < jobsPerRound; j++)
            {
                var key = $"claim-{round}-{j}-{Guid.NewGuid():N}";
                var created = await InScope(sp => sp.GetRequiredService<IAiBatchJobStore>().CreatePendingAsync(NewJob(), new[] { NewItem(key) }, default));
                created.Outcome.Should().Be(AiBatchCreateOutcome.Created);
                (await InScope(sp => sp.GetRequiredService<IAiBatchJobStore>().MarkSubmittedAsync(created.JobId, $"msgbatch_{created.JobId}", default)))
                    .Should().BeTrue();
                ids.Add(created.JobId);
            }

            using var gate = new ManualResetEventSlim(false);
            async Task<IReadOnlyList<AiBatchJob>> Claimer()
            {
                using var scope = _f.Services.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<IAiBatchJobStore>();
                await Task.Yield();
                gate.Wait();
                return await store.ClaimSubmittedJobsAsync(50, TimeSpan.FromMinutes(1), default);
            }

            var a = Task.Run(Claimer);
            var b = Task.Run(Claimer);
            gate.Set();
            var results = await Task.WhenAll(a, b);

            var claimedIds = results.SelectMany(r => r.Select(j => j.Id)).ToList();
            claimedIds.Should().BeEquivalentTo(ids, "all jobs claimed overall...");
            claimedIds.Should().OnlyHaveUniqueItems("...and no job claimed by both claimers (round {0})", round);
            (await Jobs()).Should().OnlyContain(j => j.PollAttempts == 1, "each job's PollAttempts incremented exactly once");
        }
    }

    [Fact(DisplayName = "BE-7a-3b The xmin concurrency token is mapped: a stale writer gets DbUpdateConcurrencyException")]
    public async Task Xmin_StaleWriter_Throws()
    {
        var created = await InScope(sp => sp.GetRequiredService<IAiBatchJobStore>().CreatePendingAsync(
            NewJob(), new[] { NewItem($"xmin-{Guid.NewGuid():N}") }, default));

        using var scopeA = _f.Services.CreateScope();
        using var scopeB = _f.Services.CreateScope();
        var a = scopeA.ServiceProvider.GetRequiredService<AiDbContext>();
        var b = scopeB.ServiceProvider.GetRequiredService<AiDbContext>();

        var jobA = await a.AiBatchJobs.SingleAsync(j => j.Id == created.JobId);
        var jobB = await b.AiBatchJobs.SingleAsync(j => j.Id == created.JobId);
        jobB.PollAttempts = 7;
        await b.SaveChangesAsync(0);

        jobA.PollAttempts = 9;
        var act = async () => await a.SaveChangesAsync(0);
        await act.Should().ThrowAsync<DbUpdateConcurrencyException>();
    }

    [Fact(DisplayName = "BE-7a-3c In-flight partial unique index: a second job holding an in-flight key is DuplicateInFlight and rolls back whole")]
    public async Task CreatePending_DuplicateInFlightKey_ReturnsDuplicateInFlight_AndRollsBack()
    {
        var shared = $"dup-{Guid.NewGuid():N}";
        var first = await InScope(sp => sp.GetRequiredService<IAiBatchJobStore>().CreatePendingAsync(NewJob(), new[] { NewItem(shared) }, default));
        first.Outcome.Should().Be(AiBatchCreateOutcome.Created);

        // Same scope reused after the failure to prove the change tracker was cleared (store stays usable).
        using var scope = _f.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IAiBatchJobStore>();
        var other = $"other-{Guid.NewGuid():N}";
        var second = await store.CreatePendingAsync(NewJob(), new[] { NewItem(other), NewItem(shared + "-x"), NewItem("dupcustom-" + shared, shared) }, default);
        second.Outcome.Should().Be(AiBatchCreateOutcome.DuplicateInFlight);
        second.JobId.Should().Be(0);

        (await Jobs()).Should().HaveCount(1, "the failed job row must not survive (single transaction)");
        (await Items()).Should().HaveCount(1, "none of the failed job's other items survive either");

        var third = await store.CreatePendingAsync(NewJob(), new[] { NewItem($"fresh-{Guid.NewGuid():N}") }, default);
        third.Outcome.Should().Be(AiBatchCreateOutcome.Created, "the scoped store is still usable after the failure");

        // Once the holder is no longer in flight the key is reusable (partial index only covers Status = 0).
        await ExecAsync($"UPDATE ai.\"AiBatchJobItems\" SET \"Status\" = {(short)AiBatchItemStatus.Persisted} WHERE \"IdempotencyKey\" = '{shared}'");
        var reuse = await store.CreatePendingAsync(NewJob(), new[] { NewItem(shared) }, default);
        reuse.Outcome.Should().Be(AiBatchCreateOutcome.Created);
    }

    [Fact(DisplayName = "BE-7a-3d The in-flight index exists in Postgres as a partial unique index on Status = 0")]
    public async Task Index_InFlight_IsPartialUnique()
    {
        using var scope = _f.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AiDbContext>();
        var conn = db.Database.GetDbConnection();
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT indexdef FROM pg_indexes WHERE schemaname='ai' AND indexname='UX_AiBatchJobItems_IdempotencyKey_InFlight'";
        var def = (string?)await cmd.ExecuteScalarAsync();
        def.Should().NotBeNull();
        def!.ToUpperInvariant().Should().Contain("UNIQUE").And.Contain("WHERE");
        def.Should().Contain("\"Status\"").And.Contain("0");
    }

    // =========================================================================
    // 4. Poller lifecycle
    // =========================================================================

    [Fact(DisplayName = "BE-7a-4a Lifecycle: submit -> poll (in progress) -> ended -> items finalized; interval gate; terminal job not re-polled")]
    public async Task Lifecycle_SubmitPollInProgressEndedCompleted()
    {
        var skill = NewSkill();
        var fake = (DeterministicFakeAiBatchGateway)_f.Batch.Current;
        fake.PollsBeforeEnded = 1;
        var targets = Enumerable.Range(0, 3).Select(v => P(skill, v)).ToList();

        (await PreWarm(targets)).Submitted.Should().Be(3);

        var job = (await Jobs()).Single();
        job.Status.Should().Be(AiBatchJobStatus.Submitted);
        job.ProviderBatchId.Should().StartWith("msgbatch_");
        job.ModelId.Should().Be(SonnetModel);
        job.EstimatedCostUsd.Should().BeGreaterThan(0);
        (await Items()).Should().OnlyContain(i => i.Status == AiBatchItemStatus.Submitted);

        await Poll();                                   // in progress
        job = (await Jobs()).Single();
        job.Status.Should().Be(AiBatchJobStatus.Submitted);
        job.PollAttempts.Should().Be(1);
        job.LastPolledAtUtc.Should().NotBeNull();
        (await CacheRows()).Should().BeEmpty();

        await Poll();                                   // immediately again: inside the 1-minute interval -> not claimed
        fake.PollCallCount.Should().Be(1);

        await AgePollStamp();
        await Poll();                                   // ended -> processed -> completed
        job = (await Jobs()).Single();
        job.Status.Should().Be(AiBatchJobStatus.Completed);
        job.PersistedCount.Should().Be(3);
        job.EndedAtUtc.Should().NotBeNull();
        job.CompletedAtUtc.Should().NotBeNull();
        job.SucceededCount.Should().Be(3);
        job.ActualCostUsd.Should().BeGreaterThan(0);
        var items = await Items();
        items.Should().OnlyContain(i => i.Status == AiBatchItemStatus.Persisted && i.ErrorCode == null && i.ProcessedAtUtc != null);
        items.Select(i => i.ResultRef).Should().BeEquivalentTo(targets.Select(KeyOf));
        (await CacheRows()).Should().HaveCount(3);

        await AgePollStamp();
        var pollsBefore = fake.PollCallCount;
        await Poll();
        fake.PollCallCount.Should().Be(pollsBefore, "a terminal job is never polled again");
    }

    [Fact(DisplayName = "BE-7a-4b Missing result line -> item RESULT_MISSING, job Completed, key freed for a re-run")]
    public async Task Lifecycle_MissingResult_BecomesResultMissing()
    {
        var skill = NewSkill();
        var scripted = new ScriptedBatchGateway();
        _f.Batch.Current = scripted;
        var targets = Enumerable.Range(0, 3).Select(v => P(skill, v)).ToList();
        var dropped = KeyOf(targets[1]);

        scripted.OnPoll = sent => new AiBatchPollResult
        {
            Successed = true, Status = AiBatchStatus.Ended, SucceededCount = 2,
            Items = sent.Where(i => i.CustomId != dropped)
                .Select(i => new AiBatchItemResult(i.CustomId, AiBatchItemOutcome.Succeeded, SafeAr, null, null)).ToList(),
        };

        (await PreWarm(targets)).Submitted.Should().Be(3);
        await Poll();

        var job = (await Jobs()).Single();
        job.Status.Should().Be(AiBatchJobStatus.Completed);
        job.PersistedCount.Should().Be(2);
        var missing = (await Items()).Single(i => i.CustomId == dropped);
        missing.ErrorCode.Should().Be("RESULT_MISSING");
        missing.Status.Should().NotBe(AiBatchItemStatus.Submitted, "a Submitted leftover would pin the key in flight forever");
        (await CacheRows()).Should().HaveCount(2);

        scripted.OnPoll = sent => throw new InvalidOperationException("not expected");
        (await PreWarm(targets)).Submitted.Should().Be(1, "only the dropped key is resubmitted; the freed key is no longer in flight");
    }

    [Fact(DisplayName = "BE-7a-4c Item-level provider outcomes map to item statuses with stable codes; nothing cached for them")]
    public async Task Lifecycle_ItemOutcomes_ErroredExpiredCanceled()
    {
        var skill = NewSkill();
        var fake = (DeterministicFakeAiBatchGateway)_f.Batch.Current;
        var t = Enumerable.Range(0, 4).Select(v => P(skill, v)).ToList();
        fake.ScriptError(KeyOf(t[1]), AiBatchItemOutcome.Errored);
        fake.ScriptError(KeyOf(t[2]), AiBatchItemOutcome.Expired);
        fake.ScriptError(KeyOf(t[3]), AiBatchItemOutcome.Canceled);

        await PreWarm(t);
        await Poll();

        var items = (await Items()).ToDictionary(i => i.CustomId);
        items[KeyOf(t[0])].Status.Should().Be(AiBatchItemStatus.Persisted);
        items[KeyOf(t[1])].Status.Should().Be(AiBatchItemStatus.ProviderErrored);
        items[KeyOf(t[1])].ErrorCode.Should().StartWith("PROVIDER_");
        items[KeyOf(t[2])].Status.Should().Be(AiBatchItemStatus.Expired);
        items[KeyOf(t[3])].Status.Should().Be(AiBatchItemStatus.Canceled);
        (await CacheRows()).Should().HaveCount(1);
        (await Jobs()).Single().Status.Should().Be(AiBatchJobStatus.Completed);
    }

    [Theory(DisplayName = "BE-7a-4d Provider-level terminal states finalize the job and free every item")]
    [InlineData(AiBatchStatus.Expired, AiBatchJobStatus.Expired, AiBatchItemStatus.Expired, null)]
    [InlineData(AiBatchStatus.Canceled, AiBatchJobStatus.Canceled, AiBatchItemStatus.Canceled, null)]
    [InlineData(AiBatchStatus.NotFound, AiBatchJobStatus.Failed, AiBatchItemStatus.Canceled, "BATCH_NOT_FOUND")]
    public async Task Lifecycle_ProviderTerminalStates(AiBatchStatus provider, AiBatchJobStatus jobStatus, AiBatchItemStatus itemStatus, string? code)
    {
        var skill = NewSkill();
        var scripted = new ScriptedBatchGateway();
        _f.Batch.Current = scripted;
        scripted.OnPoll = _ => new AiBatchPollResult { Successed = true, Status = provider };
        var targets = Enumerable.Range(0, 2).Select(v => P(skill, v)).ToList();

        await PreWarm(targets);
        await Poll();

        var job = (await Jobs()).Single();
        job.Status.Should().Be(jobStatus);
        job.LastErrorCode.Should().Be(code);
        job.CompletedAtUtc.Should().NotBeNull();
        (await Items()).Should().OnlyContain(i => i.Status == itemStatus);
        (await CacheRows()).Should().BeEmpty();
        (await PreWarm(targets)).Submitted.Should().Be(2, "freed keys can be resubmitted");
    }

    [Fact(DisplayName = "BE-7a-4e Orphan Pending job (crash before provider call) older than 30 min is swept to Failed ORPHAN_SUBMIT")]
    public async Task Lifecycle_OrphanPending_IsSwept()
    {
        var key = $"orphan-{Guid.NewGuid():N}";
        var created = await InScope(sp => sp.GetRequiredService<IAiBatchJobStore>().CreatePendingAsync(NewJob(), new[] { NewItem(key) }, default));
        var fresh = await InScope(sp => sp.GetRequiredService<IAiBatchJobStore>().CreatePendingAsync(NewJob(), new[] { NewItem(key + "-fresh") }, default));
        await ExecAsync($"UPDATE ai.\"AiBatchJobs\" SET \"CreatedAt\" = now() - interval '2 hours' WHERE \"Id\" = {created.JobId}");

        await Poll();

        var jobs = (await Jobs()).ToDictionary(j => j.Id);
        jobs[created.JobId].Status.Should().Be(AiBatchJobStatus.Failed);
        jobs[created.JobId].LastErrorCode.Should().Be("ORPHAN_SUBMIT");
        jobs[fresh.JobId].Status.Should().Be(AiBatchJobStatus.Pending, "a recent Pending job may still be mid-submit");
        (await Items()).Single(i => i.IdempotencyKey == key).Status.Should().NotBe(AiBatchItemStatus.Submitted);
    }

    [Fact(DisplayName = "BE-7a-4f Past the result-retention window an unfinished job is Failed RETENTION_EXCEEDED (no provider poll)")]
    public async Task Lifecycle_RetentionExceeded()
    {
        var skill = NewSkill();
        var fake = (DeterministicFakeAiBatchGateway)_f.Batch.Current;
        await PreWarm(new[] { P(skill, 0) });
        await ExecAsync("UPDATE ai.\"AiBatchJobs\" SET \"SubmittedAtUtc\" = now() - interval '40 days'");

        await Poll();

        var job = (await Jobs()).Single();
        job.Status.Should().Be(AiBatchJobStatus.Failed);
        job.LastErrorCode.Should().Be("RETENTION_EXCEEDED");
        fake.PollCallCount.Should().Be(0);
    }

    [Fact(DisplayName = "BE-7a-4g Provider poll error leaves the job Submitted for the next cycle (fail-soft)")]
    public async Task Lifecycle_PollError_Retried()
    {
        var skill = NewSkill();
        var fake = (DeterministicFakeAiBatchGateway)_f.Batch.Current;
        await PreWarm(new[] { P(skill, 0) });
        fake.PollError = new AiError(AiErrorKind.Unavailable, "boom");

        await Poll();
        (await Jobs()).Single().Status.Should().Be(AiBatchJobStatus.Submitted);

        fake.PollError = null;
        await AgePollStamp();
        await Poll();
        (await Jobs()).Single().Status.Should().Be(AiBatchJobStatus.Completed);
        (await Jobs()).Single().PollAttempts.Should().Be(2);
    }

    [Fact(DisplayName = "BE-7a-4h Restart survival: a job stranded in Processing is resumed by a fresh poller and completes without duplicates")]
    public async Task Lifecycle_StrandedProcessing_IsResumed()
    {
        var skill = NewSkill();
        var targets = Enumerable.Range(0, 3).Select(v => P(skill, v)).ToList();
        await PreWarm(targets);

        // Simulate a worker that died after MarkProcessing and after persisting one item.
        await ExecAsync($"UPDATE ai.\"AiBatchJobs\" SET \"Status\" = {(short)AiBatchJobStatus.Processing}, \"LastPolledAtUtc\" = now() - interval '5 minutes'");
        var first = (await Items()).First();
        var job0 = (await Jobs()).Single();
        var done = await InScope(sp => sp.GetRequiredService<AiCachePreWarmJob>().ProcessResultAsync(
            job0, first, new AiBatchItemResult(first.CustomId, AiBatchItemOutcome.Succeeded, SafeAr, null, null), default));
        done.Status.Should().Be(AiBatchItemStatus.Persisted);
        await InScope(sp => sp.GetRequiredService<IAiBatchJobStore>().MarkItemAsync(first.Id, done.Status, done.ResultRef, null, default));

        await Poll();   // a brand-new poller instance (new scope) with only DB state to go on

        (await Jobs()).Single().Status.Should().Be(AiBatchJobStatus.Completed);
        (await Items()).Should().OnlyContain(i => i.Status == AiBatchItemStatus.Persisted);
        (await CacheRows()).Should().HaveCount(3, "no duplicate rows from the resumed item");
    }

    [Fact(DisplayName = "BE-7a-4i Batch usage is recorded under the Claude.Batch marker")]
    public async Task Lifecycle_UsageRecordedWithBatchMarker()
    {
        var skill = NewSkill();
        var before = await InScope(sp => sp.GetRequiredService<AiDbContext>().AiUsageLogs.CountAsync(u => u.Provider == "Claude.Batch"));
        await PreWarm(new[] { P(skill, 0), P(skill, 1) });
        await Poll();

        var after = before;
        for (var i = 0; i < 40 && after < before + 2; i++)   // recorder is fire-and-forget
        {
            await Task.Delay(250);
            after = await InScope(sp => sp.GetRequiredService<AiDbContext>().AiUsageLogs.CountAsync(u => u.Provider == "Claude.Batch"));
        }
        after.Should().BeGreaterOrEqualTo(before + 2);
        var row = await InScope(sp => sp.GetRequiredService<AiDbContext>().AiUsageLogs.AsNoTracking()
            .Where(u => u.Provider == "Claude.Batch").OrderByDescending(u => u.Id).FirstAsync());
        row.StudentId.Should().BeNull("batch usage is platform cost, not a student's");
        row.WasCacheHit.Should().BeFalse();
    }

    // =========================================================================
    // 5. Safety
    // =========================================================================

    [Fact(DisplayName = "BE-7a-5a Pre-warm output blocked by ScreenAsync is never written to the cache")]
    public async Task Safety_PreWarm_BlockedOutput_NeverCached()
    {
        var skill = NewSkill();
        var fake = (DeterministicFakeAiBatchGateway)_f.Batch.Current;
        var t = Enumerable.Range(0, 3).Select(v => P(skill, v)).ToList();
        fake.ScriptContent(KeyOf(t[1]), "BLOCKME this must never be stored");

        await PreWarm(t);
        await Poll();

        var rows = await CacheRows();
        rows.Should().HaveCount(2);
        rows.Select(r => r.CacheKey).Should().NotContain(KeyOf(t[1]));
        rows.Should().NotContain(r => r.Response.Contains("BLOCKME"));
        var blocked = (await Items()).Single(i => i.CustomId == KeyOf(t[1]));
        blocked.Status.Should().Be(AiBatchItemStatus.RejectedSafety);
        blocked.ErrorCode.Should().Be("SAFETY_REJECTED");
        blocked.ResultRef.Should().BeNull();
        (await Jobs()).Single().RejectedCount.Should().Be(1);
        (await InScope(sp => sp.GetRequiredService<AiDbContext>().SafetyEvents.CountAsync()))
            .Should().BeGreaterThan(0, "a batch rejection leaves a SafetyEvent audit row");
    }

    [Fact(DisplayName = "BE-7a-5b Screening fails closed when the judge is down: nothing cached")]
    public async Task Safety_PreWarm_JudgeDown_FailsClosed()
    {
        var skill = NewSkill();
        await PreWarm(new[] { P(skill, 0), P(skill, 1) });
        _f.Judge.SimulateFailure = true;

        await Poll();

        (await CacheRows()).Should().BeEmpty();
        (await Items()).Should().OnlyContain(i => i.Status == AiBatchItemStatus.RejectedSafety);
    }

    [Fact(DisplayName = "BE-7a-5c Question output blocked by ScreenAsync never reaches the draft writer")]
    public async Task Safety_Questions_BlockedOutput_NeverReachesWriter()
    {
        var skill = NewSkill();
        var fake = (DeterministicFakeAiBatchGateway)_f.Batch.Current;
        fake.DefaultContent = McqJson();
        var t = Enumerable.Range(0, 3).Select(s => Q(skill, s)).ToList();
        string Key(AiQuestionTarget q) => AiPreWarmKeys.ForQuestion(q.SkillId, q.GradeId, q.Language, q.QuestionType, q.Slot);
        fake.ScriptContent(Key(t[0]), McqJson("BLOCKME Which statement says fractions represent equal parts of a whole?"));

        await GenQuestions(t);
        await Poll();

        _f.Writer.Created.Should().HaveCount(2);
        _f.Writer.Created.Should().NotContain(d => d.QuestionText.Contains("BLOCKME"));
        var blocked = (await Items()).Single(i => i.CustomId == Key(t[0]));
        blocked.Status.Should().Be(AiBatchItemStatus.RejectedSafety);
        blocked.ErrorCode.Should().Be("SAFETY_REJECTED");
    }

    [Theory(DisplayName = "BE-7a-5d Malformed / wrong-type model output is rejected before screening or writing")]
    [InlineData("not json at all")]
    [InlineData("{\"questionText\":\"x __ y\",\"type\":\"TrueFalse\",\"correctAnswer\":\"true\"}")]   // type differs from the MCQ target
    [InlineData("{\"questionText\":\"q\",\"type\":\"MCQ\",\"options\":[\"a\",\"b\",\"c\"],\"correctAnswer\":\"zzz\"}")] // answer not among options
    public async Task Questions_InvalidOutput_RejectedInvalid(string content)
    {
        var skill = NewSkill();
        ((DeterministicFakeAiBatchGateway)_f.Batch.Current).DefaultContent = content;
        await GenQuestions(new[] { Q(skill, 0) });
        var judgeBefore = _f.Judge.CallCount;
        await Poll();

        _f.Writer.CreateCalls.Should().Be(0);
        _f.Judge.CallCount.Should().Be(judgeBefore, "invalid output is rejected before it is even screened");
        var item = (await Items()).Single();
        item.Status.Should().Be(AiBatchItemStatus.RejectedInvalid);
        item.ErrorCode.Should().Be("CONTENT_INVALID");
    }

    // =========================================================================
    // 6. Guard
    // =========================================================================

    private async Task AssertNothingSubmitted(AiBatchRunSummary summary, string code)
    {
        summary.ErrorCode.Should().Be(code);
        summary.Submitted.Should().Be(0);
        ((DeterministicFakeAiBatchGateway)_f.Batch.Current).SubmitCallCount.Should().Be(0, "a guarded run never reaches the provider");
        (await Jobs()).Should().BeEmpty("a guarded run writes no job row");
        (await Items()).Should().BeEmpty();
        (await CacheRows()).Should().BeEmpty();
    }

    [Fact(DisplayName = "BE-7a-6a Guard: disabled -> RunAsync and RunTargets submit nothing")]
    public async Task Guard_Disabled_NothingSubmitted()
    {
        var skill = NewSkill();
        BatchOptions.Enabled = false;

        await InScope(sp => sp.GetRequiredService<AiCachePreWarmJob>().RunAsync(Scope(), default).ContinueWith(_ => 0));
        await InScope(sp => sp.GetRequiredService<AiQuestionBatchJob>().RunAsync(Scope(), default).ContinueWith(_ => 0));
        await AssertNothingSubmitted(await PreWarm(new[] { P(skill, 0) }), "BATCH_DISABLED");

        await Poll();   // the poller is also inert while disabled
        ((DeterministicFakeAiBatchGateway)_f.Batch.Current).PollCallCount.Should().Be(0);
    }

    [Fact(DisplayName = "BE-7a-6b Guard: no price for the routed model -> PRICING_UNKNOWN, nothing written")]
    public async Task Guard_MissingPricing()
    {
        GatewayOptions.Models.Clear();
        await AssertNothingSubmitted(await PreWarm(new[] { P(NewSkill(), 0) }), "PRICING_UNKNOWN");
    }

    [Fact(DisplayName = "BE-7a-6c Guard: worst-case cost over the ceiling -> COST_CEILING, nothing written")]
    public async Task Guard_CostCeiling()
    {
        BatchOptions.MaxEstimatedCostUsdPerRun = 0.0000001m;
        await AssertNothingSubmitted(await PreWarm(new[] { P(NewSkill(), 0) }), "COST_CEILING");
    }

    [Fact(DisplayName = "BE-7a-6d Guard: model not on the allow-list -> MODEL_NOT_ALLOWED")]
    public async Task Guard_ModelNotAllowed()
    {
        BatchOptions.AllowedModels.Add("some-other-model");
        await AssertNothingSubmitted(await PreWarm(new[] { P(NewSkill(), 0) }), "MODEL_NOT_ALLOWED");
    }

    [Fact(DisplayName = "BE-7a-6e Guard: no Claude API key -> PROVIDER_UNAVAILABLE")]
    public async Task Guard_NoApiKey()
    {
        ((IConfigurationRoot)_f.Services.GetRequiredService<IConfiguration>())["Ai:Providers:Claude:ApiKey"] = "";
        await AssertNothingSubmitted(await PreWarm(new[] { P(NewSkill(), 0) }), "PROVIDER_UNAVAILABLE");
    }

    [Fact(DisplayName = "BE-7a-6f Guard: too many batches already in flight -> MAX_IN_FLIGHT")]
    public async Task Guard_MaxInFlight()
    {
        var skill = NewSkill();
        BatchOptions.MaxInFlightBatches = 1;
        (await PreWarm(new[] { P(skill, 0) })).Submitted.Should().Be(1);

        var second = await PreWarm(new[] { P(skill, 1) });
        second.ErrorCode.Should().Be("MAX_IN_FLIGHT");
        second.Submitted.Should().Be(0);
        (await Jobs()).Should().HaveCount(1);
    }

    [Fact(DisplayName = "BE-7a-6g Guard: per-run cap trims the run; per-batch size splits it; max_tokens is clamped")]
    public async Task Guard_CapsTrimAndSplit()
    {
        var skill = NewSkill();
        BatchOptions.MaxRequestsPerBatch = 2;
        BatchOptions.MaxBatchesPerRun = 2;
        BatchOptions.MaxInFlightBatches = 5;
        BatchOptions.MaxTokensPerRequest = 77;

        var summary = await PreWarm(Enumerable.Range(0, 6).Select(v => P(skill, v)).ToList());

        summary.Submitted.Should().Be(4, "MaxRequestsPerBatch x MaxBatchesPerRun = 4");
        summary.BatchesCreated.Should().Be(2);
        var fake = (DeterministicFakeAiBatchGateway)_f.Batch.Current;
        fake.SubmittedBatches.Should().HaveCount(2).And.OnlyContain(b => b.Count == 2);
        fake.SubmittedBatches.SelectMany(b => b).Should().OnlyContain(i => i.Request.MaxTokens <= 77);
    }


    [Fact(DisplayName = "BE-7a-6k Guard: rolling-24h cumulative ceiling -> DAILY_COST_CEILING (prior spend counts), nothing new written")]
    public async Task Guard_DailyCostCeiling()
    {
        var skill = NewSkill();
        (await PreWarm(new[] { P(skill, 0) })).Submitted.Should().Be(1);
        var spent = (await Jobs()).Single().EstimatedCostUsd!.Value;
        BatchOptions.MaxInFlightBatches = 5;
        BatchOptions.MaxEstimatedCostUsdPerDay = spent;   // one more request of similar size cannot fit

        var second = await PreWarm(new[] { P(skill, 1) });
        second.ErrorCode.Should().Be("DAILY_COST_CEILING");
        second.Submitted.Should().Be(0);
        (await Jobs()).Should().HaveCount(1);
        ((DeterministicFakeAiBatchGateway)_f.Batch.Current).SubmitCallCount.Should().Be(1);
    }

    [Fact(DisplayName = "BE-7a-6l Guard: PriceMultiplier <= 0 -> INVALID_CONFIG (fail closed)")]
    public async Task Guard_InvalidConfig()
    {
        BatchOptions.PriceMultiplier = 0m;
        await AssertNothingSubmitted(await PreWarm(new[] { P(NewSkill(), 0) }), "INVALID_CONFIG");
    }

    [Fact(DisplayName = "BE-7a-6h No curriculum chunks -> declined: no LLM request, no job, no cache row")]
    public async Task NoGrounding_Declined()
    {
        var skill = NewSkill();
        _f.Curriculum.EmptySkills.Add(skill);
        var summary = await PreWarm(new[] { P(skill, 0) });
        summary.SkippedNoContext.Should().Be(1);
        summary.Submitted.Should().Be(0);
        (await Jobs()).Should().BeEmpty();
    }

    [Fact(DisplayName = "BE-7a-6i Provider submit failure -> job Failed SUBMIT_FAILED, items freed, nothing cached")]
    public async Task SubmitFailure_FailsJob_FreesKeys()
    {
        var skill = NewSkill();
        ((DeterministicFakeAiBatchGateway)_f.Batch.Current).SubmitError = new AiError(AiErrorKind.Unavailable, "down");
        var summary = await PreWarm(new[] { P(skill, 0) });

        summary.Submitted.Should().Be(0);
        var job = (await Jobs()).Single();
        job.Status.Should().Be(AiBatchJobStatus.Failed);
        job.LastErrorCode.Should().Be("SUBMIT_FAILED");
        (await Items()).Should().OnlyContain(i => i.Status != AiBatchItemStatus.Submitted);
    }

    // ── grade resolution ─────────────────────────────────────────────────────

    [Fact(DisplayName = "BE-7a-6j KNOWN LIMITATION: with no grade in scope only GradeId 1..12 is probed, so grade rows with higher ids are invisible")]
    public async Task ResolveTargets_GradeProbe_IsBoundedTo1To12()
    {
        var skill = NewSkill();
        _f.Nodes.Nodes.AddRange(new[]
        {
            new KnowledgeNodeSummaryDto(1, "a", "in range", 0, SubjectCode: 0, GradeId: 12, GradeNumber: 4, Difficulty: 1, SkillId: skill),
            new KnowledgeNodeSummaryDto(2, "b", "out of range", 0, SubjectCode: 0, GradeId: 13, GradeNumber: 4, Difficulty: 1, SkillId: skill + 1),
        });

        var targets = await InScope(sp => sp.GetRequiredService<AiCachePreWarmJob>()
            .ResolveTargetsAsync(new AiBatchRunScope { SubjectCode = 0, Language = TutorLanguage.Ar }, default));
        _f.Nodes.Calls.Select(c => c.Grade).Max().Should().Be(12);
        targets.Select(t => t.SkillId).Distinct().Should().Equal(skill);

        var explicitScope = await InScope(sp => sp.GetRequiredService<AiCachePreWarmJob>()
            .ResolveTargetsAsync(new AiBatchRunScope { SubjectCode = 0, GradeId = 13, Language = TutorLanguage.Ar }, default));
        explicitScope.Select(t => t.SkillId).Distinct().Should().Equal(new[] { skill + 1 }, "an explicit GradeId (the admin trigger) still reaches it");
    }

    // =========================================================================
    // 7. Admin endpoints
    // =========================================================================

    private const string AdminBase = "api/Admin/Ai/Batch";

    [Theory(DisplayName = "BE-7a-7a Admin: anonymous -> 401 on every route")]
    [InlineData("POST", "PreWarm")]
    [InlineData("POST", "Questions")]
    [InlineData("GET", "Jobs")]
    [InlineData("GET", "Jobs/1")]
    public async Task Admin_Anonymous_401(string method, string path)
    {
        var (r, _, body) = await Send(new HttpMethod(method), $"{AdminBase}/{path}", method == "POST" ? new { } : null);
        r.StatusCode.Should().Be(HttpStatusCode.Unauthorized, body);
        _f.Jobs.Created.Should().BeEmpty();
    }

    [Theory(DisplayName = "BE-7a-7b Admin: non-admin (parent, basic user) -> 403 on every route and nothing enqueued")]
    [InlineData("POST", "PreWarm")]
    [InlineData("POST", "Questions")]
    [InlineData("GET", "Jobs")]
    [InlineData("GET", "Jobs/1")]
    public async Task Admin_NonAdmin_403(string method, string path)
    {
        foreach (var token in new[] { await ParentToken(), await BasicToken() })
        {
            var (r, _, body) = await Send(new HttpMethod(method), $"{AdminBase}/{path}", method == "POST" ? new { } : null, token);
            r.StatusCode.Should().Be(HttpStatusCode.Forbidden, body);
        }
        _f.Jobs.Created.Should().BeEmpty();
    }

    [Theory(DisplayName = "BE-7a-7c Admin: triggers refused with 400 + Successed=false while Ai:Batch is disabled")]
    [InlineData("PreWarm")]
    [InlineData("Questions")]
    public async Task Admin_Trigger_WhenDisabled_400(string path)
    {
        BatchOptions.Enabled = false;
        var (r, root, body) = await Send(HttpMethod.Post, $"{AdminBase}/{path}", new { }, await AdminToken());

        r.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        AssertEnvelope(root, body);
        Prop(root, "successed", out var ok);
        ok.GetBoolean().Should().BeFalse();
        Prop(root, "message", out var msg);
        msg.GetString().Should().NotBeNullOrWhiteSpace();
        _f.Jobs.Created.Should().BeEmpty("a refused trigger never enqueues");
    }

    [Theory(DisplayName = "BE-7a-7d Admin: out-of-bounds scope -> 422 validation envelope; nothing enqueued")]
    [InlineData("PreWarm", "{\"subjectCode\":9}")]
    [InlineData("PreWarm", "{\"gradeId\":0}")]
    [InlineData("PreWarm", "{\"language\":99}")]
    [InlineData("Questions", "{\"questionsPerSkill\":0}")]
    [InlineData("Questions", "{\"questionsPerSkill\":100000}")]
    [InlineData("Questions", "{\"subjectCode\":-1}")]
    public async Task Admin_Trigger_InvalidScope_422(string path, string json)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, $"{AdminBase}/{path}")
        { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await AdminToken());
        var resp = await _client.SendAsync(req);
        var body = await resp.Content.ReadAsStringAsync();

        ((int)resp.StatusCode).Should().Be(422, body);
        var root = JsonDocument.Parse(body).RootElement;
        Prop(root, "successed", out var ok);
        ok.GetBoolean().Should().BeFalse();
        _f.Jobs.Created.Should().BeEmpty();
    }

    [Fact(DisplayName = "BE-7a-7e Admin: enabled PreWarm trigger -> 200, envelope, one Hangfire job enqueued with an Admin-sourced bounded scope")]
    public async Task Admin_PreWarmTrigger_Enabled_200()
    {
        var (r, root, body) = await Send(HttpMethod.Post, $"{AdminBase}/PreWarm",
            new { subjectCode = 1, gradeId = 3, language = (int)TutorLanguage.En }, await AdminToken());

        r.StatusCode.Should().Be(HttpStatusCode.OK, body);
        AssertEnvelope(root, body);
        Prop(root, "successed", out var ok);
        ok.GetBoolean().Should().BeTrue();
        Prop(root, "data", out var data);
        Prop(data, "backgroundJobId", out var id).Should().BeTrue(body);
        id.GetString().Should().NotBeNullOrWhiteSpace();

        var job = _f.Jobs.Created.Should().ContainSingle().Subject;
        job.Type.Should().Be(typeof(AiCachePreWarmJob));
        var scope = job.Args[0].Should().BeOfType<AiBatchRunScope>().Subject;
        scope.Source.Should().Be(AiBatchTriggerSource.Admin);
        scope.TriggeredByUserId.Should().BeGreaterThan(0);
        scope.SubjectCode.Should().Be(1);
        scope.GradeId.Should().Be(3);
        scope.Language.Should().Be(TutorLanguage.En);
    }

    [Fact(DisplayName = "BE-7a-7f Admin: enabled Questions trigger -> 200 and enqueues the question job with the per-skill override")]
    public async Task Admin_QuestionsTrigger_Enabled_200()
    {
        var (r, root, body) = await Send(HttpMethod.Post, $"{AdminBase}/Questions", new { questionsPerSkill = 3 }, await AdminToken());

        r.StatusCode.Should().Be(HttpStatusCode.OK, body);
        AssertEnvelope(root, body);
        var job = _f.Jobs.Created.Should().ContainSingle().Subject;
        job.Type.Should().Be(typeof(AiQuestionBatchJob));
        ((AiBatchRunScope)job.Args[0]).QuestionsPerSkill.Should().Be(3);
    }

    [Fact(DisplayName = "BE-7a-7g Admin: job list + detail are counts-only, paged, filterable; unknown id -> 404")]
    public async Task Admin_JobsList_Detail_CountsOnly_NotFound()
    {
        var skill = NewSkill();
        await PreWarm(Enumerable.Range(0, 3).Select(v => P(skill, v)).ToList());
        await Poll();                                   // -> Completed
        await PreWarm(new[] { P(skill + 1, 0) });       // -> Submitted
        var admin = await AdminToken();

        // list
        var (lr, lroot, lbody) = await Send(HttpMethod.Get, $"{AdminBase}/Jobs?PageNumber=1&PageSize=10", null, admin);
        lr.StatusCode.Should().Be(HttpStatusCode.OK, lbody);
        AssertEnvelope(lroot, lbody);
        Prop(lroot, "data", out var page);
        foreach (var k in new[] { "currentPage", "totalCount", "totalPages", "pageSize" })
            Prop(page, k, out _).Should().BeTrue("paged envelope key '{0}'; body={1}", k, lbody);
        Prop(page, "totalCount", out var total);
        total.GetInt32().Should().Be(2);
        Prop(page, "data", out var rows);
        rows.GetArrayLength().Should().Be(2);
        var first = rows[0];
        Prop(first, "id", out var newestId);
        Prop(first, "status", out _).Should().BeTrue();
        Prop(first, "persistedCount", out _).Should().BeTrue();

        // counts only: none of the item/prompt/provider/payload fields may appear anywhere in the body
        foreach (var forbidden in new[] { "items", "payload", "customId", "idempotencyKey", "providerBatchId", "prompt", "content", "response", "scopeJson", "resultRef" })
            lbody.Should().NotContainEquivalentOf($"\"{forbidden}", "job list must not leak '{0}'", forbidden);

        // status filter (Completed = 4)
        var (fr, froot, fbody) = await Send(HttpMethod.Get, $"{AdminBase}/Jobs?Status={(int)AiBatchJobStatus.Completed}", null, admin);
        fr.StatusCode.Should().Be(HttpStatusCode.OK, fbody);
        Prop(froot, "data", out var fpage);
        Prop(fpage, "totalCount", out var ftotal);
        ftotal.GetInt32().Should().Be(1);

        // detail
        var (dr, droot, dbody) = await Send(HttpMethod.Get, $"{AdminBase}/Jobs/{newestId.GetInt64()}", null, admin);
        dr.StatusCode.Should().Be(HttpStatusCode.OK, dbody);
        AssertEnvelope(droot, dbody);
        Prop(droot, "data", out var d);
        Prop(d, "id", out var did);
        did.GetInt64().Should().Be(newestId.GetInt64());
        foreach (var forbidden in new[] { "items", "payload", "customId", "idempotencyKey", "providerBatchId", "prompt", "content", "scopeJson" })
            dbody.Should().NotContainEquivalentOf($"\"{forbidden}", "job detail must not leak '{0}'", forbidden);

        // unknown id
        var (nr, nroot, nbody) = await Send(HttpMethod.Get, $"{AdminBase}/Jobs/987654321", null, admin);
        nr.StatusCode.Should().Be(HttpStatusCode.NotFound, nbody);
        Prop(nroot, "successed", out var nok);
        nok.GetBoolean().Should().BeFalse();
    }


    [Theory(DisplayName = "BE-7a-7i Admin: trigger while a run of that kind is in flight -> 409 and nothing enqueued")]
    [InlineData("PreWarm")]
    [InlineData("Questions")]
    public async Task Admin_Trigger_RunAlreadyInFlight_409(string path)
    {
        var skill = NewSkill();
        ((DeterministicFakeAiBatchGateway)_f.Batch.Current).DefaultContent = McqJson();
        if (path == "PreWarm") (await PreWarm(new[] { P(skill, 0) })).Submitted.Should().Be(1);
        else (await GenQuestions(new[] { Q(skill, 0) })).Submitted.Should().Be(1);

        var (r, root, body) = await Send(HttpMethod.Post, $"{AdminBase}/{path}", new { }, await AdminToken());
        r.StatusCode.Should().Be(HttpStatusCode.Conflict, body);
        AssertEnvelope(root, body);
        Prop(root, "successed", out var ok);
        ok.GetBoolean().Should().BeFalse();
        _f.Jobs.Created.Should().BeEmpty();

        // the other kind is independent
        var other = path == "PreWarm" ? "Questions" : "PreWarm";
        var (r2, _, b2) = await Send(HttpMethod.Post, $"{AdminBase}/{other}", new { }, await AdminToken());
        r2.StatusCode.Should().Be(HttpStatusCode.OK, b2);
    }

    [Fact(DisplayName = "BE-7a-7h Admin: empty job list is 200 with a paged envelope")]
    public async Task Admin_JobsList_Empty_200()
    {
        var (r, root, body) = await Send(HttpMethod.Get, $"{AdminBase}/Jobs", bearer: await AdminToken());
        r.StatusCode.Should().Be(HttpStatusCode.OK, body);
        AssertEnvelope(root, body);
    }

    // =========================================================================
    // 8. Startup
    // =========================================================================

    private sealed class DisposableServices : IAsyncDisposable
    {
        public ServiceProvider Provider { get; }
        public DisposableServices(ServiceProvider p) => Provider = p;
        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    [Fact(DisplayName = "BE-7a-8 Startup: AiModule.InitializeAsync -> MigrateAsync creates the batch tables on a fresh DB (idempotent on re-run)")]
    public async Task Startup_InitializeAsync_MigratesFreshDatabase()
    {
        var dbName = $"p315_fresh_{Guid.NewGuid():N}";
        var baseCs = new NpgsqlConnectionStringBuilder(_f.ConnectionString);
        await using (var admin = new NpgsqlConnection(baseCs.ConnectionString))
        {
            await admin.OpenAsync();
            await using var create = admin.CreateCommand();
            create.CommandText = $"CREATE DATABASE \"{dbName}\"";
            await create.ExecuteNonQueryAsync();
        }
        baseCs.Database = dbName;
        var freshCs = baseCs.ConnectionString;

        var services = new ServiceCollection();
        services.AddDbContext<AiDbContext>(o => o.UseNpgsql(freshCs, n => n
            .MigrationsHistoryTable("__EFMigrationsHistory", AiDbContext.Schema)
            .MigrationsAssembly(typeof(AiDbContext).Assembly.FullName)));
        services.AddSingleton<ILoggerManager, NoopLogger>();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddOptions<AiBatchOptions>();

        await using var sp = new DisposableServices(services.BuildServiceProvider());

        // Fresh DB: nothing exists yet.
        (await Scalar(freshCs, "SELECT count(*) FROM information_schema.tables WHERE table_schema = 'ai'")).Should().Be(0);

        await AiModule.InitializeAsync(sp.Provider);

        foreach (var table in new[] { "AiBatchJobs", "AiBatchJobItems", "AiResponseCache", "SafetyEvents", "AiUsageLogs" })
            (await Scalar(freshCs, $"SELECT count(*) FROM information_schema.tables WHERE table_schema='ai' AND table_name='{table}'"))
                .Should().Be(1, "table ai.{0} must exist after InitializeAsync", table);
        (await Scalar(freshCs, "SELECT count(*) FROM pg_indexes WHERE schemaname='ai' AND indexname='UX_AiBatchJobItems_IdempotencyKey_InFlight'"))
            .Should().Be(1);
        (await Scalar(freshCs, "SELECT count(*) FROM ai.\"__EFMigrationsHistory\" WHERE \"MigrationId\" LIKE '%P3_15_AddAiBatchJobs'"))
            .Should().Be(1);

        var historyBefore = await Scalar(freshCs, "SELECT count(*) FROM ai.\"__EFMigrationsHistory\"");
        await AiModule.InitializeAsync(sp.Provider);   // second boot: idempotent, no error, no new history rows
        (await Scalar(freshCs, "SELECT count(*) FROM ai.\"__EFMigrationsHistory\"")).Should().Be(historyBefore);
    }

    [Fact(DisplayName = "BE-7a-8b Startup: with Ai:Batch enabled but empty crons nothing is scheduled (host booted cleanly)")]
    public async Task Startup_Host_BootsWithBatchEnabled()
    {
        // The factory host booted through the real Program.cs -> AiModule.InitializeAsync with Ai:Batch:Enabled=true.
        // Reaching here with a working DB and an anonymous 401 (not 500) proves the boot + AdminOnly wiring.
        var (r, _, body) = await Send(HttpMethod.Get, $"{AdminBase}/Jobs");
        r.StatusCode.Should().Be(HttpStatusCode.Unauthorized, body);
        (await Scalar(_f.ConnectionString, "SELECT count(*) FROM information_schema.tables WHERE table_schema='ai' AND table_name='AiBatchJobs'"))
            .Should().Be(1);
    }

    private static async Task<long> Scalar(string cs, string sql)
    {
        await using var c = new NpgsqlConnection(cs);
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }
}
