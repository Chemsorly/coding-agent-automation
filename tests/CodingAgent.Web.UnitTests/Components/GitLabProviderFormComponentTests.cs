using AwesomeAssertions;
using Bunit;
using CodingAgent.Web.Components.Pages;
using Microsoft.AspNetCore.Components;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>Component tests for <see cref="GitLabProviderForm"/>: its fields, what they report and its buttons.</summary>
public sealed class GitLabProviderFormComponentTests : BunitContext
{
    private static string[] Labels(IRenderedComponent<GitLabProviderForm> cut) =>
        cut.FindAll(".form-group > label").Select(l => l.TextContent.Trim()).ToArray();

    private static AngleSharp.Dom.IElement Field(IRenderedComponent<GitLabProviderForm> cut, string label) =>
        cut.FindAll(".form-group").Single(g => g.QuerySelector("label")?.TextContent.Trim() == label).QuerySelector("input, select")!;

    [Fact]
    public void ItShowsItsFields_AndTheBaseBranchOnlyWhenAsked()
    {
        Labels(Render<GitLabProviderForm>()).Should().Equal("Platform", "Display Name", "API URL", "Access Token", "Project ID");
        Labels(Render<GitLabProviderForm>(p => p.Add(f => f.ShowBaseBranch, true)))
            .Should().Equal("Platform", "Display Name", "API URL", "Access Token", "Project ID", "Base Branch");
    }

    [Fact]
    public void ItShowsTheValuesItIsGiven_AndHidesTheToken()
    {
        var cut = Render<GitLabProviderForm>(p => p.Add(f => f.ShowBaseBranch, true).Add(f => f.DisplayName, "Shop").Add(f => f.ApiUrl, "https://git.example.com")
            .Add(f => f.AccessToken, "****").Add(f => f.ProjectId, "42").Add(f => f.BaseBranch, "develop"));

        new[] { "Display Name", "API URL", "Access Token", "Project ID", "Base Branch" }.Select(l => Field(cut, l).GetAttribute("value"))
            .Should().Equal("Shop", "https://git.example.com", "****", "42", "develop");
        Field(cut, "Access Token").GetAttribute("type").Should().Be("password");
        Field(cut, "Access Token").GetAttribute("autocomplete").Should().Be("off");
    }

    [Fact]
    public void EachField_ReportsWhatIsTyped_AsItsOwnValue()
    {
        var reported = new List<string>();
        EventCallback<string> To(string name) => EventCallback.Factory.Create<string>(this, v => reported.Add($"{name}={v}"));
        var cut = Render<GitLabProviderForm>(p => p.Add(f => f.ShowBaseBranch, true)
            .Add(f => f.ProviderTypeChanged, To("type")).Add(f => f.DisplayNameChanged, To("name")).Add(f => f.ApiUrlChanged, To("url"))
            .Add(f => f.AccessTokenChanged, To("token")).Add(f => f.ProjectIdChanged, To("project")).Add(f => f.BaseBranchChanged, To("branch")));

        Field(cut, "Display Name").Input("Shop");
        Field(cut, "API URL").Input("https://git.example.com");
        Field(cut, "Access Token").Input("glpat");
        Field(cut, "Project ID").Input("42");
        Field(cut, "Base Branch").Input("develop");
        Field(cut, "Platform").Change("GitHub");

        reported.Should().Equal("name=Shop", "url=https://git.example.com", "token=glpat", "project=42", "branch=develop", "type=GitHub");
    }

    [Theory]
    [InlineData(false, "Add repository", "Save", false)]
    [InlineData(true, "Edit repository", "Validating...", true)]
    public void TheTitleAndTheSaveButton_FollowTheState(bool busyEdit, string title, string save, bool disabled)
    {
        var cut = Render<GitLabProviderForm>(p => p.Add(f => f.SectionTitle, "repository").Add(f => f.IsEditing, busyEdit).Add(f => f.Saving, busyEdit));

        cut.Find("h3").TextContent.Should().Be(title);
        cut.Find(".btn-save").TextContent.Trim().Should().Be(save);
        cut.Find(".btn-save").HasAttribute("disabled").Should().Be(disabled);
    }

    [Theory]
    [InlineData(true, "status-success")]
    [InlineData(false, "status-error")]
    public void TheMessage_ShowsWhetherItWorked(bool success, string css) =>
        Render<GitLabProviderForm>(p => p.Add(f => f.ValidationMessage, "Said so").Add(f => f.ValidationSuccess, success))
            .Find($".settings-status.{css}").TextContent.Should().Be("Said so");

    [Fact]
    public void TheHelp_IsItsOwnUnlessGiven()
    {
        Render<GitLabProviderForm>().Find(".provider-help h4").TextContent.Should().Be("GitLab Setup");
        Render<GitLabProviderForm>(p => p.Add(f => f.HelpContent, "Another help")).Find(".provider-help").TextContent.Trim().Should().Be("Another help");
    }

    [Fact]
    public void TheButtons_CallTheirHandlers()
    {
        var called = new List<string>();
        var cut = Render<GitLabProviderForm>(p => p.Add(f => f.OnSave, () => called.Add("save")).Add(f => f.OnCancel, () => called.Add("cancel")));

        cut.Find(".btn-save").Click();
        cut.Find(".btn-cancel").Click();

        called.Should().Equal("save", "cancel");
    }
}
