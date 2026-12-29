using Parlot.Fluent;
using Parlot.SourceGenerator;
using static Parlot.Fluent.Parsers;

namespace Parlot.Standalone.Tests;

public static partial class RecursionGrammars
{
    [GenerateParser(nameof(List))]
    public static Parser<int> BuildList() => ListGrammar();

    [GenerateParser(nameof(LimitedList), MaxRecursionDepth = 3)]
    public static Parser<int> BuildLimitedList() => ListGrammar();

    [GenerateParser(nameof(Nested))]
    public static Parser<int> BuildNested() => ListGrammar();

    [GenerateParser(nameof(LimitedNested), MaxRecursionDepth = 3)]
    public static Parser<int> BuildLimitedNested() => ListGrammar();

    [GenerateParser(nameof(Negation))]
    public static Parser<int> BuildNegation() => NegationGrammar();

    [GenerateParser(nameof(LimitedNegation), MaxRecursionDepth = 3)]
    public static Parser<int> BuildLimitedNegation() => NegationGrammar();

    [GenerateParser(nameof(Prefix))]
    public static Parser<int> BuildPrefix() => PrefixGrammar();

    [GenerateParser(nameof(LimitedPrefix), MaxRecursionDepth = 2)]
    public static Parser<int> BuildLimitedPrefix() => PrefixGrammar();

    // The limit, as callbacks read it from the context
    [GenerateParser(nameof(LimitOfContext), MaxRecursionDepth = 7)]
    public static Parser<int> BuildLimitOfContext() => Literals.Char('x').Then(static (context, _) => context.MaxRecursionDepth);

    // A callback which throws at the depth of the limit
    [GenerateParser(nameof(Rejecting), MaxRecursionDepth = 3)]
    public static Parser<int> BuildRejecting() =>
        Recursive<int>(static list => Between(Literals.Char('['), list, Literals.Char(']'))
            .Or(Literals.Text("item").Then<int>(static (context, _) => throw new ParseException("Rejected", context.Scanner.Cursor.Position))));

    [GenerateParser(nameof(LargeList))]
    public static Parser<LargeValue> BuildLargeList() =>
        Recursive<LargeValue>(static list => Between(Literals.Char('['), list, Literals.Char(']'))
            .Then(static value => new LargeValue { Depth = value.Depth + 1 })
            .Or(Literals.Text("item").Then(static _ => default(LargeValue))));

    // A grammar which tracks its positions, and so is generated differently
    [GenerateParser(nameof(LargeTrackedList))]
    public static Parser<LargeValue> BuildLargeTrackedList()
    {
        var list = Deferred<LargeValue>();
        list.Parser = list.AndSkip(Literals.Char('+'))
            .Or(Between(Literals.Char('['), list, Literals.Char(']')))
            .Or(Literals.Text("item").Then(static _ => default(LargeValue)));

        return list;
    }

    // The nesting depth of brackets around "item"
    private static Parser<int> ListGrammar() =>
        Recursive<int>(static list => Between(Literals.Char('['), list, Literals.Char(']')).Then(static depth => depth + 1)
            .Or(Literals.Text("item").Then(0)));

    // The number of '-' before "a"
    private static Parser<int> NegationGrammar() =>
        Literals.Char('a').Then(0).Unary((Literals.Char('-'), static count => count + 1));

    // A table with only prefix levels
    private static Parser<int> PrefixGrammar() =>
        Literals.Char('a').Then(0).Operators()
            .Unary((Literals.Char('-'), static count => count + 1));
}
