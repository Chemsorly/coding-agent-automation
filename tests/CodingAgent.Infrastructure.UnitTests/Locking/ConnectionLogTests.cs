using AwesomeAssertions;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Pipeline.Models;
using Serilog;
using Serilog.Core;
using Serilog.Events;

namespace CodingAgent.Infrastructure.UnitTests.Locking;

/// <summary>The log lines about connections, word for word: dashboards and searches find them by their property names.</summary>
public sealed class ConnectionLogTests : ILogEventSink
{
    private readonly List<LogEvent> _events = [];
    private readonly ConnectionLog _sut;

    public ConnectionLogTests() => _sut = new ConnectionLog(new LoggerConfiguration().WriteTo.Sink(this).CreateLogger());

    void ILogEventSink.Emit(LogEvent logEvent) => _events.Add(logEvent);

    private static readonly ProviderConfig Brain = new()
    {
        Id = "c1", Kind = ProviderKind.Repository, ProviderType = ProviderTypes.GitLab, DisplayName = "Secret name",
        Settings = new Dictionary<string, string> { ["accessToken"] = "glpat-canary", ["apiUrl"] = "https://gitlab.internal.example" }
    };

    private string Line() => _events.Should().ContainSingle().Subject.RenderMessage();

    [Fact]
    public void AChange_NamesTheConnectionByIdOnly()
    {
        _sut.Change(Brain, ConnectionLog.OwnerChanged, "ada\nlovelace", "p1");

        _events.Single().Level.Should().Be(LogEventLevel.Information);
        _events.Single().MessageTemplate.Text.Should().Be(
            "Connection {ConnectionId} ({ConnectionKind}, {ProviderType}) {ConnectionAction} by {User}, project {ProjectId}");
        Line().Should().Be("Connection \"c1\" (Repository, \"GitLab\") \"owner changed\" by \"ada\\nlovelace\", project \"p1\"");
        _events.Single().Properties.Values.Select(v => v.ToString())
            .Should().NotContain(v => v.Contains("canary") || v.Contains("example") || v.Contains("Secret name"));
    }

    [Fact]
    public void AChangeOfAGlobalConnection_SaysGlobal()
    {
        _sut.Change(Brain, ConnectionLog.Added, "ada", null);

        Line().Should().EndWith("\"added\" by \"ada\", project \"global\"");
    }

    [Fact]
    public void ARefusedRequest_IsAWarning()
    {
        _sut.RequestRefused(ConnectionLog.ServerNotAllowed, "ada", "p1");

        _events.Single().Level.Should().Be(LogEventLevel.Warning);
        _events.Single().MessageTemplate.Text.Should().Be("Connection request refused: {RefusalReason} by {User}, project {ProjectId}");
        Line().Should().Be("Connection request refused: \"server not allowed\" by \"ada\", project \"p1\"");
    }

    [Fact]
    public void ARefusedWorkItem_IsAWarning()
    {
        _sut.WorkItemRefused(ConnectionLog.RepositoryInAnotherProject, "42", "p1");

        _events.Single().Level.Should().Be(LogEventLevel.Warning);
        _events.Single().MessageTemplate.Text.Should().Be("Work item refused: {RefusalReason} for {IssueIdentifier}, project {ProjectId}");
        Line().Should().Be("Work item refused: \"repository in another project\" for \"42\", project \"p1\"");
    }
}
