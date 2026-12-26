using Arxtic.Application.Pipeline.Services;
using Arxtic.Application.Usage;
using Arxtic.Domain.Users;
using Arxtic.Domain.Workspaces;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.TestSupport;
using Jagveer.Platform.Contracts.Problems;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Arxtic.Tests.Usage;

/// <summary>The gate before a section's run: whether the workspace may use AI, who is charged and what is held.</summary>
public sealed class AiMeteringTests
{
    private readonly User _user = new("user|1", "User", "user@example.com");
    private readonly InMemoryUserRepository _users = new();
    private readonly InMemoryWorkspaceRepository _workspaces = new();
    private readonly RecordingUsageMeter _meter = new();
    private readonly Workspace _team = TestWorkspaces.Team();

    public AiMeteringTests()
    {
        _users.Users.Add(_user);
        _workspaces.Workspaces.Add(_team);
        _workspaces.AddMember(_team, _user, WorkspaceRole.Member);
    }

    [Fact]
    public async Task HoldsTokens_OnThePersonWhoAsked()
    {
        var runId = Guid.NewGuid();

        var scope = await AuthorizeAsync(_user.Id);
        await Gate().ReserveAsync(scope, runId, 4_000, CancellationToken.None);

        var held = Assert.Single(_meter.Reserved);
        Assert.Equal((_team.ExternalId, _user.Sub, "ai_tokens", $"generation-run:{runId}"),
            (held.WorkspaceId, held.AccountSub, held.Meter, held.Operation));
        Assert.Equal(4_000, held.Quantity);
    }

    [Theory]
    [InlineData("viewer")]
    [InlineData("gone")]
    [InlineData("scheduled")]
    public async Task AnOwnerIsCharged_WhenThePersonWhoAskedCantBe(string asked)
    {
        var owner = new User("user|owner", "Owner", "owner@example.com");
        _users.Users.Add(owner);
        _workspaces.AddMember(_team, owner, WorkspaceRole.Owner);
        _workspaces.Members.RemoveAll(m => m.UserId == _user.Id);
        if (asked == "viewer")
            _workspaces.AddMember(_team, _user, WorkspaceRole.Viewer);

        var scope = await AuthorizeAsync(asked == "scheduled" ? null : _user.Id);

        Assert.Equal(owner.Id, scope.AttributedTo.Id);
    }

    [Fact]
    public async Task TheRunIsSkipped_WhenNobodyCanBeCharged()
    {
        _workspaces.Members.Clear();

        await Assert.ThrowsAsync<GenerationSkippedException>(() => AuthorizeAsync(null));
    }

    [Fact]
    public async Task RefusesWorkspacesWithoutTheAppOrItsAi_AndDeletedOnes()
    {
        TestWorkspaces.SetPlan(_team, plan: null);
        await Assert.ThrowsAsync<ProductNotIncludedException>(() => AuthorizeAsync(_user.Id));

        TestWorkspaces.SetPlan(_team, TestWorkspaces.Without("ai"));
        Assert.Equal("ai", (await Assert.ThrowsAsync<FeatureNotIncludedException>(() => AuthorizeAsync(_user.Id))).Feature);

        TestWorkspaces.SetPlan(_team, TestWorkspaces.Everything);
        _team.MarkDeleted(DateTime.UtcNow);
        await Assert.ThrowsAsync<RuleException>(() => AuthorizeAsync(_user.Id));
        Assert.Empty(_meter.Reserved);
    }

    [Theory]
    [InlineData(3_001, 751)]
    [InlineData(0, 0)]
    public void Estimates_UseFourCharactersPerToken(int characters, long expected) =>
        Assert.Equal(expected, AiTokenEstimate.Of(characters));

    private Task<GenerationScope> AuthorizeAsync(Guid? asked) =>
        Gate().AuthorizeAsync(_team.Id, "section 1", asked, CancellationToken.None);

    private AiGenerationGate Gate() => new(_workspaces, _users, _meter, TimeProvider.System, NullLogger<AiGenerationGate>.Instance);
}
