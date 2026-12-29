using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;

namespace Parlot.Standalone.Tests;

// Each value takes 2 KB, so that each level of the grammars of these values takes more than 16 KB of stack
[StructLayout(LayoutKind.Sequential, Size = 2048)]
public struct LargeValue
{
    public int Depth;
}

public static partial class RecursionGrammars
{
    public static partial bool List(string text, out int value);
    public static partial bool List(TextReader text, out int value);
    public static partial bool List(string text, out int value, out IReadOnlyList<(string Message, bool IsWarning, int Offset, int Line, int Column)> diagnostics);
    public static partial bool LimitedList(string text, out int value);
    public static partial bool LimitedList(string text, out int value, out IReadOnlyList<(string Message, bool IsWarning, int Offset, int Line, int Column)> diagnostics);
    public static partial bool Nested(string text, out int value, out (int Offset, int Line, int Column, bool NestedTooDeeply) failure);
    public static partial bool Nested(TextReader text, out int value, out (int Offset, bool NestedTooDeeply) failure);
    public static partial bool LimitedNested(string text, out int value, out (int Offset, bool NestedTooDeeply) failure);
    public static partial bool LimitedNested(TextReader text, out int value, out (int Offset, int Line, int Column, bool NestedTooDeeply) failure);
    public static partial bool Negation(string text, out int value);
    public static partial bool LimitedNegation(string text, out int value);
    public static partial bool LimitedNegation(string text, out int value, out (int Offset, bool NestedTooDeeply) failure);
    public static partial bool Prefix(string text, out int value);
    public static partial bool LimitedPrefix(string text, out int value);
    public static partial bool LimitedPrefix(string text, out int value, out (int Offset, bool NestedTooDeeply) failure);
    public static partial bool Rejecting(string text, out int value, out (int Offset, bool NestedTooDeeply) failure);
    public static partial bool LimitOfContext(string text, out int value);
    public static partial bool LargeList(string text, out LargeValue value, out (int Offset, bool NestedTooDeeply) failure);
    public static partial bool LargeList(TextReader text, out LargeValue value, out (int Offset, bool NestedTooDeeply) failure);
    public static partial bool LargeTrackedList(string text, out LargeValue value, out (int Offset, bool NestedTooDeeply) failure);
}
