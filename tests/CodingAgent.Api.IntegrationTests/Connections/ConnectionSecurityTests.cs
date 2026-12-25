using System.Net;
using System.Text;
using AwesomeAssertions;
using CodingAgent.Api.IntegrationTests.Security;
using CodingAgent.Contracts.Auth;
using CodingAgent.Contracts.Ui;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Models;

namespace CodingAgent.Api.IntegrationTests.Connections;

/// <summary>
/// Spec 062 10.1: the permission suites look only at IDs in routes and queries. These routes take connections and their IDs
/// in the body, so the bodies have their own cases: foreign IDs, masks, credentials in answers (T4) and hostile input (T9).
/// </summary>
[Collection(ConnectionsCollection.Name)]
public sealed class ConnectionSecurityTests(ConnectionsApiFactory api)
{
    private const string Mask = "****";

    private static string Path(string project, string rest) => $"/projects/{project}{rest}";

    /// <summary>A stored connection as a form sends it back, under the ID of <paramref name="id"/>.</summary>
    private static ProviderConfig Masked(ProviderConfig stored, string? id = null) => new()
    {
        Id = id ?? stored.Id, Kind = stored.Kind, ProviderType = stored.ProviderType, RepositoryRole = stored.RepositoryRole, DisplayName = "Copy",
        Settings = new Dictionary<string, string>(stored.Settings) { [ProviderSettingKeys.PrivateKeyBase64] = Mask }
    };

    private async Task<ProviderConfig> WithKeyAsync(string key, ProviderKind kind, string? owner, RepositoryRole role = RepositoryRole.Work)
    {
        var stored = await api.ConnectionAsync(kind, owner, role);
        stored.Settings[ProviderSettingKeys.PrivateKeyBase64] = key;
        await api.Store.SaveProviderConfigAsync(stored, default);
        return stored;
    }

    [Theory]
    [InlineData("another project")]
    [InlineData("global")]
    [InlineData("own")]
    public async Task AMask_IsNeverFilledFromAConnectionTheRequestOnlyNamesInItsBody(string whose)
    {
        var project = await api.ProjectAsync();
        var key = $"canary-{Guid.NewGuid():N}";
        var stored = await WithKeyAsync(key, ProviderKind.Repository, whose switch
        {
            "own" => project,
            "global" => null,
            _ => await api.ProjectAsync()
        });
        var mine = await api.ConnectionAsync(ProviderKind.Repository, project);
        var draft = Masked(stored);
        var admin = api.ProjectAdmin(project);

        var answers = new[]
        {
            await admin.PostAsync(Path(project, "/connections"), draft),
            await admin.PostAsync(Path(project, "/connections/check"), new UiConnectionCheckRequest(null, draft)),
            await admin.PostAsync(Path(project, "/connections/repositories"), draft),
            await admin.PutAsync(Path(project, $"/connections/{mine.Id}"), draft),
            await admin.PostAsync(Path(project, "/connections/check"), new UiConnectionCheckRequest(mine.Id, draft)),
            await admin.PostAsync(Path(project, "/repositories"), new UiAddRepositoryRequest
            {
                Name = "Api", Repository = new UiConnectionPart(null, false, draft), IssueTracker = new UiConnectionPart(null, true, null)
            }),
        };

        answers.Should().OnlyContain(a => a.StatusCode == HttpStatusCode.BadRequest);
        api.Checker.AskedFor(stored.Settings[ProviderSettingKeys.Repo]).Should().BeEmpty();
        api.GitHub.Keys.Should().NotContain(key);
    }

    [Fact]
    public async Task NoAnswerAndNoLogLine_HoldsACredential_T4()
    {
        const string canary = "canary-connection-key";
        var project = await api.ProjectAsync();
        var repo = await WithKeyAsync($"{canary}-repo", ProviderKind.Repository, project);
        var tracker = await WithKeyAsync($"{canary}-tracker", ProviderKind.Issue, project);
        var brain = await WithKeyAsync($"{canary}-brain", ProviderKind.Repository, null, RepositoryRole.Brain);
        var template = await api.TemplateAsync(project, repo, tracker, brain.Id);
        var admin = api.ProjectAdmin(project);
        var entered = Masked(tracker);
        entered.Settings[ProviderSettingKeys.PrivateKeyBase64] = $"{canary}-entered";
        entered.Settings[ProviderSettingKeys.Repo] = $"repo-{Guid.NewGuid():N}";

        var answers = new List<HttpResponseMessage>
        {
            await admin.GetAsync($"/api/ui/settings{Path(project, "/connections")}"),
            await admin.PostAsync(Path(project, "/connections"), entered),
            await admin.PutAsync(Path(project, $"/connections/{tracker.Id}"), Masked(tracker)),
            await admin.PostAsync(Path(project, "/connections/check"), new UiConnectionCheckRequest(tracker.Id, Masked(tracker))),
            await admin.PostAsync(Path(project, "/connections/repositories"), entered),
            await admin.PutAsync(Path(project, $"/repositories/{template.Id}/binding"), new UiRepositoryBinding(brain.Id, false, null, ["dotnet"], false)),
            await admin.DeleteAsync($"/api/ui/settings{Path(project, $"/repositories/{template.Id}")}"),
            await admin.PostAsync(Path(project, "/repositories"), new UiAddRepositoryRequest
            {
                Name = "Again", BrainId = brain.Id, CreateLabels = false,
                Repository = new UiConnectionPart(repo.Id, false, null), IssueTracker = new UiConnectionPart(null, true, null)
            }),
            await admin.GetAsync($"/api/ui/settings{Path(project, "/connections")}"),
        };

        foreach (var answer in answers)
        {
            var body = await answer.Content.ReadAsStringAsync();
            answer.StatusCode.Should().Be(HttpStatusCode.OK, body);
            body.Should().NotContain(canary);
        }
        api.LinesWith(canary).Should().BeEmpty();
    }

    public static TheoryData<string, string> BodyRoutes => new()
    {
        { "POST", "/connections" }, { "PUT", "/connections/{connection}" }, { "POST", "/connections/check" }, { "POST", "/connections/repositories" },
        { "POST", "/repositories" }, { "PUT", "/repositories/{template}/binding" }, { "PUT", "/epic-tracker" },
    };

    /// <summary>What a browser would never send: missing and null fields, wrong types, very long and odd values.</summary>
    private static readonly string[] HostileBodies =
    [
        "null", "[]", "{}", "\"text\"",
        """{"kind":"Repository","providerType":"GitHub","displayName":null,"settings":null}""",
        """{"kind":"Repository","providerType":"GitHub","displayName":"x","settings":{"apiUrl":null,"owner":null}}""",
        """{"kind":"Repository","providerType":"GitHub","displayName":"x","settings":{"clientId":"Iv1.x","installationId":"1","privateKeyBase64":"a2V5","owner":null,"repo":null}}""",
        """{"kind":"NoSuchKind","providerType":"GitHub","displayName":"x","settings":{}}""",
        """{"kind":"Repository","providerType":null,"displayName":"x","settings":{"repo":"..","owner":"a/../b","installationId":"99999999999999999999999"}}""",
        """{"connectionId":"not-a-guid","draft":null}""",
        """{"connectionId":"not-a-guid","draft":{"kind":"Issue","providerType":"GitLab","displayName":"x","settings":null}}""",
        """{"name":null,"repository":null,"issueTracker":null}""",
        """{"name":"x","repository":{"existingId":"not-a-guid","sameAsRepository":false,"draft":null},"issueTracker":{"existingId":null,"sameAsRepository":true,"draft":null},"brainId":"not-a-guid"}""",
        """{"name":"x","repository":{"existingId":null,"sameAsRepository":false,"draft":{"kind":"Repository","providerType":"GitHub","displayName":null,"settings":null}},"issueTracker":null,"stackLabels":[null,""]}""",
        """{"brainId":"not-a-guid","brainReadOnly":true,"ciId":"not-a-guid","stackLabels":[null],"enabled":true}""",
    ];

    [Theory]
    [MemberData(nameof(BodyRoutes))]
    public async Task HostileBodies_AreRefused_AndChangeNothing_T9(string method, string route)
    {
        var project = await api.ProjectAsync();
        var connection = await api.ConnectionAsync(ProviderKind.Repository, project);
        var tracker = await api.ConnectionAsync(ProviderKind.Issue, project);
        var template = await api.TemplateAsync(project, connection, tracker);
        await api.Store.SaveProjectAsync((await api.Store.GetProjectByIdAsync(project, default))! with { EpicIssueProviderId = tracker.Id }, default);
        var before = (await api.Store.LoadAllTemplatesAsync(default)).Single(t => t.Id == template.Id);
        before.Enabled.Should().BeTrue();
        var url = $"/api/ui/settings{Path(project, route)}".Replace("{connection}", connection.Id).Replace("{template}", template.Id);
        var veryLong = new string('x', 100_000);
        var bodies = HostileBodies.Append(
            """{"kind":"Repository","providerType":"GitHub","displayName":"LONG","settings":{"owner":"LONG"}}""".Replace("LONG", veryLong));

        foreach (var client in new[] { api.ProjectAdmin(project), api.Admin })
        {
            foreach (var body in bodies)
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                using var response = await client.SendAsync(request);
                ((int)response.StatusCode).Should().BeLessThan(500, $"{method} {route} with {body[..Math.Min(200, body.Length)]}");
            }
        }

        (await api.StoredAsync(connection.Id)).Should().BeEquivalentTo(connection);
        (await api.Store.LoadAllTemplatesAsync(default)).Single(t => t.Id == template.Id).Should().BeEquivalentTo(before);
        var after = (await api.Store.GetProjectByIdAsync(project, default))!;
        after.TemplateIds.Should().Equal(template.Id);
        after.EpicIssueProviderId.Should().Be(tracker.Id);
    }
}
