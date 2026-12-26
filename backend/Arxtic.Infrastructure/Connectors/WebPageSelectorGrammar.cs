using System.Text.RegularExpressions;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>
/// The selectors web page sources accept, parsed here rather than by AngleSharp, so that nothing outside this grammar
/// can be written, whatever AngleSharp's tokenizer would make of it (CONTRACTS C10):
/// <list type="bullet">
/// <item>type, <c>*</c>, class, id and attribute selectors (every operator, and the <c>i</c> flag: AngleSharp has no
/// <c>s</c>), without namespaces (the SVG and MathML they'd pick are dropped before matching, and AngleSharp throws on
/// some namespaced names);</item>
/// <item>the combinators space, <c>&gt;</c>, <c>+</c> and <c>~</c>, with at most
/// <see cref="WebPageSelector.MaxBacktrackingCombinators"/> spaces and <c>~</c> in each comma-separated part;</item>
/// <item><see cref="Structural"/> pseudo-classes; <c>:nth-child()</c>, <c>:nth-last-child()</c>, <c>:nth-of-type()</c>
/// and <c>:nth-last-of-type()</c> with only <c>odd</c>, <c>even</c> or An+B; and <c>:not()</c> around one compound of
/// type, class, id and attribute selectors.</item>
/// </list>
/// Names are ASCII letters, digits, <c>-</c> and <c>_</c>, starting with a letter or <c>_</c> (after at most one
/// <c>-</c>); quoted strings appear only as attribute values; whitespace is space, tab and line breaks. Everything else
/// is refused: other pseudo-classes and pseudo-elements, comments, escapes, and any <c>of</c>. No nesting can be
/// written, so a match never runs a selector inside a selector inside another.
/// </summary>
internal sealed class WebPageSelectorGrammar
{
    /// <summary>The argument-free pseudo-classes allowed (case-insensitive).</summary>
    public static readonly IReadOnlySet<string> Structural = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "first-child", "last-child", "only-child", "first-of-type", "last-of-type", "only-of-type", "empty", "root"
    };

    private static readonly HashSet<string> Nth = new(StringComparer.OrdinalIgnoreCase)
    {
        "nth-child", "nth-last-child", "nth-of-type", "nth-last-of-type"
    };

    /// <summary>
    /// An+B as AngleSharp reads it (<c>2n+1</c>, <c>-n +3</c>, <c>5</c>: no space between a sign and its digits), or
    /// <c>odd</c> or <c>even</c>.
    /// </summary>
    private static readonly Regex NthArgument = new(
        @"^[ \t\r\n\f]*(?:odd|even|[+-]?[0-9]*n(?:[ \t\r\n\f]*[+-][0-9]+)?|[+-]?[0-9]+)[ \t\r\n\f]*$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private const string Supported =
        "Web page sources take type, class, id and attribute selectors; the combinators space, >, + and ~; " +
        ":first-child, :last-child, :only-child, :first-of-type, :last-of-type, :only-of-type, :empty and :root; " +
        ":nth-child() and its variants with odd, even or An+B; and :not() around simple selectors.";

    private readonly string _text;
    private int _i;

    private WebPageSelectorGrammar(string text) => _text = text;

    /// <summary>Null when <paramref name="selector"/> is in the grammar, otherwise what is wrong.</summary>
    public static string? Check(string selector)
    {
        try
        {
            new WebPageSelectorGrammar(selector).SelectorList();
            return null;
        }
        catch (RefusedException refused)
        {
            return refused.Message;
        }
    }

    private bool AtEnd => _i >= _text.Length;

    private char Peek => _i < _text.Length ? _text[_i] : '\0';

    private void SelectorList()
    {
        SkipWhitespace();
        while (true)
        {
            Complex();
            SkipWhitespace();
            if (AtEnd)
                return;
            if (Peek != ',')
                throw Unsupported();
            _i++;
            SkipWhitespace();
        }
    }

    private void Complex()
    {
        var backtracking = 0;
        Compound(inNot: false);
        while (true)
        {
            var spaced = SkipWhitespace();
            if (AtEnd || Peek == ',')
                return;
            var combinator = ' ';
            if (Peek is '>' or '+' or '~')
            {
                combinator = Peek;
                _i++;
                SkipWhitespace();
            }
            else if (!spaced)
            {
                throw Unsupported();
            }

            if (combinator is ' ' or '~' && ++backtracking > WebPageSelector.MaxBacktrackingCombinators)
                throw new RefusedException(
                    $"The CSS selector can have at most {WebPageSelector.MaxBacktrackingCombinators} descendant (space) or ~ combinators (in each comma-separated part).");
            Compound(inNot: false);
        }
    }

    /// <summary>An optional type or <c>*</c>, then classes, ids, attributes and (outside <c>:not()</c>) pseudo-classes.</summary>
    private void Compound(bool inNot)
    {
        var start = _i;
        TypeOrUniversal();
        while (!AtEnd)
        {
            switch (Peek)
            {
                case '#':
                case '.':
                    _i++;
                    if (!TryName(out _))
                        throw Unsupported();
                    break;
                case '[':
                    Attribute();
                    break;
                case ':' when inNot:
                    throw new RefusedException("The CSS selector's :not() takes only type, class, id and attribute selectors.");
                case ':':
                    PseudoClass();
                    break;
                default:
                    if (_i == start)
                        throw Unsupported();
                    return;
            }
        }
        if (_i == start)
            throw Unsupported();
    }

    /// <summary>A type name or <c>*</c>, if there is one here.</summary>
    private void TypeOrUniversal()
    {
        if (Peek == '*')
            _i++;
        else
            TryName(out _);
    }

    private void Attribute()
    {
        _i++; // [
        SkipWhitespace();
        if (!TryName(out _))
            throw Unsupported();

        SkipWhitespace();
        if (Peek == ']')
        {
            _i++;
            return;
        }
        if (Peek is '~' or '|' or '^' or '$' or '*')
            _i++;
        if (Peek != '=')
            throw Unsupported();
        _i++;
        SkipWhitespace();

        var quoted = Peek is '"' or '\'';
        if (quoted)
            QuotedString();
        else if (!TryName(out _))
            throw Unsupported();

        var spaced = SkipWhitespace();
        if (Peek == 'i' && (spaced || quoted))
        {
            _i++;
            SkipWhitespace();
        }
        if (Peek != ']')
            throw Unsupported();
        _i++;
    }

    /// <summary>
    /// A quoted attribute value. A backslash takes the next character with it (as AngleSharp reads strings), but not a
    /// line break, and a line break can't appear unescaped either.
    /// </summary>
    private void QuotedString()
    {
        var quote = Peek;
        _i++;
        while (!AtEnd && Peek != quote)
        {
            if (Peek is '\n' or '\r' or '\f')
                throw Unsupported();
            if (Peek == '\\')
            {
                _i++;
                if (AtEnd || Peek is '\n' or '\r' or '\f')
                    throw Unsupported();
            }
            _i++;
        }
        if (AtEnd)
            throw Unsupported();
        _i++;
    }

    private void PseudoClass()
    {
        _i++; // :
        if (Peek == ':')
            throw new RefusedException($"The CSS selector can't use pseudo-elements (::). {Supported}");
        if (!TryName(out var name))
            throw Unsupported();

        if (Peek != '(')
        {
            if (!Structural.Contains(name))
                throw new RefusedException($"The CSS selector can't use :{name}. {Supported}");
            return;
        }

        _i++; // (
        if (Nth.Contains(name))
        {
            var close = _text.IndexOf(')', _i);
            if (close < 0 || !NthArgument.IsMatch(_text.AsSpan(_i, close - _i)))
                throw new RefusedException($"The CSS selector's :{name}() takes only odd, even or An+B (such as 2n+1), without \"of\".");
            _i = close + 1;
            return;
        }
        if (name.Equals("not", StringComparison.OrdinalIgnoreCase))
        {
            SkipWhitespace();
            Compound(inNot: true);
            SkipWhitespace();
            if (Peek != ')')
                throw new RefusedException("The CSS selector's :not() takes one compound of type, class, id and attribute selectors.");
            _i++;
            return;
        }
        throw new RefusedException($"The CSS selector can't use :{name}(). {Supported}");
    }

    /// <summary>
    /// A name: letters, digits, <c>-</c> and <c>_</c> (ASCII), starting with a letter or <c>_</c>, or one <c>-</c> and
    /// then a letter or <c>_</c>.
    /// </summary>
    private bool TryName(out string name)
    {
        var start = _i;
        var i = _i;
        if (i < _text.Length && _text[i] == '-')
            i++;
        if (i >= _text.Length || !(char.IsAsciiLetter(_text[i]) || _text[i] == '_'))
        {
            name = string.Empty;
            return false;
        }
        while (i < _text.Length && (char.IsAsciiLetterOrDigit(_text[i]) || _text[i] is '-' or '_'))
            i++;
        _i = i;
        name = _text[start..i];
        return true;
    }

    /// <summary>Skips spaces, tabs and line breaks; whether there were any.</summary>
    private bool SkipWhitespace()
    {
        var start = _i;
        while (!AtEnd && Peek is ' ' or '\t' or '\n' or '\r' or '\f')
            _i++;
        return _i > start;
    }

    private RefusedException Unsupported()
    {
        if (Peek == '\\')
            return new RefusedException("The CSS selector can't use backslash escapes outside quotes.");
        if (Peek == '/' && _i + 1 < _text.Length && _text[_i + 1] == '*')
            return new RefusedException("The CSS selector can't contain comments (/* */).");
        if (AtEnd)
            return new RefusedException($"The CSS selector is not valid for a web page source: it ends too early. {Supported}");
        var rest = new string([.. _text[_i..].Take(20).Select(c => char.IsControl(c) ? ' ' : c)]);
        return new RefusedException(
            $"The CSS selector is not valid for a web page source from \"{rest}{(_text.Length - _i > 20 ? "..." : "")}\" on. {Supported}");
    }

    private sealed class RefusedException(string message) : Exception(message);
}
