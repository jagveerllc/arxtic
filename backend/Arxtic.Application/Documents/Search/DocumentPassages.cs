using System.Security.Cryptography;
using System.Text;

namespace Arxtic.Application.Documents.Search;

/// <summary>
/// A part of a document that is embedded as one: the blocks it covers, their text, and a hash of that and the document's
/// title. A passage with a hash that is embedded already isn't sent again.
/// </summary>
public sealed record PassageText(IReadOnlyList<string> Blocks, string Text, string Hash);

/// <summary>
/// Cuts a document into passages (CONTRACTS C43.5): neighbouring blocks, up to about a page's third, so that a passage
/// says enough to be found by its meaning and little enough to be about one thing. A heading begins a new one.
/// </summary>
public static class DocumentPassages
{
    /// <summary>A passage ends before a block that would take it over this.</summary>
    public const int TargetChars = 1600;

    /// <summary>A heading begins a new passage when the one before it has at least this much.</summary>
    public const int MinCharsBeforeHeading = 400;

    /// <summary>The most of one block that is read.</summary>
    public const int MaxBlockChars = 6000;

    /// <summary>The most passages of one document, about 300 pages.</summary>
    public const int Max = 500;

    public static IReadOnlyList<PassageText> Split(DocumentText document)
    {
        var passages = new List<PassageText>();
        var blocks = new List<string>();
        var text = new StringBuilder();
        var afterHeading = false;
        foreach (var block in document.Blocks)
        {
            var part = TextCut.Prefix(block.Text, MaxBlockChars);
            var full = text.Length + part.Length > TargetChars || (block.IsHeading && text.Length >= MinCharsBeforeHeading);
            // A heading stays with what it is about, also when that is long.
            if (full && blocks.Count > 0 && !afterHeading)
                Close();
            blocks.Add(block.Id);
            text.Append(part).Append('\n');
            afterHeading = block.IsHeading;
        }
        // A document without text is found by its title.
        if (blocks.Count > 0 || passages.Count == 0)
            Close();
        return passages.Take(Max).ToList();

        void Close()
        {
            var says = text.Length > 0 ? text.ToString().TrimEnd() : document.Title;
            var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{document.Title}\n{says}")));
            passages.Add(new PassageText(blocks.ToArray(), says, hash));
            blocks.Clear();
            text.Clear();
        }
    }
}
