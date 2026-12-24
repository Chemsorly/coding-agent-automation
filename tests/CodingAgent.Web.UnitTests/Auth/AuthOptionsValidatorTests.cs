using AwesomeAssertions;
using CodingAgent.Web.Auth;

namespace CodingAgent.Web.UnitTests.Auth;

public class AuthOptionsValidatorTests
{
    private static readonly AuthOptionsValidator Validator = new();

    private static AuthOptions Valid() => new()
    {
        Admin = new LocalAdminOptions { Enabled = true, Password = "secret" },
        Oidc = new OidcProviderOptions
        {
            Enabled = true,
            Name = "Keycloak",
            Issuer = "https://kc.example.com/realms/acme",
            ClientId = "coding-agent",
            ClientSecret = "s3cret",
        },
        Rbac = new RbacOptions
        {
            DefaultRole = "readonly",
            Bindings =
            [
                new() { Group = "platform-team", Role = "admin" },
                new() { Group = "team-a", Role = "operator", ProjectId = "6f1c2a9e-0000-0000-0000-000000000000" },
                new() { User = "alice@acme.com", Role = "readonly" },
            ],
        },
    };

    private static IEnumerable<string> Errors(AuthOptions options) =>
        Validator.Validate(null, options).Failures ?? [];

    [Fact]
    public void ValidFullConfiguration_Succeeds()
    {
        Validator.Validate(null, Valid()).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void AdminOnlyConfiguration_Succeeds()
    {
        var options = new AuthOptions { Admin = { Password = "x" } };
        Validator.Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("https://pipeline.example.com/mcp")]
    [InlineData("https://pipeline.example.com:8443/mcp")]
    [InlineData("http://localhost:8080/mcp")]
    [InlineData("")]
    public void McpUrl_ThatIsTheEndpoint_OrEmpty_Succeeds(string url)
    {
        var options = Valid();
        options.Mcp.Url = url;
        Errors(options).Should().BeEmpty();
    }

    [Theory]
    [InlineData("http://pipeline.example.com/mcp")]
    [InlineData("https://pipeline.example.com")]
    [InlineData("https://pipeline.example.com/mcp/")]
    [InlineData("https://pipeline.example.com/ui/mcp")]
    [InlineData("https://Pipeline.example.com/mcp")]
    [InlineData("https://pipeline.example.com/mcp?x=1")]
    [InlineData("/mcp")]
    public void McpUrl_ThatIsNotTheEndpoint_Fails(string url)
    {
        var options = Valid();
        options.Mcp.Url = url;
        Errors(options).Should().ContainSingle(e => e.Contains("Auth:Mcp:Url must be"));
    }

    [Fact]
    public void McpUrl_WithoutOidc_Fails()
    {
        var options = new AuthOptions { Admin = { Password = "x" }, Mcp = { Url = "https://pipeline.example.com/mcp" } };
        Errors(options).Should().ContainSingle(e => e.Contains("OIDC is disabled"));
    }

    [Fact]
    public void NeitherLoginMethod_Fails()
    {
        var options = Valid();
        options.Admin.Enabled = false;
        options.Oidc.Enabled = false;
        Errors(options).Should().ContainSingle(e => e.Contains("cannot be disabled"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void AdminEnabledWithoutPassword_Fails(string? password)
    {
        var options = Valid();
        options.Admin.Password = password;
        Errors(options).Should().ContainSingle(e => e.Contains("Auth:Admin:Password"));
    }

    [Fact]
    public void AdminDisabledWithoutPassword_Succeeds()
    {
        var options = Valid();
        options.Admin.Enabled = false;
        options.Admin.Password = null;
        Validator.Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a url")]
    [InlineData("/realms/relative")]
    [InlineData("file:///realms/acme")]
    [InlineData("ftp://kc.example.com/realms/acme")]
    public void OidcWithoutAbsoluteIssuer_Fails(string? issuer)
    {
        var options = Valid();
        options.Oidc.Issuer = issuer;
        Errors(options).Should().ContainSingle(e => e.Contains("Auth:Oidc:Issuer"));
    }

    [Fact]
    public void OidcWithoutClientId_Fails()
    {
        var options = Valid();
        options.Oidc.ClientId = " ";
        Errors(options).Should().ContainSingle(e => e.Contains("Auth:Oidc:ClientId"));
    }

    [Fact]
    public void OidcWithoutClientSecret_Fails()
    {
        var options = Valid();
        options.Oidc.ClientSecret = null;
        Errors(options).Should().ContainSingle(e => e.Contains("Auth:Oidc:ClientSecret"));
    }

    [Fact]
    public void OidcDisabled_DoesNotRequireOidcFields()
    {
        var options = new AuthOptions { Admin = { Password = "x" }, Oidc = { Enabled = false, Issuer = null } };
        Validator.Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Theory]
    [InlineData("0h")]
    [InlineData("abc")]
    [InlineData("12")]
    [InlineData("")]
    public void InvalidSessionDuration_Fails(string duration)
    {
        var options = Valid();
        options.SessionDuration = duration;
        Errors(options).Should().ContainSingle(e => e.Contains("Auth:SessionDuration"));
    }

    [Fact]
    public void NonPositiveRateLimit_Fails()
    {
        var options = Valid();
        options.LoginRateLimitPerMinute = 0;
        Errors(options).Should().ContainSingle(e => e.Contains("LoginRateLimitPerMinute"));
    }

    [Theory]
    [InlineData("admin")]
    [InlineData("superuser")]
    public void InvalidDefaultRole_Fails(string role)
    {
        var options = Valid();
        options.Rbac.DefaultRole = role;
        Errors(options).Should().ContainSingle(e => e.Contains("Auth:Rbac:DefaultRole"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("readonly")]
    [InlineData("Operator")]
    public void AllowedDefaultRole_Succeeds(string role)
    {
        var options = Valid();
        options.Rbac.DefaultRole = role;
        Validator.Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void BindingWithUnknownRole_Fails()
    {
        var options = Valid();
        options.Rbac.Bindings.Add(new RoleBindingOptions { Group = "g", Role = "superuser" });
        Errors(options).Should().ContainSingle(e => e.Contains("Bindings:3") && e.Contains("unknown role"));
    }

    [Fact]
    public void BindingWithBothGroupAndUser_Fails()
    {
        var options = Valid();
        options.Rbac.Bindings.Add(new RoleBindingOptions { Group = "g", User = "u", Role = "readonly" });
        Errors(options).Should().ContainSingle(e => e.Contains("Bindings:3") && e.Contains("exactly one"));
    }

    [Fact]
    public void BindingWithNeitherGroupNorUser_Fails()
    {
        var options = Valid();
        options.Rbac.Bindings.Add(new RoleBindingOptions { Role = "readonly" });
        Errors(options).Should().ContainSingle(e => e.Contains("Bindings:3") && e.Contains("exactly one"));
    }

    [Fact]
    public void AdminBoundToNonDefaultProject_Succeeds()
    {
        var options = Valid();
        options.Rbac.Bindings.Add(new RoleBindingOptions { Group = "g", Role = "admin", ProjectId = "6f1c2a9e-0000-0000-0000-000000000000" });
        Validator.Validate(null, options).Succeeded.Should().BeTrue();
    }

    [Fact]
    public void MultipleProblems_AreAllReported()
    {
        var options = Valid();
        options.Admin.Password = "";
        options.Oidc.ClientId = "";
        options.Rbac.Bindings.Add(new RoleBindingOptions { Role = "nope" });
        Errors(options).Should().HaveCount(4);
    }

    // ── Requirement 9: project binding by ID validation ──────────────────────

    [Fact]
    public void OldProjectKey_IsRefused_WithMigrationMessage()
    {
        var options = Valid();
        options.Rbac.Bindings.Add(new RoleBindingOptions { Group = "g", Role = "operator", Project = "payments" });
        var errors = Errors(options).ToList();
        errors.Should().ContainSingle(e => e.Contains("no longer supported") && e.Contains("projectId"));
    }

    [Fact]
    public void NonGuidProjectId_IsRefused()
    {
        var options = Valid();
        options.Rbac.Bindings.Add(new RoleBindingOptions { Group = "g", Role = "operator", ProjectId = "payments-api" });
        Errors(options).Should().ContainSingle(e => e.Contains("which is not a project ID"));
    }

    [Fact]
    public void AdminWithDefaultProjectId_IsRefused()
    {
        var options = Valid();
        options.Rbac.Bindings.Add(new RoleBindingOptions { Group = "g", Role = "admin", ProjectId = "00000000-0000-0000-0000-000000000000" });
        Errors(options).Should().ContainSingle(e => e.Contains("Default project") && e.Contains("takes no project bindings"));
    }

    [Fact]
    public void OperatorBoundToDefaultProject_IsRefused()
    {
        var options = Valid();
        options.Rbac.Bindings.Add(new RoleBindingOptions { Group = "g", Role = "operator", ProjectId = "00000000-0000-0000-0000-000000000000" });
        Errors(options).Should().ContainSingle(e => e.Contains("Default project") && e.Contains("takes no project bindings"));
    }

    [Fact]
    public void OperatorWithGuidProjectId_Succeeds()
    {
        var options = Valid();
        options.Rbac.Bindings.Add(new RoleBindingOptions { Group = "g", Role = "operator", ProjectId = "6f1c2a9e-0000-0000-0000-000000000000" });
        Validator.Validate(null, options).Succeeded.Should().BeTrue();
    }
}
