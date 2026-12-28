using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Api;
using CodingAgent.Api.Dispatch;
using CodingAgent.Infrastructure.Persistence;
using CodingAgent.Infrastructure.Persistence.Entities;
using CodingAgent.Infrastructure.Persistence.Services;
using CodingAgent.Kubernetes;
using CodingAgent.Orchestration;
using CodingAgent.Orchestration.Registry;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;
using CodingAgent.Pipeline.Telemetry;
using CodingAgent.Pipeline.UnitTests.Helpers;
using CodingAgent.Web.TestUtilities;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Moq;

namespace CodingAgent.Pipeline.UnitTests.Dispatch;

/// <summary>
/// The queue label check right before a queued item starts, driven through
/// <see cref="DispatchWorkItemService.DispatchPendingWorkItemAsync"/> with the real router, run lifecycle and database;
/// only the trackers, the Kubernetes client and the clock are fakes.
/// </summary>
[Collection("Metrics")]
public sealed class QueueLabelGuardTests
{
    private const string Tracker = "tracker-1";
    private const string OtherTracker = "tracker-2";
    private const string Repository = "repo-1";

    private readonly Queue _queue = new();

    // ── The label is there ──────────────────────────────────────────────────

    [Theory]
    [InlineData("agent:next")]
    [InlineData("Agent:Next")] // GitHub's label filter ignores case, so the loop queues such an issue
    public async Task WhenTheQueueLabelIsOnTheIssue_ShouldStartTheItem_WithOneTrackerRequest(string label)
    {
        _queue.Issue(Tracker, "42", "bug", label);
        var id = await _queue.AddAsync("42");

        var answer = await _queue.DispatchAsync(id);

        answer.Should().Be(new DispatchPendingResponse(true, "none"));
        (await _queue.ReadAsync(id)).Status.Should().Be(WorkItemStatus.Dispatched);
        _queue.IssueReads.Should().ContainSingle();
    }

    [Theory]
    [InlineData(PipelineRunType.Implementation, WorkItemTaskType.Implementation)]
    [InlineData(PipelineRunType.Triage, WorkItemTaskType.Triage)]
    public async Task WhenTheIssueIsStillInProgress_ShouldStartTheItem(PipelineRunType runType, WorkItemTaskType taskType)
    {
        // A provider failure queues the work again before it swaps agent:state:in-progress back, and that swap is best effort.
        _queue.Issue(Tracker, "42", "agent:state:in-progress");
        var id = await _queue.AddAsync("42", runType: runType, taskType: taskType);

        (await _queue.DispatchAsync(id)).Dispatched.Should().BeTrue();
    }

    // ── The label is gone ───────────────────────────────────────────────────

    [Fact]
    public async Task WhenTheQueueLabelIsGone_ShouldCancelTheItem_AndStartNothing()
    {
        _queue.Issue(Tracker, "42", "bug");
        var id = await _queue.AddAsync("42");

        var answer = await _queue.DispatchAsync(id);

        answer.Should().Be(new DispatchPendingResponse(false, "queue_label_removed"));
        var item = await _queue.ReadAsync(id);
        item.Status.Should().Be(WorkItemStatus.Cancelled);
        item.ErrorMessage.Should().Be("agent:next was removed before the run started");
        item.CompletedAt.Should().NotBeNull();
        item.RetryCount.Should().Be(0);
        _queue.CreatedJobs.Should().Be(0);
        _queue.Gate.Disposed.Should().Be(_queue.Gate.Entered, "the start lock is released");
    }

    [Fact]
    public async Task WhenTheQueueLabelIsGone_ShouldMoveTheRunToTheHistoryAsCancelled_WithTheReason()
    {
        _queue.Issue(Tracker, "42");
        var id = await _queue.AddAsync("42");

        await _queue.DispatchAsync(id);

        _queue.Runs.GetRun(new RunId(id.ToString())).Should().BeNull("the run left the active runs");
        var run = _queue.History.Should().ContainSingle().Subject;
        run.RunId.Should().Be(id.ToString());
        run.CurrentStep.Should().Be(PipelineStep.Cancelled);
        run.FailureReason.Should().Be("agent:next was removed before the run started");
        run.CompletedAtOffset.Should().NotBeNull();
    }

    [Fact]
    public async Task WhenTheQueueLabelIsGone_ShouldWriteNoLabel_AndSendNoNotification()
    {
        _queue.Issue(Tracker, "42");
        var id = await _queue.AddAsync("42");

        await _queue.DispatchAsync(id);

        (await _queue.ReadAsync(id)).Status.Should().Be(WorkItemStatus.Cancelled);
        _queue.LabelService.Invocations.Should().BeEmpty("a person took the label off on purpose");
        _queue.TrackerWrites.Should().BeEmpty();
        _queue.Notifications.Events.Should().BeEmpty();
    }

    [Fact]
    public async Task WhenTheQueueLabelIsGone_ShouldCountACancelledDispatchAttempt()
    {
        _queue.Issue(Tracker, "42");
        var id = await _queue.AddAsync("42");
        using var attempts = new DispatchAttempts();

        await _queue.DispatchAsync(id);

        attempts.Seen.Should().Contain(("cancelled", "queue_label_removed"));
    }

    // ── Which label, on what ────────────────────────────────────────────────

    [Theory]
    [InlineData(PipelineRunType.DecompositionAnalysis, WorkItemTaskType.Decomposition, "agent:epic")]
    [InlineData(PipelineRunType.Decomposition, WorkItemTaskType.Decomposition, "agent:epic-approved")]
    [InlineData(PipelineRunType.Triage, WorkItemTaskType.Triage, "agent:triage")]
    public async Task WhenTheRunTypeHasItsOwnQueueLabel_ShouldExpectThatLabel(
        PipelineRunType runType, WorkItemTaskType taskType, string label)
    {
        _queue.Issue(Tracker, "1", label);
        _queue.Issue(Tracker, "2", "agent:next");
        var labelled = await _queue.AddAsync("1", runType: runType, taskType: taskType);
        var other = await _queue.AddAsync("2", runType: runType, taskType: taskType);

        (await _queue.DispatchAsync(labelled)).Dispatched.Should().BeTrue();
        (await _queue.DispatchAsync(other)).Reason.Should().Be("queue_label_removed");
        (await _queue.ReadAsync(other)).ErrorMessage.Should().Be($"{label} was removed before the run started");
    }

    [Fact]
    public async Task CheckAsync_EpicCheckWithItsLabel_Starts()
    {
        // Only the label itself: agent:state:in-progress would start the item anyway
        _queue.Issue(Tracker, "42", "agent:epic-check");
        var id = await _queue.AddAsync("42", runType: PipelineRunType.Triage, taskType: WorkItemTaskType.Triage, isEpicCheck: true);

        (await _queue.DispatchAsync(id)).Dispatched.Should().BeTrue();
    }

    [Fact]
    public async Task CheckAsync_EpicCheckWithoutItsLabel_IsRemoved()
    {
        // The label of an ordinary triage does not queue an epic check
        _queue.Issue(Tracker, "42", "agent:triage");
        var id = await _queue.AddAsync("42", runType: PipelineRunType.Triage, taskType: WorkItemTaskType.Triage, isEpicCheck: true);

        (await _queue.DispatchAsync(id)).Should().Be(new DispatchPendingResponse(false, "queue_label_removed"));
        (await _queue.ReadAsync(id)).ErrorMessage.Should().Be("agent:epic-check was removed before the run started");
    }

    [Fact]
    public async Task WhenAReviewsPullRequestCarriesTheLabel_ShouldStartIt_WithoutReadingTheTracker()
    {
        _queue.PullRequest(7, "agent:next");
        var id = await _queue.AddReviewAsync(7);

        (await _queue.DispatchAsync(id)).Dispatched.Should().BeTrue();
        _queue.PullRequestReads.Should().ContainSingle();
        _queue.IssueReads.Should().BeEmpty("a review's labels live on its pull request");
    }

    [Fact]
    public async Task WhenAReviewsPullRequestLostTheLabel_ShouldRemoveIt()
    {
        _queue.PullRequest(7, "enhancement");
        var id = await _queue.AddReviewAsync(7);

        (await _queue.DispatchAsync(id)).Reason.Should().Be("queue_label_removed");
        (await _queue.ReadAsync(id)).ErrorMessage.Should().Be("agent:next was removed before the run started");
    }

    [Fact]
    public async Task WhenAReworksPullRequestCarriesTheLabel_ShouldStartIt_WithoutReadingTheTracker()
    {
        _queue.PullRequest(7, "agent:rework");
        var id = await _queue.AddReworkAsync(7);

        (await _queue.DispatchAsync(id)).Dispatched.Should().BeTrue();
        _queue.PullRequestReads.Should().ContainSingle();
        _queue.IssueReads.Should().BeEmpty("a rework's labels live on its pull request");
    }

    [Fact]
    public async Task WhenAReworksPullRequestLostTheLabel_ShouldRemoveIt()
    {
        _queue.PullRequest(7, "enhancement");
        var id = await _queue.AddReworkAsync(7);

        (await _queue.DispatchAsync(id)).Reason.Should().Be("queue_label_removed");
        (await _queue.ReadAsync(id)).ErrorMessage.Should().Be("agent:rework was removed before the run started");
    }

    [Fact]
    public async Task WhenAReviewsPullRequestIsNoLongerOpen_ShouldRemoveIt_AndSayWhy()
    {
        var id = await _queue.AddReviewAsync(7); // no open pull request 7

        (await _queue.DispatchAsync(id)).Reason.Should().Be("queue_label_removed");
        var item = await _queue.ReadAsync(id);
        item.Status.Should().Be(WorkItemStatus.Cancelled);
        item.ErrorMessage.Should().Be("The pull request was closed before the run started");
    }

    // ── What is not checked ─────────────────────────────────────────────────

    [Theory]
    [InlineData("manual")]
    [InlineData("consolidation:auto")]
    [InlineData("rehydrated")]
    [InlineData("loop")]
    [InlineData("")]
    public async Task WhenTheLoopDidNotQueueTheItem_ShouldStartItWithoutATrackerRequest(string initiatedBy)
    {
        _queue.Issue(Tracker, "42"); // no queue label
        var id = await _queue.AddAsync("42", initiatedBy: initiatedBy);

        (await _queue.DispatchAsync(id)).Dispatched.Should().BeTrue();
        _queue.IssueReads.Should().BeEmpty();
    }

    [Fact]
    public async Task WhenTheRunTypeHasNoQueueLabel_ShouldStartWithoutATrackerRequest()
    {
        var id = await _queue.AddAsync("scan", runType: PipelineRunType.Consolidation, taskType: WorkItemTaskType.Consolidation);

        (await _queue.DispatchAsync(id)).Dispatched.Should().BeTrue();
        _queue.IssueReads.Should().BeEmpty();
    }

    [Fact]
    public async Task WhenALimitHoldsTheItem_ShouldAskTheTrackerNothing()
    {
        var full = new Queue(AgentStartGateFakes.Deny(new AgentStartDecision(false, LimitScope.Global, LimitSource.Ui, 4, 4)));
        full.Issue(Tracker, "42");
        var id = await full.AddAsync("42");

        (await full.DispatchAsync(id)).Reason.Should().Be("global_concurrency_limit");
        full.IssueReads.Should().BeEmpty("only an actual start costs a request");
        (await full.ReadAsync(id)).Status.Should().Be(WorkItemStatus.Pending);
    }

    [Fact]
    public async Task WhenTheProviderCannotAnswerAtAll_ShouldStartTheItem()
    {
        // The interface's default GetOpenPullRequestAsync throws NotSupportedException: waiting would never end.
        _queue.FailPullRequestReads(new NotSupportedException("no single pull requests here"));
        var id = await _queue.AddReviewAsync(7);

        (await _queue.DispatchAsync(id)).Dispatched.Should().BeTrue();
    }

    // ── The tracker cannot be read ──────────────────────────────────────────

    [Fact]
    public async Task WhenTheTrackerCannotBeRead_ShouldKeepTheItemPending_AndSayWhyItWaits()
    {
        _queue.FailIssueReads(Tracker, new HttpRequestException("502"));
        var id = await _queue.AddAsync("42");

        var answer = await _queue.DispatchAsync(id);

        answer.Reason.Should().Be("tracker_unavailable");
        answer.HoldText.Should().Be(HoldTexts.TrackerUnavailable);
        var item = await _queue.ReadAsync(id);
        item.Status.Should().Be(WorkItemStatus.Pending);
        item.HoldReason.Should().Be(HoldReasons.TrackerUnavailable);
        item.HoldText.Should().Be(HoldTexts.TrackerUnavailable);
        _queue.CreatedJobs.Should().Be(0);
        _queue.Runs.GetRun(new RunId(id.ToString())).Should().NotBeNull("the run is still queued");
        _queue.Gate.Disposed.Should().Be(_queue.Gate.Entered);
    }

    [Fact]
    public async Task WhenTheTrackerSettingsAreGone_ShouldKeepTheItemPending()
    {
        var id = await _queue.AddAsync("42", tracker: "deleted-tracker");

        (await _queue.DispatchAsync(id)).Reason.Should().Be("tracker_unavailable");
        (await _queue.ReadAsync(id)).Status.Should().Be(WorkItemStatus.Pending);
    }

    [Fact]
    public async Task WhenTheTrackerJustFailed_ShouldHoldItsOtherItems_WithoutARequestAndWithoutTheStartLock()
    {
        _queue.FailIssueReads(Tracker, new HttpRequestException("502"));
        var ids = new List<Guid>();
        for (var i = 1; i <= 5; i++)
            ids.Add(await _queue.AddAsync(i.ToString()));

        // Three Scheduler ticks of ten seconds each.
        for (var tick = 0; tick < 3; tick++)
        {
            foreach (var id in ids)
                (await _queue.DispatchAsync(id)).Reason.Should().Be("tracker_unavailable");
            _queue.Time.Advance(TimeSpan.FromSeconds(10));
        }

        _queue.IssueReads.Should().ContainSingle("a broken tracker gets one request a minute, not one per item and tick");
        _queue.Gate.Entered.Should().Be(1, "a known failure is answered before the lock that chats wait for too");
    }

    [Fact]
    public async Task WhenTheTrackerRecovers_ShouldStartItsItemsAfterAMinute()
    {
        _queue.FailIssueReads(Tracker, new HttpRequestException("502"));
        var id = await _queue.AddAsync("42");
        await _queue.DispatchAsync(id);
        _queue.Issue(Tracker, "42", "agent:next");

        (await _queue.DispatchAsync(id)).Dispatched.Should().BeFalse();
        _queue.Time.Advance(TimeSpan.FromMinutes(1));

        (await _queue.DispatchAsync(id)).Dispatched.Should().BeTrue();
        (await _queue.ReadAsync(id)).HoldReason.Should().BeNull("the hold ends with the start");
    }

    [Fact]
    public async Task WhenOneTrackerFails_ShouldStillStartTheWorkOfAnotherTracker()
    {
        _queue.FailIssueReads(Tracker, new HttpRequestException("502"));
        _queue.Issue(OtherTracker, "42", "agent:next");
        var broken = await _queue.AddAsync("42");
        var healthy = await _queue.AddAsync("42", tracker: OtherTracker);

        (await _queue.DispatchAsync(broken)).Dispatched.Should().BeFalse();
        (await _queue.DispatchAsync(healthy)).Dispatched.Should().BeTrue();
    }

    [Fact]
    public async Task WhenTheTrackerJustFailed_ShouldStillStartManualWorkOnIt()
    {
        _queue.FailIssueReads(Tracker, new HttpRequestException("502"));
        var fromTheLoop = await _queue.AddAsync("1");
        var byHand = await _queue.AddAsync("2", initiatedBy: InitiatedByConstants.Manual);

        (await _queue.DispatchAsync(fromTheLoop)).Dispatched.Should().BeFalse();
        (await _queue.DispatchAsync(byHand)).Dispatched.Should().BeTrue();
    }

    [Fact]
    public async Task WhenTheTrackerDoesNotFindTheIssue_ShouldHoldOnlyThatItem()
    {
        // A deleted issue says nothing about the tracker: its other work must not wait for it, not even a minute.
        _queue.FailIssueReads(Tracker, new Octokit.NotFoundException("Not Found", HttpStatusCode.NotFound));
        var missing = await _queue.AddAsync("1");
        var answer = await _queue.DispatchAsync(missing);
        _queue.Issue(Tracker, "2", "agent:next");
        var other = await _queue.AddAsync("2");

        answer.Reason.Should().Be("tracker_unavailable");
        answer.HoldText.Should().Be(HoldTexts.IssueNotFound);
        (await _queue.DispatchAsync(other)).Dispatched.Should().BeTrue();

        // The missing issue is asked for again after ten minutes, not every tick.
        _queue.Time.Advance(TimeSpan.FromMinutes(9));
        await _queue.DispatchAsync(missing);
        _queue.IssueReads.Count(r => r == (Tracker, "1")).Should().Be(1);
        _queue.Time.Advance(TimeSpan.FromMinutes(1));
        await _queue.DispatchAsync(missing);
        _queue.IssueReads.Count(r => r == (Tracker, "1")).Should().Be(2);
    }

    [Fact]
    public async Task WhenTheTrackerDoesNotAnswer_ShouldGiveUpAfterFiveSeconds()
    {
        // The read ignores its token, as GitLab's blocking merge request call does.
        var asked = _queue.HangIssueReads(Tracker);
        var id = await _queue.AddAsync("42");

        var dispatch = _queue.DispatchAsync(id);
        await asked.WaitAsync(TimeSpan.FromSeconds(30));
        dispatch.IsCompleted.Should().BeFalse();
        _queue.Time.Advance(TimeSpan.FromSeconds(5));

        (await dispatch.WaitAsync(TimeSpan.FromSeconds(30))).Reason.Should().Be("tracker_unavailable");
        _queue.Gate.Disposed.Should().Be(1, "the start lock, which chats wait for too, is free again");
    }

    [Fact]
    public async Task WhenTheCallerGivesUp_ShouldNotBlameTheTracker()
    {
        var asked = _queue.HangIssueReads(Tracker);
        var id = await _queue.AddAsync("42");
        using var caller = new CancellationTokenSource();

        var dispatch = _queue.DispatchAsync(id, caller.Token);
        await asked.WaitAsync(TimeSpan.FromSeconds(30));
        await caller.CancelAsync();
        await dispatch.Invoking(d => d.WaitAsync(TimeSpan.FromSeconds(30))).Should().ThrowAsync<OperationCanceledException>();

        _queue.Issue(Tracker, "42", "agent:next");
        (await _queue.DispatchAsync(id)).Dispatched.Should().BeTrue("the tracker did not fail, so nothing waits for it");
    }

    // ── The dispatch window ─────────────────────────────────────────────────

    [Theory]
    [InlineData(false)]
    [InlineData(true)] // lost repository access: every issue is "not found", and each item waits on its own
    public async Task WhenOneTrackersItemsCouldFillTheWindow_ShouldStillStartTheWorkOfAnotherTracker(bool issuesAreMissing)
    {
        _queue.FailIssueReads(Tracker, issuesAreMissing
            ? new Octokit.NotFoundException("Not Found", HttpStatusCode.NotFound)
            : new HttpRequestException("502"));
        _queue.Issue(OtherTracker, "wanted", "agent:next");
        for (var i = 1; i <= 60; i++)
            await _queue.AddAsync(i.ToString());
        var wanted = await _queue.AddAsync("wanted", tracker: OtherTracker); // the newest: behind all sixty

        await _queue.TickAsync(); // the first fifty are found to wait
        await _queue.TickAsync();

        (await _queue.ReadAsync(wanted)).Status.Should().Be(WorkItemStatus.Dispatched);
    }

    [Fact]
    public async Task WhenThePauseEnds_ShouldFetchTheItemsInTheirTurnAgain()
    {
        _queue.FailIssueReads(Tracker, new HttpRequestException("502"));
        var oldest = await _queue.AddAsync("1");
        var newest = await _queue.AddAsync("2", tracker: OtherTracker);
        (await _queue.FetchAsync()).Should().Equal(oldest, newest);
        await _queue.DispatchAsync(oldest);

        (await _queue.FetchAsync()).Should().Equal(newest, oldest);
        _queue.Time.Advance(TimeSpan.FromMinutes(1));

        (await _queue.FetchAsync()).Should().Equal([oldest, newest], "work must not stay behind newer work once its tracker may be asked again");
    }

    [Fact]
    public async Task WhenATrackerIsPaused_ShouldNotMoveManualWorkOnIt()
    {
        _queue.FailIssueReads(Tracker, new HttpRequestException("502"));
        var held = await _queue.AddAsync("1");
        var byHand = await _queue.AddAsync("2", initiatedBy: InitiatedByConstants.Manual);
        var newest = await _queue.AddAsync("3", tracker: OtherTracker);

        await _queue.DispatchAsync(held);

        (await _queue.FetchAsync()).Should().Equal(byHand, newest, held);
    }

    // ── Another transition comes first ──────────────────────────────────────

    [Theory]
    [InlineData(WorkItemStatus.Cancelled)]
    [InlineData(WorkItemStatus.Dispatched)]
    public async Task WhenTheItemLeavesPendingWhileItsLabelIsRead_ShouldLeaveItAlone(WorkItemStatus status)
    {
        _queue.Issue(Tracker, "42"); // no queue label
        var id = await _queue.AddAsync("42");
        _queue.OnIssueRead = () => _queue.SetStatusAsync(id, status);

        var answer = await _queue.DispatchAsync(id);

        answer.Reason.Should().Be("not_pending");
        var item = await _queue.ReadAsync(id);
        item.Status.Should().Be(status);
        item.ErrorMessage.Should().BeNull();
        _queue.History.Should().BeEmpty("the other transition owns the run's end");
        _queue.Runs.GetRun(new RunId(id.ToString())).Should().NotBeNull();
    }

    /// <summary>The queue, its trackers and what a dispatch did to them.</summary>
    private sealed class Queue
    {
        private readonly InMemoryDb _db = new();
        private readonly Dictionary<string, Func<string, Task<IssueDetail>>> _trackers = new(StringComparer.Ordinal);
        private readonly Dictionary<int, IReadOnlyList<string>> _pullRequests = [];
        private readonly List<PipelineRun> _history = [];
        private readonly QueueLabelGuard _guard;
        private readonly DispatchWorkItemService _service;
        private readonly DispatchLifecycleService _lifecycle;
        private readonly DispatchRouter _router;
        private Exception? _pullRequestFailure;
        private int _createdJobs;

        public Queue(FakeAgentStartGate? gate = null)
        {
            Gate = gate ?? AgentStartGateFakes.AllowAll();
            Runs = new OrchestratorRunService(Serilog.Core.Logger.None);
            var history = new Mock<IPipelineRunHistoryService>();
            history.Setup(h => h.AddRunToHistoryAsync(It.IsAny<PipelineRun>(), It.IsAny<CancellationToken>()))
                .Callback<PipelineRun, CancellationToken>((run, _) => _history.Add(run))
                .Returns(Task.CompletedTask);
            var transitions = new WorkItemTransitionService(_db, NullLogger<WorkItemTransitionService>.Instance);
            var runLifecycle = new RunLifecycleManager(new RunLifecycleManagerDependencies(
                Runs, history.Object, new AgentRegistryService(Serilog.Core.Logger.None), LabelService.Object,
                Serilog.Core.Logger.None,
                WorkItemFallbackTransition: new WorkItemFallbackTransitionService(
                    transitions, NullLogger<WorkItemFallbackTransitionService>.Instance),
                Notifications: Notifications));

            var kube = new Mock<IKubernetesJobClient>();
            kube.Setup(k => k.CreateJobAsync(It.IsAny<k8s.Models.V1Job>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback(() => _createdJobs++)
                .Returns(Task.CompletedTask);
            _lifecycle = new DispatchLifecycleService(kube.Object, transitions, new DispatchServiceOptions
            {
                Namespace = "test",
                OrchestratorUrl = "http://test",
                AgentApiKeySecretName = "secret",
                AgentApiKeyValue = "test-master-key",
                AgentServiceAccountName = "sa",
                KiroPvcPool = Enumerable.Range(0, 20).Select(i => $"pvc-{i}").ToList(),
            });

            var jobTemplates = JobTemplateStore.LoadFromYaml("""
                - labels: "kiro,dotnet"
                  image: "test-image:latest"
                  imagePullPolicy: "Always"
                  providerType: "kiro"
                  maxConcurrent: 50
                """);
            AgentRoutingTestData.SeedRoutingAsync(_db).GetAwaiter().GetResult();
            _router = TestDispatchRouter.Create(_db, jobTemplates, runs: Runs);

            _guard = new QueueLabelGuard(
                Configs(), Providers(),
                new WorkItemStatusTransitionService(
                    transitions, runLifecycle, NullLogger<WorkItemStatusTransitionService>.Instance, _db),
                Time, Serilog.Core.Logger.None);
            _service = new DispatchWorkItemService(Gate, _guard);
        }

        public FakeAgentStartGate Gate { get; }
        public FakeTimeProvider Time { get; } = new(DateTimeOffset.UtcNow);
        public OrchestratorRunService Runs { get; }
        public Mock<ILabelService> LabelService { get; } = new();
        public FakeNotificationPublisher Notifications { get; } = new();
        public IReadOnlyList<PipelineRun> History => _history;
        public int CreatedJobs => _createdJobs;
        public List<(string Tracker, string Issue)> IssueReads { get; } = [];
        public List<int> PullRequestReads { get; } = [];
        public List<string> TrackerWrites { get; } = [];

        /// <summary>Runs while the tracker answers, before the guard sees the labels.</summary>
        public Func<Task>? OnIssueRead { get; set; }

        /// <summary>The tracker's only issue from now on.</summary>
        public void Issue(string tracker, string identifier, params string[] labels)
        {
            var issues = _trackers.GetValueOrDefault(tracker);
            _trackers[tracker] = asked => asked == identifier
                ? Task.FromResult(new IssueDetail
                {
                    Identifier = identifier,
                    Title = "t",
                    Description = "",
                    Labels = labels,
                    IsAuthorVerified = true,
                })
                : issues?.Invoke(asked) ?? throw new InvalidOperationException($"no issue {asked}");
        }

        public void FailIssueReads(string tracker, Exception ex) => _trackers[tracker] = _ => Task.FromException<IssueDetail>(ex);

        /// <summary>The tracker never answers; the returned task completes when it was asked.</summary>
        public Task HangIssueReads(string tracker)
        {
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _trackers[tracker] = _ =>
            {
                asked.TrySetResult();
                return new TaskCompletionSource<IssueDetail>().Task;
            };
            return asked.Task;
        }

        public void PullRequest(int number, params string[] labels) => _pullRequests[number] = labels;

        public void FailPullRequestReads(Exception ex) => _pullRequestFailure = ex;

        public Task<Guid> AddReviewAsync(int number) =>
            AddAsync(number.ToString(), Repository, InitiatedByConstants.LoopReview, PipelineRunType.Review, WorkItemTaskType.Review);

        public Task<Guid> AddReworkAsync(int number) =>
            AddAsync(number.ToString(), Repository, InitiatedByConstants.LoopRework, PipelineRunType.Rework, WorkItemTaskType.Rework);

        public async Task<Guid> AddAsync(
            string issue,
            string tracker = Tracker,
            string initiatedBy = InitiatedByConstants.LoopIssue,
            PipelineRunType runType = PipelineRunType.Implementation,
            WorkItemTaskType taskType = WorkItemTaskType.Implementation,
            bool isEpicCheck = false)
        {
            var id = Guid.NewGuid();
            await using var db = _db.CreateDbContext();
            db.WorkItems.Add(new WorkItemEntity
            {
                Id = id,
                TaskType = taskType,
                IssueIdentifier = issue,
                IssueProviderConfigId = tracker,
                Status = WorkItemStatus.Pending,
                AgentSelector = "",
                TimeoutSeconds = 3600,
                CreatedAt = DateTimeOffset.UtcNow,
                Payload = JsonSerializer.Serialize(new JobDistributionRequest
                {
                    IssueIdentifier = new IssueIdentifier(issue),
                    IssueProviderConfigId = tracker,
                    RepoProviderConfigId = Repository,
                    InitiatedBy = initiatedBy,
                    TaskType = taskType,
                    RunType = runType,
                    IsEpicCheck = isEpicCheck,
                    TimeoutSeconds = 3600,
                    PayloadSchemaVersion = 1,
                }, PipelineJsonOptions.Default),
            });
            await db.SaveChangesAsync();
            Runs.AddRun(new PipelineRun
            {
                RunId = id.ToString(),
                IssueIdentifier = issue,
                IssueTitle = "t",
                IssueProviderConfigId = tracker,
                RepoProviderConfigId = Repository,
                RunType = runType,
            });
            return id;
        }

        public async Task<DispatchPendingResponse> DispatchAsync(Guid id, CancellationToken ct = default)
        {
            var result = await _service.DispatchPendingWorkItemAsync(id, _db, _lifecycle, _router, ct);
            return result.Should().BeOfType<Ok<DispatchPendingResponse>>().Subject.Value!;
        }

        /// <summary>The items the Scheduler fetches in one cycle, in order.</summary>
        public async Task<IReadOnlyList<Guid>> FetchAsync()
        {
            var config = new Mock<IPipelineConfigStore>();
            config.Setup(c => c.LoadPipelineConfigAsync(It.IsAny<CancellationToken>())).ReturnsAsync(new PipelineConfiguration());
            var result = await WorkItemQueryEndpoints.GetPendingWorkItems(_db, config.Object, maxResults: 50, queueLabels: _guard);
            return result.Should().BeOfType<Ok<IReadOnlyList<PendingWorkItemDto>>>().Subject.Value!.Select(i => i.Id).ToList();
        }

        /// <summary>One Scheduler cycle: tries every fetched item, then ten seconds pass.</summary>
        public async Task TickAsync()
        {
            foreach (var id in await FetchAsync())
                await DispatchAsync(id);
            Time.Advance(TimeSpan.FromSeconds(10));
        }

        public async Task<WorkItemEntity> ReadAsync(Guid id)
        {
            await using var db = _db.CreateDbContext();
            return await db.WorkItems.AsNoTracking().SingleAsync(w => w.Id == id);
        }

        public async Task SetStatusAsync(Guid id, WorkItemStatus status)
        {
            await using var db = _db.CreateDbContext();
            (await db.WorkItems.SingleAsync(w => w.Id == id)).Status = status;
            await db.SaveChangesAsync();
        }

        private static IProviderConfigStore Configs()
        {
            var configs = new Mock<IProviderConfigStore>();
            configs.Setup(c => c.GetProviderConfigByIdAsync(It.IsAny<string>(), It.IsAny<ProviderKind>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync((string id, ProviderKind kind, CancellationToken _) =>
                    (kind, id) is (ProviderKind.Issue, Tracker or OtherTracker) or (ProviderKind.Repository, Repository)
                        ? new ProviderConfig { Id = id, Kind = kind, ProviderType = "GitHub", DisplayName = id }
                        : null);
            return configs.Object;
        }

        private IProviderFactory Providers()
        {
            var factory = new Mock<IProviderFactory>();
            factory.Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>())).Returns((ProviderConfig c) => IssueProvider(c.Id));
            factory.Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>())).Returns(RepositoryProvider);
            return factory.Object;
        }

        private IIssueProvider IssueProvider(string tracker)
        {
            var provider = new Mock<IIssueProvider>();
            provider.Setup(p => p.GetIssueAsync(It.IsAny<IssueIdentifier>(), It.IsAny<CancellationToken>()))
                .Returns(async (IssueIdentifier issue, CancellationToken _) =>
                {
                    IssueReads.Add((tracker, issue.Value));
                    if (OnIssueRead is { } hook)
                        await hook();
                    return await _trackers[tracker](issue.Value);
                });
            provider.Setup(p => p.AddLabelsAsync(It.IsAny<IssueIdentifier>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<CancellationToken>()))
                .Callback(() => TrackerWrites.Add("add")).Returns(Task.CompletedTask);
            provider.Setup(p => p.RemoveLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .Callback(() => TrackerWrites.Add("remove")).Returns(Task.CompletedTask);
            return provider.Object;
        }

        private IRepositoryProvider RepositoryProvider()
        {
            var provider = new Mock<IRepositoryProvider>();
            provider.Setup(p => p.GetOpenPullRequestAsync(It.IsAny<int>(), It.IsAny<CancellationToken>()))
                .Returns((int number, CancellationToken _) =>
                {
                    PullRequestReads.Add(number);
                    if (_pullRequestFailure is not null)
                        throw _pullRequestFailure;
                    return Task.FromResult(_pullRequests.TryGetValue(number, out var labels)
                        ? new PullRequestSummary
                        {
                            Number = number,
                            Identifier = number.ToString(),
                            Title = "t",
                            Description = "",
                            Labels = labels,
                            BranchName = "b",
                            TargetBranch = "main",
                            Url = "u",
                            IsDraft = false,
                        }
                        : null);
                });
            return provider.Object;
        }
    }

    /// <summary>The (result, reason) pairs counted on <c>workdistribution.dispatch.attempts</c> while it lives.</summary>
    private sealed class DispatchAttempts : IDisposable
    {
        private readonly MeterListener _listener = new();

        public DispatchAttempts()
        {
            _listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == WorkDistributionTelemetry.MeterName && instrument.Name == "workdistribution.dispatch.attempts")
                    l.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                string? result = null, reason = null;
                foreach (var tag in tags)
                {
                    if (tag.Key == "result")
                        result = tag.Value as string;
                    else if (tag.Key == "reason")
                        reason = tag.Value as string;
                }
                Seen.Add((result, reason));
            });
            _listener.Start();
        }

        public ConcurrentBag<(string? Result, string? Reason)> Seen { get; } = [];

        public void Dispose() => _listener.Dispose();
    }

    private sealed class InMemoryDb : IDbContextFactory<PipelineDbContext>
    {
        private readonly DbContextOptions<PipelineDbContext> _options = new DbContextOptionsBuilder<PipelineDbContext>()
            .UseInMemoryDatabase($"queue-label-{Guid.NewGuid():N}")
            .ConfigureWarnings(w => w.Ignore(InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        public PipelineDbContext CreateDbContext() => new Context(_options);

        private sealed class Context(DbContextOptions<PipelineDbContext> options) : PipelineDbContext(options)
        {
            protected override void OnModelCreating(ModelBuilder modelBuilder)
            {
                base.OnModelCreating(modelBuilder);
                foreach (var rowVersion in modelBuilder.Model.GetEntityTypes().Select(t => t.FindProperty("RowVersion")).OfType<Microsoft.EntityFrameworkCore.Metadata.IMutableProperty>())
                {
                    rowVersion.IsConcurrencyToken = false;
                    rowVersion.ValueGenerated = Microsoft.EntityFrameworkCore.Metadata.ValueGenerated.Never;
                }
            }
        }
    }
}
