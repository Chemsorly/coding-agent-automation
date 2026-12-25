namespace CodingAgent.Web.E2ETests.PageObjects;

/// <summary>Selectors for the fields of a form, found by their label.</summary>
public static class FormFields
{
    /// <summary>
    /// The group of the field whose label reads exactly <paramref name="label"/>, required or not. The label of a required
    /// field holds its text in a span, and <c>:text-is</c> matches only the innermost element with the text.
    /// </summary>
    public static string Group(string label) =>
        $".form-group:has(label:text-is('{label}'), label > .required:text-is('{label}'))";
}
