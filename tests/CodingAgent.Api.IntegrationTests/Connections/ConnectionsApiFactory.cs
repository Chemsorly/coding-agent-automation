using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CodingAgent.Api.Connections;
using CodingAgent.Api.IntegrationTests.Security;
using CodingAgent.Contracts.Auth;
using CodingAgent.Infrastructure.GitHub;
using CodingAgent.Infrastructure.Locking;
using CodingAgent.Pipeline;
using CodingAgent.Pipeline.Interfaces;
using CodingAgent.Pipeline.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Serilog.Core;
using Serilog.Events;

namespace CodingAgent.Api.IntegrationTests.Connections;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConnectionsCollection : ICollectionFixture<ConnectionsApiFactory>
{
    public const string Name = "Connections";
}

/// <summary>The API host for the tests of connections and their owners (spec 062), with their log lines captured.</summary>
public sealed class ConnectionsApiFactory : ApiWebApplicationFactory, ILogEventSink
{
    private readonly ConcurrentQueue<LogEvent> _events = new();

    void ILogEventSink.Emit(LogEvent logEvent) => _events.Enqueue(logEvent);

    /// <summary>The captured log lines that contain <paramref name="text"/>, usually the ID of the test's own connection.</summary>
    public IReadOnlyList<string> LinesWith(string text) =>
        _events.Select(e => e.RenderMessage()).Where(line => line.Contains(text, StringComparison.Ordinal)).ToList();

    /// <summary>Every tracker, repository and CI client the host asks for; none is configured unless a test does.</summary>
    public Mock<IProviderFactory> Providers { get; } = new();

    /// <summary>The server the Helm values list besides the two public ones.</summary>
    public const string ListedServer = "git.example.com";

    public FakeConnectionChecker Checker { get; } = new();

    public FakeGitHubApp GitHub { get; } = new();

    /// <summary>Lets every tracker accept labels, and returns the list of those the host adds from now on.</summary>
    public IReadOnlyList<string> TracksLabels()
    {
        var added = new List<string>();
        var tracker = new Mock<IIssueProvider>();
        tracker.Setup(t => t.AddLabelAsync(It.IsAny<IssueIdentifier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback((IssueIdentifier _, string label, CancellationToken _) => added.Add(label)).Returns(Task.CompletedTask);
        Providers.Setup(p => p.CreateIssueProvider(It.IsAny<ProviderConfig>())).Returns(tracker.Object);
        return added;
    }

    protected override void ConfigureTestServices(IServiceCollection services)
    {
        services.Replace(ServiceDescriptor.Singleton(
            new ConnectionLog(new Serilog.LoggerConfiguration().WriteTo.Sink(this).CreateLogger())));
        services.Replace(ServiceDescriptor.Singleton(Providers.Object));
        services.Replace(ServiceDescriptor.Singleton<IConnectionChecker>(Checker));
        services.Replace(ServiceDescriptor.Singleton<GitHubValidationService>(GitHub));
        services.Replace(ServiceDescriptor.Singleton(new AllowedServers([ListedServer])));
    }

    // ── Users ───────────────────────────────────────────────────────────

    public HttpClient Admin => ClientFor(TestUserTokens.Global(AccessRole.Admin));

    public HttpClient ProjectAdmin(string projectId) => ClientFor(TestUserTokens.Scoped(projectId, AccessRole.Admin));

    internal HttpClient ClientFor(AccessGrant grant)
    {
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", TestUserTokens.For(grant));
        return client;
    }

    // ── Data ────────────────────────────────────────────────────────────

    public IConfigurationStore Store => Services.GetRequiredService<IConfigurationStore>();

    public async Task<string> ProjectAsync(string name = "Shop", string? epicTracker = null)
    {
        var id = Guid.NewGuid().ToString();
        await Store.SaveProjectAsync(new PipelineProject { Id = id, Name = $"{name} {id[..8]}", EpicIssueProviderId = epicTracker }, default);
        return id;
    }

    /// <summary>Stores a GitHub connection to <paramref name="repo"/> of acme; by default to a repository of its own.</summary>
    public async Task<ProviderConfig> ConnectionAsync(
        ProviderKind kind, string? owner = null, RepositoryRole role = RepositoryRole.Work, string? repo = null, string? name = null)
    {
        var id = Guid.NewGuid().ToString();
        var connection = new ProviderConfig
        {
            Id = id, Kind = kind, RepositoryRole = role, ProviderType = ProviderTypes.GitHub, DisplayName = name ?? $"{kind} {id[..8]}",
            OwnerProjectId = owner, Settings = GitHubSettings(repo ?? $"repo-{id}")
        };
        await Store.SaveProviderConfigAsync(connection, default);
        return connection;
    }

    public static Dictionary<string, string> GitHubSettings(string repo, string key = "stored-key") => new()
    {
        [ProviderSettingKeys.ApiUrl] = ProviderSettingKeys.DefaultApiUrl, [ProviderSettingKeys.ClientId] = "Iv1.client",
        [ProviderSettingKeys.InstallationId] = "456", [ProviderSettingKeys.PrivateKeyBase64] = key,
        [ProviderSettingKeys.Owner] = "acme", [ProviderSettingKeys.Repo] = repo,
    };

    /// <summary>Stores a template in the project, on connections of its own when none are given.</summary>
    public async Task<PipelineJobTemplate> TemplateAsync(
        string projectId, ProviderConfig? repo = null, ProviderConfig? issues = null, string? brain = null, string? ci = null,
        bool enabled = true, string name = "Api")
    {
        repo ??= await ConnectionAsync(ProviderKind.Repository);
        issues ??= await ConnectionAsync(ProviderKind.Issue);
        var template = new PipelineJobTemplate
        {
            Id = Guid.NewGuid().ToString(), Name = $"{name} {Guid.NewGuid():N}", RepoProviderId = repo.Id, IssueProviderId = issues.Id,
            BrainProviderId = brain, PipelineProviderId = ci, Enabled = enabled
        };
        await Store.SaveTemplateAsync(projectId, template, default);
        return template;
    }

    public async Task<ProviderConfig?> StoredAsync(string id)
    {
        foreach (var kind in new[] { ProviderKind.Issue, ProviderKind.Repository, ProviderKind.Pipeline })
        {
            if (await Store.GetProviderConfigByIdAsync(id, kind, default) is { } stored)
                return stored;
        }
        return null;
    }

    public async Task<PipelineJobTemplate?> StoredTemplateAsync(string id) =>
        (await Store.LoadAllTemplatesAsync(default)).FirstOrDefault(t => t.Id == id);
}

internal static class ConnectionRequests
{
    public static Task<HttpResponseMessage> PutAsync<T>(this HttpClient client, string path, T body) =>
        client.PutAsJsonAsync($"/api/ui/settings{path}", body, PipelineJsonOptions.Default);

    public static Task<HttpResponseMessage> PostAsync<T>(this HttpClient client, string path, T body) =>
        client.PostAsJsonAsync($"/api/ui/settings{path}", body, PipelineJsonOptions.Default);

    /// <summary>The text of a refusal: the handlers answer with a JSON string.</summary>
    public static Task<string?> TextAsync(this HttpResponseMessage response) => response.Content.ReadFromJsonAsync<string>();
}
