using Bunit;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit tests for ValidationError behaviour in RepositorySettingsEditor:
/// - Setup-step command validation (issue #4389)
/// - Regression guard for the already-working secret-key validation path
/// </summary>
public class RepositorySettingsEditorValidationTests : BunitContext
{
    private IRenderedComponent<RepositorySettingsEditor> RenderEditor(
        TemplateTableSection.TemplateFormModel? form = null)
    {
        form ??= new TemplateTableSection.TemplateFormModel();
        return Render<RepositorySettingsEditor>(p => p
            .Add(s => s.Form, form));
    }

    // ── Helpers ───────────────────────────────────────────────────────────

    private static void ExpandSetupSteps(IRenderedComponent<RepositorySettingsEditor> cut)
        => cut.Find(".setup-steps-section-header").Click();

    private static void ExpandSecrets(IRenderedComponent<RepositorySettingsEditor> cut)
        => cut.Find(".secrets-section-header").Click();

    // ── Setup-step command validation ─────────────────────────────────────

    /// <summary>
    /// After the user clears the command textarea (empty string), ValidationError must be
    /// set on the entry and the .setup-step-validation-error div must appear in the DOM.
    /// This was permanently dead before the fix.
    /// </summary>
    [Fact]
    public void UpdateSetupStepCommand_EmptyString_RendersValidationError()
    {
        var form = new TemplateTableSection.TemplateFormModel
        {
            SetupSteps = [new SetupStep { Name = "restore", Command = "dotnet restore" }]
        };
        var cut = RenderEditor(form);
        ExpandSetupSteps(cut);

        cut.Find("textarea.setup-step-command-input").Change("");

        var errorDiv = cut.Find(".setup-step-validation-error");
        Assert.False(string.IsNullOrWhiteSpace(errorDiv.TextContent),
            "Validation error div must contain a non-empty message.");
    }

    /// <summary>
    /// A whitespace-only command is also invalid — the user typed spaces but no actual command.
    /// </summary>
    [Fact]
    public void UpdateSetupStepCommand_WhitespaceOnly_RendersValidationError()
    {
        var form = new TemplateTableSection.TemplateFormModel
        {
            SetupSteps = [new SetupStep { Name = "restore", Command = "dotnet restore" }]
        };
        var cut = RenderEditor(form);
        ExpandSetupSteps(cut);

        cut.Find("textarea.setup-step-command-input").Change("   ");

        Assert.NotEmpty(cut.FindAll(".setup-step-validation-error"));
    }

    /// <summary>
    /// After entering a valid (non-empty) command the error div must disappear.
    /// Verifies the error is cleared when the input becomes valid again.
    /// </summary>
    [Fact]
    public void UpdateSetupStepCommand_ValidCommandAfterInvalid_ClearsValidationError()
    {
        var form = new TemplateTableSection.TemplateFormModel
        {
            SetupSteps = [new SetupStep { Name = "restore", Command = "dotnet restore" }]
        };
        var cut = RenderEditor(form);
        ExpandSetupSteps(cut);

        // First make it invalid
        cut.Find("textarea.setup-step-command-input").Change("");
        Assert.NotEmpty(cut.FindAll(".setup-step-validation-error"));

        // Then fix it with a valid command
        cut.Find("textarea.setup-step-command-input").Change("dotnet build");

        Assert.Empty(cut.FindAll(".setup-step-validation-error"));
    }

    /// <summary>
    /// A freshly added step must NOT show an error immediately — validation fires only on
    /// explicit user edits, not at AddStep time. This keeps the UX consistent with how
    /// a blank new secret row works.
    /// </summary>
    [Fact]
    public void AddSetupStep_NoCommandEdited_DoesNotShowValidationError()
    {
        var cut = RenderEditor();
        ExpandSetupSteps(cut);

        cut.Find("button.btn-add-inline").Click();

        // Verify a step row was actually added before checking that no error appears.
        // Without this, the assertion below would pass trivially if AddSetupStep broke.
        Assert.Single(cut.FindAll("textarea.setup-step-command-input"));
        Assert.Empty(cut.FindAll(".setup-step-validation-error"));
    }

    // ── Secret-key validation regression guard ────────────────────────────

    /// <summary>
    /// The secret-key validation path already works. This test documents it and prevents a
    /// future regression from accidentally breaking the working implementation while
    /// modifying the shared pattern.
    /// </summary>
    [Fact]
    public void UpdateSecretKey_InvalidKey_RendersSecretValidationError()
    {
        var form = new TemplateTableSection.TemplateFormModel
        {
            Secrets = new Dictionary<string, string> { ["VALID_KEY"] = "value" }
        };
        var cut = RenderEditor(form);
        ExpandSecrets(cut);

        // "123invalid" starts with a digit — fails the secret key regex
        cut.Find("input.secret-key-input").Change("123invalid");

        Assert.NotEmpty(cut.FindAll(".secret-validation-error"));
    }

    /// <summary>
    /// A secret key that matches the allowed pattern must not show an error.
    /// </summary>
    [Fact]
    public void UpdateSecretKey_ValidKey_NoSecretValidationError()
    {
        var form = new TemplateTableSection.TemplateFormModel
        {
            Secrets = new Dictionary<string, string> { ["OLD_KEY"] = "value" }
        };
        var cut = RenderEditor(form);
        ExpandSecrets(cut);

        cut.Find("input.secret-key-input").Change("NEW_VALID_KEY");

        Assert.Empty(cut.FindAll(".secret-validation-error"));
    }
}
