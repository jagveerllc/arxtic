using System.Net.Http.Json;
using Arxtic.Application.LiveSections.Notifications;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Users;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Jagveer.Platform.Contracts.Accounts;
using Jagveer.Platform.Runtime.Email;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Arxtic.Tests.LiveSections;

/// <summary>What a person's summary says (CONTRACTS C23.3).</summary>
public sealed class DigestWriterTests : IAsyncLifetime
{
    private static readonly DateTimeOffset To = DateTimeOffset.UtcNow;
    private static readonly DateTime Yesterday = To.UtcDateTime.AddHours(-20);

    private readonly InMemoryPersonalDocumentRepository _personal;
    private readonly LiveSectionsApiHarness _h;

    public DigestWriterTests()
    {
        var documents = new InMemoryDocumentRepository();
        _personal = new InMemoryPersonalDocumentRepository(documents);
        _h = new LiveSectionsApiHarness(documents: documents, more: services => services
            .AddSingleton<IPersonalDocumentRepository>(_personal)
            .AddSingleton<IDocumentSharingRepository>(new InMemoryDocumentSharingRepository { Documents = documents }));
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync() => await _h.DisposeAsync();

    private async Task<Digest?> WriteAsync(User who)
    {
        await using var scope = _h.Factory.Services.CreateAsyncScope();
        return await ActivatorUtilities.CreateInstance<DigestWriter>(scope.ServiceProvider)
            .WriteAsync(who.Sub, new DigestWindow(DigestPeriod.Daily, To.AddDays(-1), To), CancellationToken.None);
    }

    /// <summary>A change to the document by its live section, or by <paramref name="author"/>, which waits.</summary>
    private Suggestion Change(Guid document, string summary, DateTime? at = null, User? author = null)
    {
        SuggestionEditDraft edit = new("b1", "replace", "x", SuggestionEditVerdict.Ok, [], []);
        var change = author is null
            ? Suggestion.ForSectionRun(Guid.NewGuid(), _h.Acme.Id, document, Guid.NewGuid(), Guid.NewGuid(), "Prices", summary, [edit], at ?? Yesterday)
            : Suggestion.ForAuthor(Guid.NewGuid(), _h.Acme.Id, document, null, SuggestionAuthorKind.Assistant, author.Id, author.DisplayName, summary, [edit], at ?? Yesterday);
        change.RecordPatch([0], direct: false, [0], new Dictionary<int, string>(), ["b1"], at ?? Yesterday);
        _h.Store.Suggestions.Add(change);
        return change;
    }

    private Suggestion Applied(Guid document, string summary, User by, DateTime? at = null)
    {
        var change = Change(document, summary, at);
        change.ResolveBlocks(accept: true, ["b1"], [], by.Id, at ?? Yesterday);
        return change;
    }

    private void Star(User who, Guid document) => _personal.Stars.Add(new DocumentStar(who.Id, document, _h.Acme.Id, Yesterday));

    [Fact]
    public async Task ItCountsTheChangesThatCameAndStillWait_AndSaysThemByDocument()
    {
        var (brief, plan) = (await _h.CreateDocumentAsync(), await _h.CreateDocumentAsync());
        Change(brief, "Starter went from $12 to $15.");
        Change(brief, "Pro went from $30 to $35.");
        Change(plan, "The launch moved to May.");
        Change(brief, "Older than the summary.", at: To.UtcDateTime.AddDays(-2));
        Change(brief, "My own request.", author: _h.Member);

        var digest = await WriteAsync(_h.Member);

        digest!.Subject.Should().Be("3 changes wait for your review");
        digest.Items.Should().BeEquivalentTo(
        [
            new EmailItem("2 changes wait in Competitor brief · Acme", "Starter went from $12 to $15.\nPro went from $30 to $35.",
                $"https://arxtic.example.com/w/{_h.Acme.Slug}/d/{brief}?panel=changes"),
            new EmailItem("1 change waits in Competitor brief · Acme", "The launch moved to May.",
                $"https://arxtic.example.com/w/{_h.Acme.Slug}/d/{plan}?panel=changes")
        ]);
        digest.Action.Should().Be(new EmailAction("Review the changes", $"https://arxtic.example.com/w/{_h.Acme.Slug}/review"));
    }

    [Fact]
    public async Task ItSaysWhatWentIntoTheDocumentsTheyStarredOrOpened_AndNothingOfTheOthers()
    {
        var (starred, opened, other) = (await _h.CreateDocumentAsync(), await _h.CreateDocumentAsync(), await _h.CreateDocumentAsync());
        Star(_h.Viewer, starred);
        _personal.Visits.Add(new DocumentVisit(_h.Viewer.Id, opened, _h.Acme.Id, Yesterday.AddDays(-9)));
        Applied(starred, "Starter went from $12 to $15.", _h.Member);
        Applied(opened, "The launch moved to May.", _h.Owner);
        Applied(other, "Nobody they know.", _h.Member);
        Applied(starred, "Older than the summary.", _h.Member, at: To.UtcDateTime.AddDays(-2));
        Change(starred, "Waits, but they can't edit.");

        var digest = await WriteAsync(_h.Viewer);

        digest!.Subject.Should().Be("2 documents were updated");
        digest.Items.Select(i => (i.Text, i.Url)).Should().BeEquivalentTo(
        [
            ("Starter went from $12 to $15.", $"https://arxtic.example.com/w/{_h.Acme.Slug}/d/{starred}"),
            ("The launch moved to May.", $"https://arxtic.example.com/w/{_h.Acme.Slug}/d/{opened}")
        ]);
        digest.Action!.Url.Should().Be("https://arxtic.example.com/");
    }

    [Fact]
    public async Task WhatTheyAcceptedThemselvesIsNoNews_AndWithoutNewsThereIsNoEmail()
    {
        var brief = await _h.CreateDocumentAsync();
        Star(_h.Member, brief);
        Star(_h.Owner, brief);
        Applied(brief, "Starter went from $12 to $15.", _h.Member);

        (await WriteAsync(_h.Member)).Should().BeNull();
        (await WriteAsync(_h.Owner))!.Subject.Should().Be("1 document was updated");
        (await WriteAsync(_h.Outsider)).Should().BeNull();
        (await WriteAsync(new User("user|gone", "Gone", "gone@example.com"))).Should().BeNull("Arxtic doesn't know them");
    }

    [Fact]
    public async Task ARestrictedDocumentIsInNobodysSummaryWhoCantOpenIt()
    {
        var brief = await _h.CreateDocumentAsync(as_: _h.Owner);
        Star(_h.Member, brief);
        Change(brief, "Waits.");
        Applied(brief, "Went in.", _h.Owner);
        (await _h.As(_h.Owner).PutAsJsonAsync(_h.Url($"documents/{brief}/restricted"), new { restricted = true })).EnsureSuccessStatusCode();

        (await WriteAsync(_h.Member)).Should().BeNull();
        (await WriteAsync(_h.Owner))!.Subject.Should().Be("1 change waits for your review");
    }

    [Fact]
    public async Task AWorkspaceWhosePlanHasNoArxticSaysNothing()
    {
        var brief = await _h.CreateDocumentAsync();
        Change(brief, "Waits.");
        (await WriteAsync(_h.Member)).Should().NotBeNull();

        _h.Acme.Update(_h.Acme.Name, _h.Acme.Slug, plan: null, _h.Acme.Revision + 1);

        (await WriteAsync(_h.Member)).Should().BeNull();
    }
}
