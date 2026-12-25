using Bunit;
using CodingAgent.Web.Components.Pages;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.JSInterop;
using Moq;

namespace CodingAgent.Web.UnitTests.Components;

public class OnboardingChecklistComponentTests : BunitContext
{
    private readonly Mock<IJSRuntime> _mockJs = new();

    public OnboardingChecklistComponentTests()
    {
        Services.AddSingleton<IJSRuntime>(_mockJs.Object);
    }

    [Fact]
    public void Checklist_RendersWhenIncomplete()
    {
        var cut = Render<OnboardingChecklist>(p => p
            .Add(s => s.HasTemplate, false)
            .Add(s => s.IsLoopActive, false)
            .Add(s => s.OnAddRepository, EventCallback.Empty));

        Assert.Contains("Getting Started", cut.Markup);
        Assert.Contains("Add a repository", cut.Markup);
        Assert.DoesNotContain("Create a Project", cut.Markup);
        Assert.DoesNotContain("Register an Agent", cut.Markup);
        Assert.Contains("Start the pipeline loop", cut.Markup);
    }

    [Fact]
    public void Checklist_HidesWhenAllComplete()
    {
        var cut = Render<OnboardingChecklist>(p => p
            .Add(s => s.HasTemplate, true)
            .Add(s => s.IsLoopActive, true)
            .Add(s => s.OnAddRepository, EventCallback.Empty));

        Assert.DoesNotContain("Getting Started", cut.Markup);
    }

    [Fact]
    public void Checklist_ShowsCheckmarkForCompletedSteps()
    {
        var cut = Render<OnboardingChecklist>(p => p
            .Add(s => s.HasTemplate, true)
            .Add(s => s.IsLoopActive, false)
            .Add(s => s.OnAddRepository, EventCallback.Empty));

        var steps = cut.FindAll(".onboarding-steps li");
        Assert.Equal(2, steps.Count);
        Assert.Contains("step-complete", steps[0].ClassName);
        Assert.DoesNotContain("step-complete", steps[1].ClassName ?? "");
    }

    [Fact]
    public void Checklist_AddRepository_OpensTheForm()
    {
        var opened = 0;
        var cut = Render<OnboardingChecklist>(p => p
            .Add(s => s.HasTemplate, false)
            .Add(s => s.IsLoopActive, false)
            .Add(s => s.OnAddRepository, () => opened++));

        var link = Assert.Single(cut.FindAll(".onboarding-steps a[href]"));
        Assert.Equal("pipelines", link.GetAttribute("href"));
        link.Click();

        Assert.Equal(1, opened);
    }

    [Fact]
    public void Checklist_DismissButtonHidesChecklist()
    {
        var cut = Render<OnboardingChecklist>(p => p
            .Add(s => s.HasTemplate, false)
            .Add(s => s.IsLoopActive, false)
            .Add(s => s.OnAddRepository, EventCallback.Empty));

        Assert.Contains("Getting Started", cut.Markup);

        cut.Find(".onboarding-dismiss").Click();

        Assert.DoesNotContain("Getting Started", cut.Markup);
    }

    [Fact]
    public void Checklist_HiddenWhenDismissedViaLocalStorage()
    {
        _mockJs.Setup(j => j.InvokeAsync<string?>("localStorageGet", It.IsAny<CancellationToken>(), It.IsAny<object[]>()))
            .ReturnsAsync("true");

        var cut = Render<OnboardingChecklist>(p => p
            .Add(s => s.HasTemplate, false)
            .Add(s => s.IsLoopActive, false)
            .Add(s => s.OnAddRepository, EventCallback.Empty));

        // After OnAfterRenderAsync runs, component should be hidden
        cut.WaitForState(() => !cut.Markup.Contains("Getting Started"), TimeSpan.FromSeconds(1));
        Assert.DoesNotContain("Getting Started", cut.Markup);
    }

    [Theory]
    [InlineData(0, 0, false, false)]
    [InlineData(1, 50, true, false)]
    [InlineData(1, 50, false, true)]
    public void Checklist_ShowsTheProgress(int done, int width, bool hasTemplate, bool isLoop)
    {
        var cut = Render<OnboardingChecklist>(p => p
            .Add(s => s.HasTemplate, hasTemplate)
            .Add(s => s.IsLoopActive, isLoop)
            .Add(s => s.OnAddRepository, EventCallback.Empty));

        Assert.Contains($"{done} of 2 steps complete", cut.Markup);
        Assert.Contains($"width: {width}%", cut.Find(".progress-fill").GetAttribute("style"));
        var progressBar = cut.Find("[role='progressbar']");
        Assert.Equal(done.ToString(), progressBar.GetAttribute("aria-valuenow"));
        Assert.Equal("2", progressBar.GetAttribute("aria-valuemax"));
    }

    [Fact]
    public void Checklist_HighlightsCurrentStep()
    {
        var cut = Render<OnboardingChecklist>(p => p
            .Add(s => s.HasTemplate, true)
            .Add(s => s.IsLoopActive, false)
            .Add(s => s.OnAddRepository, EventCallback.Empty));

        var steps = cut.FindAll(".onboarding-steps li");
        Assert.Contains("step-complete", steps[0].ClassName);
        Assert.Contains("step-current", steps[1].ClassName);
    }

    [Fact]
    public void Checklist_CompletedStepsHaveCheckCircleIcon()
    {
        var cut = Render<OnboardingChecklist>(p => p
            .Add(s => s.HasTemplate, true)
            .Add(s => s.IsLoopActive, false)
            .Add(s => s.OnAddRepository, EventCallback.Empty));

        var steps = cut.FindAll(".onboarding-steps li");

        // First step is complete — should have check-circle icon
        var checkIcon = steps[0].QuerySelector("[data-icon='check-circle']");
        Assert.NotNull(checkIcon);
    }

    [Fact]
    public void Checklist_PendingStepsHaveCircleIcon()
    {
        var cut = Render<OnboardingChecklist>(p => p
            .Add(s => s.HasTemplate, false)
            .Add(s => s.IsLoopActive, false)
            .Add(s => s.OnAddRepository, EventCallback.Empty));

        var steps = cut.FindAll(".onboarding-steps li");

        // All steps are pending — should have circle icon
        var circleIcon = steps[0].QuerySelector("[data-icon='circle']");
        Assert.NotNull(circleIcon);
    }

    [Fact]
    public void Checklist_DoesNotPoll()
    {
        var cut = Render<OnboardingChecklist>(p => p
            .Add(s => s.HasTemplate, false)
            .Add(s => s.IsLoopActive, false)
            .Add(s => s.OnAddRepository, EventCallback.Empty));

        Assert.Empty(cut.FindComponents<CodingAgent.Web.Components.Shared.AutoRefresh>());
    }

    [Fact]
    public void Checklist_FirstIncompleteStep_IsCurrentWhenNoneComplete()
    {
        var cut = Render<OnboardingChecklist>(p => p
            .Add(s => s.HasTemplate, false)
            .Add(s => s.IsLoopActive, false)
            .Add(s => s.OnAddRepository, EventCallback.Empty));

        var steps = cut.FindAll(".onboarding-steps li");

        // First step should be current
        Assert.Contains("step-current", steps[0].ClassName);
        // Second step should NOT be current
        Assert.DoesNotContain("step-current", steps[1].ClassName ?? "");
    }
}
