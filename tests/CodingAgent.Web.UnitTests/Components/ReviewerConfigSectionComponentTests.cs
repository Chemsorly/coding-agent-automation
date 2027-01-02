using CodingAgent.Web.Ui;
using Bunit;
using Moq;
using Microsoft.AspNetCore.Components;
using CodingAgent.Api.Client;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit component tests for the ReviewerConfigSection component.
/// Covers rendering of reviewer configurations, add/edit/delete flows, and form validation.
/// </summary>
public class ReviewerConfigSectionComponentTests : BunitContext
{
    private readonly Mock<IUiSettingsClient> _mockStore;

    public ReviewerConfigSectionComponentTests()
    {
        _mockStore = new Mock<IUiSettingsClient>();
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ReviewerConfiguration>());
    }

    // ═══ Empty State ═══

    [Fact]
    public void Section_RendersHeader()
    {
        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        Assert.Contains(cut.FindAll("h2"), h => h.TextContent == "Reviewers");
    }

    [Fact]
    public void Section_WhenNoConfigs_ShowsEmptyMessage()
    {
        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        Assert.Contains("No reviewers yet", cut.Markup);
    }

    [Fact]
    public void Section_ShowsAddButton()
    {
        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        Assert.Contains("Add reviewer", cut.Markup);
    }

    [Fact]
    public void Section_WhileLoading_ShowsLoadingInsteadOfTheEmptyMessage()
    {
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<IReadOnlyList<ReviewerConfiguration>>().Task);

        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        Assert.Contains("Loading…", cut.Markup);
        Assert.DoesNotContain("No reviewers yet", cut.Markup);
        Assert.DoesNotContain("+ Add reviewer", cut.Markup);
    }

    // TODO [WARNING] This test does not wire OnShowStatus, so it does not record whether a failed first load reports a status (Requirement 3 says it must not; the section still does). Assert the chosen behaviour once the owner decides.
    [Fact]
    public void Section_WhenTheLoadFails_ShowsTheErrorInsteadOfTheEmptyMessage()
    {
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));

        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        Assert.Equal("Failed to load the reviewer configurations: boom", cut.Find("[data-testid='reviewer-configs-load-error']").TextContent);
        Assert.DoesNotContain("No reviewers yet", cut.Markup);
        Assert.DoesNotContain("+ Add reviewer", cut.Markup);
    }

    // ═══ Table Rendering ═══

    [Fact]
    public void Section_WithConfigs_ShowsTable()
    {
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ReviewerConfiguration>
            {
                new()
                {
                    Id = "rc-1",
                    DisplayName = "DotNet Reviewers",
                    MatchLabels = new[] { "dotnet", "csharp" },
                    Agents = new[] { new ReviewAgent { Name = "Correctness", Prompt = "Review for correctness" } },
                    Enabled = true,
                    ExecutionOrder = 1
                }
            });

        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        Assert.Contains("DotNet Reviewers", cut.Markup);
        Assert.Contains("dotnet", cut.Markup);
        Assert.Contains("csharp", cut.Markup);
        Assert.Contains("Correctness", cut.Markup);
    }

    [Fact]
    public void Section_WithGlobalConfig_ShowsGlobalBadge()
    {
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ReviewerConfiguration>
            {
                new()
                {
                    Id = "rc-global",
                    DisplayName = "Global Reviewer",
                    MatchLabels = Array.Empty<string>(),
                    Agents = new[] { new ReviewAgent { Name = "General", Prompt = "General review" } },
                    Enabled = true
                }
            });

        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        Assert.Contains("GLOBAL", cut.Markup);
        Assert.Contains("(all jobs)", cut.Markup);
    }

    [Fact]
    public void Section_ShowsEnabledStatus()
    {
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ReviewerConfiguration>
            {
                new()
                {
                    Id = "rc-1",
                    DisplayName = "Enabled Config",
                    MatchLabels = Array.Empty<string>(),
                    Agents = new[] { new ReviewAgent { Name = "Agent1", Prompt = "Prompt" } },
                    Enabled = true
                },
                new()
                {
                    Id = "rc-2",
                    DisplayName = "Disabled Config",
                    MatchLabels = Array.Empty<string>(),
                    Agents = new[] { new ReviewAgent { Name = "Agent2", Prompt = "Prompt" } },
                    Enabled = false
                }
            });

        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        // TODO: Assertions don't verify icon-to-row association — test would pass even if conditional logic were inverted
        Assert.NotNull(cut.Find("[data-icon=\"check-circle\"]"));
        Assert.NotNull(cut.Find("[data-icon=\"x-circle\"]"));
    }

    [Fact]
    public void Section_ShowsEditAndDeleteButtons()
    {
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ReviewerConfiguration>
            {
                new()
                {
                    Id = "rc-1",
                    DisplayName = "Test Config",
                    MatchLabels = Array.Empty<string>(),
                    Agents = new[] { new ReviewAgent { Name = "Agent", Prompt = "Prompt" } }
                }
            });

        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        Assert.Contains("Edit", cut.Markup);
        Assert.Contains("Delete", cut.Markup);
    }

    // ═══ Add Form ═══

    [Fact]
    public async Task Section_ClickAdd_ShowsForm()
    {
        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        var addBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Add reviewer"));
        await addBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Contains(cut.FindAll("h3"), h => h.TextContent == "Add reviewer");
        Assert.Contains("Display Name", cut.Markup);
        Assert.Contains("Match Labels", cut.Markup);
        Assert.Contains("Agent Name", cut.Markup);
        Assert.Contains("Agent Prompt", cut.Markup);
    }

    [Fact]
    public async Task Section_FormSave_WithEmptyName_ShowsError()
    {
        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        var addBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Add reviewer"));
        await addBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        var saveBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Save"));
        await saveBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Contains("Display Name is required", cut.Markup);
    }

    [Fact]
    public async Task Section_FormCancel_HidesForm()
    {
        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        var addBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Add reviewer"));
        await addBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Contains("Display Name", cut.Markup);

        var cancelBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Cancel"));
        await cancelBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.DoesNotContain("Display Name", cut.Markup);
    }

    // ═══ Save Flow ═══

    [Fact]
    public async Task Section_FormSave_CallsConfigClient()
    {
        _mockStore.Setup(s => s.SaveReviewerConfigAsync(It.IsAny<ReviewerConfiguration>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        var addBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Add reviewer"));
        await addBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        // Fill in the form
        var inputs = cut.FindAll("input[type='text']");
        await inputs[0].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "My Reviewer" }); // DisplayName

        // Fill agent name and prompt
        var allTextInputs = cut.FindAll("input[type='text']");
        await allTextInputs[2].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "Agent1" }); // Agent Name

        var textareas = cut.FindAll("textarea");
        await textareas[0].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "Review prompt" }); // Agent Prompt

        var saveBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Save"));
        await saveBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        _mockStore.Verify(s => s.SaveReviewerConfigAsync(It.IsAny<ReviewerConfiguration>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Section_FormSave_InvokesOnShowStatus()
    {
        _mockStore.Setup(s => s.SaveReviewerConfigAsync(It.IsAny<ReviewerConfiguration>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        (string Message, bool IsError) status = default;
        var cut = Render<ReviewerConfigSection>(p => p
            .Add(s => s.ConfigClient, _mockStore.Object)
            .Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string, bool)>(this, v => status = v)));

        var addBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Add reviewer"));
        await addBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        // Fill form
        var inputs = cut.FindAll("input[type='text']");
        await inputs[0].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "My Reviewer" });
        var allTextInputs = cut.FindAll("input[type='text']");
        await allTextInputs[2].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "Agent1" });
        var textareas = cut.FindAll("textarea");
        await textareas[0].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "Review prompt" });

        var saveBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Save"));
        await saveBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Contains("saved", status.Message);
        Assert.False(status.IsError);
    }

    // ═══ Edit Flow ═══

    [Theory]
    [InlineData(null, "Correctness", "Review this.", "Display Name is required.")]
    [InlineData("Stored", null, "Review this.", "Agent #1: Name is required.")]
    [InlineData("Stored", "Correctness", null, "Agent #1 (Correctness): Prompt is required.")]
    public async Task Section_FormSave_OfAStoredReviewerWithANullText_ShowsTheRuleMessage(
        string? displayName, string? agentName, string? prompt, string expected)
    {
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ReviewerConfiguration>
            {
                new()
                {
                    Id = "rc-1",
                    DisplayName = displayName!,
                    Agents = new[] { new ReviewAgent { Name = agentName!, Prompt = prompt! } }
                }
            });
        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        await cut.Find("button.btn-edit").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        await cut.Find("button.btn-save").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Equal(expected, cut.Find(".provider-form .status-error").TextContent);
        _mockStore.Verify(s => s.SaveReviewerConfigAsync(It.IsAny<ReviewerConfiguration>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Section_FormSave_SavesTheTextsTrimmed()
    {
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ReviewerConfiguration>
            {
                new()
                {
                    Id = "rc-1",
                    DisplayName = "  Stored  ",
                    Agents = new[] { new ReviewAgent { Name = " Correctness ", Prompt = " Review this. " } }
                }
            });
        ReviewerConfiguration? saved = null;
        _mockStore.Setup(s => s.SaveReviewerConfigAsync(It.IsAny<ReviewerConfiguration>(), It.IsAny<CancellationToken>()))
            .Callback<ReviewerConfiguration, CancellationToken>((config, _) => saved = config)
            .Returns(Task.CompletedTask);
        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        await cut.Find("button.btn-edit").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        await cut.Find("button.btn-save").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.NotNull(saved);
        Assert.Equal("rc-1", saved.Id);
        Assert.Equal("Stored", saved.DisplayName);
        Assert.Equal(new ReviewAgent { Name = "Correctness", Prompt = "Review this." }, Assert.Single(saved.Agents));
    }

    // ═══ Delete Flow ═══

    [Fact]
    public async Task Section_ClickDelete_ShowsConfirmation()
    {
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ReviewerConfiguration>
            {
                new()
                {
                    Id = "rc-1",
                    DisplayName = "To Delete",
                    MatchLabels = Array.Empty<string>(),
                    Agents = new[] { new ReviewAgent { Name = "Agent", Prompt = "Prompt" } }
                }
            });

        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        var deleteBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Delete"));
        await deleteBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Contains("Delete reviewer configuration", cut.Markup);
        Assert.Contains("To Delete", cut.Markup);
    }

    [Fact]
    public async Task Section_ConfirmDelete_CallsConfigClient()
    {
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ReviewerConfiguration>
            {
                new()
                {
                    Id = "rc-1",
                    DisplayName = "To Delete",
                    MatchLabels = Array.Empty<string>(),
                    Agents = new[] { new ReviewAgent { Name = "Agent", Prompt = "Prompt" } }
                }
            });
        _mockStore.Setup(s => s.DeleteReviewerConfigAsync("rc-1", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        // Click Delete to show confirmation
        var deleteBtn = cut.FindAll("button").First(b => b.TextContent.Trim() == "Delete");
        await deleteBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        // Click Confirm Delete
        var confirmBtn = cut.FindAll("button.btn-delete").Last();
        await confirmBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        _mockStore.Verify(s => s.DeleteReviewerConfigAsync("rc-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    // ═══ Error Handling ═══

    [Fact]
    public async Task Section_WhenAReloadAfterADeleteFails_KeepsTheListAndReportsThroughOnShowStatus()
    {
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ReviewerConfiguration>
            {
                new()
                {
                    Id = "rc-1",
                    DisplayName = "To Delete",
                    MatchLabels = Array.Empty<string>(),
                    Agents = new[] { new ReviewAgent { Name = "Agent", Prompt = "Prompt" } }
                }
            });
        _mockStore.Setup(s => s.DeleteReviewerConfigAsync("rc-1", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var statuses = new List<(string Message, bool IsError)>();
        var cut = Render<ReviewerConfigSection>(p => p
            .Add(s => s.ConfigClient, _mockStore.Object)
            .Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string, bool)>(this, v => statuses.Add(v))));
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));

        var deleteBtn = cut.FindAll("button").First(b => b.TextContent.Trim() == "Delete");
        await deleteBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        var confirmBtn = cut.FindAll("button.btn-delete").Last();
        await confirmBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Contains(("Failed to load reviewer configs: boom", true), statuses);
        Assert.Contains("To Delete", cut.Markup);
        Assert.Empty(cut.FindAll("[data-testid='reviewer-configs-load-error']"));
    }

    [Fact]
    public async Task Section_LoadFails_InvokesOnShowStatus()
    {
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("disk error"));

        (string Message, bool IsError) status = default;
        var cut = Render<ReviewerConfigSection>(p => p
            .Add(s => s.ConfigClient, _mockStore.Object)
            .Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string, bool)>(this, v => status = v)));

        Assert.Contains("Failed to load", status.Message);
        Assert.True(status.IsError);
    }

    // ═══ Pending save, delete cancel, late results and reset ═══

    [Fact]
    public async Task Section_WhileASaveIsPending_DisablesSaveAndIgnoresASecondDispatch()
    {
        var pending = new TaskCompletionSource();
        _mockStore.Setup(s => s.SaveReviewerConfigAsync(It.IsAny<ReviewerConfiguration>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        await ConfigSectionTestSupport.PendingSaveDisablesSaveAndBlocksASecondDispatch(
            cut, FillValidForm, () => pending.SetResult());

        _mockStore.Verify(s => s.SaveReviewerConfigAsync(It.IsAny<ReviewerConfiguration>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Section_WhenASaveFails_SaveIsEnabledAgainAndAnotherSaveCanBeSent()
    {
        var pending = new TaskCompletionSource();
        _mockStore.Setup(s => s.SaveReviewerConfigAsync(It.IsAny<ReviewerConfiguration>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        await ConfigSectionTestSupport.SaveFailureReleasesTheGuardAndAllowsAnotherSave(
            cut, FillValidForm, () => pending.SetException(new HttpRequestException("boom")));

        _mockStore.Verify(s => s.SaveReviewerConfigAsync(It.IsAny<ReviewerConfiguration>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Section_WhenADeleteFails_ClosesTheConfirmationAndReportsTheError()
    {
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ReviewerConfiguration>
            {
                new()
                {
                    Id = "rc-1",
                    DisplayName = "To Delete",
                    Agents = new[] { new ReviewAgent { Name = "Agent", Prompt = "Prompt" } }
                }
            });
        var pending = new TaskCompletionSource();
        _mockStore.Setup(s => s.DeleteReviewerConfigAsync("rc-1", It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var statuses = new List<(string Message, bool IsError)>();
        var cut = Render<ReviewerConfigSection>(p => p
            .Add(s => s.ConfigClient, _mockStore.Object)
            .Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string, bool)>(this, v => statuses.Add(v))));

        await ConfigSectionTestSupport.DeleteFirstRowAndConfirmWhilePending(
            cut, () => pending.SetException(new HttpRequestException("boom")));

        ConfigSectionTestSupport.AssertDeleteFailedAndConfirmationClosed(cut, statuses, "To Delete");
    }

    [Fact]
    public void Section_CancelDeleteConfirmation_HidesItAndSendsNoRequest()
    {
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ReviewerConfiguration>
            {
                new()
                {
                    Id = "rc-1",
                    DisplayName = "To Keep",
                    Agents = new[] { new ReviewAgent { Name = "Agent", Prompt = "Prompt" } }
                }
            });
        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        ConfigSectionTestSupport.CancelDeleteConfirmation(cut);

        _mockStore.Verify(s => s.DeleteReviewerConfigAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Section_WhenASaveFinishesAfterAnotherEntryOpened_ThatEntryStaysOpen()
    {
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ReviewerConfiguration>
            {
                Reviewer("rc-1", "First"),
                Reviewer("rc-2", "Second")
            });
        var pending = new TaskCompletionSource();
        var saved = new List<ReviewerConfiguration>();
        _mockStore.Setup(s => s.SaveReviewerConfigAsync(It.IsAny<ReviewerConfiguration>(), It.IsAny<CancellationToken>()))
            .Callback<ReviewerConfiguration, CancellationToken>((config, _) => saved.Add(config))
            .Returns(pending.Task);
        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        await ConfigSectionTestSupport.SaveEndingAfterCancelAndAnotherEntryOpened(
            cut, () => pending.SetResult(), "Second");

        Assert.Equal("rc-1", Assert.Single(saved).Id);
    }

    [Fact]
    public async Task Section_WhenASaveFailsAfterAnotherEntryOpened_ReportsItWithoutMarkingThatEntry()
    {
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ReviewerConfiguration>
            {
                Reviewer("rc-1", "First"),
                Reviewer("rc-2", "Second")
            });
        var pending = new TaskCompletionSource();
        _mockStore.Setup(s => s.SaveReviewerConfigAsync(It.IsAny<ReviewerConfiguration>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var statuses = new List<(string Message, bool IsError)>();
        var cut = Render<ReviewerConfigSection>(p => p
            .Add(s => s.ConfigClient, _mockStore.Object)
            .Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string, bool)>(this, v => statuses.Add(v))));

        await ConfigSectionTestSupport.SaveEndingAfterCancelAndAnotherEntryOpened(
            cut, () => pending.SetException(new HttpRequestException("boom")), "Second");

        Assert.Contains(("First: Failed to save: boom", true), statuses);
    }

    [Fact]
    public async Task Section_WhenASaveFailsAfterCancel_ReportsItWithNoFormOpen()
    {
        _mockStore.Setup(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ReviewerConfiguration>
            {
                Reviewer("rc-1", "First")
            });
        var pending = new TaskCompletionSource();
        _mockStore.Setup(s => s.SaveReviewerConfigAsync(It.IsAny<ReviewerConfiguration>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var statuses = new List<(string Message, bool IsError)>();
        var cut = Render<ReviewerConfigSection>(p => p
            .Add(s => s.ConfigClient, _mockStore.Object)
            .Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string, bool)>(this, v => statuses.Add(v))));

        await ConfigSectionTestSupport.SaveEndingAfterCancelWithoutAnotherEntryOpened(
            cut, () => pending.SetException(new HttpRequestException("boom")));

        Assert.Contains(("First: Failed to save: boom", true), statuses);
    }

    [Fact]
    public async Task Section_FormSave_SavesMatchLabelsTrimmedWithoutEmptyEntries()
    {
        ReviewerConfiguration? saved = null;
        _mockStore.Setup(s => s.SaveReviewerConfigAsync(It.IsAny<ReviewerConfiguration>(), It.IsAny<CancellationToken>()))
            .Callback<ReviewerConfiguration, CancellationToken>((config, _) => saved = config)
            .Returns(Task.CompletedTask);
        var cut = Render<ReviewerConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));
        cut.Find("button.btn-add").Click();
        cut.FindAll(".provider-form input[type='text']")[0].Change("My Reviewer");
        cut.FindAll(".provider-form input[type='text']")[1].Change(" dotnet , , csharp ");
        cut.FindAll(".provider-form input[type='text']")[2].Change("Agent1");
        cut.Find(".provider-form textarea").Change("Review prompt");

        await cut.Find("button.btn-save").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Equal(["dotnet", "csharp"], saved!.MatchLabels);
    }

    [Fact]
    public void Section_ResetToDefaults_ResetsClosesTheConfirmationAndReloads()
    {
        _mockStore.Setup(s => s.ResetReviewerConfigsToDefaultAsync(It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var statuses = new List<(string Message, bool IsError)>();
        var cut = Render<ReviewerConfigSection>(p => p
            .Add(s => s.ConfigClient, _mockStore.Object)
            .Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string, bool)>(this, v => statuses.Add(v))));

        cut.Find("button.btn-revert").Click();
        cut.Find(".agent-detail-confirm .btn-delete").Click();

        Assert.Contains(("Reviewer configurations reset to defaults.", false), statuses);
        Assert.Empty(cut.FindAll(".agent-detail-confirm"));
        _mockStore.Verify(s => s.ResetReviewerConfigsToDefaultAsync(It.IsAny<CancellationToken>()), Times.Once);
        _mockStore.Verify(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public void Section_ResetToDefaultsFails_ReportsTheErrorAndKeepsTheConfirmation()
    {
        _mockStore.Setup(s => s.ResetReviewerConfigsToDefaultAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));
        var statuses = new List<(string Message, bool IsError)>();
        var cut = Render<ReviewerConfigSection>(p => p
            .Add(s => s.ConfigClient, _mockStore.Object)
            .Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string, bool)>(this, v => statuses.Add(v))));

        cut.Find("button.btn-revert").Click();
        cut.Find(".agent-detail-confirm .btn-delete").Click();

        Assert.Contains(("Failed to reset: boom", true), statuses);
        Assert.Single(cut.FindAll(".agent-detail-confirm"));
        _mockStore.Verify(s => s.GetReviewerConfigsAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    private static ReviewerConfiguration Reviewer(string id, string name) => new()
    {
        Id = id,
        DisplayName = name,
        Agents = new[] { new ReviewAgent { Name = "Agent", Prompt = "Prompt" } }
    };

    private static void FillValidForm(IRenderedComponent<ReviewerConfigSection> cut)
    {
        cut.FindAll(".provider-form input[type='text']")[0].Change("My Reviewer");
        cut.FindAll(".provider-form input[type='text']")[2].Change("Agent1");
        cut.Find(".provider-form textarea").Change("Review prompt");
    }
}
