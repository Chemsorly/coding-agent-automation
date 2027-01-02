using CodingAgent.Web.Ui;
using Bunit;
using Moq;
using Microsoft.AspNetCore.Components;
using CodingAgent.Api.Client;
using CodingAgent.Web.Components.Pages;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// bUnit component tests for the QualityGateConfigSection component.
/// Covers rendering of quality gate configurations, add/edit/delete flows, and form validation.
/// </summary>
public class QualityGateConfigSectionComponentTests : BunitContext
{
    private readonly Mock<IUiSettingsClient> _mockStore;

    public QualityGateConfigSectionComponentTests()
    {
        _mockStore = new Mock<IUiSettingsClient>();
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<QualityGateConfiguration>());
    }

    // ═══ Empty State ═══

    [Fact]
    public void Section_RendersHeader()
    {
        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        Assert.Contains(cut.FindAll("h2"), h => h.TextContent == "Quality gates");
    }

    [Fact]
    public void Section_WhenNoConfigs_ShowsEmptyMessage()
    {
        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        Assert.Contains("No quality gates yet", cut.Markup);
    }

    [Fact]
    public void Section_ShowsAddButton()
    {
        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        Assert.Contains("Add quality gate", cut.Markup);
    }

    [Fact]
    public void Section_WhileLoading_ShowsLoadingInsteadOfTheEmptyMessage()
    {
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .Returns(new TaskCompletionSource<IReadOnlyList<QualityGateConfiguration>>().Task);

        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        Assert.Contains("Loading…", cut.Markup);
        Assert.DoesNotContain("No quality gates yet", cut.Markup);
        Assert.DoesNotContain("+ Add quality gate", cut.Markup);
    }

    // TODO [WARNING] This test does not wire OnShowStatus, so it does not record whether a failed first load reports a status (Requirement 3 says it must not; the section still does). Assert the chosen behaviour once the owner decides.
    [Fact]
    public void Section_WhenTheLoadFails_ShowsTheErrorInsteadOfTheEmptyMessage()
    {
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));

        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        Assert.Equal("Failed to load the quality gate configurations: boom", cut.Find("[data-testid='quality-gate-configs-load-error']").TextContent);
        Assert.DoesNotContain("No quality gates yet", cut.Markup);
        Assert.DoesNotContain("+ Add quality gate", cut.Markup);
    }

    // ═══ Table Rendering ═══

    [Fact]
    public void Section_WithConfigs_ShowsTable()
    {
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<QualityGateConfiguration>
            {
                new()
                {
                    Id = "qgc-1",
                    DisplayName = ".NET Quality Gates",
                    MatchLabels = new[] { "dotnet" },
                    CompilationCommand = "dotnet",
                    CompilationArguments = new[] { "build", "--no-restore" },
                    TestCommand = "dotnet",
                    TestArguments = new[] { "test", "--no-restore" },
                    Enabled = true,
                    ExecutionOrder = 1
                }
            });

        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        Assert.Contains(".NET Quality Gates", cut.Markup);
        Assert.Contains("dotnet", cut.Markup);
    }

    [Fact]
    public void Section_WithGlobalConfig_ShowsGlobalBadge()
    {
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<QualityGateConfiguration>
            {
                new()
                {
                    Id = "qgc-global",
                    DisplayName = "Global QG",
                    MatchLabels = Array.Empty<string>(),
                    CompilationCommand = "make",
                    Enabled = true
                }
            });

        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        Assert.Contains("GLOBAL", cut.Markup);
        Assert.Contains("(all jobs)", cut.Markup);
    }

    [Fact]
    public void Section_ShowsEnabledStatus()
    {
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<QualityGateConfiguration>
            {
                new()
                {
                    Id = "qgc-1",
                    DisplayName = "Enabled",
                    CompilationCommand = "dotnet",
                    Enabled = true
                },
                new()
                {
                    Id = "qgc-2",
                    DisplayName = "Disabled",
                    CompilationCommand = "dotnet",
                    Enabled = false
                }
            });

        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        // TODO: Assertions don't verify icon-to-row association — test would pass even if conditional logic were inverted. Scope assertions to each row's markup.
        Assert.Contains("data-icon=\"check-circle\"", cut.Markup);
        Assert.Contains("data-icon=\"x-circle\"", cut.Markup);
    }

    [Fact]
    public void Section_ShowsEditAndDeleteButtons()
    {
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<QualityGateConfiguration>
            {
                new()
                {
                    Id = "qgc-1",
                    DisplayName = "Test QGC",
                    CompilationCommand = "dotnet",
                    Enabled = true
                }
            });

        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        Assert.Contains("Edit", cut.Markup);
        Assert.Contains("Delete", cut.Markup);
    }

    // ═══ Add Form ═══

    [Fact]
    public async Task Section_ClickAdd_ShowsForm()
    {
        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        var addBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Add quality gate"));
        await addBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Contains(cut.FindAll("h3"), h => h.TextContent == "Add quality gate");
        Assert.Contains("Display Name", cut.Markup);
        Assert.Contains("Compilation Command", cut.Markup);
        Assert.Contains("Test Command", cut.Markup);
    }

    [Fact]
    public async Task Section_FormSave_WithEmptyName_ShowsError()
    {
        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        var addBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Add quality gate"));
        await addBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        var saveBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Save"));
        await saveBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Contains("Display Name is required", cut.Markup);
    }

    [Fact]
    public async Task Section_FormSave_WithNoCommands_ShowsError()
    {
        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        var addBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Add quality gate"));
        await addBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        // Fill display name but leave commands empty
        var inputs = cut.FindAll("input[type='text']");
        await inputs[0].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "My QGC" });

        var saveBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Save"));
        await saveBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Contains("At least one of Compilation Command or Test Command must be specified", cut.Markup);
    }

    [Fact]
    public async Task Section_FormCancel_HidesForm()
    {
        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        var addBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Add quality gate"));
        await addBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Contains("Display Name", cut.Markup);

        var cancelBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Cancel"));
        await cancelBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        // Form should be hidden — the "Create" heading should be gone
        Assert.DoesNotContain("Compilation Command", cut.Markup);
    }

    // ═══ Save Flow ═══

    [Fact]
    public async Task Section_FormSave_CallsConfigClient()
    {
        _mockStore.Setup(s => s.SaveQualityGateConfigAsync(It.IsAny<QualityGateConfiguration>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        var addBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Add quality gate"));
        await addBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        // Fill in the form — re-find elements after each change to avoid stale references
        var inputs = cut.FindAll("input[type='text']");
        await inputs[0].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "My QGC" }); // DisplayName

        inputs = cut.FindAll("input[type='text']");
        await inputs[2].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "dotnet" }); // CompilationCommand

        inputs = cut.FindAll("input[type='text']");
        await inputs[3].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "build" }); // CompilationArguments

        var saveBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Save"));
        await saveBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        _mockStore.Verify(s => s.SaveQualityGateConfigAsync(It.IsAny<QualityGateConfiguration>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Section_FormSave_InvokesOnShowStatus()
    {
        _mockStore.Setup(s => s.SaveQualityGateConfigAsync(It.IsAny<QualityGateConfiguration>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        (string Message, bool IsError) status = default;
        var cut = Render<QualityGateConfigSection>(p => p
            .Add(s => s.ConfigClient, _mockStore.Object)
            .Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string, bool)>(this, v => status = v)));

        var addBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Add quality gate"));
        await addBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        var inputs = cut.FindAll("input[type='text']");
        await inputs[0].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "My QGC" });

        inputs = cut.FindAll("input[type='text']");
        await inputs[2].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "dotnet" });

        inputs = cut.FindAll("input[type='text']");
        await inputs[3].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "build" });

        var saveBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Save"));
        await saveBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Contains("saved", status.Message);
        Assert.False(status.IsError);
    }

    // ═══ Delete Flow ═══

    [Fact]
    public async Task Section_ClickDelete_ShowsConfirmation()
    {
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<QualityGateConfiguration>
            {
                new()
                {
                    Id = "qgc-1",
                    DisplayName = "To Delete",
                    CompilationCommand = "dotnet",
                    Enabled = true
                }
            });

        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        var deleteBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Delete"));
        await deleteBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Contains("Delete quality gate configuration", cut.Markup);
        Assert.Contains("To Delete", cut.Markup);
    }

    [Fact]
    public async Task Section_ConfirmDelete_CallsConfigClient()
    {
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<QualityGateConfiguration>
            {
                new()
                {
                    Id = "qgc-1",
                    DisplayName = "To Delete",
                    CompilationCommand = "dotnet",
                    Enabled = true
                }
            });
        _mockStore.Setup(s => s.DeleteQualityGateConfigAsync("qgc-1", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        // Click Delete to show confirmation
        var deleteBtn = cut.FindAll("button").First(b => b.TextContent.Trim() == "Delete");
        await deleteBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        // Click Confirm Delete
        var confirmBtn = cut.FindAll("button.btn-delete").Last();
        await confirmBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        _mockStore.Verify(s => s.DeleteQualityGateConfigAsync("qgc-1", It.IsAny<CancellationToken>()), Times.Once);
    }

    // ═══ Error Handling ═══

    [Fact]
    public async Task Section_LoadFails_InvokesOnShowStatus()
    {
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("disk error"));

        (string Message, bool IsError) status = default;
        var cut = Render<QualityGateConfigSection>(p => p
            .Add(s => s.ConfigClient, _mockStore.Object)
            .Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string, bool)>(this, v => status = v)));

        Assert.Contains("Failed to load", status.Message);
        Assert.True(status.IsError);
    }

    [Fact]
    public async Task Section_WhenAReloadAfterADeleteFails_KeepsTheListAndReportsThroughOnShowStatus()
    {
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<QualityGateConfiguration>
            {
                new()
                {
                    Id = "qgc-1",
                    DisplayName = "To Delete",
                    CompilationCommand = "dotnet",
                    Enabled = true
                }
            });
        _mockStore.Setup(s => s.DeleteQualityGateConfigAsync("qgc-1", It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var statuses = new List<(string Message, bool IsError)>();
        var cut = Render<QualityGateConfigSection>(p => p
            .Add(s => s.ConfigClient, _mockStore.Object)
            .Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string, bool)>(this, v => statuses.Add(v))));
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));

        var deleteBtn = cut.FindAll("button").First(b => b.TextContent.Trim() == "Delete");
        await deleteBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());
        var confirmBtn = cut.FindAll("button.btn-delete").Last();
        await confirmBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Contains(("Failed to load QGCs: boom", true), statuses);
        Assert.Contains("To Delete", cut.Markup);
        Assert.Empty(cut.FindAll("[data-testid='quality-gate-configs-load-error']"));
    }

    [Fact]
    public async Task Section_SaveFails_ShowsFormError()
    {
        _mockStore.Setup(s => s.SaveQualityGateConfigAsync(It.IsAny<QualityGateConfiguration>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("write error"));

        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        var addBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Add quality gate"));
        await addBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        var inputs = cut.FindAll("input[type='text']");
        await inputs[0].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "My QGC" });

        inputs = cut.FindAll("input[type='text']");
        await inputs[2].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "dotnet" });

        inputs = cut.FindAll("input[type='text']");
        await inputs[3].ChangeAsync(new Microsoft.AspNetCore.Components.ChangeEventArgs { Value = "build" });

        var saveBtn = cut.FindAll("button").First(b => b.TextContent.Contains("Save"));
        await saveBtn.ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Contains("write error", cut.Markup);
    }

    // ═══ Table Headers ═══

    [Fact]
    public void Section_WithConfigs_ShowsTableHeaders()
    {
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<QualityGateConfiguration>
            {
                new()
                {
                    Id = "qgc-1",
                    DisplayName = "Test",
                    CompilationCommand = "dotnet",
                    Enabled = true
                }
            });

        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        Assert.Contains("Display Name", cut.Markup);
        Assert.Contains("Match Labels", cut.Markup);
        Assert.Contains("Commands", cut.Markup);
        Assert.Contains("Enabled", cut.Markup);
        Assert.Contains("Order", cut.Markup);
        Assert.Contains("Actions", cut.Markup);
    }

    // ═══ Pending save, delete cancel and late results ═══

    [Fact]
    public async Task Section_WhileASaveIsPending_DisablesSaveAndIgnoresASecondDispatch()
    {
        var pending = new TaskCompletionSource();
        _mockStore.Setup(s => s.SaveQualityGateConfigAsync(It.IsAny<QualityGateConfiguration>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        await ConfigSectionTestSupport.PendingSaveDisablesSaveAndBlocksASecondDispatch(
            cut, FillValidForm, () => pending.SetResult());

        _mockStore.Verify(s => s.SaveQualityGateConfigAsync(It.IsAny<QualityGateConfiguration>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Section_WhenASaveFails_SaveIsEnabledAgainAndAnotherSaveCanBeSent()
    {
        var pending = new TaskCompletionSource();
        _mockStore.Setup(s => s.SaveQualityGateConfigAsync(It.IsAny<QualityGateConfiguration>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        await ConfigSectionTestSupport.SaveFailureReleasesTheGuardAndAllowsAnotherSave(
            cut, FillValidForm, () => pending.SetException(new HttpRequestException("boom")));

        _mockStore.Verify(s => s.SaveQualityGateConfigAsync(It.IsAny<QualityGateConfiguration>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Fact]
    public async Task Section_WhenADeleteFails_ClosesTheConfirmationAndReportsTheError()
    {
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<QualityGateConfiguration>
            {
                new() { Id = "qgc-1", DisplayName = "To Delete", CompilationCommand = "dotnet", Enabled = true }
            });
        var pending = new TaskCompletionSource();
        _mockStore.Setup(s => s.DeleteQualityGateConfigAsync("qgc-1", It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var statuses = new List<(string Message, bool IsError)>();
        var cut = Render<QualityGateConfigSection>(p => p
            .Add(s => s.ConfigClient, _mockStore.Object)
            .Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string, bool)>(this, v => statuses.Add(v))));

        await ConfigSectionTestSupport.DeleteFirstRowAndConfirmWhilePending(
            cut, () => pending.SetException(new HttpRequestException("boom")));

        ConfigSectionTestSupport.AssertDeleteFailedAndConfirmationClosed(cut, statuses, "To Delete");
    }

    [Fact]
    public void Section_CancelDeleteConfirmation_HidesItAndSendsNoRequest()
    {
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<QualityGateConfiguration>
            {
                new() { Id = "qgc-1", DisplayName = "To Keep", CompilationCommand = "dotnet", Enabled = true }
            });
        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        ConfigSectionTestSupport.CancelDeleteConfirmation(cut);

        _mockStore.Verify(s => s.DeleteQualityGateConfigAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Section_WhenASaveFinishesAfterAnotherEntryOpened_ThatEntryStaysOpen()
    {
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<QualityGateConfiguration>
            {
                new() { Id = "qgc-1", DisplayName = "First", CompilationCommand = "dotnet", Enabled = true },
                new() { Id = "qgc-2", DisplayName = "Second", CompilationCommand = "dotnet", Enabled = true }
            });
        var pending = new TaskCompletionSource();
        var saved = new List<QualityGateConfiguration>();
        _mockStore.Setup(s => s.SaveQualityGateConfigAsync(It.IsAny<QualityGateConfiguration>(), It.IsAny<CancellationToken>()))
            .Callback<QualityGateConfiguration, CancellationToken>((config, _) => saved.Add(config))
            .Returns(pending.Task);
        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));

        await ConfigSectionTestSupport.SaveEndingAfterCancelAndAnotherEntryOpened(
            cut, () => pending.SetResult(), "Second");

        Assert.Equal("qgc-1", Assert.Single(saved).Id);
    }

    [Fact]
    public async Task Section_WhenASaveFailsAfterAnotherEntryOpened_ReportsItWithoutMarkingThatEntry()
    {
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<QualityGateConfiguration>
            {
                new() { Id = "qgc-1", DisplayName = "First", CompilationCommand = "dotnet", Enabled = true },
                new() { Id = "qgc-2", DisplayName = "Second", CompilationCommand = "dotnet", Enabled = true }
            });
        var pending = new TaskCompletionSource();
        _mockStore.Setup(s => s.SaveQualityGateConfigAsync(It.IsAny<QualityGateConfiguration>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var statuses = new List<(string Message, bool IsError)>();
        var cut = Render<QualityGateConfigSection>(p => p
            .Add(s => s.ConfigClient, _mockStore.Object)
            .Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string, bool)>(this, v => statuses.Add(v))));

        await ConfigSectionTestSupport.SaveEndingAfterCancelAndAnotherEntryOpened(
            cut, () => pending.SetException(new HttpRequestException("boom")), "Second");

        Assert.Contains(("First: Failed to save: boom", true), statuses);
    }

    [Fact]
    public async Task Section_WhenASaveFailsAfterCancel_ReportsItWithNoFormOpen()
    {
        _mockStore.Setup(s => s.GetQualityGateConfigsAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<QualityGateConfiguration>
            {
                new() { Id = "qgc-1", DisplayName = "First", CompilationCommand = "dotnet", Enabled = true }
            });
        var pending = new TaskCompletionSource();
        _mockStore.Setup(s => s.SaveQualityGateConfigAsync(It.IsAny<QualityGateConfiguration>(), It.IsAny<CancellationToken>()))
            .Returns(pending.Task);
        var statuses = new List<(string Message, bool IsError)>();
        var cut = Render<QualityGateConfigSection>(p => p
            .Add(s => s.ConfigClient, _mockStore.Object)
            .Add(s => s.OnShowStatus, EventCallback.Factory.Create<(string, bool)>(this, v => statuses.Add(v))));

        await ConfigSectionTestSupport.SaveEndingAfterCancelWithoutAnotherEntryOpened(
            cut, () => pending.SetException(new HttpRequestException("boom")));

        Assert.Contains(("First: Failed to save: boom", true), statuses);
    }

    [Fact]
    public async Task Section_FormSave_SavesMatchLabelsTrimmedWithoutEmptyEntries()
    {
        QualityGateConfiguration? saved = null;
        _mockStore.Setup(s => s.SaveQualityGateConfigAsync(It.IsAny<QualityGateConfiguration>(), It.IsAny<CancellationToken>()))
            .Callback<QualityGateConfiguration, CancellationToken>((config, _) => saved = config)
            .Returns(Task.CompletedTask);
        var cut = Render<QualityGateConfigSection>(p => p.Add(s => s.ConfigClient, _mockStore.Object));
        cut.Find("button.btn-add").Click();
        cut.FindAll(".provider-form input[type='text']")[0].Change("My QGC");
        cut.FindAll(".provider-form input[type='text']")[1].Change(" dotnet , , csharp ");
        cut.FindAll(".provider-form input[type='text']")[2].Change("dotnet");

        await cut.Find("button.btn-save").ClickAsync(new Microsoft.AspNetCore.Components.Web.MouseEventArgs());

        Assert.Equal(["dotnet", "csharp"], saved!.MatchLabels);
    }

    private static void FillValidForm(IRenderedComponent<QualityGateConfigSection> cut)
    {
        cut.FindAll(".provider-form input[type='text']")[0].Change("My QGC");
        cut.FindAll(".provider-form input[type='text']")[2].Change("dotnet");
    }
}
