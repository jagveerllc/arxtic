using Jagveer.Platform.Contracts;
using Jagveer.Platform.Contracts.Problems;

namespace Arxtic.Tests.Fakes;

/// <summary>The pages of a list in memory, as <c>ListOrder</c> reads them from the database. A cursor is the last item's key.</summary>
internal static class ListPages
{
    public static ListPage<T> Page<T, TKey>(this IEnumerable<T> ordered, Func<T, TKey> key, string? cursor, int? limit) where TKey : notnull
    {
        var items = ordered.ToList();
        var from = cursor is null ? 0 : items.FindIndex(item => key(item).ToString() == cursor) + 1;
        if (cursor is not null && from == 0)
            throw new RuleException(400, "This cursor isn't valid for this list. Start again from the first page.");
        var page = items.Skip(from).Take(Math.Clamp(limit ?? 50, 1, 100)).ToList();
        return new(page, from + page.Count < items.Count ? key(page[^1]).ToString() : null);
    }
}
