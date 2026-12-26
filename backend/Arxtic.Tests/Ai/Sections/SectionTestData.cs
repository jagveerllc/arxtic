using Arxtic.Application.Ai.Sections;

namespace Arxtic.Tests.Ai.Sections;

/// <summary>A pricing section with a heading, a paragraph and a table, read from one web page and one upstream section.</summary>
internal static class SectionTestData
{
    public static readonly Guid SectionId = Guid.Parse("6f9c7a52-0d3e-4c1b-9b8e-2a6f1d4c3e10");
    public static readonly Guid SourceId = Guid.Parse("0b5e8d2a-41f7-4a39-8c66-93d7f1e2a4b1");
    public static readonly Guid SnapshotId = Guid.Parse("c1d2e3f4-a5b6-4c7d-8e9f-0a1b2c3d4e5f");
    public static readonly Guid UpstreamId = Guid.Parse("9a8b7c6d-5e4f-4a3b-2c1d-0e9f8a7b6c5d");
    public static readonly DateTimeOffset FetchedAt = new(2026, 10, 30, 12, 0, 0, TimeSpan.Zero);

    public const string Table = """
        | Plan | Price | Seats |
        |---|---|---|
        | Starter | $12 | 3 seats |
        | Team | $49 | 20 seats |
        """;

    public const string SourceText = """
        # Acme pricing
        Starter: $15/mo for up to 3 seats.
        Team: $49/mo for up to 20 seats.
        Enterprise: contact sales.
        """;

    public const string SourceDiff = """
        @@ -2,3 +2,3 @@
        -Starter: $12/mo for up to 3 seats.
        +Starter: $15/mo for up to 3 seats.
         Team: $49/mo for up to 20 seats.
        """;

    public static SectionRunContext Context(
        SectionMode mode = SectionMode.KeepCurrent,
        IReadOnlyList<SectionBlock>? blocks = null,
        SourcePromptItem? source = null) =>
        new(
            "Acme competitor brief",
            "What Acme sells and charges.",
            [new OutlineItem("h-intro", 2, "Overview"), new OutlineItem("b1", 2, "Pricing"), new OutlineItem("h-team", 2, "Team")],
            SectionId,
            "Pricing",
            "Table of Acme's plans: name, monthly price, seat limit",
            mode,
            blocks ?? DefaultBlocks(),
            [source ?? Source()],
            [new UpstreamPromptItem("u1", UpstreamId, "Acme overview", "Acme sells **developer tools** to 1,200 teams.")]);

    public static IReadOnlyList<SectionBlock> DefaultBlocks() =>
    [
        Block("b1", "heading", "## Pricing"),
        Block("b2", "paragraph", "Acme has two self-serve plans and an enterprise tier."),
        Block("b3", "table", Table)
    ];

    public static SourcePromptItem Source(string text = SourceText, string? diff = SourceDiff) =>
        new("s1", SourceId, SnapshotId, "Acme pricing", "WebPage", "https://acme.example/pricing", FetchedAt, diff, text, false);

    public static SectionBlock Block(string id, string type, string markdown) =>
        new(id, type, markdown, TextNormalization.Normalize(markdown.Replace("|", " ").Replace("#", "").Replace("---", "")), "hash-" + id);

    public static PatchEdit Replace(string block, string markdown, params PatchCitation[] citations) =>
        new(PatchOp.Replace, block, markdown, citations);

    public static PatchCitation Cite(string quote, string source = "s1") => new(source, quote);

    public static BlockPatch Patch(params PatchEdit[] edits) => new(true, "Starter plan price rose from $12 to $15 per month.", edits);
}
