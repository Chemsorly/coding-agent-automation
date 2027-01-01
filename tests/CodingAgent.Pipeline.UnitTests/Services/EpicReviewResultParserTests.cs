using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Pipeline.Services;

namespace CodingAgent.Pipeline.UnitTests.Services;

/// <summary>The result file of an epic review is read leniently, and what cannot be read never makes it better.</summary>
public class EpicReviewResultParserTests
{
    private const string Unread = "The review's entry for this goal could not be read.";

    private static EpicReviewResult Parse(string json)
    {
        var (result, error) = EpicReviewResultParser.Parse(json);
        error.Should().BeNull();
        return result!;
    }

    [Fact]
    public void Parse_CodeFenceAndTextAroundTheJson_ReadsEveryField()
    {
        const string json = """
            Here is the result of my review:

            ```json
            {
              "summary": "  The summary.  ",
              "goals": [
                { "goal": "Goal one", "state": "met", "explanation": "Explanation one", "evidence": "Evidence one" },
                { "goal": "Goal two", "state": "partly", "explanation": "Explanation two", "evidence": "Evidence two" },
                { "goal": "Goal three", "state": "missing", "explanation": "Explanation three", "evidence": "Evidence three" }
              ],
              "missingParts": [
                { "title": "Title one", "scope": "Scope one", "dependencies": "Dependencies one", "verification": "Verification one", "repository": "Repository one" },
                { "title": "Title two", "scope": "Scope two", "dependencies": "Dependencies two", "verification": "Verification two", "repository": "Repository two" }
              ]
            }
            ```

            That is all.
            """;

        var result = Parse(json);

        result.Summary.Should().Be("The summary.");
        result.Goals.Should().Equal(
            new EpicReviewGoal("Goal one", EpicReviewGoalState.Met, "Explanation one", "Evidence one"),
            new EpicReviewGoal("Goal two", EpicReviewGoalState.Partly, "Explanation two", "Evidence two"),
            new EpicReviewGoal("Goal three", EpicReviewGoalState.Missing, "Explanation three", "Evidence three"));
        result.MissingParts.Should().Equal(
            new EpicReviewPart("Title one", "Scope one", "Dependencies one", "Verification one", "Repository one"),
            new EpicReviewPart("Title two", "Scope two", "Dependencies two", "Verification two", "Repository two"));
    }

    [Theory]
    [InlineData("\"Met\"", EpicReviewGoalState.Met)]
    [InlineData("\" PARTLY \"", EpicReviewGoalState.Partly)]
    [InlineData("\"done\"", EpicReviewGoalState.Missing)]
    [InlineData("\"met | partly | missing\"", EpicReviewGoalState.Missing)]
    [InlineData("true", EpicReviewGoalState.Missing)]
    [InlineData("null", EpicReviewGoalState.Missing)]
    public void Parse_State_IsReadWithoutCase_AndAnUnknownStateIsMissing(string state, EpicReviewGoalState expected)
    {
        var result = Parse($$"""{ "goals": [ { "goal": "G", "state": {{state}} } ] }""");

        result.Goals.Should().ContainSingle().Which.State.Should().Be(expected);
    }

    [Fact]
    public void Parse_GoalWithoutAState_IsMissing()
    {
        var result = Parse("""{ "goals": [ { "goal": "G" } ] }""");

        result.Goals.Should().Equal(new EpicReviewGoal("G", EpicReviewGoalState.Missing, "", ""));
    }

    [Fact]
    public void Parse_GoalThatIsNotAnObject_StaysAsAMissingGoal()
    {
        var result = Parse("""{ "goals": [ "Written as text", 42, null, ["a", "b"] ] }""");

        result.Goals.Should().Equal(
            new EpicReviewGoal("Written as text", EpicReviewGoalState.Missing, Unread, ""),
            new EpicReviewGoal("42", EpicReviewGoalState.Missing, Unread, ""),
            new EpicReviewGoal("", EpicReviewGoalState.Missing, Unread, ""),
            new EpicReviewGoal("a, b", EpicReviewGoalState.Missing, Unread, ""));
        result.Outcome.Should().Be(EpicReviewOutcome.NeedsPerson);
    }

    [Theory]
    [InlineData("""["First", "", "Second"]""", "First, Second")]
    [InlineData("""[]""", "")]
    [InlineData("""{ "after": "First" }""", "")]
    [InlineData("3", "3")]
    [InlineData("null", "")]
    public void Parse_Dependencies_ThatAreNoText(string dependencies, string expected)
    {
        var result = Parse($$"""{ "goals": [], "missingParts": [ { "title": "T", "dependencies": {{dependencies}} } ] }""");

        result.MissingParts.Should().Equal(new EpicReviewPart("T", "", expected, "", ""));
    }

    [Fact]
    public void Parse_MissingParts_WithoutATitleOrNotAnObject_AreDropped()
    {
        var result = Parse("""
            { "goals": [], "missingParts": [
              "a text", null, 7, { "scope": "no title" }, { "title": "   " }, { "title": "Kept" } ] }
            """);

        result.MissingParts.Should().Equal(new EpicReviewPart("Kept", "", "", "", ""));
    }

    [Theory]
    [InlineData("""{ "goals": [] }""")]
    [InlineData("""{ "goals": [], "missingParts": "None" }""")]
    [InlineData("""{ "goals": [], "missingParts": null }""")]
    public void Parse_WithoutAListOfMissingParts_HasNone(string json)
    {
        var result = Parse(json);

        result.MissingParts.Should().BeEmpty();
        result.Summary.Should().BeEmpty();
    }

    [Fact]
    public void Parse_NamesInAnotherCase_CommentsAndTrailingCommas_AreAccepted()
    {
        var result = Parse("""
            {
              // what the epic promised
              "Summary": "S",
              "Goals": [ { "Goal": "G", "State": "met", "Explanation": "E", "Evidence": "V", }, ],
              "MissingParts": [ { "Title": "T", "Scope": "C", "Dependencies": "D", "Verification": "W", "Repository": "R" } ],
            }
            """);

        result.Summary.Should().Be("S");
        result.Goals.Should().Equal(new EpicReviewGoal("G", EpicReviewGoalState.Met, "E", "V"));
        result.MissingParts.Should().Equal(new EpicReviewPart("T", "C", "D", "W", "R"));
    }

    [Theory]
    [InlineData("""{ "summary": "no goals" }""")]
    [InlineData("""{ "goals": "all met" }""")]
    public void Parse_WithoutAGoalsList_GivesAnError(string json)
    {
        var (result, error) = EpicReviewResultParser.Parse(json);

        result.Should().BeNull();
        error.Should().Be("the result has no \"goals\" list");
    }

    [Theory]
    [InlineData("")]
    [InlineData("All goals are met.")]
    [InlineData("[1, 2]")]
    [InlineData("} nothing {")]
    [InlineData("{ \"goals\": [")]
    public void Parse_WithoutAJsonObject_GivesAnError(string json)
    {
        var (result, error) = EpicReviewResultParser.Parse(json);

        result.Should().BeNull();
        error.Should().Be("the file holds no JSON object");
    }

    [Theory]
    [InlineData("""{ "goals": [ }""")]
    [InlineData("""{ "goals": [] } and { "goals": [] }""")]
    public void Parse_BrokenJson_GivesAnError(string json)
    {
        var (result, error) = EpicReviewResultParser.Parse(json);

        result.Should().BeNull();
        error.Should().StartWith("the file is not valid JSON: ");
    }

    [Theory]
    [InlineData("""{ "goals": [], "goals": [] }""")]
    [InlineData("""{ "goals": [], "Goals": [] }""")]
    [InlineData("""{ "goals": [ { "goal": "G", "state": "missing", "state": "met" } ] }""")]
    public void Parse_TheSameNameTwiceInOneObject_GivesAnError(string json)
    {
        var (result, error) = EpicReviewResultParser.Parse(json);

        result.Should().BeNull();
        error.Should().StartWith("the file is not valid JSON: ");
    }

    [Theory]
    [InlineData("""{ "goals": [ { "goal": "x \ud800", "state": "met" } ] }""")]
    [InlineData("""{ "goals": [ { "x \ud800": "G" } ] }""")]
    public void Parse_HalfASurrogatePair_GivesAnError(string json)
    {
        var (result, error) = EpicReviewResultParser.Parse(json);

        result.Should().BeNull();
        error.Should().StartWith("the file is not valid JSON: ");
    }

    [Fact]
    public void Parse_Null_Throws()
    {
        var parse = () => EpicReviewResultParser.Parse(null!);

        parse.Should().Throw<ArgumentNullException>();
    }
}
