using System.Reflection;
using System.Text;
using AngleSharp.Css;
using AngleSharp.Css.Dom;
using AngleSharp.Css.Parser;
using Arxtic.Infrastructure.Connectors;
using FluentAssertions;
using Xunit;
using Xunit.Abstractions;

namespace Arxtic.Tests.Connectors;

/// <summary>
/// A differential fuzz of the selector grammar against AngleSharp's own reading of each selector. Every selector
/// <see cref="WebPageSelector.Validate"/> accepts must come out of AngleSharp's parser with no selector argument inside
/// another (depth at most 1) and no <c>:nth-*(… of S)</c>. Both are read from AngleSharp's objects by reflection, since
/// it keeps them internal: if those fields change (an upgrade), <see cref="TheOracle_SeesNestingAndOf"/> fails loudly.
/// The seed is fixed, so a failure always reproduces. It runs <see cref="DefaultCount"/> selectors; set
/// <c>ARXTIC_FUZZ_SELECTORS=1000000</c> for the full million (nightly), with the same seed, so the default run is the
/// first part of it (CONTRACTS C10).
/// </summary>
public class WebPageSelectorFuzzTests(ITestOutputHelper output)
{
    private const int Seed = 20261105;
    public const int DefaultCount = 100_000;
    public const string CountVariable = "ARXTIC_FUZZ_SELECTORS";

    /// <summary>The selectors to generate: <paramref name="setting"/> when it is a positive whole number, else <see cref="DefaultCount"/>.</summary>
    /// <exception cref="InvalidOperationException">The setting is there but isn't a positive whole number: a typo shouldn't quietly run less.</exception>
    public static int SelectorCount(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting))
            return DefaultCount;
        if (int.TryParse(setting.Trim().Replace("_", "", StringComparison.Ordinal), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var count) && count > 0)
            return count;
        throw new InvalidOperationException($"{CountVariable} must be a positive whole number, such as 1000000; it is \"{setting}\".");
    }

    [Theory]
    [InlineData(null, DefaultCount)]
    [InlineData("", DefaultCount)]
    [InlineData("1000000", 1_000_000)]
    [InlineData("1_000_000", 1_000_000)]
    [InlineData(" 2000 ", 2000)]
    public void TheCount_IsTheSettingOrTheDefault(string? setting, int count) => SelectorCount(setting).Should().Be(count);

    [Theory]
    [InlineData("0")]
    [InlineData("-5")]
    [InlineData("1e6")]
    [InlineData("lots")]
    public void ACountThatIsntAPositiveWholeNumber_IsRefused(string setting) =>
        FluentActions.Invoking(() => SelectorCount(setting)).Should().Throw<InvalidOperationException>().WithMessage("*ARXTIC_FUZZ_SELECTORS*");

    [Fact]
    public void TheOracle_SeesNestingAndOf()
    {
        Oracle.Measure(Parse("p")).Should().Be((0, false));
        Oracle.Measure(Parse("table tr:not(.ad) td")).Should().Be((1, false));
        Oracle.Measure(Parse(":is(:is(a))")).Should().Be((2, false));
        Oracle.Measure(Parse(":where(.x, :not(.y))")).Should().Be((2, false));
        Oracle.Measure(Parse(":host-context(:not(a))")).Should().Be((2, false));
        Oracle.Measure(Parse("p:has(:not(a))")).Should().Be((2, false));
        Oracle.Measure(Parse("li:nth-child(2n of .x)")).Should().Be((1, true));
        Oracle.Measure(Parse(":is(:nth-child(n :of p))")).Should().Be((2, true), "AngleSharp reads \"of\" after \":\"");
        Oracle.Measure(Parse("p:nth-child(n <!--of p)")).Should().Be((1, true), "and after \"<!--\"");
        Oracle.Measure(Parse("li:nth-child(2n+1)")).Should().Be((0, false));
    }

    [Fact]
    public void EverySelectorTheGrammarAccepts_HasNoNestedArguments_AndNoOf()
    {
        var count = SelectorCount(Environment.GetEnvironmentVariable(CountVariable));
        var random = new Random(Seed);
        var parser = new CssSelectorParser();
        var accepted = 0;
        var failures = new List<string>();
        for (var n = 0; n < count; n++)
        {
            var selector = Generate(random);
            string? problem;
            try
            {
                problem = selector.Length > WebPageExtractor.MaxSelectorLength ? "too long" : WebPageSelector.Validate(selector);
            }
            catch (Exception ex)
            {
                failures.Add($"Validate threw {ex.GetType().Name} ({ex.Message}): {selector}");
                continue;
            }
            if (problem is not null)
                continue;
            accepted++;
            var parsed = parser.ParseSelector(selector);
            if (parsed is null)
            {
                failures.Add($"accepted but not parsed: {selector}");
                continue;
            }
            var (depth, of) = Oracle.Measure(parsed);
            if (depth > 1 || of)
                failures.Add($"depth {depth}, of {of}: {selector}");
        }

        output.WriteLine($"{count} generated, {accepted} accepted");
        failures.Should().BeEmpty();
        accepted.Should().BeGreaterThan(count / 10, "the fuzz has to reach the selectors the grammar accepts");
    }

    private static ISelector Parse(string selector) =>
        new CssSelectorParser().ParseSelector(selector) ?? throw new InvalidOperationException($"AngleSharp didn't parse {selector}");

    // ---- generating ----

    private static readonly string[] Names = ["p", "div", "a", "li", "section", "x", "of", "OF", "n", "odd", "_a", "-b", "u", "é", "ns"];

    /// <summary>Names the grammar takes, for selectors meant to be accepted.</summary>
    private static readonly string[] PlainNames = ["p", "div", "a", "li", "section", "x", "of", "n", "odd", "_a", "-b", "u", "item"];

    private static readonly string[] Structural =
        [":first-child", ":last-child", ":only-child", ":first-of-type", ":last-of-type", ":only-of-type", ":empty", ":root", ":ROOT", ":hover", ":scope"];

    private static readonly string[] NthNames = ["nth-child", "nth-last-child", "nth-of-type", "nth-last-of-type", "NTH-CHILD"];

    private static readonly string[] NthArguments = ["2n+1", "odd", "even", "-n+3", "n", "5", "2n -1", "0n+0", "+n", "foo"];

    /// <summary>Ways of writing "of" that AngleSharp's nth parser reads, and some it doesn't.</summary>
    private static readonly string[] OfForms = ["of", " of", " OF", " (of", " :of", " ::of", " :of(", " <!--of", " -->of", " o\\66", "/**/of"];

    private static readonly string[] Functions = [":is(", ":not(", ":where(", ":matches(", ":has(", ":contains(", ":lang(", ":host-context(", "::slotted(", ":NOT(", ":Is("];

    private static readonly string[] Mutations =
    [
        "<!--", "-->", "\u0001", "\u000B", "\u0000", " ", " ", "　", "\f", "\r\n", "\t", "url(", "U+", "u+1", "@", "@media",
        "/**/", "/*", "*/", "\\69", "\\", "\"(of\"", "'(of'", "\")\"", "::", "||", ">>>", "é", "ß", " of ", " (of", " :of", " ::of", " :of(",
        "<!--of", "o\\66", "(", ")", ",", "[", "]", "*", "|", "~", "+", ">", " ", ":", "\"", "'", "!", "#", ".", "=", "n", "2n+1",
        "of", "is(", "not(", ":is(", ":not(", ":nth-child(", ":has(", "%", "{", "}", ";", "&", "$", "^"
    ];

    private static string Generate(Random random)
    {
        // Half plain (mostly accepted), half nested and mutated (mostly refused, some borderline).
        var plain = random.Next(2) == 0;
        var selector = SelectorList(random, depth: plain ? 6 : 0, plain);
        if (!plain || random.Next(4) == 0)
        {
            var mutations = random.Next(1, 4);
            for (var m = 0; m < mutations; m++)
                selector = Mutate(random, selector);
        }
        return selector;
    }

    private static string SelectorList(Random random, int depth, bool plain)
    {
        var parts = random.Next(10) == 0 ? 2 : 1;
        return string.Join(random.Next(2) == 0 ? ", " : ",", Enumerable.Range(0, parts).Select(_ => Complex(random, depth, plain)));
    }

    private static string Complex(Random random, int depth, bool plain)
    {
        var text = new StringBuilder(Compound(random, depth, plain));
        var steps = random.Next(4);
        for (var s = 0; s < steps; s++)
            text.Append(Pick(random, " ", " > ", ">", " + ", "~", " ~ ")).Append(Compound(random, depth, plain));
        return text.ToString();
    }

    private static string Compound(Random random, int depth, bool plain)
    {
        var text = new StringBuilder();
        switch (random.Next(5))
        {
            case 0: break;
            case 1: text.Append('*'); break;
            case 2 when !plain: text.Append(Pick(random, "ns|", "*|", "|")).Append(Pick(random, Names)); break;
            default: text.Append(Pick(random, plain ? PlainNames : Names)); break;
        }
        var parts = random.Next(text.Length == 0 ? 1 : 0, 4);
        for (var p = 0; p < parts; p++)
            text.Append(Subclass(random, depth, plain));
        return text.Length == 0 ? "p" : text.ToString();
    }

    private static string Subclass(Random random, int depth, bool plain)
    {
        var choice = random.Next(plain ? 9 : 12);
        return choice switch
        {
            0 => "." + Pick(random, plain ? PlainNames : Names),
            1 => "#" + Pick(random, plain ? PlainNames : Names),
            2 => $"[{Pick(random, plain ? PlainNames : Names)}]",
            3 => $"[{Pick(random, Names)}{Pick(random, "=", "~=", "|=", "^=", "$=", "*=")}{Pick(random, "x", "\"a b\"", "'(of p)'", "\"/**/\"", "\"a\\\"b\"")}{Pick(random, "", " i", "i", " s")}]",
            4 or 5 => Pick(random, Structural),
            6 => $":{Pick(random, NthNames)}({Pick(random, NthArguments)})",
            7 => $":not({Compound(random, depth + 6, plain: true)})",
            8 => $":not(.{Pick(random, Names)}[{Pick(random, Names)}])",
            9 when depth < 6 => $":{Pick(random, NthNames)}(n{Pick(random, OfForms)} {Complex(random, depth + 1, plain: false)})",
            10 when depth < 6 => Pick(random, Functions) + SelectorList(random, depth + 1, plain: false) + ")",
            _ when depth < 6 => $":not({Pick(random, Functions)}{Complex(random, depth + 1, plain: false)}))",
            _ => "." + Pick(random, Names)
        };
    }

    private static string Mutate(Random random, string selector)
    {
        var at = random.Next(selector.Length + 1);
        return random.Next(4) switch
        {
            0 when selector.Length > 1 => selector.Remove(Math.Min(at, selector.Length - 1), 1),
            1 when selector.Length > 1 => selector.Remove(Math.Min(at, selector.Length - 1), 1).Insert(Math.Min(at, selector.Length - 1), Pick(random, Mutations)),
            _ => selector.Insert(at, Pick(random, Mutations))
        };
    }

    private static string Pick(Random random, params string[] options) => options[random.Next(options.Length)];

    // ---- the oracle ----

    /// <summary>Nesting depth and "of", read from the objects AngleSharp builds.</summary>
    private static class Oracle
    {
        private const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

        private static readonly Assembly AngleSharp = typeof(CssSelectorParser).Assembly;

        // AngleSharp 1.11 stores parsed arguments on the selector nodes themselves.
        private static readonly FieldInfo[] ArgumentFields =
        [
            ArgumentField("ArgumentPseudoClassSelector", "_argument"), // :not, :is, :where, :matches
            ArgumentField("HasSelector", "_selector"),
            ArgumentField("PseudoClassSelector", "_argument") // :host-context
        ];

        private static readonly Type ChildType = Require(AngleSharp.GetType("AngleSharp.Css.Dom.ChildSelector"), "ChildSelector");

        private static readonly FieldInfo Kind = Require(ChildType.GetField("_kind", Fields), "ChildSelector._kind");

        public static (int Depth, bool Of) Measure(ISelector selector)
        {
            var depth = 0;
            var of = false;
            var parts = new Children();
            selector.Accept(parts);
            foreach (var child in parts.Selectors)
            {
                var (d, o) = Measure(child);
                depth = Math.Max(depth, d);
                of |= o;
            }

            if (Argument(selector) is { } argument)
            {
                var (d, o) = Measure(argument);
                depth = Math.Max(depth, d + 1);
                of |= o;
            }

            // :nth-child(2n) keeps * here; anything else is an "of" selector.
            if (ChildType.IsInstanceOfType(selector) && Kind.GetValue(selector) is ISelector kind && kind.Text != "*")
            {
                var (d, _) = Measure(kind);
                depth = Math.Max(depth, d + 1);
                of = true;
            }

            return (depth, of);
        }

        private static FieldInfo ArgumentField(string name, string field)
        {
            var type = Require(AngleSharp.GetType($"AngleSharp.Css.Dom.{name}"), name);
            return Require(type.GetField(field, Fields), $"{name}.{field}");
        }

        private static ISelector? Argument(ISelector selector)
        {
            foreach (var field in ArgumentFields)
                if (field.DeclaringType == selector.GetType())
                    return (ISelector?)field.GetValue(selector);
            return null;
        }

        private static T Require<T>(T? found, string what) where T : class =>
            found ?? throw new InvalidOperationException(
                $"AngleSharp changed: {what} isn't there. Update this oracle (and recheck WebPageSelectorGrammar) before upgrading.");

        private sealed class Children : ISelectorVisitor
        {
            public List<ISelector> Selectors { get; } = [];

            public void List(IEnumerable<ISelector> selectors) => Selectors.AddRange(selectors);

            public void Combinator(IEnumerable<ISelector> selectors, IEnumerable<string> symbols) => Selectors.AddRange(selectors);

            public void Many(IEnumerable<ISelector> selectors) => Selectors.AddRange(selectors);

            public void Attribute(string name, string op, string? value) { }

            public void Type(string name) { }

            public void Id(string value) { }

            public void Child(string name, int step, int offset, ISelector? selector) { }

            public void Class(string name) { }

            public void PseudoClass(string name) { }

            public void PseudoElement(string name) { }
        }
    }
}
