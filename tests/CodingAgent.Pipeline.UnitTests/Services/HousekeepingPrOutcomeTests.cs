using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net.Http;
using AwesomeAssertions;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Telemetry;
using Moq;
using Serilog;
using Serilog.Events;
using Xunit;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// Tests for <c>pipeline.pull_requests.closed</c> (Counter) and
/// <c>pipeline.pull_requests.time_to_merge</c> (Histogram) emission by
/// <see cref="HousekeepingService"/>.
///
/// Verifies:
/// 1. Counter fires with correct <c>outcome</c> tag when a PR leaves the <c>agent:done</c> list.
/// 2. Deduplication: the counter fires at most once per PR across multiple poll cycles.
/// 3. Histogram fires for <c>merged</c> PRs with a positive seconds value.
/// 4. Histogram is NOT emitted for <c>closed_unmerged</c> PRs.
/// 5. Histogram is NOT emitted when <c>CreatedAt</c> is null.
/// 6. Neither counter nor histogram fires when the outcome seam returns null.
///
/// Must be in <c>[Collection("Metrics")]</c> to serialize execution against the static
/// <see cref="PipelineTelemetry.Meter"/>. <see cref="HousekeepingServiceTests"/> runs
/// concurrently and emits to the same meter — without serialization, measurements
/// from that class bleed into assertions here.
/// </summary>
[Collection("Metrics")]
public class HousekeepingPrOutcomeTests
{
    private const string RepoId = "rp-pr-outcome";
    private const string IssueProviderId = "ip-pr-outcome";

    private static PullRequestSummary MakePr(int number, DateTime? createdAt = null) => new()
    {
        Number = number,
        Identifier = number.ToString(),
        Title = $"PR #{number}",
        Description = string.Empty,
        Labels = Array.Empty<string>(),
        BranchName = $"agent/pr-{number}",
        TargetBranch = "main",
        Url = $"https://github.com/owner/repo/pull/{number}",
        IsDraft = false,
        CreatedAt = createdAt
    };

    private static (HousekeepingService Service, Mock<IRepositoryProvider> ProviderMock, Mock<IIssueProvider> IssueMock)
        Create(string? outcomeOverride = null, Func<IRepositoryProvider, int, CancellationToken, Task<string?>>? outcomeSeam = null)
    {
        var runsMock = new Mock<IOrchestratorRunService>();
        runsMock.Setup(r => r.GetActiveRunBranchesAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new HashSet<string>());

        var staleMock = new Mock<IStaleBranchCleaner>();
        staleMock.Setup(s => s.RunIfDueAsync(It.IsAny<StaleBranchCleanupRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var reworkMock = new Mock<IIssueReworkService>();
        reworkMock.Setup(s => s.TriggerConflictReworkAsync(It.IsAny<ConflictReworkRequest>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var providerMock = new Mock<IRepositoryProvider>();
        // IsPullRequestBehindBaseAsync must return UpToDate for PRs that are "current" (in the list).
        // For absent PRs it won't be called (they're not in agentDonePrs).
        providerMock.Setup(p => p.IsPullRequestBehindBaseAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync(PrMergeabilityStatus.UpToDate);

        var svc = new HousekeepingService(runsMock.Object, staleMock.Object, reworkMock.Object, Log.Logger);
        svc.FireAndForget = task => task;
        svc.MergeabilityReprobeDelay = TimeSpan.Zero;

        // Install the outcome seam.
        if (outcomeSeam is not null)
            svc.GetPrOutcomeAsync = outcomeSeam;
        else if (outcomeOverride is not null)
            svc.GetPrOutcomeAsync = (_, _, _) => Task.FromResult<string?>(outcomeOverride);
        else
            // Default: return null (unknown outcome — no metric emitted)
            svc.GetPrOutcomeAsync = (_, _, _) => Task.FromResult<string?>(null);

        return (svc, providerMock, new Mock<IIssueProvider>());
    }

    private static Task ExecAsync(
        HousekeepingService svc,
        Mock<IRepositoryProvider> repo,
        Mock<IIssueProvider> issues,
        IReadOnlyList<PullRequestSummary> currentPrs,
        int limit = 5,
        bool truncated = false)
        => svc.ExecuteAsync(
            new HousekeepingRequest
            {
                RepoProvider = repo.Object,
                RepoProviderId = RepoId,
                IssueProvider = issues.Object,
                IssueProviderId = IssueProviderId,
                AgentDonePrs = currentPrs,
                WasInputTruncated = truncated,
                EffectiveConcurrencyLimit = limit,
                BranchCleanupEnabled = false,
                CleanupIntervalMinutes = 60,
                TriggerCooldownMinutes = 25
            },
            CancellationToken.None);

    private (MeterListener Listener,
             ConcurrentBag<(string Name, long Value, KeyValuePair<string, object?>[] Tags)> Counters,
             ConcurrentBag<(string Name, double Value, KeyValuePair<string, object?>[] Tags)> Histograms)
        CreateMeterListener()
    {
        var counters = new ConcurrentBag<(string, long, KeyValuePair<string, object?>[])>();
        var histograms = new ConcurrentBag<(string, double, KeyValuePair<string, object?>[])>();

        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, l) =>
        {
            if (instrument.Meter.Name == PipelineTelemetry.SourceName)
                l.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((instrument, value, tags, _) =>
        {
            // TODO: The comment below is misleading — no actual repo-ID tag filter is applied here.
            // Cross-test contamination is prevented by [Collection("Metrics")] serialization, not
            // by tag-based filtering. If the collection serialization is ever removed, unrelated
            // tests emitting to pipeline.pull_requests.closed could bleed into these assertions.
            // Consider adding a per-test discriminator tag or switching to isolated MeterProvider
            // instances to make the isolation explicit rather than relying on serialization.
            // Filter by repo ID to prevent cross-test contamination from parallel tests
            var tagsArr = tags.ToArray();
            if (instrument.Name == "pipeline.pull_requests.closed")
                counters.Add((instrument.Name, value, tagsArr));
        });
        listener.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            if (instrument.Name == "pipeline.pull_requests.time_to_merge")
                histograms.Add((instrument.Name, value, tags.ToArray()));
        });
        listener.Start();
        return (listener, counters, histograms);
    }

    // ── Seed: PR in-flight, then disappears ───────────────────────────────────

    private static async Task SeedPrInFlight(HousekeepingService svc,
        Mock<IRepositoryProvider> providerMock, Mock<IIssueProvider> issueMock,
        PullRequestSummary pr)
    {
        // First cycle: PR is in the list → not evicted, added to in-flight
        // To get it into in-flight, we need the PR to be Behind first.
        providerMock.Setup(p => p.IsPullRequestBehindBaseAsync(pr.Number, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(PrMergeabilityStatus.Behind);
        providerMock.Setup(p => p.UpdatePullRequestBranchAsync(pr.Number, It.IsAny<CancellationToken>()))
                    .Returns(Task.CompletedTask);

        await ExecAsync(svc, providerMock, issueMock, [pr]);

        // Reset mergeability so subsequent cycles don't trigger updates
        providerMock.Setup(p => p.IsPullRequestBehindBaseAsync(pr.Number, It.IsAny<CancellationToken>()))
                    .ReturnsAsync(PrMergeabilityStatus.UpToDate);
    }

    // ── Counter: merged outcome ───────────────────────────────────────────────

    [Fact]
    public async Task WhenPrDisappearsFromList_EmitsMergedOutcomeOnce()
    {
        var (svc, repo, issues) = Create("merged");
        var pr = MakePr(101, DateTime.UtcNow.AddHours(-2));
        var (listener, counters, _) = CreateMeterListener();

        await SeedPrInFlight(svc, repo, issues, pr);

        // Second cycle: PR absent → eviction + metric
        await ExecAsync(svc, repo, issues, []);
        listener.Dispose();

        var closed = counters.Where(c => c.Name == "pipeline.pull_requests.closed").ToList();
        closed.Should().ContainSingle("counter must fire exactly once");
        closed[0].Tags.Should().Contain(new KeyValuePair<string, object?>("outcome", "merged"));
        closed[0].Value.Should().Be(1L);
    }

    // ── Counter: closed_unmerged outcome ─────────────────────────────────────

    [Fact]
    public async Task WhenPrDisappearsFromList_EmitsClosedUnmergedOutcomeOnce()
    {
        var (svc, repo, issues) = Create("closed_unmerged");
        var pr = MakePr(102, DateTime.UtcNow.AddHours(-1));
        var (listener, counters, _) = CreateMeterListener();

        await SeedPrInFlight(svc, repo, issues, pr);
        await ExecAsync(svc, repo, issues, []);
        listener.Dispose();

        var closed = counters.Where(c => c.Name == "pipeline.pull_requests.closed").ToList();
        closed.Should().ContainSingle();
        closed[0].Tags.Should().Contain(new KeyValuePair<string, object?>("outcome", "closed_unmerged"));
    }

    // ── Deduplication: second poll doesn't re-emit ────────────────────────────

    [Fact]
    public async Task WhenSamePrDisappearsAcrossMultiplePollCycles_EmitsOnlyOnce()
    {
        var (svc, repo, issues) = Create("merged");
        var pr = MakePr(103, DateTime.UtcNow.AddHours(-3));
        var (listener, counters, _) = CreateMeterListener();

        await SeedPrInFlight(svc, repo, issues, pr);

        // Second cycle: PR absent (metric should fire)
        await ExecAsync(svc, repo, issues, []);

        // Third cycle: PR still absent (metric should NOT fire again)
        await ExecAsync(svc, repo, issues, []);

        listener.Dispose();

        counters.Where(c => c.Name == "pipeline.pull_requests.closed").Should().ContainSingle(
            "counter must fire at most once per PR regardless of how many cycles it stays absent");
    }

    // ── Histogram: merged PR with CreatedAt ───────────────────────────────────

    [Fact]
    public async Task WhenMergedPr_EmitsTimeToMergeHistogram()
    {
        var createdAt = DateTime.UtcNow.AddHours(-5);
        var now = DateTimeOffset.UtcNow;
        var expectedSeconds = (now - createdAt).TotalSeconds;

        var (svc, repo, issues) = Create("merged");
        svc.UtcNow = () => now;

        // TODO: expectedSeconds is computed from DateTimeOffset.UtcNow captured *before* SeedPrInFlight
        // runs. The seed call involves async execution (mock setups, await ExecAsync) and real clock
        // time elapses before RecordPrOutcomesAsync is called with the fixed svc.UtcNow value. The
        // 1.0-second precision tolerance may be insufficient on a slow CI machine. Fix: compute
        // expectedSeconds from a fixed clock value that is also assigned to svc.UtcNow — both should
        // use the same DateTimeOffset constant so the expected and actual values are derived
        // identically regardless of wall-clock time elapsed during the seed step.

        var pr = MakePr(104, createdAt);
        var (listener, _, histograms) = CreateMeterListener();

        await SeedPrInFlight(svc, repo, issues, pr);
        await ExecAsync(svc, repo, issues, []);
        listener.Dispose();

        var timeToMerge = histograms.Where(h => h.Name == "pipeline.pull_requests.time_to_merge").ToList();
        timeToMerge.Should().ContainSingle("histogram must fire once for a merged PR");
        timeToMerge[0].Value.Should().BeApproximately(expectedSeconds, precision: 1.0,
            "histogram value must be (UtcNow - CreatedAt).TotalSeconds");
    }

    // ── Histogram: closed_unmerged PR does NOT emit histogram ────────────────

    [Fact]
    public async Task WhenClosedUnmergedPr_DoesNotEmitTimeToMergeHistogram()
    {
        var (svc, repo, issues) = Create("closed_unmerged");
        var pr = MakePr(105, DateTime.UtcNow.AddHours(-2));
        var (listener, _, histograms) = CreateMeterListener();

        await SeedPrInFlight(svc, repo, issues, pr);
        await ExecAsync(svc, repo, issues, []);
        listener.Dispose();

        histograms.Where(h => h.Name == "pipeline.pull_requests.time_to_merge").Should().BeEmpty(
            "histogram must NOT fire for closed_unmerged PRs");
    }

    // ── Histogram: CreatedAt null → no histogram ──────────────────────────────

    [Fact]
    public async Task WhenMergedPr_CreatedAtIsNull_TimeToMergeHistogramSkipped()
    {
        var (svc, repo, issues) = Create("merged");
        var pr = MakePr(106, createdAt: null); // no creation timestamp
        var (listener, _, histograms) = CreateMeterListener();

        await SeedPrInFlight(svc, repo, issues, pr);
        await ExecAsync(svc, repo, issues, []);
        listener.Dispose();

        histograms.Where(h => h.Name == "pipeline.pull_requests.time_to_merge").Should().BeEmpty(
            "histogram must not fire when CreatedAt is null");
    }

    // ── Null outcome: no metric ───────────────────────────────────────────────

    [Fact]
    public async Task WhenGetPrOutcomeReturnsNull_NeitherCounterNorHistogramEmitted()
    {
        // Default seam returns null
        var (svc, repo, issues) = Create();
        var pr = MakePr(107, DateTime.UtcNow.AddHours(-1));
        var (listener, counters, histograms) = CreateMeterListener();

        await SeedPrInFlight(svc, repo, issues, pr);
        await ExecAsync(svc, repo, issues, []);
        listener.Dispose();

        counters.Should().BeEmpty("no counter when outcome is null");
        histograms.Should().BeEmpty("no histogram when outcome is null");
    }

    // ── Every listed PR counts, also without a branch update ──────────────────

    [Fact]
    public async Task WhenPrWasNeverInFlight_AndDisappearsFromList_EmitsMergedOutcomeOnce()
    {
        var (svc, repo, issues) = Create("merged");
        var (listener, counters, histograms) = CreateMeterListener();

        // The PR is up to date all the time, so housekeeping never updates its branch.
        await ExecAsync(svc, repo, issues, [MakePr(108, DateTime.UtcNow.AddHours(-1))]);
        await ExecAsync(svc, repo, issues, []);
        await ExecAsync(svc, repo, issues, []);
        listener.Dispose();

        counters.Should().ContainSingle()
            .Which.Tags.Should().Contain(new KeyValuePair<string, object?>("outcome", "merged"));
        histograms.Should().ContainSingle();
    }

    [Fact]
    public async Task WhenTheListIsIncomplete_CountsNothingUntilTheNextCompleteOne()
    {
        var (svc, repo, issues) = Create("merged");
        var (listener, counters, _) = CreateMeterListener();
        await SeedPrInFlight(svc, repo, issues, MakePr(109, DateTime.UtcNow.AddHours(-1)));

        await ExecAsync(svc, repo, issues, [], truncated: true);
        counters.Should().BeEmpty("a failed poll says nothing about the PR");

        await ExecAsync(svc, repo, issues, []);
        listener.Dispose();
        counters.Should().ContainSingle("the PR of the last complete list is still known");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhenTheOutcomeRequestFails_AsksAgainInTheNextSweep(bool timeout)
    {
        var calls = 0;
        var (svc, repo, issues) = Create(outcomeSeam: (_, _, _) =>
        {
            calls++;
            if (calls == 1)
                throw timeout ? (Exception)new TaskCanceledException("timeout") : new HttpRequestException("transient 503");
            return Task.FromResult<string?>("merged");
        });
        var (listener, counters, _) = CreateMeterListener();
        await SeedPrInFlight(svc, repo, issues, MakePr(110, DateTime.UtcNow.AddHours(-1)));

        await ExecAsync(svc, repo, issues, []);
        counters.Should().BeEmpty();

        await ExecAsync(svc, repo, issues, []);
        listener.Dispose();
        counters.Should().ContainSingle();
        calls.Should().Be(2);
    }

    [Fact]
    public async Task WhenTheOutcomeIsUnknown_DoesNotAskAgain()
    {
        var calls = 0;
        var (svc, repo, issues) = Create(outcomeSeam: (_, _, _) =>
        {
            calls++;
            return Task.FromResult<string?>(null);
        });

        await ExecAsync(svc, repo, issues, [MakePr(111)]);
        await ExecAsync(svc, repo, issues, []);
        await ExecAsync(svc, repo, issues, []);

        calls.Should().Be(1);
    }

    [Fact]
    public async Task WhenAReopenedPrCloses_CountsAgain()
    {
        var (svc, repo, issues) = Create("merged");
        var pr = MakePr(112, DateTime.UtcNow.AddHours(-1));
        var (listener, counters, _) = CreateMeterListener();

        await ExecAsync(svc, repo, issues, [pr]);
        await ExecAsync(svc, repo, issues, []);
        await ExecAsync(svc, repo, issues, [pr]);
        await ExecAsync(svc, repo, issues, []);
        listener.Dispose();

        counters.Should().HaveCount(2);
    }

    // ── Only a PR that is missing from a complete list is asked about ─────────

    [Fact]
    public async Task WhenAPrStaysListed_IsNotAskedAbout()
    {
        var asked = new List<int>();
        var (svc, repo, issues) = Create(outcomeSeam: (_, prNumber, _) =>
        {
            asked.Add(prNumber);
            return Task.FromResult<string?>("merged");
        });
        var (listener, counters, _) = CreateMeterListener();

        await ExecAsync(svc, repo, issues, [MakePr(113), MakePr(114)]);
        await ExecAsync(svc, repo, issues, [MakePr(113), MakePr(114)]);
        asked.Should().BeEmpty("both PRs are still open");

        await ExecAsync(svc, repo, issues, [MakePr(113)]);
        listener.Dispose();

        asked.Should().Equal(114);
        counters.Should().ContainSingle();
    }

    [Fact]
    public async Task WhenTheListIsCutOff_NeitherAsksNorRemembersItsPrs()
    {
        var asked = new List<int>();
        var (svc, repo, issues) = Create(outcomeSeam: (_, prNumber, _) =>
        {
            asked.Add(prNumber);
            return Task.FromResult<string?>("merged");
        });

        await ExecAsync(svc, repo, issues, [MakePr(115)]);
        // Cut off at the page limit: the list is not empty, but says nothing about the PRs it lacks.
        await ExecAsync(svc, repo, issues, [MakePr(116)], truncated: true);
        asked.Should().BeEmpty();

        await ExecAsync(svc, repo, issues, []);

        asked.Should().Equal(115);
    }

    [Fact]
    public async Task WhenAPrIsListedTwice_CountsItOnce()
    {
        var (svc, repo, issues) = Create("merged");
        var pr = MakePr(117);
        var (listener, counters, _) = CreateMeterListener();

        // A list that is read page by page can hold the same PR twice.
        await ExecAsync(svc, repo, issues, [pr, pr]);
        await ExecAsync(svc, repo, issues, []);
        listener.Dispose();

        counters.Should().ContainSingle();
    }

    [Fact]
    public async Task WhenAnotherRepositoryIsSwept_DoesNotCountTheFirstOnesPrs()
    {
        var asked = new List<(IRepositoryProvider Provider, int PrNumber)>();
        var (svc, repo, issues) = Create(outcomeSeam: (provider, prNumber, _) =>
        {
            asked.Add((provider, prNumber));
            return Task.FromResult<string?>("merged");
        });
        var otherRepo = new Mock<IRepositoryProvider>();

        await ExecAsync(svc, repo, issues, [MakePr(118)]);
        await svc.ExecuteAsync(EmptyListRequest("rp-other", otherRepo, issues), CancellationToken.None);
        asked.Should().BeEmpty("the other repository never listed PR #118");

        await ExecAsync(svc, repo, issues, []);

        asked.Should().Equal((repo.Object, 118));
    }

    // ── A failed outcome request ──────────────────────────────────────────────

    [Fact]
    public async Task WhenOneOutcomeRequestFails_StillCountsTheOtherPrsAndLogsAWarning()
    {
        var (_, repo, issues) = Create();
        var runs = new Mock<IRunActivityQuery>();
        runs.Setup(r => r.GetActiveRunBranchesAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new HashSet<string>());
        var sink = new CaptureSink();
        var svc = new HousekeepingService(runs.Object, Mock.Of<IStaleBranchCleaner>(), Mock.Of<IIssueReworkService>(),
            new LoggerConfiguration().WriteTo.Sink(sink).CreateLogger());
        var failure = new HttpRequestException("transient 503");
        var asked = new List<int>();
        svc.GetPrOutcomeAsync = (_, prNumber, _) =>
        {
            asked.Add(prNumber);
            if (asked.Count == 1) throw failure;
            return Task.FromResult<string?>(prNumber == 120 ? null : "merged");
        };
        var (listener, counters, _) = CreateMeterListener();

        await ExecAsync(svc, repo, issues, [MakePr(119), MakePr(120), MakePr(121)]);
        await ExecAsync(svc, repo, issues, []);

        asked.Should().Equal(119, 120, 121);
        counters.Should().ContainSingle("#119 failed and #120 has an unknown outcome");
        var warning = sink.Events.Should().ContainSingle(e => e.Level == LogEventLevel.Warning).Which;
        warning.Exception.Should().BeSameAs(failure);
        warning.Properties["PrNumber"].ToString().Should().Be("119");
        warning.Properties["RepoId"].ToString().Should().Be($"\"{RepoId}\"");

        await ExecAsync(svc, repo, issues, []);
        listener.Dispose();

        asked.Should().Equal(119, 120, 121, 119);
        counters.Should().HaveCount(2);
    }

    [Fact]
    public async Task WhenTheCallerCancelsTheOutcomeRequest_ThrowsAndKeepsThePr()
    {
        using var cts = new CancellationTokenSource();
        var calls = 0;
        var (svc, repo, issues) = Create(outcomeSeam: async (_, _, ct) =>
        {
            if (++calls == 1)
            {
                await cts.CancelAsync();
                ct.ThrowIfCancellationRequested();
            }
            return "merged";
        });
        var (listener, counters, _) = CreateMeterListener();
        await ExecAsync(svc, repo, issues, [MakePr(122)]);

        var sweep = () => svc.ExecuteAsync(EmptyListRequest(RepoId, repo, issues), cts.Token);

        await sweep.Should().ThrowAsync<OperationCanceledException>();
        counters.Should().BeEmpty();

        await ExecAsync(svc, repo, issues, []);
        listener.Dispose();
        counters.Should().ContainSingle("the PR is still known after the cancelled sweep");
    }

    // ExecAsync fixes the repository and the token, so the tests that vary them build the request here.
    private static HousekeepingRequest EmptyListRequest(
        string repoId, Mock<IRepositoryProvider> repo, Mock<IIssueProvider> issues) => new()
        {
            RepoProvider = repo.Object,
            RepoProviderId = repoId,
            IssueProvider = issues.Object,
            IssueProviderId = IssueProviderId,
            AgentDonePrs = [],
            WasInputTruncated = false,
            EffectiveConcurrencyLimit = 5,
            BranchCleanupEnabled = false,
            CleanupIntervalMinutes = 60,
            TriggerCooldownMinutes = 25
        };
}
