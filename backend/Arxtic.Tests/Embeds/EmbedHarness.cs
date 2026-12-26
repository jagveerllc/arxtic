using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Arxtic.Application.Documents.Collab;
using Arxtic.Domain.Documents;
using Arxtic.Domain.LiveSections;
using Arxtic.Domain.Sources;
using Arxtic.Domain.Users;
using Arxtic.Tests.Fakes;
using Arxtic.Tests.Sharing;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;

namespace Arxtic.Tests.Embeds;

/// <summary>
/// The sharing harness with transclusion (CONTRACTS C42): document B (the harness's "Competitor brief") shows the live
/// section S ("Plans") of document A ("Pricing source"), both in Acme. A holds C18.5's canaries where the API could
/// leak them from: a pending suggestion's text and summary, S's instruction, and an API source's URL among S's inputs.
/// The fake collab service renders S as its accepted reader view only ("Starter is $15 a month."), as the real one
/// does; what the API asks it for is recorded. Other workspace's document has a section of its own (<see cref="ForeignSection"/>),
/// and B a section of its own (<see cref="HostSection"/>), for forged embeds.
/// </summary>
public sealed class EmbedHarness : IAsyncDisposable
{
    public const string PendingCanary = "CANARY-PENDING-7f3a";
    public const string InstructionCanary = "CANARY-INSTRUCTION-91c2";
    public const string SourceUrlCanary = "canary-api-token-55d1";
    public const string CommentCanary = "CANARY-COMMENT-2b8e";
    public const string AcceptedText = "Starter is $15 a month.";

    public SharingHarness H { get; }
    public InMemorySectionEmbedRepository Embeds { get; }

    public Document Host => H.Doc;
    public Document Source { get; }
    public LiveSection Section { get; }
    public LiveSection ForeignSection { get; }
    public LiveSection HostSection { get; }
    public Source ApiSource { get; }

    /// <summary>A guest with View on B only.</summary>
    public User GuestOnHost => H.Gus;

    /// <summary>A guest with Comment on B and View on A.</summary>
    public User GuestOnBoth => H.Gwen;

    public DocumentShare GuestShareOnSource { get; }

    public EmbedHarness(Dictionary<string, string?>? settings = null)
    {
        InMemorySectionEmbedRepository? embeds = null;
        H = new SharingHarness(settings, services => services.AddSingleton<ISectionEmbedRepository>(_ => embeds!));
        Embeds = embeds = new InMemorySectionEmbedRepository(H.Documents, H.Store);
        var now = DateTime.UtcNow;

        Source = H.AddDocument(H.Acme, H.Roadmap, H.Owner, "Pricing source");
        Section = AddSection(Source, "Plans", $"Keep the plans current. {InstructionCanary}");
        ForeignSection = AddSection(H.Foreign, "Their plans", null);
        HostSection = AddSection(Host, "Our plans", null);
        // Stored long ago, as B's and the other workspace's: whatever a test stores later is newer (Stamp).
        H.Documents.Projections[Source.Id] = (FakeCollabClient.ProjectionOf(AcceptedText, Section.Id) with { StateHash = "a-1" }, now.AddMinutes(-5));

        // The API source S reads; its URL carries a token.
        ApiSource = new Source(H.Roadmap.Id, ConnectorType.Api, "Billing API", $$"""{"url":"https://billing.internal/plans?token={{SourceUrlCanary}}"}""");
        H.Sources.Sources.Add(ApiSource);
        Section.SetInputs([new SectionInputSpec(SectionInputKind.Source, ApiSource.Id)], now);

        // A pending suggestion in A's section, with a canary in its text.
        var suggestion = Suggestion.ForSectionRun(Guid.NewGuid(), Source.WorkspaceId, Source.Id, Section.Id, Guid.NewGuid(),
            "Plans", $"Raise Starter {PendingCanary}",
            [new SuggestionEditDraft("b0", "replace", $"Starter is {PendingCanary}", SuggestionEditVerdict.Ok, [], [])], now);
        suggestion.RecordPatch([0], false, new HashSet<int> { 0 }, new Dictionary<int, string>(), ["b0"], now);
        H.Store.Suggestions.Add(suggestion);

        foreach (var stored in new[] { Host.Id, H.Foreign.Id })
            H.Documents.Projections[stored] = (H.Documents.Projections[stored].Projection, now.AddMinutes(-5));

        H.Collab.SeedSection(Source.Id, Section.Id, AcceptedText);
        H.Collab.SeedSection(H.Foreign.Id, ForeignSection.Id, "Their Starter is $9.");
        H.Collab.SeedSection(Host.Id, HostSection.Id, "Our own words.");

        H.Share(Host, GuestOnHost, ShareAccess.View);
        H.Share(Host, GuestOnBoth, ShareAccess.Comment);
        GuestShareOnSource = H.Share(Source, GuestOnBoth, ShareAccess.View);

        EmbedInHost(Section.Id);
    }

    public LiveSection AddSection(Document document, string title, string? instruction)
    {
        var now = DateTime.UtcNow;
        var section = new LiveSection(document.Id, document.WorkspaceId, title, instruction, LiveSectionMode.KeepCurrent, ChangesMode.AskFirst,
            SectionRhythm.OnChange(), AddPosition.Bottom, H.Owner.Id, now, now);
        H.Store.Sections.Add(section);
        return section;
    }

    /// <summary>B's stored projection: one paragraph, then an embed of each section (blocks <c>e0</c>, <c>e1</c>…).</summary>
    public void EmbedInHost(params Guid[] sectionIds) => SetProjection(Host, "hash-b", sectionIds);

    public void SetProjection(Document document, string stateHash, params Guid[] sectionIds)
    {
        var projection = FakeCollabClient.ProjectionOf("Our brief.", document.Id == Host.Id ? [HostSection.Id] : []);
        var blocks = projection.Blocks.Concat(sectionIds.Select((id, i) =>
            new ProjectionBlock($"e{i}", ProjectionBlock.EmbedType, null, "", $"<!-- arxtic:embed {id} -->", $"he{i}", []) { EmbedSectionId = id })).ToList();
        H.Documents.Projections[document.Id] = (projection with
        {
            StateHash = stateHash,
            Blocks = blocks,
            Embeds = sectionIds.Select((id, i) => new ProjectionEmbed($"e{i}", id)).ToList()
        }, Stamp());
    }

    private DateTime _stamped = DateTime.MinValue;

    /// <summary>
    /// When a projection the test stores was stored: settled (the sweep reads it), and after every one stored before, as
    /// the database's now() moves forward, so the sweep's cursor never passes it however slow the machine.
    /// </summary>
    private DateTime Stamp()
    {
        var at = DateTime.UtcNow.AddSeconds(-30);
        _stamped = at > _stamped ? at : _stamped.AddMilliseconds(1);
        return _stamped;
    }

    /// <summary>A's stored state changed (an accept, or an edit the collab service stored).</summary>
    public void SourceStored(string stateHash, params string[] paragraphs)
    {
        var (projection, _) = H.Documents.Projections[Source.Id];
        H.Documents.Projections[Source.Id] = (projection with { StateHash = stateHash }, Stamp());
        if (paragraphs.Length > 0)
            H.Collab.SeedSection(Source.Id, Section.Id, paragraphs);
    }

    public string EmbedUrl(Guid sectionId, bool shared, Document? host = null) =>
        shared ? $"/api/shared/documents/{(host ?? Host).Id}/embeds/{sectionId}" : H.Url($"documents/{(host ?? Host).Id}/embeds/{sectionId}");

    /// <summary>The embed through the route a person of this kind uses: the workspace's for members, the shared one for guests.</summary>
    public async Task<HttpResponseMessage> GetEmbedAsync(User user, Guid sectionId, bool? shared = null, string? ifNoneMatch = null)
    {
        var client = H.As(user);
        var request = new HttpRequestMessage(HttpMethod.Get, EmbedUrl(sectionId, shared ?? IsGuest(user)));
        if (ifNoneMatch is not null)
            request.Headers.TryAddWithoutValidation("If-None-Match", ifNoneMatch);
        return await client.SendAsync(request);
    }

    public bool IsGuest(User user) => user == H.Gus || user == H.Gwen || user == H.Tess || user == H.Uma;

    public static async Task<JsonElement> ViewAsync(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.OK, body);
        return JsonDocument.Parse(body).RootElement.Clone();
    }

    /// <summary>Every string in the JSON (names and values), parsed, for leak checks.</summary>
    public static List<string> Strings(JsonElement element)
    {
        var found = new List<string>();
        Walk(element);
        return found;

        void Walk(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    foreach (var p in e.EnumerateObject())
                    {
                        found.Add(p.Name);
                        Walk(p.Value);
                    }
                    break;
                case JsonValueKind.Array:
                    foreach (var child in e.EnumerateArray())
                        Walk(child);
                    break;
                case JsonValueKind.String:
                    found.Add(e.GetString()!);
                    break;
            }
        }
    }

    /// <summary>The canaries, and what an answer must not name unless it shows the section.</summary>
    public static readonly string[] Canaries = [PendingCanary, InstructionCanary, SourceUrlCanary, CommentCanary];

    /// <summary>What the API asked the collab service to render, as <c>render-section &lt;doc&gt; &lt;view&gt; &lt;section&gt;</c>.</summary>
    public List<string> RenderCalls() => H.Collab.Calls.Where(c => c.StartsWith("render", StringComparison.Ordinal)).ToList();

    public async ValueTask DisposeAsync() => await H.DisposeAsync();
}
