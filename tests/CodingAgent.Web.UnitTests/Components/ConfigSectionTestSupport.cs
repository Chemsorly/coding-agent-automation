using System.Reflection;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace CodingAgent.Web.UnitTests.Components;

/// <summary>
/// Shared flows of the quality gate, reviewer and agent profile section tests, so the same scenario is not copied
/// into each test class.
/// </summary>
internal static class ConfigSectionTestSupport
{
    public static async Task PendingSaveDisablesSaveAndBlocksASecondDispatch<TComponent>(
        IRenderedComponent<TComponent> cut,
        Action<IRenderedComponent<TComponent>> fillForm,
        Action completeSave)
        where TComponent : IComponent
    {
        await cut.Find("button.btn-add").ClickAsync(new MouseEventArgs());
        fillForm(cut);

        var save = cut.Find("button.btn-save").ClickAsync(new MouseEventArgs());
        Assert.True(cut.Find("button.btn-save").HasAttribute("disabled"));

        // bUnit suppresses clicks on disabled buttons, so invoke the handler directly to reach its guard.
        var second = InvokeSaveAsync(cut.Instance);
        completeSave();
        await Task.WhenAll(save, second);

        Assert.Empty(cut.FindAll(".provider-form"));

        // A completed save releases the guard: another entry can be saved.
        await cut.Find("button.btn-add").ClickAsync(new MouseEventArgs());
        cut.WaitForAssertion(() => Assert.False(cut.Find("button.btn-save").HasAttribute("disabled")));
    }

    public static async Task SaveFailureReleasesTheGuardAndAllowsAnotherSave<TComponent>(
        IRenderedComponent<TComponent> cut,
        Action<IRenderedComponent<TComponent>> fillForm,
        Action failSave)
        where TComponent : IComponent
    {
        await cut.Find("button.btn-add").ClickAsync(new MouseEventArgs());
        fillForm(cut);

        var first = cut.Find("button.btn-save").ClickAsync(new MouseEventArgs());
        Assert.True(cut.Find("button.btn-save").HasAttribute("disabled"));

        failSave();
        await first;

        var saveButton = cut.Find("button.btn-save");
        Assert.False(saveButton.HasAttribute("disabled"));
        await saveButton.ClickAsync(new MouseEventArgs());
    }

    public static void CancelDeleteConfirmation<TComponent>(IRenderedComponent<TComponent> cut)
        where TComponent : IComponent
    {
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Delete").Click();
        cut.Find(".agent-detail-confirm .btn-cancel").Click();
        Assert.Empty(cut.FindAll(".agent-detail-confirm"));
    }

    public static async Task DeleteFirstRowAndConfirmWhilePending<TComponent>(
        IRenderedComponent<TComponent> cut,
        Action failDelete)
        where TComponent : IComponent
    {
        cut.FindAll("button").First(b => b.TextContent.Trim() == "Delete").Click();
        var delete = cut.Find(".agent-detail-confirm .btn-delete").ClickAsync(new MouseEventArgs());

        // The confirmation must close before the API call is awaited, not only once it fails.
        Assert.Empty(cut.FindAll(".agent-detail-confirm"));

        failDelete();
        await delete;
    }

    public static void AssertDeleteFailedAndConfirmationClosed<TComponent>(
        IRenderedComponent<TComponent> cut,
        IReadOnlyCollection<(string Message, bool IsError)> statuses,
        string itemName)
        where TComponent : IComponent
    {
        Assert.Contains(("Failed to delete: boom", true), statuses);
        Assert.Empty(cut.FindAll(".agent-detail-confirm"));
        Assert.Contains(itemName, cut.Markup);
    }

    public static async Task SaveEndingAfterCancelAndAnotherEntryOpened<TComponent>(
        IRenderedComponent<TComponent> cut,
        Action completeSave,
        string secondDisplayName)
        where TComponent : IComponent
    {
        cut.FindAll("button.btn-edit")[0].Click();
        var save = cut.Find("button.btn-save").ClickAsync(new MouseEventArgs());
        Assert.True(cut.Find("button.btn-save").HasAttribute("disabled"));

        cut.Find("button.btn-cancel").Click();
        cut.FindAll("button.btn-edit")[1].Click();
        Assert.Equal(secondDisplayName, DisplayNameValue(cut));

        completeSave();
        await save;

        Assert.NotEmpty(cut.FindAll(".provider-form"));
        Assert.Equal(secondDisplayName, DisplayNameValue(cut));
        Assert.Empty(cut.FindAll(".provider-form .status-error"));
    }

    public static async Task SaveEndingAfterCancelWithoutAnotherEntryOpened<TComponent>(
        IRenderedComponent<TComponent> cut,
        Action completeSave)
        where TComponent : IComponent
    {
        cut.FindAll("button.btn-edit")[0].Click();
        var save = cut.Find("button.btn-save").ClickAsync(new MouseEventArgs());
        Assert.True(cut.Find("button.btn-save").HasAttribute("disabled"));

        cut.Find("button.btn-cancel").Click();
        Assert.Empty(cut.FindAll(".provider-form"));

        completeSave();
        await save;

        Assert.Empty(cut.FindAll(".provider-form"));
    }

    public static string? DisplayNameValue<TComponent>(IRenderedComponent<TComponent> cut)
        where TComponent : IComponent =>
        cut.FindAll(".provider-form input[type='text']")[0].GetAttribute("value");

    private static Task InvokeSaveAsync(IComponent component)
    {
        for (var type = component.GetType(); type is not null; type = type.BaseType)
        {
            var method = type.GetMethod("SaveAsync", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (method is not null)
                return (Task)method.Invoke(component, null)!;
        }

        throw new InvalidOperationException("SaveAsync was not found on the section.");
    }
}
