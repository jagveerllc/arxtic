using System.Net;
using Arxtic.Application.Documents.Collab;
using Arxtic.Infrastructure.Collab;
using Arxtic.Tests.Collab;
using FluentAssertions;
using Jagveer.Platform.Contracts.Problems;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>
/// The collab client calls live sections add to C7, against a fake HTTP server: unwrapping a section
/// (<c>DELETE .../live-sections/{sectionId}</c>), and the <c>superseded</c> list a patch answers with.
/// </summary>
public sealed class CollabLiveSectionsContractTests : IAsyncLifetime
{
    private const string Secret = "internal-secret-for-the-contract-test-0123";
    private static readonly Guid Document = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid Section = Guid.Parse("44444444-4444-4444-8444-444444444444");
    private static readonly Guid Older = Guid.Parse("77777777-7777-4777-8777-777777777777");

    private FakeCollabServer _server = null!;

    public async Task InitializeAsync() => _server = await FakeCollabServer.StartAsync(Secret);

    public async Task DisposeAsync() => await _server.DisposeAsync();

    [Fact]
    public async Task RemoveLiveSection_DeletesTheSectionsRoute_AndReadsTheProjection()
    {
        _server.Answer = context => Results.Json(new { projection = FakeCollabServer.SampleProjection }).ExecuteAsync(context);

        var projection = await Client().RemoveLiveSectionAsync(Document, Section);

        var request = _server.Requests.Single();
        request.Method.Should().Be("DELETE");
        request.Path.Should().Be($"/internal/documents/{Document}/live-sections/{Section}");
        request.Authorization.Should().Be($"Bearer {Secret}");
        projection.StateHash.Should().Be("abc123");
    }

    [Fact]
    public async Task RemoveLiveSection_OfAnUnknownSection_IsNotFound()
    {
        _server.Answer = context => FakeCollabServer.Problem(context, 404, "not-found", "No such live section.");

        var refusal = await FluentActions.Invoking(() => Client().RemoveLiveSectionAsync(Document, Section))
            .Should().ThrowAsync<CollabRequestException>();

        refusal.Which.Kind.Should().Be(CollabErrorKind.NotFound);
        refusal.Which.Status.Should().Be((int)HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Patch_ReadsTheSupersededSuggestions_AndNoneWhenTheyAreLeftOut()
    {
        _server.Answer = context => Results.Json(new
        {
            applied = new[] { 0 },
            conflicts = Array.Empty<object>(),
            projection = FakeCollabServer.SampleProjection,
            superseded = new[] { Older }
        }).ExecuteAsync(context);
        var request = new CollabPatchRequest(Section, Guid.NewGuid(), CollabPatchMode.Suggest, [new CollabPatchEdit("replace", "p2", "Starter $15", "a1b2")]);

        (await Client().PatchAsync(Document, request)).Superseded.Should().Equal(Older);

        _server.Answer = context => Results.Json(new
        {
            applied = new[] { 0 },
            conflicts = Array.Empty<object>(),
            projection = FakeCollabServer.SampleProjection
        }).ExecuteAsync(context);
        (await Client().PatchAsync(Document, request)).Superseded.Should().BeEmpty();
    }

    [Fact]
    public async Task Patch_ReadsEachEditsBlocks_AndResolve_TheBlocksItResolved()
    {
        _server.Answer = context => Results.Json(new
        {
            applied = new[] { 0, 2 },
            conflicts = new[] { new { edit = 1, reason = "hash-mismatch" } },
            editBlocks = new[] { new[] { "p2" }, Array.Empty<string>(), new[] { "n1", "n2" } },
            projection = FakeCollabServer.SampleProjection
        }).ExecuteAsync(context);
        var request = new CollabPatchRequest(Section, Guid.NewGuid(), CollabPatchMode.Suggest, [new CollabPatchEdit("replace", "p2", "Starter $15", "a1b2")]);

        var patched = await Client().PatchAsync(Document, request);

        patched.EditBlocks.Should().NotBeNull();
        patched.EditBlocks!.Select(b => string.Join(",", b)).Should().Equal("p2", "", "n1,n2");

        _server.Answer = context => Results.Json(new
        {
            remainingBlocks = new[] { "n2" },
            resolvedBlocks = new[] { "n1" },
            projection = FakeCollabServer.SampleProjection
        }).ExecuteAsync(context);
        var resolved = await Client().ResolveSuggestionAsync(Document, Guid.NewGuid(), new CollabResolveRequest(CollabResolveAction.Accept, ["n1"], Guid.NewGuid()));
        resolved.ResolvedBlocks.Should().Equal("n1");
        resolved.RemainingBlocks.Should().Equal("n2");
    }

    [Fact]
    public async Task Patch_SendsTheSuggestionsToSupersede_ByIdOnlyWhenGiven_AndNeverTheOldFlag()
    {
        _server.Answer = context => Results.Json(new { applied = new[] { 0 }, conflicts = Array.Empty<object>(), projection = FakeCollabServer.SampleProjection })
            .ExecuteAsync(context);
        var edit = new CollabPatchEdit("replace", "p2", "Starter $15", "a1b2");

        await Client().PatchAsync(Document, new CollabPatchRequest(Section, Guid.NewGuid(), CollabPatchMode.Suggest, [edit]) { SupersedeIds = [Older] });
        await Client().PatchAsync(Document, new CollabPatchRequest(Section, Guid.NewGuid(), CollabPatchMode.Suggest, [edit]) { SupersedeIds = [] });
        await Client().PatchAsync(Document, new CollabPatchRequest(Section, Guid.NewGuid(), CollabPatchMode.Suggest, [edit]));

        var bodies = _server.Requests.Select(r => r.Body!.Value).ToList();
        bodies[0].GetProperty("supersedeIds").EnumerateArray().Select(i => i.GetGuid()).Should().Equal(Older);
        bodies[1].GetProperty("supersedeIds").GetArrayLength().Should().Be(0, "a run with nothing to replace says so");
        bodies[2].TryGetProperty("supersedeIds", out _).Should().BeFalse("other callers don't send it");
        bodies.Select(b => b.TryGetProperty("supersede", out var _)).Should().OnlyContain(present => !present, "supersede: true is gone (C25.1)");
    }

    [Fact]
    public async Task Patch_RefusesMoreSuggestionsToSupersedeThanTheCollabServiceTakes_WithoutSendingIt()
    {
        var request = new CollabPatchRequest(Section, Guid.NewGuid(), CollabPatchMode.Suggest, [new CollabPatchEdit("replace", "p2", "Starter $15", "a1b2")])
        {
            SupersedeIds = Enumerable.Range(0, CollabPatchRequest.MaxSupersedeIds + 1).Select(_ => Guid.NewGuid()).ToList()
        };

        await FluentActions.Invoking(() => Client().PatchAsync(Document, request)).Should().ThrowAsync<ArgumentException>().WithMessage("*at most 1000*");
        _server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task ADirectPatch_ReadsTheWordsItRemoved_AndASuggestOneHasNone()
    {
        _server.Answer = context => Results.Json(new
        {
            applied = new[] { 0 }, conflicts = Array.Empty<object>(), projection = FakeCollabServer.SampleProjection,
            deletion = new { removedWords = 3, totalWords = 12 }
        }).ExecuteAsync(context);
        var direct = new CollabPatchRequest(Section, Guid.NewGuid(), CollabPatchMode.Direct, [new CollabPatchEdit("delete", "p2", null, "h")], MaxDeletionShare: 0.4);

        (await Client().PatchAsync(Document, direct)).Deletion.Should().Be(new CollabDeletion(3, 12));

        _server.Answer = context => Results.Json(new { applied = new[] { 0 }, conflicts = Array.Empty<object>(), projection = FakeCollabServer.SampleProjection })
            .ExecuteAsync(context);
        (await Client().PatchAsync(Document, direct with { Mode = CollabPatchMode.Suggest, MaxDeletionShare = null })).Deletion.Should().BeNull();
    }

    [Fact]
    public async Task ARepeatedPatch_IsAlreadyApplied_AndAnUnstoredOneIsUnavailable()
    {
        var request = new CollabPatchRequest(Section, Guid.NewGuid(), CollabPatchMode.Direct, [new CollabPatchEdit("replace", "p2", "x", "h")],
            MaxDeletionShare: 0.4) { SupersedeIds = [] };

        _server.Answer = context => FakeCollabServer.Problem(context, 409, "already-applied", "This suggestion was already applied.");
        (await FluentActions.Invoking(() => Client().PatchAsync(Document, request)).Should().ThrowAsync<CollabRequestException>())
            .Which.Kind.Should().Be(CollabErrorKind.AlreadyApplied);

        _server.Answer = context => FakeCollabServer.Problem(context, 503, "unavailable", "Applied, not yet stored.");
        await FluentActions.Invoking(() => Client().PatchAsync(Document, request)).Should().ThrowAsync<CollabUnavailableException>();
    }

    [Fact]
    public async Task ADirectPatchThatRemovesTooMuch_IsALargeDeletion_AndAnotherConflictIsnt()
    {
        var request = new CollabPatchRequest(Section, Guid.NewGuid(), CollabPatchMode.Direct, [new CollabPatchEdit("delete", "p2", null, "h")],
            MaxDeletionShare: 0.4) { SupersedeIds = [] };

        _server.Answer = context => Results.Json(
            new { type = "conflict", title = "Conflict", status = 409, detail = "The patch would remove 9 of the section's 9 words.", reason = "large-deletion", deletedShare = 1, maxDeletionShare = 0.4 },
            statusCode: 409, contentType: "application/problem+json").ExecuteAsync(context);
        var refusal = (await FluentActions.Invoking(() => Client().PatchAsync(Document, request)).Should().ThrowAsync<CollabRequestException>()).Which;
        (refusal.Kind, refusal.Reason, refusal.IsLargeDeletion).Should().Be((CollabErrorKind.Conflict, "large-deletion", true));
        _server.Requests.Last().Body!.Value.GetProperty("maxDeletionShare").GetDouble().Should().Be(0.4);

        // The document over its size limits, in the trash...: a conflict without that reason.
        _server.Answer = context => FakeCollabServer.Problem(context, 409, "conflict", "The document is over its size limits, so only restoring a version can change it.");
        (await FluentActions.Invoking(() => Client().PatchAsync(Document, request)).Should().ThrowAsync<CollabRequestException>())
            .Which.IsLargeDeletion.Should().BeFalse();
        // A reason that isn't a string is none.
        _server.Answer = context => Results.Json(new { type = "conflict", status = 409, detail = "x", reason = 7 }, statusCode: 409, contentType: "application/problem+json")
            .ExecuteAsync(context);
        (await FluentActions.Invoking(() => Client().PatchAsync(Document, request)).Should().ThrowAsync<CollabRequestException>())
            .Which.Reason.Should().BeNull();
    }

    [Fact]
    public async Task ADirectPatchWithoutItsDeletionShare_OrAResolveWithoutBlocks_IsntSent()
    {
        var edit = new CollabPatchEdit("delete", "p2", null, "h");
        await FluentActions.Invoking(() => Client().PatchAsync(Document, new CollabPatchRequest(Section, Guid.NewGuid(), CollabPatchMode.Direct, [edit])))
            .Should().ThrowAsync<RuleException>().WithMessage("*maximum deletion share*");
        await FluentActions.Invoking(() => Client().PatchAsync(Document,
                new CollabPatchRequest(Section, Guid.NewGuid(), CollabPatchMode.Direct, [edit], MaxDeletionShare: 1.5)))
            .Should().ThrowAsync<RuleException>().WithMessage("*0 to 1*");
        await FluentActions.Invoking(() => Client().ResolveSuggestionAsync(Document, Guid.NewGuid(), new CollabResolveRequest(CollabResolveAction.Accept, [], Guid.NewGuid())))
            .Should().ThrowAsync<ArgumentException>();
        _server.Requests.Should().BeEmpty();
    }

    [Fact]
    public async Task APatchOverTheLimits_IsntSent()
    {
        var tooMany = Enumerable.Range(0, CollabPatchRequest.MaxEdits + 1).Select(i => new CollabPatchEdit("insert_after", "p1", $"- {i}")).ToList();
        var tooLarge = new CollabPatchEdit("replace", "p1", new string('x', CollabPatchRequest.MaxEditMarkdownBytes + 1), "h");

        await FluentActions.Invoking(() => Client().PatchAsync(Document, new CollabPatchRequest(Section, Guid.NewGuid(), CollabPatchMode.Suggest, tooMany)))
            .Should().ThrowAsync<RuleException>().WithMessage("*at most 40 edits*");
        await FluentActions.Invoking(() => Client().PatchAsync(Document, new CollabPatchRequest(Section, Guid.NewGuid(), CollabPatchMode.Suggest, [tooLarge])))
            .Should().ThrowAsync<RuleException>().WithMessage("*64 KiB*");
        _server.Requests.Should().BeEmpty();
    }

    private HttpCollabClient Client()
    {
        var http = new HttpClient(HttpCollabClient.CreateHandler());
        HttpCollabClient.Configure(http);
        return new HttpCollabClient(http, Options.Create(new CollabOptions { Url = _server.Url, InternalSecret = Secret }),
            NullLogger<HttpCollabClient>.Instance);
    }
}
