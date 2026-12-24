using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.UnitTests.TestUtilities;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>The one check for secret keys that the secret rows of every page share (issue #4991).</summary>
public class SecretRowsEditorTests
{
    private const string Duplicate = "Duplicate key.";
    private const string Invalid = SecretRowQueries.InvalidKeyMessage;

    [Theory]
    [InlineData(new[] { "A", "C", "A" }, new[] { Duplicate, null, Duplicate })]
    [InlineData(new[] { "A", "A", "A" }, new[] { Duplicate, Duplicate, Duplicate })]
    [InlineData(new[] { "API_KEY", "api_key" }, new string?[] { null, null })]
    [InlineData(new[] { "_ok9", "9digit", "has space", "has-dash" }, new[] { null, Invalid, Invalid, Invalid })]
    [InlineData(new[] { "1BAD", "1BAD" }, new[] { Invalid, Invalid })]
    [InlineData(new[] { "TOKEN\n" }, new[] { Invalid })]
    [InlineData(new[] { "", "" }, new string?[] { null, null })]
    [InlineData(new[] { "  " }, new[] { Invalid })]
    public void CheckKeys_ReportsTheErrorOfEachKey(string[] keys, string?[] expected)
    {
        Assert.Equal(expected.AsEnumerable(), SecretRowsEditor.CheckKeys(keys));
    }

    [Fact]
    public void MarkKeyErrors_PutsTheErrorsOnTheRows_AndClearsThemAgain()
    {
        var rows = new List<SecretRowsEditor.SecretEntry>
        {
            new() { Key = "A" },
            new() { Key = "A" },
            new() { Key = "B", ValidationError = "stale" }
        };

        Assert.False(SecretRowsEditor.MarkKeyErrors(rows));
        Assert.Equal(new[] { Duplicate, Duplicate, null }.AsEnumerable(), rows.Select(r => r.ValidationError));

        rows[1].Key = "A2";

        Assert.True(SecretRowsEditor.MarkKeyErrors(rows));
        Assert.All(rows, r => Assert.Null(r.ValidationError));
    }

    [Fact]
    public void CheckKeys_WithoutKeys_Throws()
    {
        var thrown = Assert.Throws<ArgumentNullException>(() => SecretRowsEditor.CheckKeys(null!));

        Assert.Equal("keys", thrown.ParamName);
    }

    [Fact]
    public void MarkKeyErrors_WithoutRows_Throws()
    {
        var thrown = Assert.Throws<ArgumentNullException>(() => SecretRowsEditor.MarkKeyErrors(null!));

        Assert.Equal("rows", thrown.ParamName);
    }
}
