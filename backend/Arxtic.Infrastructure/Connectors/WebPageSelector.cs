using AngleSharp.Css;
using AngleSharp.Css.Dom;
using AngleSharp.Css.Parser;
using AngleSharp.Dom;
using Arxtic.Application.Connectors;

namespace Arxtic.Infrastructure.Connectors;

/// <summary>
/// The CSS selectors a web page source may use, and matching that can't hold the worker. A selector must be in
/// <see cref="WebPageSelectorGrammar"/>, a small grammar parsed here, with no selector arguments inside others, and
/// AngleSharp must parse it too. AngleSharp matches a descendant (space) or <c>~</c> combinator by trying every
/// ancestor or earlier sibling, and again from each of those, so <see cref="SelectAll"/> matches each step of a
/// selector at most once per element instead: its work grows with the page's size, not its depth to a power, stops
/// past <see cref="MaxVisits"/>, and runs the caller's checkpoint every <see cref="CheckpointEvery"/> visits or
/// <see cref="CheckpointInterval"/>, whichever comes first.
/// </summary>
internal static class WebPageSelector
{
    /// <summary>Most descendant (space) and <c>~</c> combinators a selector may have, per comma-separated part.</summary>
    public const int MaxBacktrackingCombinators = 3;

    /// <summary>
    /// Most element visits for one match: an element tested against a step of the selector, or passed on the way to
    /// one. That is under a second of work; selectors of four steps on a page at the 100,000-element limit take
    /// under a million.
    /// </summary>
    public const int MaxVisits = 4_000_000;

    /// <summary>The checkpoint runs every so many visits...</summary>
    private const int CheckpointEvery = 1024;

    /// <summary>...and at least this often, so a small page whose visits are slow still stops in time.</summary>
    private static readonly TimeSpan CheckpointInterval = TimeSpan.FromMilliseconds(10);

    /// <summary>Null when <paramref name="selector"/> is valid and within the limits, otherwise what is wrong.</summary>
    public static string? Validate(string selector)
    {
        if (WebPageSelectorGrammar.Check(selector) is { } problem)
            return problem;
        ISelector? parsed;
        try
        {
            parsed = new CssSelectorParser().ParseSelector(selector);
        }
        catch (DomException)
        {
            // AngleSharp throws on some names it can't make an element of.
            parsed = null;
        }
        return parsed is null || !AsParsedWithinTheGrammar(parsed) ? Invalid(selector) : null;
    }

    /// <summary>
    /// What AngleSharp built agrees with the grammar: supported combinators within the cap, structural pseudo-classes
    /// and <c>:not()</c> only, and no <c>of</c>. The grammar already guarantees it; this guards against a reading of
    /// AngleSharp's that differs.
    /// </summary>
    private static bool AsParsedWithinTheGrammar(ISelector selector)
    {
        var parts = Parts.Read(selector);
        if (parts.Combinators is { } combinators
            && (combinators.Any(c => !Chain.Supported(c)) || combinators.Count(Chain.Backtracks) > MaxBacktrackingCombinators))
            return false;
        if (parts.PseudoClass is { } pseudo
            && !WebPageSelectorGrammar.Structural.Contains(pseudo)
            && !pseudo.StartsWith("not(", StringComparison.OrdinalIgnoreCase))
            return false;
        if (parts.NthOf is { Text: not "*" })
            return false;
        return (parts.Alternatives ?? parts.Steps ?? []).All(AsParsedWithinTheGrammar);
    }

    /// <summary>
    /// The elements of <paramref name="document"/> that <paramref name="selector"/> matches, in document order, as
    /// <c>QuerySelectorAll</c> finds them. The selector must pass <see cref="Validate"/>. <paramref name="checkpoint"/>
    /// runs every so often, and may throw to stop; past <paramref name="maxVisits"/> this throws
    /// <see cref="InvalidOperationException"/>.
    /// </summary>
    public static List<IElement> SelectAll(IDocument document, string selector, Action checkpoint, int maxVisits = MaxVisits)
    {
        var parsed = new CssSelectorParser().ParseSelector(selector)
                     ?? throw new SourceReadException(Invalid(selector));
        var page = new Page(document, selector, checkpoint, maxVisits);
        var alternatives = (Parts.Read(parsed).Alternatives ?? [parsed]).Select(a => new Chain(a, page)).ToList();

        var matches = new List<IElement>();
        for (var element = 0; element < page.Count; element++)
        {
            if (alternatives.Any(chain => chain.Matches(element)))
                matches.Add(page.Elements[element]);
        }

        return matches;
    }

    private static string Invalid(string selector) => $"The CSS selector \"{selector}\" is not valid.";

    /// <summary>
    /// The page's elements in document order, with each one's parent and previous element sibling (indexes, -1 for
    /// none), found once without recursion; and the visit count.
    /// </summary>
    private sealed class Page
    {
        private readonly string _selector;
        private readonly Action _checkpoint;
        private readonly int _maxVisits;
        private readonly long _checkpointTicks = (long)(CheckpointInterval.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
        private long _lastCheckpoint = System.Diagnostics.Stopwatch.GetTimestamp();
        private int _visits;

        public Page(IDocument document, string selector, Action checkpoint, int maxVisits)
        {
            _selector = selector;
            _checkpoint = checkpoint;
            _maxVisits = maxVisits;
            Scope = document.DocumentElement;

            var lastChild = new List<int>();
            var pending = new Stack<(IElement Element, int Parent)>();
            if (document.DocumentElement is { } root)
                pending.Push((root, -1));
            while (pending.Count > 0)
            {
                var (element, parent) = pending.Pop();
                var index = Elements.Count;
                Elements.Add(element);
                Parents.Add(parent);
                // Children are taken in document order, and only a child's own descendants come between two of them.
                Previous.Add(parent < 0 ? -1 : lastChild[parent]);
                if (parent >= 0)
                    lastChild[parent] = index;
                lastChild.Add(-1);

                var children = element.ChildNodes;
                for (var i = children.Length - 1; i >= 0; i--)
                {
                    if (children[i] is IElement child)
                        pending.Push((child, index));
                }
            }
        }

        public IElement? Scope { get; }

        public List<IElement> Elements { get; } = [];

        public List<int> Parents { get; } = [];

        public List<int> Previous { get; } = [];

        public int Count => Elements.Count;

        public void Visit()
        {
            if (++_visits > _maxVisits)
                throw new SourceReadException(
                    $"The CSS selector \"{_selector}\" takes too much work on this page, so its text isn't read.");
            var now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (_visits % CheckpointEvery == 0 || now - _lastCheckpoint >= _checkpointTicks)
            {
                _lastCheckpoint = now;
                _checkpoint();
            }
        }
    }

    /// <summary>
    /// One comma-separated part of a selector, matched right to left like AngleSharp's own complex selectors, but
    /// remembering, per step and element, whether the element matches the step and everything to its left
    /// (<see cref="Hit"/>), and whether an element its combinator reaches does (<see cref="Reaches"/>). Each is worked
    /// out once, so a descendant or <c>~</c> combinator costs one look at the next ancestor or sibling, not a search
    /// of all of them from every element.
    /// </summary>
    private sealed class Chain
    {
        private readonly Page _page;
        private readonly ISelector[] _steps;
        private readonly string[] _combinators;
        private readonly byte[]?[] _hits;
        private readonly byte[]?[] _reaches;
        private readonly List<int>?[] _paths;

        private const byte Unknown = 0, No = 1, Yes = 2;

        public Chain(ISelector selector, Page page)
        {
            _page = page;
            var parts = Parts.Read(selector);
            _steps = parts.Combinators is not null ? [.. parts.Steps!] : [selector];
            _combinators = [.. parts.Combinators ?? []];
            if (_combinators.FirstOrDefault(c => !Supported(c)) is { } unsupported)
                throw new SourceReadException($"The CSS selector can't use the \"{unsupported}\" combinator.");
            _hits = new byte[]?[_steps.Length];
            _reaches = new byte[]?[_steps.Length];
            _paths = new List<int>?[_steps.Length];
        }

        /// <summary>Space and <c>~</c>: any ancestor or earlier sibling, which AngleSharp searches by backtracking.</summary>
        public static bool Backtracks(string combinator) => combinator is " " or "~";

        /// <summary>The combinators this matches; <c>|</c> joins a namespace to a type on the same element.</summary>
        public static bool Supported(string combinator) => combinator is " " or ">" or "~" or "+" or "|";

        public bool Matches(int element) => Hit(_steps.Length - 1, element);

        /// <summary>Whether <paramref name="element"/> matches step <paramref name="step"/> and the steps to its left.</summary>
        private bool Hit(int step, int element)
        {
            var known = _hits[step] ??= new byte[_page.Count];
            if (known[element] != Unknown)
                return known[element] == Yes;

            _page.Visit();
            var hit = _steps[step].Match(_page.Elements[element], _page.Scope)
                      && (step == 0 || Reaches(step - 1, element));
            known[element] = hit ? Yes : No;
            return hit;
        }

        /// <summary>
        /// Whether an element that combinator <paramref name="step"/> reaches from <paramref name="element"/> hits step
        /// <paramref name="step"/>. For space and <c>~</c>: the next ancestor or earlier sibling hits, or reaches one
        /// that does; that chain is walked without recursion, and the answer kept for every element on it.
        /// </summary>
        private bool Reaches(int step, int element)
        {
            var combinator = _combinators[step];
            if (combinator == "|")
                return Hit(step, element);
            if (!Backtracks(combinator))
                return Next(combinator, element) is >= 0 and var next && Hit(step, next);

            var known = _reaches[step] ??= new byte[_page.Count];
            var path = _paths[step] ??= [];
            path.Clear();
            var at = element;
            bool reaches;
            while (true)
            {
                if (known[at] != Unknown)
                {
                    reaches = known[at] == Yes;
                    break;
                }

                var next = Next(combinator, at);
                if (next < 0)
                {
                    known[at] = No;
                    reaches = false;
                    break;
                }

                _page.Visit();
                path.Add(at);
                at = next;
            }

            // path[i] reaches path[i + 1] (the last one reaches at): it reaches a hit when that one is one, or reaches one.
            for (var i = path.Count - 1; i >= 0; i--)
            {
                reaches = reaches || Hit(step, i + 1 < path.Count ? path[i + 1] : at);
                known[path[i]] = reaches ? Yes : No;
            }

            return reaches;
        }

        private int Next(string combinator, int element) =>
            combinator is " " or ">" ? _page.Parents[element] : _page.Previous[element];
    }

    /// <summary>What AngleSharp's visitor shows of a selector; at most one group is set.</summary>
    private sealed class Parts : ISelectorVisitor
    {
        /// <summary><c>a, b</c>: the comma-separated parts.</summary>
        public IReadOnlyList<ISelector>? Alternatives { get; private set; }

        /// <summary><c>a &gt; b c</c>: the steps, and the combinators between them; or <c>a.b:c</c>: its simple selectors.</summary>
        public IReadOnlyList<ISelector>? Steps { get; private set; }

        public IReadOnlyList<string>? Combinators { get; private set; }

        /// <summary>A pseudo-class's text without its colon, such as <c>not(a b)</c>.</summary>
        public string? PseudoClass { get; private set; }

        /// <summary>The <c>of</c> selector of <c>:nth-child(2n of S)</c> (<c>*</c> without one).</summary>
        public ISelector? NthOf { get; private set; }

        public static Parts Read(ISelector selector)
        {
            var parts = new Parts();
            selector.Accept(parts);
            return parts;
        }

        void ISelectorVisitor.List(IEnumerable<ISelector> selectors) => Alternatives = [.. selectors];

        void ISelectorVisitor.Combinator(IEnumerable<ISelector> selectors, IEnumerable<string> symbols)
        {
            Steps = [.. selectors];
            Combinators = [.. symbols];
        }

        void ISelectorVisitor.Many(IEnumerable<ISelector> selectors) => Steps = [.. selectors];

        void ISelectorVisitor.PseudoClass(string name) => PseudoClass = name;

        void ISelectorVisitor.Child(string name, int step, int offset, ISelector? selector) => NthOf = selector;

        void ISelectorVisitor.Attribute(string name, string op, string? value) { }

        void ISelectorVisitor.Type(string name) { }

        void ISelectorVisitor.Id(string value) { }

        void ISelectorVisitor.Class(string name) { }

        void ISelectorVisitor.PseudoElement(string name) { }
    }
}
