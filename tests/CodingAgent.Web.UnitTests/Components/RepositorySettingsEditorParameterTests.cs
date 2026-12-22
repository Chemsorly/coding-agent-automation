using Bunit;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Components.Pages;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit tests for the new HideLabels and SecretsWriteOnly parameters added to RepositorySettingsEditor.
/// </summary>
public class RepositorySettingsEditorParameterTests : BunitContext
{
    private IRenderedComponent<RepositorySettingsEditor> Render(
        TemplateTableSection.TemplateFormModel form,
        bool hideLabels = false,
        bool secretsWriteOnly = false)
    {
        var cut = Render<RepositorySettingsEditor>(p => p
            .Add(s => s.Form, form)
            .Add(s => s.HideLabels, hideLabels)
            .Add(s => s.SecretsWriteOnly, secretsWriteOnly));
        return cut;
    }

    [Fact]
    public void HideLabels_SuppressesLabelsInput()
    {
        var form = new TemplateTableSection.TemplateFormModel
        {
            RequiredLabels = ["kiro", "dotnet"]
        };

        var cut = Render(form, hideLabels: true);

        // "Required Agent Labels" input must not appear
        Assert.DoesNotContain("Required Agent Labels", cut.Markup);
    }

    [Fact]
    public void HideLabels_False_ShowsLabelsInput()
    {
        var cut = Render(new TemplateTableSection.TemplateFormModel());

        // Default: labels input is rendered
        Assert.Contains("Required Agent Labels", cut.Markup);
    }

    [Fact]
    public void SecretsWriteOnly_DoesNotRenderStoredValues()
    {
        var form = new TemplateTableSection.TemplateFormModel
        {
            Secrets = new Dictionary<string, string> { ["API_KEY"] = "value123_secret" }
        };

        var cut = Render(form, secretsWriteOnly: true);

        // Expand the secrets section
        cut.Find(".secrets-section-header").Click();

        // The stored secret value must NEVER appear in markup
        Assert.DoesNotContain("value123_secret", cut.Markup);
    }

    [Fact]
    public void SecretsWriteOnly_ShowsKeyNamesAndReplaceButton()
    {
        var form = new TemplateTableSection.TemplateFormModel
        {
            Secrets = new Dictionary<string, string>
            {
                ["KEY_ONE"] = "secret1",
                ["KEY_TWO"] = "secret2"
            }
        };

        var cut = Render(form, secretsWriteOnly: true);
        cut.Find(".secrets-section-header").Click();

        // Key names are visible
        Assert.Contains("KEY_ONE", cut.Markup);
        Assert.Contains("KEY_TWO", cut.Markup);

        // "Replace" buttons are present (one per secret)
        var replaceButtons = cut.FindAll("button[title='Replace']");
        Assert.Equal(2, replaceButtons.Count);

        // No password inputs (the stored value is never bound to an input)
        Assert.Empty(cut.FindAll("input[type='password']"));
    }

    [Fact]
    public async Task SecretsWriteOnly_ReplaceInput_AppearsAfterClickAndDoesNotShowStoredValue()
    {
        var form = new TemplateTableSection.TemplateFormModel
        {
            Secrets = new Dictionary<string, string> { ["DB_PASS"] = "old-secret-xyz" }
        };

        var cut = Render(form, secretsWriteOnly: true);
        cut.Find(".secrets-section-header").Click();

        // Initially: Replace button visible, no text input shown, stored value absent
        Assert.NotEmpty(cut.FindAll("button[title='Replace']"));
        Assert.Empty(cut.FindAll("input.secret-value-input"));
        Assert.DoesNotContain("old-secret-xyz", cut.Markup);

        // Click Replace for the first secret
        await cut.InvokeAsync(() => cut.Find("button[title='Replace']").Click());

        // After click: Replace input appears (empty, not pre-filled with stored value)
        var replaceInput = cut.Find("input.secret-value-input");
        Assert.NotNull(replaceInput);
        var inputValue = replaceInput.GetAttribute("value") ?? "";
        Assert.DoesNotContain("old-secret-xyz", inputValue);

        // The stored value must never appear anywhere in markup
        Assert.DoesNotContain("old-secret-xyz", cut.Markup);

        // Cancel button appears, allows dismissing replace
        var cancelBtn = cut.Find("button[title='Cancel replace']");
        Assert.NotNull(cancelBtn);
    }

    [Fact]
    public void SecretsNotWriteOnly_ShowsPasswordInputsWithReveal()
    {
        var form = new TemplateTableSection.TemplateFormModel
        {
            Secrets = new Dictionary<string, string> { ["TOKEN"] = "my-token" }
        };

        var cut = Render(form, secretsWriteOnly: false);
        cut.Find(".secrets-section-header").Click();

        // Standard mode: password input exists with reveal button
        Assert.NotEmpty(cut.FindAll("input[type='password']"));
        Assert.NotEmpty(cut.FindAll("button[title='Reveal']"));
        // No "Replace" buttons in standard mode
        Assert.Empty(cut.FindAll("button[title='Replace']"));
        // NOTE: This test does not verify that the stored value "my-token" is pre-populated in
        // the password input. A regression that also hides stored values in non-write-only mode
        // would not be detected. Add an assertion that the input's value equals "my-token" after
        // clicking Reveal (switching to input[type='text']). (TestQualityReviewer finding, issue #3576)
    }

    // ── Write-only mode: adding, replacing and removing secrets (issue #4822) ──

    private static TemplateTableSection.TemplateFormModel FormWithSecrets(params (string Key, string Value)[] secrets) =>
        new() { Secrets = secrets.ToDictionary(s => s.Key, s => s.Value) };

    /// <summary>Write-only mode with the Secrets section open, as on the repository page.</summary>
    private IRenderedComponent<RepositorySettingsEditor> OpenWriteOnly(TemplateTableSection.TemplateFormModel form)
    {
        var cut = Render(form, secretsWriteOnly: true);
        cut.Find(".secrets-section-header").Click();
        return cut;
    }

    /// <summary>Adds a row and types into it. A new row is the last one, so its inputs are the last ones.</summary>
    private static void AddRow(IRenderedComponent<RepositorySettingsEditor> cut, string key, string value)
    {
        cut.Find(".secrets-section-body button.btn-add-inline").Click();
        cut.FindAll("input.secret-key-input")[^1].Change(key);
        cut.FindAll("input.secret-value-input")[^1].Change(value);
    }

    [Fact]
    public void SecretsWriteOnly_AddSecret_HasAKeyAndAValueInput_AndReachesTheForm()
    {
        var form = FormWithSecrets(("OLD", "****"));
        var cut = OpenWriteOnly(form);

        AddRow(cut, "NUGET_TOKEN", "new-value");

        Assert.Equal(new Dictionary<string, string> { ["OLD"] = "****", ["NUGET_TOKEN"] = "new-value" }, form.Secrets);
    }

    [Fact]
    public void SecretsWriteOnly_CancelReplace_RestoresTheLoadedValue()
    {
        var form = FormWithSecrets(("DB_PASS", "stored-value"));
        var cut = OpenWriteOnly(form);
        cut.Find("button[title='Replace']").Click();
        cut.Find("input.secret-value-input").Change("typed");
        Assert.Equal("typed", form.Secrets!["DB_PASS"]);

        cut.Find("button[title='Cancel replace']").Click();

        Assert.Equal("stored-value", form.Secrets!["DB_PASS"]);
        Assert.DoesNotContain("stored-value", cut.Markup);
        // The row has left replace mode and is masked again.
        Assert.Empty(cut.FindAll("input.secret-value-input"));
        Assert.Empty(cut.FindAll("button[title='Cancel replace']"));
        Assert.Single(cut.FindAll("button[title='Replace']"));
    }

    [Fact]
    public void SecretsWriteOnly_BlankReplacement_KeepsTheLoadedValue()
    {
        var form = FormWithSecrets(("DB_PASS", "stored-value"));
        var cut = OpenWriteOnly(form);

        cut.Find("button[title='Replace']").Click();

        Assert.Single(cut.FindAll("input.secret-value-input"));
        Assert.Equal("stored-value", form.Secrets!["DB_PASS"]);
    }

    [Fact]
    public void SecretsWriteOnly_ClearedReplacement_KeepsTheLoadedValue()
    {
        var form = FormWithSecrets(("DB_PASS", "stored-value"));
        var cut = OpenWriteOnly(form);
        cut.Find("button[title='Replace']").Click();
        cut.Find("input.secret-value-input").Change("typed");

        cut.Find("input.secret-value-input").Change("");

        Assert.Equal("stored-value", form.Secrets!["DB_PASS"]);
    }

    [Fact]
    public void SecretsWriteOnly_RemovingAnEarlierRow_KeepsTheReplacementOnItsRow()
    {
        var form = FormWithSecrets(("A", "a"), ("B", "b"));
        var cut = OpenWriteOnly(form);
        cut.FindAll("button[title='Replace']")[1].Click();
        cut.Find("input.secret-value-input").Change("new-b");

        cut.FindAll(".secrets-section-body button[title='Remove']")[0].Click();

        Assert.Equal(new Dictionary<string, string> { ["B"] = "new-b" }, form.Secrets);
        Assert.Equal("B", cut.Find(".secret-key-readonly").TextContent);
        var input = Assert.Single(cut.FindAll("input.secret-value-input"));
        Assert.Equal("new-b", input.GetAttribute("value"));
    }

    [Fact]
    public void SecretsWriteOnly_RemovingEveryRow_ClearsTheSecrets()
    {
        var form = FormWithSecrets(("OLD", "****"));
        var cut = OpenWriteOnly(form);

        cut.Find(".secrets-section-body button[title='Remove']").Click();

        Assert.Null(form.Secrets);
    }

    // ── Write-only mode: the check the page runs before it saves (issue #4822) ──

    /// <summary>Runs the check on the renderer's thread; null when it did not run.</summary>
    private static async Task<bool?> ValidateNewSecretsAsync(IRenderedComponent<RepositorySettingsEditor> cut)
    {
        bool? valid = null;
        await cut.InvokeAsync(() => { valid = cut.Instance.ValidateNewSecrets(); });
        return valid;
    }

    [Theory]
    [InlineData("", "v", "Key is required.")]
    [InlineData("1BAD", "v", "Key must start with a letter or underscore and contain only letters, digits and underscores.")]
    [InlineData("OLD", "v", "Duplicate key.")]
    [InlineData("NEW", "", "Value is required.")]
    public async Task ValidateNewSecrets_AnIncompleteOrInvalidRow_IsReported(string key, string value, string message)
    {
        var form = FormWithSecrets(("OLD", "****"));
        var cut = OpenWriteOnly(form);
        AddRow(cut, key, value);

        Assert.False(await ValidateNewSecretsAsync(cut));

        Assert.Contains(message, cut.Find(".secret-validation-error").TextContent);
        // A new row never overwrites a stored secret, and a row without a key is no secret at all.
        Assert.Equal("****", form.Secrets!["OLD"]);
        Assert.DoesNotContain("", form.Secrets.Keys);
    }

    [Fact]
    public async Task ValidateNewSecrets_TwoNewRowsWithTheSameKey_AreReportedAsDuplicates()
    {
        var cut = OpenWriteOnly(FormWithSecrets(("OLD", "****")));
        AddRow(cut, "A", "1");
        AddRow(cut, "A", "2");

        Assert.False(await ValidateNewSecretsAsync(cut));

        Assert.Equal(["Duplicate key.", "Duplicate key."], cut.FindAll(".secret-validation-error").Select(e => e.TextContent));
    }

    [Fact]
    public async Task ValidateNewSecrets_ACompleteAndAnIncompleteNewRow_IsFalse()
    {
        var cut = OpenWriteOnly(FormWithSecrets(("OLD", "****")));
        AddRow(cut, "FIRST", "v");
        AddRow(cut, "SECOND", "");

        Assert.False(await ValidateNewSecretsAsync(cut));

        Assert.Equal("Value is required.", Assert.Single(cut.FindAll(".secret-validation-error")).TextContent);
    }

    [Fact]
    public async Task ValidateNewSecrets_CompleteRowsOrNoNewRow_IsTrue()
    {
        // "stored-key" is not a valid name, so typing a replacement puts an error on its row. That row is not new:
        // it must neither fail the check nor be reported as a new secret.
        var cut = OpenWriteOnly(FormWithSecrets(("OLD", "****"), ("stored-key", "****")));
        cut.FindAll("button[title='Replace']")[1].Click();
        cut.Find("input.secret-value-input").Change("replacement");

        Assert.True(await ValidateNewSecretsAsync(cut));
        Assert.Single(cut.FindAll(".secret-validation-error"));

        AddRow(cut, "NEW_KEY", "v");

        Assert.True(await ValidateNewSecretsAsync(cut));
        Assert.Single(cut.FindAll(".secret-validation-error"));
    }

    [Fact]
    public async Task ValidateNewSecrets_CollapsedSection_IsOpenedToShowTheReason()
    {
        var cut = OpenWriteOnly(FormWithSecrets(("OLD", "****")));
        cut.Find(".secrets-section-body button.btn-add-inline").Click();
        cut.Find(".secrets-section-header").Click();
        Assert.Empty(cut.FindAll(".secret-row"));

        Assert.False(await ValidateNewSecretsAsync(cut));

        Assert.Contains("Key is required.", cut.Find(".secret-validation-error").TextContent);
    }

    [Fact]
    public async Task SecretsWriteOnly_TypingTheMissingValue_ClearsTheMessageAndAddsTheSecret()
    {
        var form = FormWithSecrets(("OLD", "****"));
        var cut = OpenWriteOnly(form);
        AddRow(cut, "NEW", "");
        Assert.False(await ValidateNewSecretsAsync(cut));
        Assert.Equal(["OLD"], form.Secrets!.Keys);

        cut.Find("input.secret-value-input").Change("v");

        Assert.Empty(cut.FindAll(".secret-validation-error"));
        Assert.Equal("v", form.Secrets!["NEW"]);
    }
}
