using System.Text.Json;
using System.Text.Json.Serialization;
using FluentAssertions;
using Learnexia.Modules.Learning.Domain.Enums;
using Learnexia.Modules.Learning.Domain.Services;
using Xunit;

namespace Modules.Learning.UnitTests;

/// <summary>
/// P3-13a unit tests — persistence, mastery trajectory and time-of-day derivations in
/// <see cref="StudentProfileEngine.Derive"/>. Sibling of StudentProfileEngineTests (left unmodified).
/// </summary>
public sealed class StudentProfileDepthEngineTests
{
    private static readonly DateTime Day0 = new(2026, 3, 1, 10, 0, 0, DateTimeKind.Utc);

    private static StudentProfileOptions Opts() => new();

    private static StudentSignals Signals(
        IReadOnlyList<SkillAttemptPoint>? points = null,
        IReadOnlyList<HourBucket>? hours = null,
        int totalAnswers = 40,
        int hintCount = 0)
        => new StudentSignals(
            AnswersByType:          Array.Empty<(QuestionType, int, int)>(),
            SkillErrorCounts:       Array.Empty<(int, int)>(),
            SessionAccuracyBuckets: Array.Empty<(int, double)>(),
            OverallAccuracy:        0.5,
            TotalAnswers:           totalAnswers,
            HintAnswerCountByType:  hintCount > 0
                ? new[] { (QuestionType.MCQ, hintCount, totalAnswers) }
                : Array.Empty<(QuestionType, int, int)>())
        {
            SkillAttemptPoints = points ?? Array.Empty<SkillAttemptPoint>(),
            AnswersByLocalHour = hours  ?? Array.Empty<HourBucket>(),
        };

    private static SkillAttemptPoint P(int attempt, int skill, int correct, int total = 2)
        => new(attempt, Day0.AddDays(attempt), skill, correct, total);

    // ── Cold start ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void ColdStart_AllDepthDimensionsEmpty()
    {
        var points = Enumerable.Range(1, 10).Select(i => P(i, 1, 1)).ToList();
        var hours = new[] { new HourBucket(10, 10, 30) };

        var p = StudentProfileEngine.Derive(Signals(points, hours, totalAnswers: 5), Opts());

        p.Persistence.Should().BeNull();
        p.MasteryTrajectories.Should().BeEmpty();
        p.TimeOfDay.Should().BeNull();
    }

    [Fact]
    public void DefaultsConstructed_ExistingShape_HasEmptyDepth()
    {
        var p = new DerivedProfile(new Dictionary<string, double>(), Array.Empty<int>(), null, ExplanationStyle.Standard, 0);
        p.Persistence.Should().BeNull();
        p.MasteryTrajectories.Should().NotBeNull().And.BeEmpty();
        p.TimeOfDay.Should().BeNull();
    }

    // ── Persistence ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Persistence_BelowMinEpisodes_Null()
    {
        // 2 wrong episodes (attempts 1,2 skill 1), both followed by skill 1 → 2 resolved < 3.
        var points = new[] { P(1, 1, 0), P(2, 1, 0), P(3, 1, 2) };
        StudentProfileEngine.Derive(Signals(points), Opts()).Persistence.Should().BeNull();
    }

    [Fact]
    public void Persistence_AtThreshold_ThreeResolvedEpisodes_AllRetried_High()
    {
        // wrong in attempts 1..3; each followed by skill 1 in the next attempt → retried=3.
        var points = new[] { P(1, 1, 0), P(2, 1, 0), P(3, 1, 0), P(4, 1, 2) };
        var sig = StudentProfileEngine.Derive(Signals(points), Opts()).Persistence;

        sig.Should().NotBeNull();
        sig!.ResolvedWrongEpisodes.Should().Be(3);
        sig.RetryAfterWrongRate.Should().Be(1.0);
        sig.HintRate.Should().Be(0.0);
        sig.Score.Should().Be(1.0);
        sig.Band.Should().Be(PersistenceBand.High);
    }

    [Fact]
    public void Persistence_PendingEpisodesExcluded()
    {
        // Wrong in attempt 4 has no later attempts (<5) and is pending → excluded; other 3 retried.
        var points = new[] { P(1, 1, 0), P(2, 1, 0), P(3, 1, 0), P(4, 1, 0) };
        var sig = StudentProfileEngine.Derive(Signals(points), Opts()).Persistence;
        sig!.ResolvedWrongEpisodes.Should().Be(3);
    }

    [Fact]
    public void Persistence_NotRetriedWhenLookaheadElapsed_Low()
    {
        // Wrong on skill 1 in attempts 1..3, then 5+ attempts on skill 2 only → not retried.
        var points = new List<SkillAttemptPoint> { P(1, 1, 0), P(2, 1, 0), P(3, 1, 0) };
        for (var i = 4; i <= 9; i++) points.Add(P(i, 2, 2));
        var sig = StudentProfileEngine.Derive(Signals(points, hintCount: 20), Opts()).Persistence;

        sig.Should().NotBeNull();
        // attempts 1,2 have 5 later attempts w/o skill 1 only when... attempt 1: later 2,3 contain skill 1 → retried.
        // attempt 2: attempt 3 contains skill 1 → retried. attempt 3: later 4..8 skill 2 only → not retried.
        sig!.ResolvedWrongEpisodes.Should().Be(3);
        sig.RetryAfterWrongRate.Should().Be(0.6667);
        sig.HintRate.Should().Be(0.5);
        // 0.6*0.6667 + 0.4*0.5 = 0.6 → Medium
        sig.Score.Should().Be(0.6);
        sig.Band.Should().Be(PersistenceBand.Medium);
    }

    [Fact]
    public void Persistence_LowBand_BoundaryBelow()
    {
        var points = new List<SkillAttemptPoint> { P(1, 1, 0), P(2, 2, 0), P(3, 3, 0) };
        for (var i = 4; i <= 9; i++) points.Add(P(i, 9, 2));
        var sig = StudentProfileEngine.Derive(Signals(points, hintCount: 40), Opts()).Persistence;
        // retried 0/3; hintRate 1.0 → score 0 → Low
        sig!.Score.Should().Be(0.0);
        sig.Band.Should().Be(PersistenceBand.Low);
    }

    [Fact]
    public void Persistence_BadWeights_FallBackToDefaults_AndScoreClamped()
    {
        var points = new[] { P(1, 1, 0), P(2, 1, 0), P(3, 1, 0), P(4, 1, 2) };
        var o = Opts();
        o.PersistenceRetryWeight = -5;
        o.PersistenceHintWeight = 0;
        o.RetryLookaheadAttempts = 0; // clamped to 1
        var sig = StudentProfileEngine.Derive(Signals(points), o).Persistence;
        sig!.Score.Should().BeInRange(0.0, 1.0);
        sig.Score.Should().Be(1.0);
    }

    // ── Trajectory ───────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Trajectory_FewerThanMinPoints_Omitted()
    {
        var points = new[] { P(1, 1, 0), P(2, 1, 2) };
        StudentProfileEngine.Derive(Signals(points), Opts()).MasteryTrajectories.Should().BeEmpty();
    }

    [Fact]
    public void Trajectory_PointsBelowMinAnswers_DoNotCount()
    {
        var points = new[] { P(1, 1, 0, total: 1), P(2, 1, 1, total: 1), P(3, 1, 1, total: 1) };
        StudentProfileEngine.Derive(Signals(points), Opts()).MasteryTrajectories.Should().BeEmpty();
    }

    [Fact]
    public void Trajectory_Improving_AtMinPoints()
    {
        var points = new[] { P(1, 1, 0), P(2, 1, 1), P(3, 1, 2) };
        var t = StudentProfileEngine.Derive(Signals(points), Opts()).MasteryTrajectories.Single();
        t.SkillId.Should().Be(1);
        t.PointCount.Should().Be(3);
        t.SlopePerAttempt.Should().Be(0.5);
        t.Direction.Should().Be(TrajectoryDirection.Improving);
        t.FirstAccuracy.Should().Be(0.0);
        t.LastAccuracy.Should().Be(1.0);
    }

    [Fact]
    public void Trajectory_Declining_And_Steady()
    {
        var down = new[] { P(1, 1, 2), P(2, 1, 1), P(3, 1, 0) };
        StudentProfileEngine.Derive(Signals(down), Opts()).MasteryTrajectories.Single()
            .Direction.Should().Be(TrajectoryDirection.Declining);

        var flat = new[] { P(1, 1, 1), P(2, 1, 1), P(3, 1, 1) };
        var t = StudentProfileEngine.Derive(Signals(flat), Opts()).MasteryTrajectories.Single();
        t.Direction.Should().Be(TrajectoryDirection.Steady);
        t.SlopePerAttempt.Should().Be(0.0);
    }

    [Fact]
    public void Trajectory_WindowKeepsLastFivePoints()
    {
        // Old points decline hard; last 5 are flat → Steady, PointCount 5.
        var points = new List<SkillAttemptPoint> { P(1, 1, 2), P(2, 1, 0), P(3, 1, 0) };
        for (var i = 4; i <= 8; i++) points.Add(P(i, 1, 1));
        var t = StudentProfileEngine.Derive(Signals(points), Opts()).MasteryTrajectories.Single();
        t.PointCount.Should().Be(5);
        t.Direction.Should().Be(TrajectoryDirection.Steady);
    }

    [Fact]
    public void Trajectory_CapAndOrdering_MostRecentFirstThenSkillId()
    {
        var points = new List<SkillAttemptPoint>();
        // skills 1..3: skill 3 and 2 practiced in the latest attempt (same last start) → tie → SkillId asc.
        foreach (var skill in new[] { 1, 2, 3 })
        {
            var last = skill == 1 ? 3 : 4;
            for (var a = last - 2; a <= last; a++) points.Add(P(a * 10 + skill, skill, 1) with { StartedAtUtc = Day0.AddDays(a) });
        }
        var o = Opts();
        o.MaxTrajectorySkills = 2;
        var list = StudentProfileEngine.Derive(Signals(points), o).MasteryTrajectories;
        list.Select(t => t.SkillId).Should().Equal(2, 3);
    }

    // ── Time of day ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void TimeOfDay_NoQualifyingBand_Null()
    {
        var hours = new[] { new HourBucket(9, 10, 19) };
        StudentProfileEngine.Derive(Signals(hours: hours), Opts()).TimeOfDay.Should().BeNull();
    }

    [Fact]
    public void TimeOfDay_SingleBandAtThreshold_MostActiveOnly()
    {
        var hours = new[] { new HourBucket(9, 10, 20) };
        var t = StudentProfileEngine.Derive(Signals(hours: hours), Opts()).TimeOfDay;
        t.Should().NotBeNull();
        t!.MostActiveBand.Should().Be(TimeBand.Morning);
        t.BestAccuracyBand.Should().BeNull();
        t.QualifyingBandCount.Should().Be(1);
        t.AccuracyByBand["Morning"].Should().Be(0.5);
    }

    [Theory]
    [InlineData(4, TimeBand.Night)]
    [InlineData(5, TimeBand.Morning)]
    [InlineData(11, TimeBand.Morning)]
    [InlineData(12, TimeBand.Afternoon)]
    [InlineData(16, TimeBand.Afternoon)]
    [InlineData(17, TimeBand.Evening)]
    [InlineData(20, TimeBand.Evening)]
    [InlineData(21, TimeBand.Night)]
    [InlineData(0, TimeBand.Night)]
    public void TimeOfDay_BandBoundaries(int hour, TimeBand expected)
    {
        var t = StudentProfileEngine.Derive(Signals(hours: new[] { new HourBucket(hour, 5, 20) }), Opts()).TimeOfDay;
        t!.MostActiveBand.Should().Be(expected);
    }

    [Fact]
    public void TimeOfDay_BestBand_RequiresMargin()
    {
        // Morning 18/20=0.9, Evening 16/20=0.8 → margin 0.10 met (rounded) → Morning best.
        var clear = new[] { new HourBucket(8, 18, 20), new HourBucket(18, 16, 20) };
        StudentProfileEngine.Derive(Signals(hours: clear), Opts()).TimeOfDay!.BestAccuracyBand.Should().Be(TimeBand.Morning);

        // 0.9 vs 0.85 → below margin → null.
        var close = new[] { new HourBucket(8, 18, 20), new HourBucket(18, 17, 20) };
        StudentProfileEngine.Derive(Signals(hours: close), Opts()).TimeOfDay!.BestAccuracyBand.Should().BeNull();
    }

    [Fact]
    public void TimeOfDay_MostActiveTie_UsesEnumOrder_AndMergesHoursInBand()
    {
        var hours = new[]
        {
            new HourBucket(22, 10, 20), // Night
            new HourBucket(6, 5, 10), new HourBucket(7, 5, 10), // Morning, merged → 20
        };
        var t = StudentProfileEngine.Derive(Signals(hours: hours), Opts()).TimeOfDay!;
        t.MostActiveBand.Should().Be(TimeBand.Morning);
        t.QualifyingBandCount.Should().Be(2);
    }

    // ── Africa/Cairo hour mapping (DST vs non-DST) ───────────────────────────────────────────────

    private static int CairoHour(DateTime utc)
    {
        var tz = TimeZoneInfo.FindSystemTimeZoneById("Africa/Cairo"); // must exist; fail loudly otherwise
        return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz).Hour;
    }

    [Fact]
    public void Cairo_July_IsUtcPlus3_Dst()
    {
        var utc = new DateTime(2026, 7, 15, 9, 0, 0, DateTimeKind.Utc);
        var hour = CairoHour(utc);
        hour.Should().Be(12);
        var t = StudentProfileEngine.Derive(Signals(hours: new[] { new HourBucket(hour, 10, 20) }), Opts()).TimeOfDay!;
        t.MostActiveBand.Should().Be(TimeBand.Afternoon); // UTC 09 would have been Morning
    }

    [Fact]
    public void Cairo_January_IsUtcPlus2_NoDst()
    {
        var utc = new DateTime(2026, 1, 15, 9, 0, 0, DateTimeKind.Utc);
        var hour = CairoHour(utc);
        hour.Should().Be(11);
        var t = StudentProfileEngine.Derive(Signals(hours: new[] { new HourBucket(hour, 10, 20) }), Opts()).TimeOfDay!;
        t.MostActiveBand.Should().Be(TimeBand.Morning);
    }

    // ── Determinism ──────────────────────────────────────────────────────────────────────────────

    [Fact]
    public void Derive_Twice_ProducesIdenticalSerializedDepthOutput()
    {
        var points = new List<SkillAttemptPoint>();
        for (var i = 1; i <= 8; i++) { points.Add(P(i, 1, i % 3)); points.Add(P(i, 2, 1)); }
        var hours = new[] { new HourBucket(8, 18, 20), new HourBucket(18, 12, 25) };
        var signals = Signals(points, hours, hintCount: 4);

        var o = new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } };
        string Ser(DerivedProfile d) => JsonSerializer.Serialize(new { d.Persistence, d.MasteryTrajectories, d.TimeOfDay }, o);

        Ser(StudentProfileEngine.Derive(signals, Opts())).Should().Be(Ser(StudentProfileEngine.Derive(signals, Opts())));
    }
}
