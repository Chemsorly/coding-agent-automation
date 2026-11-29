using AwesomeAssertions;
using CodingAgent.Agent.ClaudeCode;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;

namespace CodingAgent.Agent.UnitTests.ClaudeCode;

/// <summary>
/// Spec 058 D2, req 2.6, Q2, DD7: <see cref="ClaudeModelLister"/> starts the CLI in stream-json mode, sends one
/// <c>initialize</c> request with the pod's credential (subscription token first, no fallback) and reads the answer.
/// </summary>
public sealed class ClaudeModelListerTests
{
    private const string CliPath = "/home/ubuntu/.local/bin/claude";

    private static Func<string, string?> Env(params (string Name, string Value)[] variables)
    {
        var map = variables.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);
        return name => map.GetValueOrDefault(name);
    }

    private static ClaudeModelLister Lister(FakeClaudeProcessLauncher launcher, Func<string, string?>? env = null) =>
        new(CliPath, env ?? Env((AgentDefaults.EnvClaudeOAuthToken, "sk-ant-oat01-test")), launcher);

    private static FakeClaudeRun Answering(string answer) =>
        new(["""{"type":"system","subtype":"hook_started"}""", answer], KeepRunningAfterOutput: true);

    [Fact]
    public async Task ListModelsAsync_StartsTheStreamJsonHandshake_AndSendsOneInitializeLine_Req2_6()
    {
        var launcher = new FakeClaudeProcessLauncher().Enqueue(Answering(ClaudeInitializeModelsTests.TokenAnswer));

        var models = await Lister(launcher).ListModelsAsync(CancellationToken.None);

        models.Should().Contain(m => m.ModelId == "sonnet");
        var start = launcher.Started.Single();
        start.FileName.Should().Be(CliPath);
        start.ArgumentList.Should().Equal("-p", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose");
        launcher.Stdin.Should().Equal(
            """{"type":"control_request","request_id":"models-1","request":{"subtype":"initialize"}}""" + "\n");
        start.Environment["DISABLE_AUTOUPDATER"].Should().Be("1");
    }

    [Fact]
    public async Task ListModelsAsync_RunsInAFreshTempDirectory_AndRemovesIt_DD7()
    {
        var launcher = new FakeClaudeProcessLauncher().Enqueue(Answering(ClaudeInitializeModelsTests.TokenAnswer));

        await Lister(launcher).ListModelsAsync(CancellationToken.None);

        var directory = launcher.Started.Single().WorkingDirectory;
        directory.Should().StartWith(Path.GetTempPath());
        Directory.Exists(directory).Should().BeFalse("the working directory is removed afterwards");
    }

    // Q2: a present subscription token is used, never the API key.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ListModelsAsync_WithAToken_PassesOnlyTheToken_Q2(bool alsoApiKey)
    {
        var variables = new List<(string, string)> { (AgentDefaults.EnvClaudeOAuthToken, "sk-ant-oat01-test") };
        if (alsoApiKey)
            variables.Add((AgentDefaults.EnvClaudeApiKey, "sk-ant-api03-test"));
        var launcher = new FakeClaudeProcessLauncher().Enqueue(Answering(ClaudeInitializeModelsTests.TokenAnswer));

        await Lister(launcher, Env([.. variables])).ListModelsAsync(CancellationToken.None);

        var env = launcher.Started.Single().Environment;
        env["CLAUDE_CODE_OAUTH_TOKEN"].Should().Be("sk-ant-oat01-test");
        env.ContainsKey("ANTHROPIC_API_KEY").Should().BeFalse();
    }

    [Fact]
    public async Task ListModelsAsync_WithOnlyAnApiKey_PassesTheApiKey_Req2_6()
    {
        var launcher = new FakeClaudeProcessLauncher().Enqueue(Answering(ClaudeInitializeModelsTests.TokenAnswer));

        await Lister(launcher, Env((AgentDefaults.EnvClaudeApiKey, "sk-ant-api03-test"))).ListModelsAsync(CancellationToken.None);

        var env = launcher.Started.Single().Environment;
        env["ANTHROPIC_API_KEY"].Should().Be("sk-ant-api03-test");
        env.ContainsKey("CLAUDE_CODE_OAUTH_TOKEN").Should().BeFalse();
    }

    [Fact]
    public async Task ListModelsAsync_WithoutACredential_StillRuns_AndTheAnswerGivesTheDV1Error()
    {
        var launcher = new FakeClaudeProcessLauncher().Enqueue(Answering(ClaudeInitializeModelsTests.NoTokenAnswer));

        var act = () => Lister(launcher, Env()).ListModelsAsync(CancellationToken.None);

        await act.Should().ThrowAsync<AgentModelListException>().WithMessage("No Claude credential in the pod*");
        launcher.Started.Should().ContainSingle();
    }

    [Fact]
    public async Task ListModelsAsync_ExitWithoutAnAnswer_ThrowsTheLastStderrLine_DD7()
    {
        var launcher = new FakeClaudeProcessLauncher().Enqueue(new FakeClaudeRun(
            ["""{"type":"system","subtype":"hook_started"}"""], ExitCode: 1, Stderr: ["first", "Error: unknown option '--input-format'"]));

        var act = () => Lister(launcher).ListModelsAsync(CancellationToken.None);

        await act.Should().ThrowAsync<AgentModelListException>().WithMessage("Error: unknown option '--input-format'");
    }

    [Fact]
    public async Task ListModelsAsync_200OtherLines_ThrowsDidNotAnswer_DD7()
    {
        var lines = Enumerable.Range(0, 250).Select(i => $$"""{"type":"system","n":{{i}}}""").ToArray();
        var launcher = new FakeClaudeProcessLauncher().Enqueue(new FakeClaudeRun(lines, KeepRunningAfterOutput: true));

        var act = () => Lister(launcher).ListModelsAsync(CancellationToken.None);

        await act.Should().ThrowAsync<AgentModelListException>().WithMessage("Claude Code did not answer the model request");
    }

    [Fact]
    public async Task ListModelsAsync_TerminatesTheCliAfterTheAnswer_DD7()
    {
        var launcher = new FakeClaudeProcessLauncher().Enqueue(Answering(ClaudeInitializeModelsTests.TokenAnswer));

        await Lister(launcher).ListModelsAsync(CancellationToken.None);

        launcher.Processes.Single().Terminated.Should().BeTrue();
        launcher.Processes.Single().Disposed.Should().BeTrue();
    }
}
