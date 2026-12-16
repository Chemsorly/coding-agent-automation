using System.Security.Claims;
using AwesomeAssertions;
using CodingAgent.Web.Auth;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;

namespace CodingAgent.Web.UnitTests.Auth;

/// <summary>
/// Covers the OpenID Connect token-validated callback that <see cref="OidcRegistration"/> wires up.
/// The callback only runs in the full Keycloak integration tests, which are excluded from the
/// coverage run, so it is exercised here through the real options registration.
/// </summary>
public sealed class OidcRegistrationTests
{
    [Fact]
    public async Task OnTokenValidated_WithEnabledLogger_LogsLoginSucceededForSubject()
    {
        // The success LogInformation is wrapped in `if (logger.IsEnabled(LogLevel.Information))`.
        var logger = new Mock<ILogger>();
        logger.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);
        var loggerFactory = new Mock<ILoggerFactory>();
        loggerFactory.Setup(f => f.CreateLogger(It.IsAny<string>())).Returns(logger.Object);

        var services = new ServiceCollection();
        services.AddSingleton(loggerFactory.Object);
        services.AddSingleton(TimeProvider.System);
        services.Configure<AuthOptions>(o =>
        {
            o.Oidc.Enabled = true;
            o.Oidc.Name = "Test";
            o.Oidc.Issuer = "https://idp.invalid";
            o.Oidc.ClientId = "client";
            o.Oidc.ClientSecret = "secret";
        });
        services.AddAuthentication().AddOidcLogin();

        await using var provider = services.BuildServiceProvider();
        var options = provider.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>()
            .Get(OidcRegistration.OidcScheme);

        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", "subject-1"), new Claim("email", "user@example.com")], "test"));
        var properties = new AuthenticationProperties();
        var context = new TokenValidatedContext(
            new DefaultHttpContext(),
            new AuthenticationScheme(OidcRegistration.OidcScheme, "oidc", typeof(OpenIdConnectHandler)),
            options,
            principal,
            properties);

        await options.Events.OnTokenValidated(context);

        context.Principal.Should().NotBeNull("the callback replaces the token principal with the session principal");
        properties.IsPersistent.Should().BeTrue();
        properties.ExpiresUtc.Should().NotBeNull("the session expiry must be applied to the auth properties");
        properties.AllowRefresh.Should().BeFalse();
        logger.Verify(
            l => l.Log(
                LogLevel.Information,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, _) => v.ToString()!.Contains("Login succeeded for subject 'subject-1'")),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once,
            "the login-succeeded log must be emitted when Information is enabled");
    }
}
