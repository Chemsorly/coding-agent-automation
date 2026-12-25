using AwesomeAssertions;
using FsCheck;
using FsCheck.Xunit;
using MessagePack;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Pipeline.UnitTests;

/// <summary>
/// Property-based tests for MessagePack serialization round-trip fidelity.
/// </summary>
public class MessageSerializationPropertyTests
{
    private static readonly MessagePackSerializerOptions MsgPackOptions =
        MessagePackSerializerOptions.Standard.WithResolver(
            MessagePack.Resolvers.ContractlessStandardResolver.Instance);

    /// <summary>
    /// Property 18: Message Serialization Round-Trip Fidelity
    /// For any AgentRegistrationMessage, serialize then deserialize produces equivalent object.
    /// **Validates: Requirements 15.3, 15.4, 15.5, 15.6, 15.7**
    /// </summary>
    [Property(MaxTest = 20)]
    public void AgentRegistrationMessage_RoundTrip(
        NonEmptyString agentId,
        NonEmptyString hostname,
        NonEmptyString[] labels)
    {
        var original = new AgentRegistrationMessage
        {
            AgentId = agentId.Get,
            Hostname = hostname.Get,
            Labels = labels.Select(l => l.Get).ToList()
        };

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<AgentRegistrationMessage>(bytes, MsgPackOptions);

        deserialized.AgentId.Should().Be(original.AgentId);
        deserialized.Hostname.Should().Be(original.Hostname);
        deserialized.Labels.Should().BeEquivalentTo(original.Labels);
    }

    /// <summary>
    /// Property 18 (continued): HeartbeatMessage round-trip with DateTimeOffset and nullable PipelineStep.
    /// **Validates: Requirements 15.3, 15.4, 15.5, 15.6, 15.7**
    /// </summary>
    [Property(MaxTest = 20)]
    public void HeartbeatMessage_RoundTrip(
        NonEmptyString agentId,
        bool hasCurrentStep,
        long memoryUsageMb)
    {
        var original = new HeartbeatMessage
        {
            AgentId = agentId.Get,
            Timestamp = DateTimeOffset.UtcNow,
            CurrentStep = hasCurrentStep ? PipelineStep.AnalyzingCode : null,
            MemoryUsageMb = memoryUsageMb
        };

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<HeartbeatMessage>(bytes, MsgPackOptions);

        deserialized.AgentId.Should().Be(original.AgentId);
        deserialized.Timestamp.Should().BeCloseTo(original.Timestamp, TimeSpan.FromSeconds(1));
        deserialized.CurrentStep.Should().Be(original.CurrentStep);
        deserialized.MemoryUsageMb.Should().Be(original.MemoryUsageMb);
    }

    /// <summary>
    /// Property 18 (continued): JobCompletionPayload round-trip with all fields.
    /// **Validates: Requirements 15.3, 15.4, 15.5, 15.6, 15.7**
    /// </summary>
    [Property(MaxTest = 20)]
    public void JobCompletionPayload_RoundTrip(
        bool isDraftPr,
        int retryCount,
        int filesChanged,
        bool brainUpdatesPushed,
        RunMode runMode)
    {
        var original = new JobCompletionPayload
        {
            FinalStep = PipelineStep.Completed,
            FailureReason = isDraftPr ? "Quality gates failed" : null,
            PullRequestUrl = "https://github.com/test/pr/1",
            PullRequestNumber = "42",
            IsDraftPr = isDraftPr,
            RetryCount = retryCount,
            CompletedAt = DateTimeOffset.UtcNow,
            FilesChangedCount = filesChanged,
            LinesAdded = 100,
            LinesRemoved = 50,
            BrainUpdatesPushed = brainUpdatesPushed,
            AnalysisRecommendation = AnalysisGateResult.Ready,
            RunMode = runMode,
            AnalysisConcerns = new[] { "concern1" },
            AnalysisBlockingIssues = new List<string>(),
            BlacklistedFilesDetected = new[] { ".agent/test" },
            CodeReviewAgentsRun = new[] { "Correctness" },
            CodeReviewCriticalCount = 0,
            CodeReviewWarningCount = 1,
            CodeReviewSuggestionCount = 3,
            FinalLabel = isDraftPr ? AgentLabels.Error : AgentLabels.Done
        };

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<JobCompletionPayload>(bytes, MsgPackOptions);

        deserialized.FinalStep.Should().Be(original.FinalStep);
        deserialized.FailureReason.Should().Be(original.FailureReason);
        deserialized.PullRequestUrl.Should().Be(original.PullRequestUrl);
        deserialized.PullRequestNumber.Should().Be(original.PullRequestNumber);
        deserialized.IsDraftPr.Should().Be(original.IsDraftPr);
        deserialized.RetryCount.Should().Be(original.RetryCount);
        deserialized.CompletedAt.Should().BeCloseTo(original.CompletedAt, TimeSpan.FromSeconds(1));
        deserialized.FilesChangedCount.Should().Be(original.FilesChangedCount);
        deserialized.BrainUpdatesPushed.Should().Be(original.BrainUpdatesPushed);
        deserialized.RunMode.Should().Be(original.RunMode);
        deserialized.AnalysisConcerns.Should().BeEquivalentTo(original.AnalysisConcerns);
        deserialized.BlacklistedFilesDetected.Should().BeEquivalentTo(original.BlacklistedFilesDetected);
        deserialized.CodeReviewAgentsRun.Should().BeEquivalentTo(original.CodeReviewAgentsRun);
        deserialized.FinalLabel.Should().Be(original.FinalLabel);
    }

    /// <summary>
    /// Property 18 (continued): TokenRefreshResponse round-trip with DateTimeOffset.
    /// **Validates: Requirements 15.3, 15.4, 15.5, 15.6, 15.7**
    /// </summary>
    [Property(MaxTest = 20)]
    public void TokenRefreshResponse_RoundTrip(NonEmptyString token)
    {
        var original = new TokenRefreshResponse
        {
            Token = token.Get,
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
        };

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<TokenRefreshResponse>(bytes, MsgPackOptions);

        deserialized.Token.Should().Be(original.Token);
        deserialized.ExpiresAt.Should().BeCloseTo(original.ExpiresAt, TimeSpan.FromSeconds(1));
    }

    /// <summary>
    /// Property 18 (continued): CommentPayload round-trip with nullable fields.
    /// **Validates: Requirements 15.3, 15.4, 15.5, 15.6, 15.7**
    /// </summary>
    [Property(MaxTest = 20)]
    public void CommentPayload_RoundTrip(bool hasAnalysis, bool hasAssessment)
    {
        var original = new CommentPayload
        {
            AnalysisMarkdown = hasAnalysis ? "## Analysis\nSome content" : null,
            AssessmentJson = hasAssessment ? "{\"recommendation\":\"ready\"}" : null
        };

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<CommentPayload>(bytes, MsgPackOptions);

        deserialized.AnalysisMarkdown.Should().Be(original.AnalysisMarkdown);
        deserialized.AssessmentJson.Should().Be(original.AssessmentJson);
    }

    /// <summary>
    /// Property P4: JobAssignmentMessage round-trip with DecompositionAnalysis RunType.
    /// Verifies that the new decomposition RunType values serialize/deserialize correctly via MessagePack.
    /// **Validates: Requirements 17.8, 17.11**
    /// </summary>
    [Fact]
    public void JobAssignmentMessage_RoundTrip_DecompositionAnalysis()
    {
        var original = CreateMinimalJobAssignmentMessage(PipelineRunType.DecompositionAnalysis);

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<JobAssignmentMessage>(bytes, MsgPackOptions);

        deserialized.Should().NotBeNull();
        deserialized.JobId.Should().Be(original.JobId);
        deserialized.IssueIdentifier.Should().Be(original.IssueIdentifier);
        deserialized.RunType.Should().Be(PipelineRunType.DecompositionAnalysis);
        deserialized.InitiatedBy.Should().Be(original.InitiatedBy);
        deserialized.RepoProviderConfigId.Should().Be(original.RepoProviderConfigId);
        deserialized.AgentProviderConfigId.Should().Be(original.AgentProviderConfigId);
    }

    /// <summary>
    /// Property P4: JobAssignmentMessage round-trip with Decomposition RunType.
    /// Verifies that the new decomposition RunType values serialize/deserialize correctly via MessagePack.
    /// **Validates: Requirements 17.8, 17.11**
    /// </summary>
    [Fact]
    public void JobAssignmentMessage_RoundTrip_Decomposition()
    {
        var original = CreateMinimalJobAssignmentMessage(PipelineRunType.Decomposition);

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<JobAssignmentMessage>(bytes, MsgPackOptions);

        deserialized.Should().NotBeNull();
        deserialized.JobId.Should().Be(original.JobId);
        deserialized.IssueIdentifier.Should().Be(original.IssueIdentifier);
        deserialized.RunType.Should().Be(PipelineRunType.Decomposition);
        deserialized.InitiatedBy.Should().Be(original.InitiatedBy);
    }

    /// <summary>
    /// Property P4: JobAssignmentMessage backward compatibility — default RunType is Implementation.
    /// Verifies that existing messages without explicit RunType deserialize to Implementation.
    /// **Validates: Requirements 17.8, 17.11**
    /// </summary>
    [Fact]
    public void JobAssignmentMessage_RoundTrip_DefaultRunType_IsImplementation()
    {
        var original = CreateMinimalJobAssignmentMessage(PipelineRunType.Implementation);

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<JobAssignmentMessage>(bytes, MsgPackOptions);

        deserialized.Should().NotBeNull();
        deserialized.RunType.Should().Be(PipelineRunType.Implementation);
    }

    /// <summary>
    /// Property P4: All PipelineRunType enum values round-trip correctly via MessagePack.
    /// **Validates: Requirements 17.8, 17.11**
    /// </summary>
    [Theory]
    [InlineData(PipelineRunType.Implementation)]
    [InlineData(PipelineRunType.Review)]
    [InlineData(PipelineRunType.DecompositionAnalysis)]
    [InlineData(PipelineRunType.Decomposition)]
    [InlineData(PipelineRunType.Consolidation)]
    public void JobAssignmentMessage_RoundTrip_AllRunTypes(PipelineRunType runType)
    {
        var original = CreateMinimalJobAssignmentMessage(runType);

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<JobAssignmentMessage>(bytes, MsgPackOptions);

        deserialized.Should().NotBeNull();
        deserialized.RunType.Should().Be(runType);
    }

    /// <summary>
    /// ProviderConfig round-trip: Secrets and SetupSteps survive MessagePack serialization
    /// via ContractlessStandardResolver (matching runtime SignalR behavior).
    /// **Validates: Requirements 2.1, 6.2**
    /// </summary>
    [Fact]
    public void ProviderConfig_RoundTrip_SecretsAndSetupSteps_Preserved()
    {
        var original = new ProviderConfig
        {
            Kind = ProviderKind.Repository,
            ProviderType = "GitHub",
            DisplayName = "myorg/private-project",
            Settings = new Dictionary<string, string>
            {
                ["apiUrl"] = "https://api.github.com",
                ["owner"] = "myorg",
                ["repo"] = "private-project"
            },
            RepositoryRole = RepositoryRole.Work,
            Secrets = new Dictionary<string, string>
            {
                ["NUGET_FEED_TOKEN"] = "ghp_abc123secretvalue",
                ["PRIVATE_FEED_URL"] = "https://nuget.pkg.github.com/myorg/index.json"
            },
            SetupSteps =
            [
                new SetupStep
                {
                    Name = "Configure private NuGet feed",
                    Command = "dotnet nuget add source \"$PRIVATE_FEED_URL\" --name github --username x --password \"$NUGET_FEED_TOKEN\" --store-password-in-clear-text"
                },
                new SetupStep
                {
                    Name = "Restore dependencies",
                    Command = "dotnet restore"
                }
            ]
        };

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<ProviderConfig>(bytes, MsgPackOptions);

        deserialized.Should().NotBeNull();
        deserialized.Kind.Should().Be(original.Kind);
        deserialized.ProviderType.Should().Be(original.ProviderType);
        deserialized.DisplayName.Should().Be(original.DisplayName);
        deserialized.RepositoryRole.Should().Be(original.RepositoryRole);

        // Secrets preserved
        deserialized.Secrets.Should().NotBeNull();
        deserialized.Secrets.Should().HaveCount(2);
        deserialized.Secrets!["NUGET_FEED_TOKEN"].Should().Be("ghp_abc123secretvalue");
        deserialized.Secrets["PRIVATE_FEED_URL"].Should().Be("https://nuget.pkg.github.com/myorg/index.json");

        // SetupSteps preserved in order
        deserialized.SetupSteps.Should().NotBeNull();
        deserialized.SetupSteps.Should().HaveCount(2);
        deserialized.SetupSteps![0].Name.Should().Be("Configure private NuGet feed");
        deserialized.SetupSteps[0].Command.Should().Be("dotnet nuget add source \"$PRIVATE_FEED_URL\" --name github --username x --password \"$NUGET_FEED_TOKEN\" --store-password-in-clear-text");
        deserialized.SetupSteps[1].Name.Should().Be("Restore dependencies");
        deserialized.SetupSteps[1].Command.Should().Be("dotnet restore");
    }

    /// <summary>
    /// JobAssignmentMessage round-trip with populated TraceContext dictionary.
    /// Verifies W3C trace context fields survive MessagePack serialization.
    /// </summary>
    [Fact]
    public void JobAssignmentMessage_RoundTrip_WithTraceContext()
    {
        var original = CreateMinimalJobAssignmentMessage(PipelineRunType.Implementation);
        original = original with
        {
            TraceContext = new Dictionary<string, string>
            {
                ["traceparent"] = "00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01",
                ["tracestate"] = "congo=t61rcWkgMzE"
            }
        };

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<JobAssignmentMessage>(bytes, MsgPackOptions);

        deserialized.TraceContext.Should().NotBeNull();
        deserialized.TraceContext.Should().HaveCount(2);
        deserialized.TraceContext!["traceparent"].Should().Be("00-4bf92f3577b34da6a3ce929d0e0e4736-00f067aa0ba902b7-01");
        deserialized.TraceContext["tracestate"].Should().Be("congo=t61rcWkgMzE");
    }

    /// <summary>
    /// JobAssignmentMessage round-trip with null TraceContext (backward compatibility).
    /// </summary>
    [Fact]
    public void JobAssignmentMessage_RoundTrip_NullTraceContext()
    {
        var original = CreateMinimalJobAssignmentMessage(PipelineRunType.Implementation);

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<JobAssignmentMessage>(bytes, MsgPackOptions);

        deserialized.TraceContext.Should().BeNull();
    }

    /// <summary>
    /// ConsolidationJobMessage round-trip with populated TraceContext dictionary.
    /// </summary>
    [Fact]
    public void ConsolidationJobMessage_RoundTrip_WithTraceContext()
    {
        var original = new ConsolidationJobMessage
        {
            JobId = "consolidation-1",
            Type = ConsolidationRunType.BrainConsolidation,
            ProviderConfigs = Array.Empty<ProviderConfig>(),
            PipelineConfiguration = new PipelineConfiguration(),
            TraceContext = new Dictionary<string, string>
            {
                ["traceparent"] = "00-abcdef1234567890abcdef1234567890-1234567890abcdef-01"
            }
        };

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<ConsolidationJobMessage>(bytes, MsgPackOptions);

        deserialized.TraceContext.Should().NotBeNull();
        deserialized.TraceContext.Should().HaveCount(1);
        deserialized.TraceContext!["traceparent"].Should().Be("00-abcdef1234567890abcdef1234567890-1234567890abcdef-01");
    }

    /// <summary>
    /// ConsolidationJobMessage round-trip with null TraceContext (backward compatibility).
    /// </summary>
    [Fact]
    public void ConsolidationJobMessage_RoundTrip_NullTraceContext()
    {
        var original = new ConsolidationJobMessage
        {
            JobId = "consolidation-2",
            Type = ConsolidationRunType.RefactoringDetection,
            ProviderConfigs = Array.Empty<ProviderConfig>(),
            PipelineConfiguration = new PipelineConfiguration()
        };

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<ConsolidationJobMessage>(bytes, MsgPackOptions);

        deserialized.TraceContext.Should().BeNull();
    }

    /// <summary>
    /// ConsolidationJobMessage round-trip with AutoDispatch=true (Key 10).
    /// </summary>
    [Fact]
    public void ConsolidationJobMessage_RoundTrip_WithAutoDispatchTrue()
    {
        var original = new ConsolidationJobMessage
        {
            JobId = "consolidation-3",
            Type = ConsolidationRunType.RefactoringDetection,
            ProviderConfigs = Array.Empty<ProviderConfig>(),
            PipelineConfiguration = new PipelineConfiguration(),
            AutoDispatch = true
        };

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<ConsolidationJobMessage>(bytes, MsgPackOptions);

        deserialized.AutoDispatch.Should().BeTrue();
    }

    /// <summary>
    /// ConsolidationJobMessage backward compatibility: missing AutoDispatch field defaults to false.
    /// Simulates receiving a payload from a pre-feature version by writing raw MessagePack bytes
    /// as a 10-element array (Keys 0-9, no Key 10), then deserializing as ConsolidationJobMessage.
    /// </summary>
    // TODO: Consider capturing raw bytes from an actual pre-feature binary as a test fixture
    // to guard against structural format changes that raw-byte construction might not catch.
    [Fact]
    public void ConsolidationJobMessage_RoundTrip_WithoutAutoDispatch_DefaultsFalse()
    {
        // Build a MessagePack payload manually that represents a pre-feature ConsolidationJobMessage
        // with only 10 keys (0-9). The source-generated formatter uses array format where
        // the position corresponds to the Key index.
        var bufferWriter = new System.Buffers.ArrayBufferWriter<byte>();
        var writer = new MessagePack.MessagePackWriter(bufferWriter);

        // Array of 10 elements (Keys 0 through 9, no Key 10 for AutoDispatch)
        writer.WriteArrayHeader(10);
        writer.Write("consolidation-4");                              // [0] JobId
        writer.Write((int)ConsolidationRunType.RefactoringDetection); // [1] Type
        writer.WriteNil();                                            // [2] TemplateId
        writer.WriteNil();                                            // [3] TemplateName
        writer.WriteArrayHeader(0);                                   // [4] ProviderConfigs (empty array)
        // [5] PipelineConfiguration — serialize a default instance
        MessagePackSerializer.Serialize(ref writer, new PipelineConfiguration(), MsgPackOptions);
        writer.WriteNil();                                            // [6] LastSuccessfulRunUtc
        writer.WriteNil();                                            // [7] retired
        writer.WriteNil();                                            // [8] retired (was WorkspacePath)
        writer.WriteNil();                                            // [9] TraceContext

        writer.Flush();
        var bytes = bufferWriter.WrittenMemory;

        // Deserialize as ConsolidationJobMessage — Key(10) is absent, should default to false
        var deserialized = MessagePackSerializer.Deserialize<ConsolidationJobMessage>(bytes, MsgPackOptions);

        deserialized.AutoDispatch.Should().BeFalse();
        deserialized.JobId.Should().Be("consolidation-4");
        deserialized.Type.Should().Be(ConsolidationRunType.RefactoringDetection);
    }

    private static JobAssignmentMessage CreateMinimalJobAssignmentMessage(PipelineRunType runType)
    {
        return new JobAssignmentMessage
        {
            JobId = Guid.NewGuid().ToString(),
            IssueIdentifier = "42",
            IssueDetail = new IssueDetail
            {
                IsAuthorVerified = true,
                Identifier = "42",
                Title = "Test Epic",
                Description = "Test description",
                Labels = Array.Empty<string>()
            },
            ParsedIssue = new ParsedIssue
            {
                RequirementsSection = string.Empty,
                AcceptanceCriteria = Array.Empty<string>()
            },
            IssueComments = Array.Empty<IssueComment>(),
            RepoProviderConfigId = "repo-config-1",
            AgentProviderConfigId = "agent-config-1",
            ProviderConfigs = Array.Empty<ProviderConfig>(),
            PipelineConfiguration = new PipelineConfiguration(),
            InitiatedBy = "test",
            QualityGateConfigs = Array.Empty<QualityGateConfiguration>(),
            RunType = runType
        };
    }

    // ── JobAssignmentMessage Consolidation Fields (Keys 32-34) ────────────

    /// <summary>
    /// Round-trip test for JobAssignmentMessage with consolidation fields populated (Keys 32-34).
    /// Validates that TaskType, ConsolidationRunType, and ConsolidationTemplateId survive
    /// MessagePack serialization.
    /// </summary>
    [Fact]
    public void JobAssignmentMessage_RoundTrip_WithConsolidationFields()
    {
        var original = CreateMinimalJobAssignmentMessage(PipelineRunType.Implementation) with
        {
            TaskType = WorkItemTaskType.Consolidation,
            ConsolidationRunType = ConsolidationRunType.BrainConsolidation,
            ConsolidationTemplateId = "template-abc"
        };

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<JobAssignmentMessage>(bytes, MsgPackOptions);

        deserialized.TaskType.Should().Be(WorkItemTaskType.Consolidation);
        deserialized.ConsolidationRunType.Should().Be(ConsolidationRunType.BrainConsolidation);
        deserialized.ConsolidationTemplateId.Should().Be("template-abc");
    }

    /// <summary>
    /// Round-trip test for JobAssignmentMessage with default consolidation fields (backward compat).
    /// When consolidation fields are absent, TaskType defaults to Implementation and
    /// consolidation-specific fields are null.
    /// </summary>
    [Fact]
    public void JobAssignmentMessage_RoundTrip_WithoutConsolidationFields_DefaultsCorrectly()
    {
        var original = CreateMinimalJobAssignmentMessage(PipelineRunType.Review);

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<JobAssignmentMessage>(bytes, MsgPackOptions);

        deserialized.TaskType.Should().Be(WorkItemTaskType.Implementation,
            "TaskType defaults to Implementation for backward compatibility");
        deserialized.ConsolidationRunType.Should().BeNull();
        deserialized.ConsolidationTemplateId.Should().BeNull();
    }

    /// <summary>
    /// Round-trip for all ConsolidationRunType enum values to catch serialization mismatches.
    /// </summary>
    [Theory]
    [InlineData(ConsolidationRunType.BrainConsolidation)]
    [InlineData(ConsolidationRunType.RefactoringDetection)]
    public void JobAssignmentMessage_RoundTrip_AllConsolidationRunTypes(ConsolidationRunType runType)
    {
        var original = CreateMinimalJobAssignmentMessage(PipelineRunType.Implementation) with
        {
            TaskType = WorkItemTaskType.Consolidation,
            ConsolidationRunType = runType
        };

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<JobAssignmentMessage>(bytes, MsgPackOptions);

        deserialized.ConsolidationRunType.Should().Be(runType);
    }

    /// <summary>
    /// ConsolidationJobResult with a populated ScanOutcome survives a MessagePack round-trip.
    /// Validates that the new Key(14) ScanOutcome field and its nested types serialize correctly.
    /// </summary>
    [Fact]
    public void ConsolidationJobResult_RoundTrip_WithScanOutcome()
    {
        var original = new ConsolidationJobResult
        {
            JobId = "scan-run-1",
            Success = true,
            Summary = "Created 2 refactoring issue(s): #10, #11",
            ScanOutcome = new RefactoringScanOutcome
            {
                Detectors =
                [
                    new RefactoringDetectorOutcome { Name = "Structural debt", Succeeded = true, FindingCount = 3 },
                    new RefactoringDetectorOutcome { Name = "Correctness and hygiene", Succeeded = true, FindingCount = null },
                    new RefactoringDetectorOutcome { Name = "Design consistency", Succeeded = false, FindingCount = null }
                ],
                ProposalCount = 3,
                CreatedIssues =
                [
                    new CreatedIssueInfo { Identifier = "10", Title = "Fix duplication", Url = "https://example.com/10", Category = "duplication" },
                    new CreatedIssueInfo { Identifier = "11", Title = "Remove dead code", Url = "https://example.com/11", Category = "dead-code" }
                ],
                DroppedProposals =
                [
                    new RefactoringProposalNote { Title = "Out-of-scope item", Category = "bug", Reason = "category is outside the scan focus" }
                ],
                UnfiledProposals = [],
                AnalyzedCommitSha = "abc1234",
                MaxIssues = 3,
                HotspotLookbackDays = 90,
                ReviewEnabled = true,
                AutoDispatch = false
            }
        };

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<ConsolidationJobResult>(bytes, MsgPackOptions);

        deserialized.JobId.Should().Be(original.JobId);
        deserialized.Success.Should().Be(original.Success);
        deserialized.ScanOutcome.Should().NotBeNull();

        var outcome = deserialized.ScanOutcome!;
        outcome.ProposalCount.Should().Be(3);
        outcome.Detectors.Should().HaveCount(3);
        outcome.Detectors[0].Name.Should().Be("Structural debt");
        outcome.Detectors[0].Succeeded.Should().BeTrue();
        outcome.Detectors[0].FindingCount.Should().Be(3);
        outcome.Detectors[1].Name.Should().Be("Correctness and hygiene");
        outcome.Detectors[1].FindingCount.Should().BeNull();
        outcome.Detectors[2].Succeeded.Should().BeFalse();
        outcome.CreatedIssues.Should().HaveCount(2);
        outcome.CreatedIssues[0].Category.Should().Be("duplication");
        outcome.CreatedIssues[1].Category.Should().Be("dead-code");
        outcome.DroppedProposals.Should().HaveCount(1);
        outcome.DroppedProposals[0].Title.Should().Be("Out-of-scope item");
        outcome.DroppedProposals[0].Reason.Should().Be("category is outside the scan focus");
        outcome.UnfiledProposals.Should().BeEmpty();
        outcome.AnalyzedCommitSha.Should().Be("abc1234");
        outcome.MaxIssues.Should().Be(3);
        outcome.HotspotLookbackDays.Should().Be(90);
        outcome.ReviewEnabled.Should().BeTrue();
        outcome.AutoDispatch.Should().BeFalse();
    }

    /// <summary>
    /// ConsolidationJobResult without ScanOutcome (null) round-trips with null ScanOutcome
    /// (backward compatibility: existing payloads from agents that predate this field).
    /// </summary>
    [Fact]
    public void ConsolidationJobResult_RoundTrip_WithNullScanOutcome()
    {
        var original = new ConsolidationJobResult
        {
            JobId = "scan-run-null",
            Success = true,
            ScanOutcome = null
        };

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<ConsolidationJobResult>(bytes, MsgPackOptions);

        deserialized.ScanOutcome.Should().BeNull("null ScanOutcome must survive round-trip as null");
    }

    /// <summary>
    /// ConsolidationJobResult with a populated BrainOutcome survives a MessagePack round-trip.
    /// Validates that the new Key(15) BrainOutcome field and all its nested fields serialize correctly.
    /// </summary>
    [Fact]
    public void ConsolidationJobResult_RoundTrip_WithBrainOutcome()
    {
        var original = new ConsolidationJobResult
        {
            JobId = "brain-run-1",
            Success = true,
            Summary = "Files modified: 14, Entries merged: 9, Contradictions resolved: 2, Entries pruned: 17",
            BrainOutcome = new BrainConsolidationOutcome
            {
                FilesModified = 14,
                EntriesMerged = 9,
                ContradictionsResolved = 2,
                EntriesPruned = 17,
                PushedCommitSha = "3f9b2c1d0e",
                PushedCommitUrl = "https://github.com/org/brain/commit/3f9b2c1d0e",
                PushAttempts = 2,
                BaseBranch = "main"
            }
        };

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<ConsolidationJobResult>(bytes, MsgPackOptions);

        deserialized.JobId.Should().Be(original.JobId);
        deserialized.Success.Should().Be(original.Success);
        deserialized.BrainOutcome.Should().NotBeNull();

        var outcome = deserialized.BrainOutcome!;
        outcome.FilesModified.Should().Be(14);
        outcome.EntriesMerged.Should().Be(9);
        outcome.ContradictionsResolved.Should().Be(2);
        outcome.EntriesPruned.Should().Be(17);
        outcome.PushedCommitSha.Should().Be("3f9b2c1d0e");
        outcome.PushedCommitUrl.Should().Be("https://github.com/org/brain/commit/3f9b2c1d0e");
        outcome.PushAttempts.Should().Be(2);
        outcome.BaseBranch.Should().Be("main");
    }

    /// <summary>
    /// ConsolidationJobResult without BrainOutcome (null) round-trips with null BrainOutcome
    /// (backward compatibility: existing payloads from agents that predate Key(15)).
    /// </summary>
    [Fact]
    public void ConsolidationJobResult_RoundTrip_WithNullBrainOutcome()
    {
        var original = new ConsolidationJobResult
        {
            JobId = "brain-run-null",
            Success = true,
            BrainOutcome = null
        };

        var bytes = MessagePackSerializer.Serialize(original, MsgPackOptions);
        var deserialized = MessagePackSerializer.Deserialize<ConsolidationJobResult>(bytes, MsgPackOptions);

        deserialized.BrainOutcome.Should().BeNull("null BrainOutcome must survive round-trip as null");
    }

    /// <summary>Spec 062 DD1: the owner is not part of the wire format, so agents of any release read the same bytes.</summary>
    [Fact]
    public void ProviderConfig_WithAnOwner_IsTheSameMessagePack()
    {
        var global = new ProviderConfig { Id = "c1", Kind = ProviderKind.Issue, ProviderType = ProviderTypes.GitHub, DisplayName = "Issues" };

        MessagePackSerializer.Serialize(global.WithOwner("0a620000-0000-4000-8000-000000000001"), MsgPackOptions)
            .Should().Equal(MessagePackSerializer.Serialize(global, MsgPackOptions));
    }
}
