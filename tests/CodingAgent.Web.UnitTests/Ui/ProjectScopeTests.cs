using AwesomeAssertions;
using CodingAgent.Pipeline.Models;
using CodingAgent.Web.Ui;

namespace CodingAgent.Web.UnitTests.Ui;

/// <summary>Tests for <see cref="ProjectScope"/>: whoever uses no projects reads nothing about them (spec 062 1.8).</summary>
public sealed class ProjectScopeTests
{
    private const string Shop = "0a620000-0000-4000-8000-00000000000a";

    private static ProviderConfig Connection(string? owner) =>
        new() { Kind = ProviderKind.Issue, ProviderType = ProviderTypes.GitHub, DisplayName = "Tracker", OwnerProjectId = owner };

    [Fact]
    public void OnlyTheDefaultProject_IsNotInUse() =>
        ProjectScope.InUse([WellKnownIds.DefaultProjectId], [Connection(null)]).Should().BeFalse();

    [Fact]
    public void TheDefaultProjectOwningAConnection_IsInUse() =>
        ProjectScope.InUse([WellKnownIds.DefaultProjectId], [Connection(null), Connection(WellKnownIds.DefaultProjectId)]).Should().BeTrue();

    [Fact]
    public void ASecondProject_IsInUse() => ProjectScope.InUse([WellKnownIds.DefaultProjectId, Shop]).Should().BeTrue();

    [Fact]
    public void AProjectAdminWhoReadsOnlyTheirProject_IsInUse() => ProjectScope.InUse([Shop]).Should().BeTrue();

    [Fact]
    public void WithoutAnyProject_IsNotInUse() => ProjectScope.InUse([]).Should().BeFalse();
}
