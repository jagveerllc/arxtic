namespace Arxtic.Application.Documents;

public static class TextCut
{
    /// <summary>
    /// The first <paramref name="maxLength"/> UTF-16 units of <paramref name="text"/> or fewer, never ending inside a
    /// surrogate pair: a lone high surrogate isn't valid text, and the database's UTF-8 encoder refuses it.
    /// </summary>
    public static string Prefix(string text, int maxLength)
    {
        if (text.Length <= maxLength)
            return text;
        var cut = Math.Max(0, maxLength);
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1]))
            cut--;
        return text[..cut];
    }
}
