using System.Text.Json;
using CodingAgent.Agent.OpenCode;

namespace CodingAgent.Agent.UnitTests.OpenCode;

/// <summary>
/// The v2 prompt and model bodies: null fields are left out (<c>WhenWritingNull</c>), IDs use OpenCode's spelling.
/// </summary>
[Trait("Feature", "issue-image-extraction")]
public class MessagePartSerializationTests
{
    [Fact]
    public void TextOnlyPrompt_OmitsFiles()
    {
        var json = JsonSerializer.Serialize(new PromptRequest { Text = "hello" }, OpenCodeJson.JsonOptions);

        Assert.Equal("""{"text":"hello"}""", json);
    }

    [Fact]
    public void PromptWithAFile_WritesItsUriAndName()
    {
        var json = JsonSerializer.Serialize(new PromptRequest
        {
            Text = "look",
            Files = [new PromptFile { Uri = "data:image/png;base64,AAAA", Name = "shot.png" }]
        }, OpenCodeJson.JsonOptions);

        Assert.Equal("""{"text":"look","files":[{"uri":"data:image/png;base64,AAAA","name":"shot.png"}]}""", json);
    }

    [Fact]
    public void ModelRef_UsesProviderIDAndId_AndLeavesAnUnsetVariantOut()
    {
        Assert.Equal("""{"providerID":"p","id":"m"}""",
            JsonSerializer.Serialize(new OpenCodeModelRef { ProviderId = "p", Id = "m" }, OpenCodeJson.JsonOptions));
        Assert.Equal("""{"providerID":"p","id":"m","variant":"high"}""",
            JsonSerializer.Serialize(OpenCodeModelRef.Parse("p/m", "high"), OpenCodeJson.JsonOptions));
    }

    [Fact]
    public void Event_DeserializesTheV2Envelope()
    {
        var evt = JsonSerializer.Deserialize<OpenCodeEvent>(
            """{"id":"evt_1","type":"session.tool.input.started","data":{"sessionID":"ses_1","assistantMessageID":"msg_1","id":"call_1","name":"shell"}}""",
            OpenCodeJson.JsonOptions)!;

        Assert.Equal("session.tool.input.started", evt.Type);
        Assert.Equal("ses_1", evt.Data.SessionId);
        Assert.Equal("msg_1", evt.Data.AssistantMessageId);
        Assert.Equal("call_1", evt.Data.Id);
        Assert.Equal("shell", evt.Data.Name);
    }
}
