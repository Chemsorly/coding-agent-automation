using System.Buffers;
using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;
using Microsoft.AspNetCore.SignalR.Protocol;
using Microsoft.Extensions.DependencyInjection;

namespace CodingAgent.Agent.UnitTests;

/// <summary>
/// Runs a hub invocation through Microsoft's <c>MessagePackHubProtocol</c> configured by
/// <see cref="AgentHubProtocolExtensions.AddAgentHubProtocol"/>. Microsoft's protocol is compiled against the
/// MessagePack v2/v3 API; a MessagePack version that removed that API (v4, PR #4453) compiles but fails here with
/// <see cref="MissingMethodException"/> or <see cref="TypeLoadException"/>.
/// </summary>
public class AgentHubProtocolCompatibilityTests
{
    private const string MethodName = "ReportProgress";

    [Fact]
    public void WhenStronglyTypedIdsAreSent_ShouldBindToStringParametersOnTheOtherEnd()
    {
        var protocol = CreateAgentHubProtocol();
        var sent = new InvocationMessage(MethodName, new object[] { new JobId("job-42"), new AgentId("agent-7") });

        var buffer = new ArrayBufferWriter<byte>();
        protocol.WriteMessage(sent, buffer);
        var input = new ReadOnlySequence<byte>(buffer.WrittenMemory);
        var parsed = protocol.TryParseMessage(ref input, new StringParametersBinder(), out var message);

        parsed.Should().BeTrue();
        var received = message.Should().BeOfType<InvocationMessage>().Subject;
        received.Target.Should().Be(MethodName);
        received.Arguments.Should().Equal("job-42", "agent-7");
    }

    private static IHubProtocol CreateAgentHubProtocol()
    {
        var builder = new HubConnectionBuilder();
        builder.AddAgentHubProtocol();
        using var provider = builder.Services.BuildServiceProvider();
        return provider.GetServices<IHubProtocol>().Single(p => p.Name == "messagepack");
    }

    /// <summary>Binds like a hub method declared with two <c>string</c> parameters.</summary>
    private sealed class StringParametersBinder : IInvocationBinder
    {
        public IReadOnlyList<Type> GetParameterTypes(string methodName) => [typeof(string), typeof(string)];

        public Type GetReturnType(string invocationId) => typeof(object);

        public Type GetStreamItemType(string streamId) => typeof(object);
    }
}
