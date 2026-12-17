using AwesomeAssertions;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>
/// The shared resume rule: a non-empty explicit <c>ResumeSessionId</c> wins, an empty one names no
/// session, <c>UseResume</c> continues the workspace's main conversation, and the first fresh session
/// becomes it. Workspace keys are ordinal, and eviction only drops the main session it names.
/// </summary>
public class WorkspaceSessionRegistryTests
{
    private const string Workspace = "/tmp/pipeline-workspaces/ws-a";

    private static WorkspaceSessionRegistry WithMainSession(string sessionId, string workspacePath = Workspace)
    {
        var registry = new WorkspaceSessionRegistry();
        registry.TryAddMainSession(workspacePath, sessionId);
        return registry;
    }

    [Fact]
    public void Resolve_NonEmptyExplicitSessionId_WinsOverTheMainSession()
    {
        var registry = WithMainSession("main");

        var explicitOther = registry.Resolve("explicit", useResume: true, Workspace);
        var explicitMain = registry.Resolve("main", useResume: false, Workspace);

        explicitOther.ResumeSessionId.Should().Be("explicit");
        explicitOther.OnMainConversation.Should().BeFalse();
        explicitMain.ResumeSessionId.Should().Be("main");
        explicitMain.OnMainConversation.Should().BeTrue("an explicit ID that names the main session is on it");
    }

    [Fact]
    public void Resolve_EmptyResumeSessionId_IsTreatedAsAbsent()
    {
        var registry = WithMainSession("main");

        var resuming = registry.Resolve("", useResume: true, Workspace);
        var isolated = registry.Resolve("", useResume: false, Workspace);

        resuming.ResumeSessionId.Should().Be("main");
        resuming.OnMainConversation.Should().BeTrue();
        isolated.ResumeSessionId.Should().BeNull();
        isolated.OnMainConversation.Should().BeFalse();
    }

    [Fact]
    public void Resolve_EmptyResumeSessionIdWithoutAMainSession_StartsOneIsolated()
    {
        var selection = new WorkspaceSessionRegistry().Resolve("", useResume: false, Workspace);

        selection.ResumeSessionId.Should().BeNull();
        selection.OnMainConversation.Should().BeTrue("the call starts the workspace's first session");
    }

    [Fact]
    public void Resolve_UseResumeWithoutAMainSession_ReportsNoSessionToResume()
    {
        var selection = new WorkspaceSessionRegistry().Resolve(null, useResume: true, Workspace);

        selection.ResumeSessionId.Should().BeNull();
        selection.OnMainConversation.Should().BeTrue();
    }

    [Fact]
    public void Resolve_UseResumeWithAMainSession_ContinuesIt()
    {
        var selection = WithMainSession("main").Resolve(null, useResume: true, Workspace);

        selection.ResumeSessionId.Should().Be("main");
        selection.OnMainConversation.Should().BeTrue();
    }

    [Fact]
    public void TryAddMainSession_SecondFreshSession_DoesNotReplaceTheFirst()
    {
        var registry = new WorkspaceSessionRegistry();

        var first = registry.TryAddMainSession(Workspace, "first");
        var second = registry.TryAddMainSession(Workspace, "second");

        first.Should().BeTrue();
        second.Should().BeFalse("an isolated call must not become the main conversation");
        registry.GetMainSession(Workspace).Should().Be("first");
    }

    [Fact]
    public void TryEvict_SessionThatIsNotTheMainOne_LeavesTheMainSession()
    {
        var registry = WithMainSession("main");

        var evicted = registry.TryEvict(Workspace, "isolated");

        evicted.Should().BeFalse();
        registry.GetMainSession(Workspace).Should().Be("main");
    }

    [Fact]
    public void TryEvict_MainSession_RemovesIt()
    {
        var registry = WithMainSession("main");

        var evicted = registry.TryEvict(Workspace, "main");

        evicted.Should().BeTrue();
        registry.HasMainSession(Workspace).Should().BeFalse();
    }

    [Fact]
    public void GetMainSession_WorkspacePathsDifferingOnlyInCase_AreDifferentKeys()
    {
        var registry = WithMainSession("upper", "/tmp/ws/A");

        registry.GetMainSession("/tmp/ws/a").Should().BeNull("workspace keys are compared ordinally");
        registry.HasMainSession("/tmp/ws/a").Should().BeFalse();
        registry.TryAddMainSession("/tmp/ws/a", "lower").Should().BeTrue();
        registry.GetMainSession("/tmp/ws/A").Should().Be("upper");
        registry.GetMainSession("/tmp/ws/a").Should().Be("lower");
    }

    [Fact]
    public void HasMainSession_IsFalseBeforeTheFirstSession_AndTrueAfter()
    {
        var registry = new WorkspaceSessionRegistry();

        registry.HasMainSession(Workspace).Should().BeFalse();
        registry.TryAddMainSession(Workspace, "main");
        registry.HasMainSession(Workspace).Should().BeTrue();
    }

    [Fact]
    public void ReplaceMainSession_ReplacesTheOldMainConversation()
    {
        var registry = WithMainSession("old");

        registry.ReplaceMainSession(Workspace, "new");

        registry.GetMainSession(Workspace).Should().Be("new");
    }

    [Fact]
    public void GetMainSessionIds_ListsEveryWorkspacesMainConversation()
    {
        var registry = WithMainSession("one", "/tmp/ws/a");
        registry.TryAddMainSession("/tmp/ws/b", "two");

        registry.GetMainSessionIds().Should().BeEquivalentTo(["one", "two"]);
    }

    [Fact]
    public void Clear_RemovesEveryMainConversation()
    {
        var registry = WithMainSession("one", "/tmp/ws/a");
        registry.TryAddMainSession("/tmp/ws/b", "two");

        registry.Clear();

        registry.HasMainSession("/tmp/ws/a").Should().BeFalse();
        registry.HasMainSession("/tmp/ws/b").Should().BeFalse();
        registry.GetMainSessionIds().Should().BeEmpty();
    }
}
