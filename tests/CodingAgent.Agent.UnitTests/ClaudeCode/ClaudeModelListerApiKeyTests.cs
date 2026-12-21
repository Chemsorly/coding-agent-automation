using System.Net;
using System.Net.Http;
using System.Text;
using AwesomeAssertions;
using CodingAgent.Agent.ClaudeCode;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;

namespace CodingAgent.Agent.UnitTests.ClaudeCode;

/// <summary>
/// Spec 061 req 6.2, S7, req 8.3: <see cref="ClaudeModelLister"/> fetches an API key's list from Anthropic's models
/// endpoint and uses only the named credential for a subscription list.
/// </summary>
public sealed class ClaudeModelListerApiKeyTests
{
    private const string CliPath = "/home/ubuntu/.local/bin/claude";

    private static Func<string, string?> Env(params (string Name, string Value)[] variables)
    {
        var map = variables.ToDictionary(v => v.Name, v => v.Value, StringComparer.Ordinal);
        return name => map.GetValueOrDefault(name);
    }

    private static ClaudeModelLister Lister(
        FakeClaudeProcessLauncher launcher, StubHandler handler, Func<string, string?>? env = null) =>
        new(CliPath, env ?? Env((AgentDefaults.EnvClaudeApiKey, "test-key")), launcher, handler);

    private static FakeClaudeRun Answering(string answer) =>
        new(["""{"type":"system","subtype":"hook_started"}""", answer], KeepRunningAfterOutput: true);

    [Fact]
    public async Task ApiKey_ListsEveryPage_WithNamesLabelsAndEfforts_Spec061Req6_2()
    {
        using var cts = new CancellationTokenSource();
        const string page1 = """
            {"data":[
              {"id":"claude-opus-5-5","display_name":"Claude Opus 5.5","capabilities":{"effort":{"supported":true,"low":{"supported":true},"medium":{"supported":true},"high":{"supported":true},"xhigh":{"supported":true},"max":{"supported":true}}}},
              {"id":"claude-sonnet-5-5","display_name":"Claude Sonnet 5.5","capabilities":null}
            ],"has_more":true,"first_id":"claude-opus-5-5","last_id":"m2"}
            """;
        const string page2 = """
            {"data":[
              {"id":"claude-haiku-5-5","capabilities":null}
            ],"has_more":false,"last_id":"claude-haiku-5-5"}
            """;
        var handler = new StubHandler()
            .Answer(HttpStatusCode.OK, page1)
            .Answer(HttpStatusCode.OK, page2);
        var launcher = new FakeClaudeProcessLauncher();

        var models = await Lister(launcher, handler).ListModelsAsync("apiKey", cts.Token);

        models.Select(m => m.ModelId).Should().Equal("claude-opus-5-5", "claude-sonnet-5-5", "claude-haiku-5-5");
        models.Select(m => m.Description).Should().Equal("Claude Opus 5.5", "Claude Sonnet 5.5", "");
        models[0].Efforts.Should().Equal("low", "medium", "high", "xhigh", "max");
        models[1].Efforts.Should().BeNull();
        models[2].Efforts.Should().BeNull();
        handler.Requests.Should().HaveCount(2);
        handler.ReadTokens.Should().HaveCount(2).And.AllSatisfy(t => t.CanBeCanceled.Should().BeTrue());
        handler.Requests[0].Uri!.AbsoluteUri.Should().Contain("limit=1000").And.Contain("lifecycle");
        handler.Requests[1].Uri!.AbsoluteUri.Should().Contain("after_id=m2").And.Contain("limit=1000").And.Contain("lifecycle");
        handler.Requests.Should().AllSatisfy(r =>
        {
            r.ApiKey.Should().Be("test-key");
            r.AnthropicVersion.Should().Be("2026-10-21");
        });
        launcher.Started.Should().BeEmpty();
    }

    [Fact]
    public async Task ApiKey_ReadsOnlyTheFiveLevels_Spec061S7()
    {
        const string body = """
            {"data":[{"id":"m","capabilities":{"effort":{"supported":true,"low":{"supported":true},"turbo":{"supported":true},"max":{"supported":false},"xhigh":null}}}],"has_more":false}
            """;
        var handler = new StubHandler().Answer(HttpStatusCode.OK, body);

        var models = await Lister(new FakeClaudeProcessLauncher(), handler).ListModelsAsync("apiKey", CancellationToken.None);

        models.Single().Efforts.Should().Equal("low");
    }

    [Fact]
    public async Task ApiKey_EffortNotSupported_HasNoEfforts_Spec061S7()
    {
        const string body = """
            {"data":[{"id":"m","capabilities":{"effort":{"supported":false,"low":{"supported":true}}}}],"has_more":false}
            """;
        var handler = new StubHandler().Answer(HttpStatusCode.OK, body);

        var models = await Lister(new FakeClaudeProcessLauncher(), handler).ListModelsAsync("apiKey", CancellationToken.None);

        models.Single().Efforts.Should().BeNull();
    }

    [Fact]
    public async Task ApiKey_WithoutAKey_FailsBeforeAnyRequest_Spec061Req6_2()
    {
        var handler = new StubHandler();
        var launcher = new FakeClaudeProcessLauncher();

        var act = () => Lister(launcher, handler, Env()).ListModelsAsync("apiKey", CancellationToken.None);

        await act.Should().ThrowAsync<AgentModelListException>().WithMessage(ClaudeModelLister.NoApiKeyText);
        handler.Requests.Should().BeEmpty();
        launcher.Started.Should().BeEmpty();
    }

    [Fact]
    public async Task ApiKey_Http401_FailsWithTheStatusOnly_Spec061Req8_3()
    {
        var handler = new StubHandler().Answer(HttpStatusCode.Unauthorized, """{"error":"test-key body-marker"}""");

        var act = () => Lister(new FakeClaudeProcessLauncher(), handler).ListModelsAsync("apiKey", CancellationToken.None);

        var exception = (await act.Should().ThrowAsync<AgentModelListException>()).Which;
        exception.Message.Should().Contain("401").And.NotContain("test-key").And.NotContain("body-marker");
    }

    [Fact]
    public async Task ApiKey_UnreadableAnswer_Fails_Spec061Req6_2()
    {
        var handler = new StubHandler().Answer(HttpStatusCode.OK, "<html>");

        var act = () => Lister(new FakeClaudeProcessLauncher(), handler).ListModelsAsync("apiKey", CancellationToken.None);

        await act.Should().ThrowAsync<AgentModelListException>()
            .WithMessage("The Anthropic models endpoint sent an unreadable answer");
    }

    [Fact]
    public async Task ApiKey_Timeout_FailsWithAReadableMessage_Spec061Req6_2()
    {
        var handler = new StubHandler().Throw(new TaskCanceledException());

        var act = () => Lister(new FakeClaudeProcessLauncher(), handler).ListModelsAsync("apiKey", CancellationToken.None);

        await act.Should().ThrowAsync<AgentModelListException>()
            .WithMessage("Could not reach the Anthropic models endpoint: timeout");
    }

    [Fact]
    public async Task ApiKey_HasMoreWithoutLastId_StopsAfterThatPage_Spec061Req6_2()
    {
        var handler = new StubHandler().Answer(HttpStatusCode.OK, """{"data":[{"id":"only"}],"has_more":true}""");

        var models = await Lister(new FakeClaudeProcessLauncher(), handler).ListModelsAsync("apiKey", CancellationToken.None);

        models.Select(m => m.ModelId).Should().Equal("only");
        handler.Requests.Should().ContainSingle();
    }

    [Fact]
    public async Task Subscription_UsesOnlyTheToken_AndNoHttp_Spec061S7()
    {
        var launcher = new FakeClaudeProcessLauncher().Enqueue(Answering(ClaudeInitializeModelsTests.TokenAnswer));
        var handler = new StubHandler();
        var env = Env(
            (AgentDefaults.EnvClaudeOAuthToken, "sk-ant-oat01-test"),
            (AgentDefaults.EnvClaudeApiKey, "sk-ant-api03-test"));

        await Lister(launcher, handler, env).ListModelsAsync("subscription", CancellationToken.None);

        var started = launcher.Started.Single().Environment;
        started["CLAUDE_CODE_OAUTH_TOKEN"].Should().Be("sk-ant-oat01-test");
        started.ContainsKey("ANTHROPIC_API_KEY").Should().BeFalse();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task Subscription_WithoutAToken_DoesNotFallBackToTheApiKey_Spec061S7()
    {
        var launcher = new FakeClaudeProcessLauncher().Enqueue(Answering(ClaudeInitializeModelsTests.NoTokenAnswer));
        var handler = new StubHandler();
        var env = Env((AgentDefaults.EnvClaudeApiKey, "sk-ant-api03-test"));

        var act = () => Lister(launcher, handler, env).ListModelsAsync("subscription", CancellationToken.None);

        await act.Should().ThrowAsync<AgentModelListException>().WithMessage("No Claude credential in the pod*");
        launcher.Started.Single().Environment.ContainsKey("ANTHROPIC_API_KEY").Should().BeFalse();
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task NullAuthMode_KeepsTodaysChoice_Spec061S7()
    {
        var launcher = new FakeClaudeProcessLauncher().Enqueue(Answering(ClaudeInitializeModelsTests.TokenAnswer));
        var handler = new StubHandler();
        var env = Env((AgentDefaults.EnvClaudeApiKey, "sk-ant-api03-test"));

        await Lister(launcher, handler, env).ListModelsAsync(null, CancellationToken.None);

        launcher.Started.Single().Environment["ANTHROPIC_API_KEY"].Should().Be("sk-ant-api03-test");
        handler.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ApiKey_HttpRequestError_FailsWithTheTypeOnly()
    {
        var handler = new StubHandler().Throw(new HttpRequestException("test-key boom"));

        var act = () => Lister(new FakeClaudeProcessLauncher(), handler).ListModelsAsync("apiKey", CancellationToken.None);

        var exception = (await act.Should().ThrowAsync<AgentModelListException>()).Which;
        exception.Message.Should().Be("Could not reach the Anthropic models endpoint: HttpRequestException");
    }

    [Fact]
    public async Task ApiKey_Cancelled_Propagates()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        var handler = new StubHandler().CancelWhenCancelled();

        var act = () => Lister(new FakeClaudeProcessLauncher(), handler).ListModelsAsync("apiKey", cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        handler.SendTokens.Should().ContainSingle().Which.IsCancellationRequested.Should().BeTrue();
    }

    [Fact]
    public async Task ApiKey_MaxPages_StopsSilentlyAndReturnsWhatWasRead()
    {
        var handler = new StubHandler();
        for (var i = 0; i < 20; i++)
            handler.Answer(HttpStatusCode.OK, $$"""{"data":[{"id":"m{{i}}"}],"has_more":true,"last_id":"l{{i}}"}""");

        var models = await Lister(new FakeClaudeProcessLauncher(), handler).ListModelsAsync("apiKey", CancellationToken.None);

        models.Should().HaveCount(20);
        handler.Requests.Should().HaveCount(20);
    }

    [Fact]
    public async Task ApiKey_AnswerWithoutDataArray_FailsAsUnreadable()
    {
        var handler = new StubHandler().Answer(HttpStatusCode.OK, "{}");

        var act = () => Lister(new FakeClaudeProcessLauncher(), handler).ListModelsAsync("apiKey", CancellationToken.None);

        await act.Should().ThrowAsync<AgentModelListException>()
            .WithMessage("The Anthropic models endpoint sent an unreadable answer");
    }

    [Fact]
    public async Task BlankAuthMode_KeepsTodaysChoice()
    {
        var launcher = new FakeClaudeProcessLauncher().Enqueue(Answering(ClaudeInitializeModelsTests.TokenAnswer));
        var env = Env((AgentDefaults.EnvClaudeApiKey, "sk-ant-api03-test"));

        await Lister(launcher, new StubHandler(), env).ListModelsAsync("  ", CancellationToken.None);

        launcher.Started.Single().Environment["ANTHROPIC_API_KEY"].Should().Be("sk-ant-api03-test");
    }

    [Fact]
    public async Task UnknownAuthMode_DoesNotFallBackToTheApiKey()
    {
        var launcher = new FakeClaudeProcessLauncher().Enqueue(Answering(ClaudeInitializeModelsTests.NoTokenAnswer));
        var env = Env((AgentDefaults.EnvClaudeApiKey, "sk-ant-api03-test"));

        var act = () => Lister(launcher, new StubHandler(), env).ListModelsAsync("auto", CancellationToken.None);

        await act.Should().ThrowAsync<AgentModelListException>().WithMessage("No Claude credential in the pod*");
        launcher.Started.Single().Environment.ContainsKey("ANTHROPIC_API_KEY").Should().BeFalse();
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly Queue<Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>>> _answers = new();

        public List<(Uri? Uri, string? ApiKey, string? AnthropicVersion)> Requests { get; } = [];

        public List<CancellationToken> SendTokens { get; } = [];

        public List<CancellationToken> ReadTokens { get; } = [];

        public StubHandler Answer(HttpStatusCode status, string body) =>
            Enqueue((_, _) => Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new RecordingContent(body, ReadTokens),
            }));

        public StubHandler Throw(Exception exception) =>
            Enqueue((_, _) => Task.FromException<HttpResponseMessage>(exception));

        public StubHandler CancelWhenCancelled() =>
            Enqueue((_, ct) => ct.IsCancellationRequested
                ? Task.FromCanceled<HttpResponseMessage>(ct)
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new RecordingContent("""{"data":[],"has_more":false}""", ReadTokens),
                }));

        private StubHandler Enqueue(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> answer)
        {
            _answers.Enqueue(answer);
            return this;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            SendTokens.Add(cancellationToken);
            Requests.Add((request.RequestUri, Header(request, "x-api-key"), Header(request, "anthropic-version")));
            return _answers.Count > 0
                ? _answers.Dequeue()(request, cancellationToken)
                : throw new InvalidOperationException("No stub HTTP answer was queued");
        }

        private static string? Header(HttpRequestMessage request, string name) =>
            request.Headers.TryGetValues(name, out var values) ? values.Single() : null;
    }

    private sealed class RecordingContent : StringContent
    {
        private readonly List<CancellationToken> _readTokens;

        public RecordingContent(string body, List<CancellationToken> readTokens)
            : base(body, Encoding.UTF8, "application/json")
        {
            _readTokens = readTokens;
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            _readTokens.Add(cancellationToken);
            return base.SerializeToStreamAsync(stream, context, cancellationToken);
        }
    }
}
