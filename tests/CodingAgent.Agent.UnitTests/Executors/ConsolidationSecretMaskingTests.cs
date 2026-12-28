using System.Collections;
using System.Reflection;
using System.Text.Json;
using AwesomeAssertions;
using CodingAgent.Agent.Executors;
using CodingAgent.Infrastructure;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using KiroCliLib.Core;
using Microsoft.AspNetCore.SignalR.Client;
using Moq;

namespace CodingAgent.Agent.UnitTests.Executors;

/// <summary>
/// The secrets of the project and the repository, which the OpenCode server of a consolidation run gets as environment
/// variables, never leave the pod in the text an agent wrote: output lines, issues of a refactoring scan, the reported
/// result. The files a brain review pushes are covered by <see cref="BrainConsolidationAgentGitStateTests"/>.
/// </summary>
public sealed class ConsolidationSecretMaskingTests : IDisposable
{
    private const string Canary = "project-canary-1";

    private readonly string _tempDir = Path.Combine(Path.GetTempPath(), $"consolidation-masking-{Guid.NewGuid():N}");
    private readonly CaptureSink _sink = new();
    private readonly Mock<IAgentProvider> _agent = new();
    private readonly Mock<IIssueProvider> _issues = new();
    private readonly Mock<IRepositoryProvider> _repository = new();
    private readonly List<string> _issueTexts = [];

    public ConsolidationSecretMaskingTests()
    {
        Directory.CreateDirectory(_tempDir);
        var noIssues = new PagedResult<IssueSummary> { Items = [], Page = 1, PageSize = 50, HasMore = false };
        _issues.Setup(i => i.ListOpenIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(noIssues);
        _issues.Setup(i => i.ListClosedIssuesAsync(It.IsAny<int>(), It.IsAny<int>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<DateTime?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(noIssues);
        _issues.Setup(i => i.CreateIssueAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<CancellationToken>()))
            .Callback((string title, string body, IReadOnlyList<string>? _, CancellationToken _) => _issueTexts.AddRange([title, body]))
            .ReturnsAsync(new CreatedIssueResult { Identifier = "42", Url = "https://example.test/issues/42" });
        _agent.SetupGet(a => a.McpConfigPath).Returns(Path.Combine(_tempDir, "mcp.json"));
    }

    public void Dispose() => Directory.Delete(_tempDir, recursive: true);

    [Fact]
    public async Task RefactoringScan_SecretInAProposal_ReachesNeitherTheIssueNorTheResult()
    {
        _repository.Setup(r => r.CloneAsync(It.IsAny<WorkspacePath>(), It.IsAny<CancellationToken>()))
            .Callback((WorkspacePath path, CancellationToken _) => RefactoringTestWorkspace.WriteProposals(path, $$"""
                [
                  {
                    "title": "Use {{Canary}} once", "affectedFiles": ["src/Service.cs"],
                    "description": "The call sends {{Canary}}.", "rationale": "Because {{Canary}}.",
                    "evidence": "curl -H {{Canary}}", "scopeQuery": "git grep {{Canary}}",
                    "acceptanceCriteria": ["{{Canary}} is gone"], "prerequisites": ["Rotate {{Canary}}"]
                  },
                  {
                    "title": "Dropped {{Canary}}", "affectedFiles": [], "description": "d", "rationale": "r"
                  }
                ]
                """))
            .Returns(Task.CompletedTask);
        AgentAnswers(new AgentResult { ExitCode = 0, OutputLines = [] }, "token: " + Canary);

        var result = await RunScanAsync();

        result.Success.Should().BeTrue(result.ErrorMessage);
        _issueTexts.Should().HaveCount(2, "one of the two proposals is valid");
        _issueTexts.Should().AllSatisfy(text => text.Should().Contain("***").And.NotContain(Canary));
        result.ScanOutcome!.DroppedProposals.Should().ContainSingle();
        JsonSerializer.Serialize(result).Should().NotContain(Canary);
        _sink.Events.Should().Contain(e => e.RenderMessage(null).Contains("token: ***"));
        _sink.Events.Should().NotContain(e => e.RenderMessage(null).Contains(Canary));
    }

    [Fact]
    public async Task SecretInAnError_IsMaskedInTheReportedResult()
    {
        _agent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .ThrowsAsync(new InvalidOperationException($"refused {Canary}"));

        var result = await RunScanAsync();

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().NotContain(Canary);
    }

    [Fact]
    public void Mask_CoversEveryTextOfAProposal()
    {
        var masked = ConsolidationSecretMasking.Mask(Filled<RefactoringProposal>(), Secrets);

        JsonSerializer.Serialize(masked).Should().Contain("***").And.NotContain(Canary);
    }

    // A text field that is added later is filled here, so it fails this test until it is masked or listed.
    [Fact]
    public void Mask_CoversEveryTextOfAResult_ExceptIdsAndLinks()
    {
        string[] idsAndLinks =
        [
            "ConsolidationJobResult.JobId", "ConsolidationJobResult.BrainReviewRefusalReason", "CreatedIssueInfo.Identifier", "CreatedIssueInfo.Url",
            "RefactoringScanOutcome.AnalyzedCommitSha", "BrainConsolidationOutcome.PushedCommitSha", "BrainConsolidationOutcome.PushedCommitUrl",
            "BrainConsolidationOutcome.BaseBranch", "AgentProviderFailure.Category", "AgentProviderFailure.Model"
        ];

        var masked = ConsolidationSecretMasking.Mask(Filled<ConsolidationJobResult>(), Secrets);

        TextsWithCanary(masked).Distinct().Should().BeSubsetOf(idsAndLinks);
        masked.Summary.Should().Be("a *** b");
    }

    private static readonly Dictionary<string, string> Secrets = new() { ["API_TOKEN"] = Canary };

    private void AgentAnswers(AgentResult answer, string line) =>
        _agent.Setup(a => a.ExecuteAsync(It.IsAny<AgentRequest>(), It.IsAny<CancellationToken>(), It.IsAny<Action<string>?>()))
            .Returns((AgentRequest _, CancellationToken _, Action<string>? onLine) =>
            {
                onLine!(line);
                return Task.FromResult(answer);
            });

    private async Task<ConsolidationJobResult> RunScanAsync()
    {
        var factory = new Mock<IProviderFactory>();
        factory.Setup(f => f.CreateAgentProvider(It.IsAny<ProviderConfig>())).Returns(_agent.Object);
        factory.Setup(f => f.CreateRepositoryProvider(It.IsAny<ProviderConfig>())).Returns(_repository.Object);
        factory.Setup(f => f.CreateIssueProvider(It.IsAny<ProviderConfig>())).Returns(_issues.Object);
        var logger = new Serilog.LoggerConfiguration().MinimumLevel.Debug().WriteTo.Sink(_sink).CreateLogger();
        var executor = new LocalConsolidationExecutor(
            Mock.Of<IKiroCliOrchestrator>(), Mock.Of<IHttpClientFactory>(), logger, providerFactoryOverride: factory.Object);
        await using var connection = new HubConnectionBuilder().WithUrl("http://localhost/hub").Build();

        return await executor.ExecuteAsync(new ConsolidationJobMessage
        {
            JobId = Guid.NewGuid().ToString(),
            Type = ConsolidationRunType.RefactoringDetection,
            ProviderConfigs =
            [
                Config(ProviderKind.Repository, ProviderTypes.GitHub), Config(ProviderKind.Agent, ProviderTypes.KiroCli),
                Config(ProviderKind.Issue, ProviderTypes.GitHub)
            ],
            PipelineConfiguration = new PipelineConfiguration
            {
                WorkspaceBaseDirectory = _tempDir, TransientRetryDelay = TimeSpan.Zero, RefactoringReviewEnabled = false
            },
            AgentSecrets = Secrets
        }, () => connection, CancellationToken.None);
    }

    private static ProviderConfig Config(ProviderKind kind, string providerType) => new()
    {
        Id = $"{kind}-1",
        Kind = kind,
        ProviderType = providerType,
        DisplayName = $"Test {kind}",
        RepositoryRole = RepositoryRole.Work,
        Settings = new Dictionary<string, string>()
    };

    // ── An object whose every string, also in nested objects and lists, contains the canary ──

    private static T Filled<T>() => (T)Fill(typeof(T))!;

    private static object? Fill(Type type)
    {
        type = Nullable.GetUnderlyingType(type) ?? type;
        if (type == typeof(string)) return $"a {Canary} b";
        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
        {
            var item = type.GetGenericArguments()[0];
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(item))!;
            list.Add(Fill(item));
            return list;
        }
        if (type.IsValueType) return Activator.CreateInstance(type);
        if (type.IsInterface) return null;

        var instance = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(type);
        foreach (var property in WritableProperties(type))
            property.SetValue(instance, Fill(property.PropertyType));
        return instance;
    }

    private static IEnumerable<string> TextsWithCanary(object? value, string name = "")
    {
        if (value is string text)
            return text.Contains(Canary) ? [name] : [];
        if (value is IEnumerable items)
            return items.Cast<object?>().SelectMany(item => TextsWithCanary(item, name));
        if (value is null || value.GetType().IsValueType)
            return [];
        return WritableProperties(value.GetType()).SelectMany(p => TextsWithCanary(p.GetValue(value), $"{value.GetType().Name}.{p.Name}"));
    }

    private static IEnumerable<PropertyInfo> WritableProperties(Type type) =>
        type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.SetMethod is not null && p.GetIndexParameters().Length == 0);
}
