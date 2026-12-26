using System.Globalization;
using System.Text;
using System.Text.Json;
using Arxtic.Application.Ai.Sections;
using Arxtic.Application.Collaboration.Comments;
using Arxtic.Application.Documents.Collab;
using Arxtic.Application.Documents.Queries;
using Arxtic.Domain.Collaboration;
using static Jagveer.Platform.Runtime.Tools.ToolSchema;

namespace Arxtic.Application.Tools;

/// <summary>
/// <c>comment</c> (C26.2): starts a comment thread on a document, on a passage of one block or on the whole document.
/// The tool finds the first occurrence of the quote (C2-normalized) in the block's text and makes the C19 points from
/// it; the collab service checks the quote again at those points, so a comment never lands on other text.
/// The comment is the person's, shown "via" the agent's name (<see cref="ToolCaller.AgentName"/>). Known
/// limit: the points come from the block's projected text, so in a block with mentions, images or pending suggestions
/// before the quote, or with several paragraphs (a list, a table), the anchor can miss: that is a <c>conflict</c>, and
/// commenting on the whole document still works.
/// </summary>
public sealed class CommentTool(ToolServices services, ICollabClient collab) : ArxticTool<CommentTool.Input>(services)
{
    public sealed record Anchor(string Block, string Quote);

    public sealed record Input(Guid DocumentId, Anchor? Anchor, string Body);

    private static readonly JsonElement InputJson = Root(Obj(
        Req("documentId", Id()),
        Opt("anchor", Obj(
            Req("block", Str("The block's ID from read_document", maxLength: 100, minLength: 1)),
            Req("quote", Str("The passage of the block to comment on; its first occurrence is used", maxLength: CommentThread.MaxQuoteLength, minLength: 1)))),
        Req("body", Str("Markdown; mention someone as @[Name](arxtic-user:<userId>)", maxLength: Comment.MaxBodyLength, minLength: 1))));

    private static readonly JsonElement OutputJson = Root(ToolShapes.Thread());

    public override string Name => "comment";
    public override string Description =>
        "Starts a comment thread on a document: on a passage of one block (anchor: block ID and the exact text), or on the whole document. " +
        "Needs access to comment on the document.";
    public override ToolScope Scope => ToolScope.Comment;
    public override JsonElement InputSchema => InputJson;
    public override JsonElement OutputSchema => OutputJson;

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        CommentAnchorRequest? anchor = null;
        if (input.Anchor is { } wanted)
        {
            // Read access first, as the API's route would refuse it: nothing about the document is read otherwise.
            await Services.Mediator.Send(new GetDocumentQuery(caller.Sub, caller.WorkspaceSlug, input.DocumentId), cancellationToken);
            var projection = await collab.GetProjectionAsync(input.DocumentId, cancellationToken);
            var block = projection.Blocks.FirstOrDefault(b => b.Id == wanted.Block)
                        ?? throw new ToolException(ToolErrors.InvalidInput, "input.anchor.block: isn't a block of this document now; read it again");
            var range = QuoteRange.Find(block.Text, wanted.Quote)
                        ?? throw new ToolException(ToolErrors.InvalidInput, "input.anchor.quote: isn't in that block's text");
            anchor = new CommentAnchorRequest(new TextPointRequest(block.Id, range.Start), new TextPointRequest(block.Id, range.End), range.Text);
        }
        try
        {
            var thread = await Services.Mediator.Send(
                new CreateCommentThreadCommand(caller.Sub, caller.WorkspaceSlug, input.DocumentId, anchor, null, input.Body, caller.AgentName), cancellationToken);
            return new ToolOutput(ToolThread.From(thread));
        }
        catch (AnchorMovedException)
        {
            throw new ToolException(ToolErrors.Conflict,
                "The comment couldn't be anchored there: the text changed, or the block holds mentions, images, pending suggestions or several paragraphs " +
                "before the quote. Read the document again, quote a passage nearer the start of the block, or comment without an anchor.");
        }
    }
}

/// <summary><c>reply</c> (C26.2): adds a comment to a thread, shown "via" the agent like <c>comment</c>'s.</summary>
public sealed class ReplyTool(ToolServices services) : ArxticTool<ReplyTool.Input>(services)
{
    public sealed record Input(Guid ThreadId, string Body);

    private static readonly JsonElement InputJson = Root(Obj(
        Req("threadId", Id()),
        Req("body", Str("Markdown; mention someone as @[Name](arxtic-user:<userId>)", maxLength: Comment.MaxBodyLength, minLength: 1))));

    private static readonly JsonElement OutputJson = Root(ToolShapes.Comment());

    public override string Name => "reply";
    public override string Description => "Replies to a comment thread. Needs access to comment on its document.";
    public override ToolScope Scope => ToolScope.Comment;
    public override JsonElement InputSchema => InputJson;
    public override JsonElement OutputSchema => OutputJson;

    protected override async Task<ToolOutput> ExecuteAsync(ToolCaller caller, Input input, CancellationToken cancellationToken)
    {
        var comment = await Services.Mediator.Send(
            new ReplyToThreadCommand(caller.Sub, caller.WorkspaceSlug, input.ThreadId, input.Body, caller.AgentName), cancellationToken);
        return new ToolOutput(ToolComment.From(comment));
    }
}

/// <summary>
/// Where a quote is in a block's text: the first passage whose C2 normalization (<see cref="TextNormalization.Normalize"/>)
/// is the quote's, as UTF-16 offsets into the text, and the passage itself.
/// </summary>
public static class QuoteRange
{
    public sealed record Range(int Start, int End, string Text);

    public static Range? Find(string text, string quote)
    {
        var wanted = TextNormalization.Normalize(quote);
        if (wanted.Length == 0 || string.IsNullOrEmpty(text))
            return null;
        // The text normalized element by element, remembering where each normalized character came from.
        var normalized = new StringBuilder(text.Length);
        var from = new List<int>(text.Length);
        var space = false;
        var elements = StringInfo.GetTextElementEnumerator(text);
        while (elements.MoveNext())
        {
            var element = (string)elements.Current;
            var at = elements.ElementIndex;
            var folded = TextNormalization.Normalize(element);
            if (folded.Length == 0)
            {
                // Whitespace: one space for a run, never at the start.
                if (normalized.Length > 0 && !space)
                {
                    normalized.Append(' ');
                    from.Add(at);
                    space = true;
                }
                continue;
            }
            space = false;
            foreach (var c in folded)
            {
                normalized.Append(c);
                from.Add(at);
            }
        }
        var index = normalized.ToString().IndexOf(wanted, StringComparison.Ordinal);
        if (index < 0)
            return null;
        var start = from[index];
        var lastFrom = from[index + wanted.Length - 1];
        var end = lastFrom + StringInfo.GetNextTextElementLength(text, lastFrom);
        return new Range(start, end, text[start..end]);
    }
}
