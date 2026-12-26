using System.Text.RegularExpressions;
using Arxtic.Application.Common;
using Arxtic.Application.Documents;
using Arxtic.Domain.Collaboration;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Application.Collaboration.Comments;

/// <summary>A comment body as stored (mention labels cut), and the people and documents it mentions.</summary>
public sealed record ParsedCommentBody(string Body, IReadOnlyList<Guid> UserIds, IReadOnlyList<Guid> DocumentIds);

/// <summary>
/// Comment bodies (CONTRACTS C19.6): plain text, with mentions in C2's syntax, <c>@[label](arxtic-user:&lt;uuid&gt;)</c>
/// and <c>@[label](arxtic-document:&lt;uuid&gt;)</c>. Labels are only for display and are cut to 100 characters; who is
/// mentioned comes from the IDs. Anything else that looks like a mention (another scheme, an ID that isn't a lower-case
/// UUID, a label with brackets or a line break) is plain text.
/// </summary>
public static partial class CommentBody
{
    public const int MaxMentions = 20;
    public const int MaxLabelLength = 100;

    /// <summary>The longest excerpt of a comment shown in a notification or an email.</summary>
    public const int ExcerptLength = 300;

    [GeneratedRegex(@"@\[(?<label>[^\[\]\r\n]{1,1000})\]\(arxtic-(?<kind>user|document):(?<id>[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\)")]
    private static partial Regex Mention();

    /// <summary>
    /// Checks and reads a body: 422 <c>invalid-comment</c> when it is empty, longer than
    /// <see cref="Comment.MaxBodyLength"/> characters, or mentions more than <see cref="MaxMentions"/> people and
    /// documents.
    /// </summary>
    public static ParsedCommentBody Parse(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
            throw new InvalidCommentException("A comment can't be empty.");
        var users = new List<Guid>();
        var documents = new List<Guid>();
        var normalized = Mention().Replace(body.Trim(), match =>
        {
            var id = Guid.Parse(match.Groups["id"].Value);
            (match.Groups["kind"].Value == "user" ? users : documents).Add(id);
            var label = match.Groups["label"].Value;
            return label.Length <= MaxLabelLength ? match.Value
                : $"@[{TextCut.Prefix(label, MaxLabelLength)}](arxtic-{match.Groups["kind"].Value}:{match.Groups["id"].Value})";
        });
        if (normalized.Length > Comment.MaxBodyLength)
            throw new InvalidCommentException($"A comment is at most {Comment.MaxBodyLength:N0} characters.");
        users = users.Distinct().ToList();
        documents = documents.Distinct().ToList();
        if (users.Count + documents.Count > MaxMentions)
            throw new InvalidCommentException($"A comment mentions at most {MaxMentions} people and documents.");
        return new ParsedCommentBody(normalized, users, documents);
    }

    /// <summary>The body as plain text, each mention as <c>@label</c>.</summary>
    public static string PlainText(string body) =>
        Mention().Replace(body, match => "@" + TextCut.Prefix(match.Groups["label"].Value, MaxLabelLength));

    /// <summary>The first <see cref="ExcerptLength"/> characters of the plain text, on one line.</summary>
    public static string Excerpt(string body)
    {
        var text = string.Join(' ', PlainText(body).Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries)).Trim();
        return text.Length <= ExcerptLength ? text : TextCut.Prefix(text, ExcerptLength - 1) + "…";
    }
}

/// <summary>
/// 422 <c>invalid-comment</c>: an empty body, one over 10,000 characters, more than 20 mentions, or an anchor the
/// collab service can't use (malformed, or over 50 blocks or 10,000 characters).
/// </summary>
public sealed class InvalidCommentException(string detail) : ProblemException("invalid-comment", 422, "Invalid comment", detail);

/// <summary>409 <c>anchor-moved</c>: the text under the anchor changed (or a block is gone); retry with fresh points.</summary>
public sealed class AnchorMovedException()
    : ProblemException("anchor-moved", 409, "The text changed",
        "The text you selected changed while you were writing. Select it again and retry.");
