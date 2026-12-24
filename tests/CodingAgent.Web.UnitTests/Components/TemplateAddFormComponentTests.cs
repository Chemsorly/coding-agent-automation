using Bunit;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Web.UnitTests.TestUtilities;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit tests for TemplateAddForm, which adds a new pipeline job template.
/// Editing an existing template happens on its repository page (/pipelines/{id}).
/// </summary>
public class TemplateAddFormComponentTests : BunitContext
{
    private const string SecretRefusal = "Nothing was saved: a secret key is invalid or repeated. See the Secrets section.";

    private int _saves;

    private IRenderedComponent<TemplateAddForm> RenderForm(TemplateTableSection.TemplateFormModel form) =>
        Render<TemplateAddForm>(p => p
            .Add(s => s.Form, form)
            .Add(s => s.Projects, new List<PipelineProject> { new() { Id = "proj", Name = "Product" } })
            .Add(s => s.IssueProviders, new List<ProviderConfig>())
            .Add(s => s.RepoProviders, new List<ProviderConfig>())
            .Add(s => s.BrainProviders, new List<ProviderConfig>())
            .Add(s => s.PipelineProviders, new List<ProviderConfig>())
            .Add(s => s.OnSave, () => _saves++));

    [Fact]
    public void AddMode_OffersProjectAndBindings()
    {
        var cut = RenderForm(new TemplateTableSection.TemplateFormModel());

        Assert.Contains("Add Pipeline Job Template", cut.Markup);
        var selects = cut.FindAll("select");
        Assert.Contains(selects, s => s.OuterHtml.Contains("Product"));
        Assert.All(selects, s => Assert.False(s.HasAttribute("disabled")));
    }

    // ── Repository secrets (issue #4991) ──

    /// <summary>A form with a repository provider, so the repository settings are shown.</summary>
    private static TemplateTableSection.TemplateFormModel FormWithSecrets(params (string Key, string Value)[] secrets) =>
        new() { RepoProviderId = "rp", Secrets = secrets.ToDictionary(s => s.Key, s => s.Value) };

    private IRenderedComponent<TemplateAddForm> RenderWithOpenSecrets(TemplateTableSection.TemplateFormModel form)
    {
        var cut = RenderForm(form);
        cut.Find(".secrets-section-header").Click();
        return cut;
    }

    private static void AddRow(IRenderedComponent<TemplateAddForm> cut) =>
        cut.Find(".secrets-section-body button.btn-add-inline").Click();

    private static void SetKey(IRenderedComponent<TemplateAddForm> cut, int row, string key) =>
        cut.FindAll("input.secret-key-input")[row].Change(key);

    private static void SetValue(IRenderedComponent<TemplateAddForm> cut, int row, string value) =>
        cut.FindAll("input.secret-value-input")[row].Change(value);

    private static void Remove(IRenderedComponent<TemplateAddForm> cut, int row) =>
        cut.FindAll(".secrets-section-body button[title='Remove']")[row].Click();

    private static void Save(IRenderedComponent<TemplateAddForm> cut) =>
        cut.Find(".form-buttons button.btn-save").Click();

    [Fact]
    public void RemovingARow_ShowsOnlyTheRevealedSecretAsText()
    {
        var cut = RenderWithOpenSecrets(FormWithSecrets(("A", "a"), ("B", "b"), ("C", "c")));
        cut.FindAll("button[title='Reveal']")[1].Click();

        Remove(cut, 0);

        Assert.Equal(["text", "password"], cut.SecretValueTypes());
        Assert.Equal(["B", "C"], cut.SecretKeys());
        Assert.Equal(["b", "c"], cut.SecretValues());
    }

    [Fact]
    public void ARepeatedKey_IsShownOnBothRows_AndStopsSaveUntilOneIsRemoved()
    {
        var form = FormWithSecrets(("A", "1"), ("C", "3"), ("B", "2"));
        var cut = RenderWithOpenSecrets(form);

        Assert.Null(Record.Exception(() => SetKey(cut, 2, "A")));

        Assert.Equal(["Duplicate key.", "", "Duplicate key."], cut.SecretRowErrors());
        Assert.Empty(cut.FindAll("[data-testid='template-secret-error']"));

        Save(cut);

        Assert.Equal(0, _saves);
        var refusal = cut.Find("[data-testid='template-secret-error']");
        Assert.Equal(SecretRefusal, refusal.TextContent);
        Assert.Contains("status-error", refusal.ClassList);

        Remove(cut, 0);

        Assert.Empty(cut.FindAll(".secret-validation-error"));
        Assert.Empty(cut.FindAll(".status-error"));
        Assert.Equal(new Dictionary<string, string> { ["C"] = "3", ["A"] = "2" }, form.Secrets);

        Save(cut);

        Assert.Equal(1, _saves);
    }

    [Fact]
    public void ATypedSecret_ReachesTheForm()
    {
        var form = FormWithSecrets();
        var cut = RenderWithOpenSecrets(form);

        AddRow(cut);
        SetKey(cut, 0, "NUGET_TOKEN");
        SetValue(cut, 0, "typed-value");
        Save(cut);

        Assert.Equal(1, _saves);
        Assert.Empty(cut.FindAll("[data-testid='template-secret-error']"));
        Assert.Equal(new Dictionary<string, string> { ["NUGET_TOKEN"] = "typed-value" }, form.Secrets);
    }

    [Fact]
    public void AnEditedValue_ReachesTheForm()
    {
        var form = FormWithSecrets(("A", "old"), ("B", "b"));
        var cut = RenderWithOpenSecrets(form);

        SetValue(cut, 0, "new");

        Assert.Equal(new Dictionary<string, string> { ["A"] = "new", ["B"] = "b" }, form.Secrets);
    }

    [Fact]
    public void ARenamedKey_ReachesTheForm()
    {
        var form = FormWithSecrets(("OLD", "v"), ("B", "b"));
        var cut = RenderWithOpenSecrets(form);

        SetKey(cut, 0, "NEW");

        Assert.Equal(new Dictionary<string, string> { ["NEW"] = "v", ["B"] = "b" }, form.Secrets);
    }

    [Fact]
    public void RemovingTheOnlyRow_ClearsTheSecrets()
    {
        var form = FormWithSecrets(("A", "a"));
        var cut = RenderWithOpenSecrets(form);

        Remove(cut, 0);

        Assert.Null(form.Secrets);
    }

    [Fact]
    public void AWrongKeyAlreadyInTheForm_StopsSaveAndOpensTheSection()
    {
        var cut = RenderForm(FormWithSecrets(("GOOD", "1"), ("1BAD", "2")));
        Assert.Empty(cut.FindAll(".secret-row"));

        Save(cut);

        Assert.Equal(0, _saves);
        Assert.Equal(["", SecretRowQueries.InvalidKeyMessage], cut.SecretRowErrors());
        Assert.Equal(SecretRefusal, cut.Find("[data-testid='template-secret-error']").TextContent);
    }

    [Fact]
    public void RowsWithoutAKey_DoNotStopSave_AndAreLeftOut()
    {
        var form = FormWithSecrets(("A", "1"));
        var cut = RenderWithOpenSecrets(form);

        AddRow(cut);
        AddRow(cut);
        SetValue(cut, 2, "value without a key");
        Save(cut);

        Assert.Equal(1, _saves);
        Assert.Equal(["", "", ""], cut.SecretRowErrors());
        Assert.Equal(new Dictionary<string, string> { ["A"] = "1" }, form.Secrets);
    }

    [Fact]
    public void AfterARefusedSave_ClearingTheRepositoryProvider_SubmitsTheForm()
    {
        var cut = RenderForm(FormWithSecrets(("1BAD", "v")));
        Save(cut);
        Assert.Equal(0, _saves);
        Assert.NotEmpty(cut.FindAll("[data-testid='template-secret-error']"));

        // "-- Select --" as repository provider removes the repository settings; the parent reports the missing provider.
        cut.FindAll("select")[2].Change("");
        Assert.Empty(cut.FindAll(".repository-settings-editor"));
        Save(cut);

        Assert.Equal(1, _saves);
        Assert.Empty(cut.FindAll("[data-testid='template-secret-error']"));
    }
}
