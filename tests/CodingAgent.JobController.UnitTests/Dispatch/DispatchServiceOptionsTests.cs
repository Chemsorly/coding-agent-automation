using AwesomeAssertions;
using CodingAgent.Kubernetes;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace CodingAgent.JobController.UnitTests.Dispatch;

/// <summary>
/// Unit tests for <see cref="DispatchServiceOptions.ValidateAndClamp"/> and
/// <see cref="DispatchServiceOptionsFactory.Create"/>.
/// </summary>
public sealed class DispatchServiceOptionsTests
{
    private static readonly string[] ExpectedPvcPool = ["pvc-1", "pvc-2"];
    // ── ValidateAndClamp ─────────────────────────────────────────────────────

    [Fact]
    public void ValidateAndClamp_ValuesAboveMinimum_Unchanged()
    {
        var opts = new DispatchServiceOptions
        {
            ChatJobMaxDurationSeconds = 3600,
            ChatPodConnectTimeoutSeconds = 120,
            ChatTerminationGracePeriodSeconds = 120
        };

        opts.ValidateAndClamp();

        opts.ChatJobMaxDurationSeconds.Should().Be(3600);
        opts.ChatPodConnectTimeoutSeconds.Should().Be(120);
        opts.ChatTerminationGracePeriodSeconds.Should().Be(120);
    }

    [Fact]
    public void ValidateAndClamp_ChatJobMaxDuration_BelowMinimum_ClampsTo60()
    {
        var opts = new DispatchServiceOptions { ChatJobMaxDurationSeconds = 10 };
        opts.ValidateAndClamp();
        opts.ChatJobMaxDurationSeconds.Should().Be(60);
    }

    [Fact]
    public void ValidateAndClamp_ConnectTimeout_BelowMinimum_ClampsTo5()
    {
        var opts = new DispatchServiceOptions { ChatPodConnectTimeoutSeconds = 0 };
        opts.ValidateAndClamp();
        opts.ChatPodConnectTimeoutSeconds.Should().Be(5);
    }

    [Fact]
    public void ValidateAndClamp_TerminationGrace_BelowMinimum_ClampsTo5()
    {
        var opts = new DispatchServiceOptions { ChatTerminationGracePeriodSeconds = 1 };
        opts.ValidateAndClamp();
        opts.ChatTerminationGracePeriodSeconds.Should().Be(5);
    }

    [Fact]
    public void ValidateAndClamp_ChatIdleTimeout_BelowMinimum_ClampsTo10()
    {
        var opts = new DispatchServiceOptions { ChatIdleTimeoutSeconds = 3 };
        opts.ValidateAndClamp();
        opts.ChatIdleTimeoutSeconds.Should().Be(10);
    }

    [Fact]
    public void ValidateAndClamp_NullDispatchedAtGraceWindow_BelowMinimum_ClampsTo60()
    {
        var opts = new DispatchServiceOptions { NullDispatchedAtGraceWindowSeconds = 10 };
        opts.ValidateAndClamp();
        opts.NullDispatchedAtGraceWindowSeconds.Should().Be(60,
            "NullDispatchedAtGraceWindowSeconds must not be shorter than TimeoutCanaryMinAgeSeconds (60s) " +
            "to prevent the canary guard from re-blocking enforcement after escalation");
    }

    [Fact]
    public void ValidateAndClamp_NullDispatchedAtGraceWindow_AboveMinimum_Unchanged()
    {
        var opts = new DispatchServiceOptions { NullDispatchedAtGraceWindowSeconds = 3600 };
        opts.ValidateAndClamp();
        opts.NullDispatchedAtGraceWindowSeconds.Should().Be(3600);
    }

    [Fact]
    public void ValidateAndClamp_AtExactMinimum_Unchanged()
    {
        var opts = new DispatchServiceOptions
        {
            ChatJobMaxDurationSeconds = 60,
            ChatPodConnectTimeoutSeconds = 5,
            ChatTerminationGracePeriodSeconds = 5
        };

        opts.ValidateAndClamp();

        opts.ChatJobMaxDurationSeconds.Should().Be(60);
        opts.ChatPodConnectTimeoutSeconds.Should().Be(5);
        opts.ChatTerminationGracePeriodSeconds.Should().Be(5);
    }

    [Fact]
    public void ValidateAndClamp_NegativeValues_AllClamped()
    {
        var opts = new DispatchServiceOptions
        {
            ChatJobMaxDurationSeconds = -100,
            ChatPodConnectTimeoutSeconds = -1,
            ChatTerminationGracePeriodSeconds = -50
        };

        opts.ValidateAndClamp();

        opts.ChatJobMaxDurationSeconds.Should().Be(60);
        opts.ChatPodConnectTimeoutSeconds.Should().Be(5);
        opts.ChatTerminationGracePeriodSeconds.Should().Be(5);
    }
}

/// <summary>
/// Unit tests for <see cref="DispatchServiceOptionsFactory.Create"/>.
/// </summary>
[Collection("EnvironmentVariables")]
public sealed class DispatchServiceOptionsFactoryTests
{
    private static readonly string[] ExpectedPvcPool = ["pvc-1", "pvc-2"];

    private static IConfiguration BuildConfig(Dictionary<string, string?> values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values)
            .Build();

    [Fact]
    public void Create_WithAllKeys_MapsCorrectly()
    {
        var config = BuildConfig(new()
        {
            ["WorkDistribution:Dispatch:PollIntervalSeconds"] = "30",
            ["WorkDistribution:Dispatch:RateLimitPerSecond"] = "20",
            ["WorkDistribution:OrchestratorUrl"] = "http://orch:5000",
            ["WorkDistribution:AgentApiKeySecretName"] = "my-secret",
            ["WorkDistribution:AgentServiceAccountName"] = "my-sa",
            ["WorkDistribution:Namespace"] = "production",
            ["WorkDistribution:OpencodeConfigSecretName"] = "oc-secret",
            ["WorkDistribution:ClaudeAuthSecretName"] = "claude-secret",
            ["AGENT_API_KEY"] = "master-key"
        });

        var opts = DispatchServiceOptionsFactory.Create(config);

        opts.PollIntervalSeconds.Should().Be(30);
        opts.RateLimitPerSecond.Should().Be(20);
        opts.OrchestratorUrl.Should().Be("http://orch:5000");
        opts.AgentApiKeySecretName.Should().Be("my-secret");
        opts.AgentServiceAccountName.Should().Be("my-sa");
        opts.Namespace.Should().Be("production");
        opts.OpencodeConfigSecretName.Should().Be("oc-secret");
        opts.ClaudeAuthSecretName.Should().Be("claude-secret");
        opts.AgentApiKeyValue.Should().Be("master-key");
    }

    [Fact]
    public void Create_MissingKeys_UsesDefaults()
    {
        var config = BuildConfig(new Dictionary<string, string?>());

        var opts = DispatchServiceOptionsFactory.Create(config);

        opts.OrchestratorUrl.Should().Be("");
        opts.AgentApiKeySecretName.Should().Be("");
        opts.AgentServiceAccountName.Should().Be("");
        opts.OpencodeConfigSecretName.Should().Be("");
        opts.AgentApiKeyValue.Should().Be("");
        // Namespace falls back to "default" when neither config nor env is set
        opts.Namespace.Should().BeOneOf("default", Environment.GetEnvironmentVariable("POD_NAMESPACE") ?? "default");
    }

    [Fact]
    public void Create_PvcPool_BoundFromSection()
    {
        var config = BuildConfig(new()
        {
            ["WorkDistribution:CredentialPools:Kiro:0"] = "pvc-1",
            ["WorkDistribution:CredentialPools:Kiro:1"] = "pvc-2"
        });

        var opts = DispatchServiceOptionsFactory.Create(config);

        opts.KiroPvcPool.Should().BeEquivalentTo(ExpectedPvcPool);
    }

    [Fact]
    public void Create_NoPvcPool_DefaultsToEmpty()
    {
        var config = BuildConfig(new Dictionary<string, string?>());

        var opts = DispatchServiceOptionsFactory.Create(config);

        opts.KiroPvcPool.Should().BeEmpty();
    }

    [Fact]
    public void Create_MissingNamespaceConfig_FallsBackToEnvironmentVariable()
    {
        var config = BuildConfig(new()
        {
            ["WorkDistribution:Dispatch:PollIntervalSeconds"] = "10"
        });

        var previousValue = Environment.GetEnvironmentVariable("POD_NAMESPACE");
        try
        {
            Environment.SetEnvironmentVariable("POD_NAMESPACE", "test-ns-from-env");

            var opts = DispatchServiceOptionsFactory.Create(config);

            opts.Namespace.Should().Be("test-ns-from-env");
        }
        finally
        {
            Environment.SetEnvironmentVariable("POD_NAMESPACE", previousValue);
        }
    }

    [Fact]
    public void Create_MissingNamespaceConfigAndEnvVar_FallsBackToDefault()
    {
        var config = BuildConfig(new()
        {
            ["WorkDistribution:Dispatch:PollIntervalSeconds"] = "10"
        });

        var previousValue = Environment.GetEnvironmentVariable("POD_NAMESPACE");
        try
        {
            Environment.SetEnvironmentVariable("POD_NAMESPACE", null);

            var opts = DispatchServiceOptionsFactory.Create(config);

            opts.Namespace.Should().Be("default");
        }
        finally
        {
            Environment.SetEnvironmentVariable("POD_NAMESPACE", previousValue);
        }
    }

    [Fact]
    public void Create_ClampsNullDispatchedAtGraceWindowSeconds_Zero_To60()
    {
        var config = BuildConfig(new()
        {
            ["WorkDistribution:Dispatch:NullDispatchedAtGraceWindowSeconds"] = "0"
        });

        var opts = DispatchServiceOptionsFactory.Create(config);

        opts.NullDispatchedAtGraceWindowSeconds.Should().Be(60,
            "Create must clamp NullDispatchedAtGraceWindowSeconds to the 60s minimum so the " +
            "JobController's ReconciliationLoop never reads a raw value below the canary guard threshold");
    }

    [Fact]
    public void Create_ClampsChatPodConnectTimeoutSeconds_Zero_To5()
    {
        var config = BuildConfig(new()
        {
            ["WorkDistribution:Dispatch:ChatPodConnectTimeoutSeconds"] = "0"
        });

        var opts = DispatchServiceOptionsFactory.Create(config);

        opts.ChatPodConnectTimeoutSeconds.Should().Be(5,
            "Create must clamp ChatPodConnectTimeoutSeconds to the 5s minimum so the " +
            "JobController's EnforceDispatchedTimeoutAsync never fails freshly dispatched items immediately");
    }

    // Spec 057 req 1.2, 5.3: the Helm global agent limit.
    [Fact]
    public void Create_ReadsMaxConcurrentAgents()
    {
        var opts = DispatchServiceOptionsFactory.Create(BuildConfig(new() { ["WorkDistribution:MaxConcurrentAgents"] = "6" }));

        opts.MaxConcurrentAgents.Should().Be(6);
    }

    // Spec 057 req 1.2: no value means no Helm global limit.
    [Fact]
    public void Create_WithoutMaxConcurrentAgents_DefaultsTo0()
    {
        DispatchServiceOptionsFactory.Create(BuildConfig(new())).MaxConcurrentAgents.Should().Be(0);
    }

    // Spec 057 req 1.2: a negative value counts as no limit.
    [Fact]
    public void Create_ClampsNegativeMaxConcurrentAgents_To0()
    {
        var opts = DispatchServiceOptionsFactory.Create(BuildConfig(new() { ["WorkDistribution:MaxConcurrentAgents"] = "-2" }));

        opts.MaxConcurrentAgents.Should().Be(0);
    }
}
