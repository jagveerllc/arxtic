using System.Text;
using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Retrieval;
using Arxtic.Tests.Ai.Sections;
using Arxtic.Tests.Fakes;
using FluentAssertions;
using Jagveer.Platform.Runtime.Ai;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Arxtic.Tests.Retrieval;

/// <summary>
/// The source digest with retrieval (C43.4, C43.6): off, it is today's digest byte for byte; on, a long source's
/// prompt holds the passages that answer the section, and its citations verify against the full text; every failure
/// falls back to today's excerpts.
/// </summary>
public class RetrievalDigestTests
{
    private const string Answer = "Acme pricing: the Starter plan is $15 per month for up to 3 seats, and the Team plan is $49 per month for up to 20 seats.";
    private const string Excerpt = "Note 00016. Our Lisbon office opened in 2006 and runs design workshops on Tuesdays.";

    private static readonly SourceInput Long = new(
        "s1", SectionTestData.SourceId, SectionTestData.SnapshotId, "Acme handbook", "WebPage", "https://acme.example/handbook",
        SectionTestData.FetchedAt, LongText(), "+Note 09999. Our Perth office moved.", "hash-of-the-handbook");

    private readonly StubEmbeddingClient _embeddings = new();
    private readonly EmbeddingBill _bill = new();
    private readonly InMemoryChunkStore _store;
    private readonly RecordingEmbeddingQueue _queue = new();

    public RetrievalDigestTests() => _store = new() { WorkspaceId = _bill.Workspace.Id };

    private static string Query => RetrievalQuery.ForSection("Pricing", "Table of Acme's plans: name, monthly price, seat limit",
        SectionTestData.DefaultBlocks().Select(b => b.Text));

    /// <summary>About 300 KB of handbook notes with the pricing paragraph in the middle.</summary>
    private static string LongText()
    {
        string[] cities = ["Lisbon", "Oslo", "Austin", "Kyoto", "Nairobi", "Lima", "Hanoi", "Perth"];
        string[] topics = ["design", "safety", "writing", "gardening", "photography", "cooking", "chess", "pottery"];
        string[] days = ["Mondays", "Tuesdays", "Wednesdays", "Thursdays", "Fridays"];
        var text = new StringBuilder();
        for (var i = 1; text.Length < 300_000; i++)
        {
            text.Append($"Note {i:00000}. Our {cities[i % cities.Length]} office opened in {1990 + i % 30} and runs {topics[i % topics.Length]} workshops on {days[i % days.Length]}.\n\n");
            if (i == 1700)
                text.Append(Answer).Append("\n\n");
        }
        return text.ToString().TrimEnd();
    }

    private SourceDigest Digest(IAiClient ai, ISourceRetriever? retriever) =>
        new(ai, new SourceSummaryCache(), NullLogger<SourceDigest>.Instance, retriever);

    private SourceRetriever Retriever(RetrievalOptions? options = null) =>
        new(Options.Create(options ?? RetrievalTestOptions.On()), Options.Create(RetrievalTestOptions.Ai()), _embeddings, _store,
            new QueryEmbedder(_embeddings, new QueryEmbeddingCache(), _bill.Meter(), NullLogger<QueryEmbedder>.Instance), _queue, NullLogger<SourceRetriever>.Instance);

    private static ScriptedAiClient ExcerptingAi() => new ScriptedAiClient().Then(new { excerpts = Excerpt });

    [Fact]
    public void TheFixture_IsALongSource()
    {
        Long.Text.Length.Should().BeInRange(300_000, 301_000);
        Long.Text.Should().Contain(Answer);
    }

    [Fact]
    public async Task On_ALongSourcesPrompt_HoldsThePassagesThatAnswerTheSection_AndItsCitationsVerify()
    {
        await _store.EmbedAsync(Long.SourceId, Long.SnapshotId!.Value, Long.Text, _embeddings);
        var ai = new ScriptedAiClient();

        var item = await Digest(ai, Retriever()).PrepareAsync(Long with { RetrievalQuery = Query }, 6000);

        item.Summarized.Should().BeTrue("retrieved passages are marked as excerpts");
        item.Text.Should().Contain(Answer);
        item.Text.Length.Should().BeLessThanOrEqualTo((6000 - SourceDigest.EstimateTokens(item.Diff)) * SourceDigest.CharsPerToken);
        item.FullText.Should().Be(Long.Text);
        item.Diff.Should().Be(Long.Diff);
        item.Usage.Should().BeNull("nobody is charged for the query");
        ai.Requests.Should().BeEmpty("no excerpt pre-pass runs");
        foreach (var passage in item.Text.Split(SourceRetriever.Separator))
            Long.Text.Should().Contain(passage);

        var context = SectionTestData.Context(source: item);
        var validated = new PatchValidator(Options.Create(new PatchValidatorOptions())).Validate(SectionTestData.Patch(
            SectionTestData.Replace("b3", "| Plan | Price | Seats |\n|---|---|---|\n| Starter | $15 | 3 seats |\n| Team | $49 | 20 seats |",
                SectionTestData.Cite("the Starter plan is $15 per month for up to 3 seats"))), context);
        validated.Edits.Should().ContainSingle().Which.Citations.Should().ContainSingle().Which.Verified.Should().BeTrue();
    }

    [Fact]
    public async Task Off_TheDigestIsUnchanged_ByteForByte()
    {
        await _store.EmbedAsync(Long.SourceId, Long.SnapshotId!.Value, Long.Text, _embeddings);
        var withQuery = Long with { RetrievalQuery = Query };

        var baselineAi = ExcerptingAi();
        var baseline = await Digest(baselineAi, null).PrepareAsync(Long, 6000);
        var offAi = ExcerptingAi();
        var off = await Digest(offAi, Retriever(new RetrievalOptions())).PrepareAsync(withQuery, 6000);
        var noQueryAi = ExcerptingAi();
        var noQuery = await Digest(noQueryAi, Retriever()).PrepareAsync(Long, 6000);

        off.Should().BeEquivalentTo(baseline);
        noQuery.Should().BeEquivalentTo(baseline);
        baseline.Text.Should().Be(Excerpt);
        offAi.Requests.Single().Prompt.Should().Be(baselineAi.Requests.Single().Prompt);
        noQueryAi.Requests.Single().Prompt.Should().Be(baselineAi.Requests.Single().Prompt);
        _embeddings.Queries.Should().BeEmpty("retrieval was never asked");
    }

    [Fact]
    public async Task ASourceThatFits_NeedsNoRetrieval()
    {
        var small = Long with { Text = SectionTestData.SourceText, Diff = null, RetrievalQuery = Query };

        var item = await Digest(new ScriptedAiClient(), Retriever()).PrepareAsync(small, 6000);

        item.Summarized.Should().BeFalse();
        item.Text.Should().Be(SectionTestData.SourceText);
        _embeddings.Calls.Should().BeEmpty();
        _queue.Queued.Should().BeEmpty();
    }

    [Fact]
    public async Task NoChunksYet_FallsBackToExcerpts_AndQueuesTheSnapshot()
    {
        var ai = ExcerptingAi();

        var item = await Digest(ai, Retriever()).PrepareAsync(Long with { RetrievalQuery = Query }, 6000);

        item.Text.Should().Be(Excerpt);
        ai.Requests.Should().ContainSingle().Which.Name.Should().Be("source_excerpts");
        _queue.Queued.Should().Equal(Long.SnapshotId!.Value);
    }

    [Fact]
    public async Task AProviderAnswering500_FallsBackToExcerpts()
    {
        await _store.EmbedAsync(Long.SourceId, Long.SnapshotId!.Value, Long.Text, _embeddings);
        _embeddings.Fail = true;
        var ai = ExcerptingAi();

        var item = await Digest(ai, Retriever()).PrepareAsync(Long with { RetrievalQuery = Query }, 6000);

        item.Text.Should().Be(Excerpt);
        item.Usage.Should().Be(ScriptedAiClient.Usage);
    }

    [Fact]
    public async Task ADimensionChange_FallsBackToExcerpts_AndEmbedsAgain()
    {
        await _store.EmbedAsync(Long.SourceId, Long.SnapshotId!.Value, Long.Text, new StubEmbeddingClient(dimensions: 256));
        var ai = ExcerptingAi();

        var item = await Digest(ai, Retriever()).PrepareAsync(Long with { RetrievalQuery = Query }, 6000);

        item.Text.Should().Be(Excerpt);
        _queue.Queued.Should().Equal(Long.SnapshotId!.Value);
    }
}
