using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Parlot.Fluent;

public class ParseContext
{
    /// <summary>
    /// Whether to disable loop detection for recursive parsers. Default is <c>false</c>.
    /// </summary>
    /// <remarks>
    /// When <c>false</c>, loop detection is enabled and will prevent infinite recursion at the same position.
    /// When <c>true</c>, loop detection is disabled. This may be needed when the ParseContext itself is mutated
    /// during loops and can change the end result of parsing at the same location.
    /// </remarks>
#if PARLOT_STANDALONE
    // Generated parsers detect their cycles with fields of their own context, only callbacks read it
    public bool DisableLoopDetection => _coldState?.DisableLoopDetection ?? false;
#else
    public bool DisableLoopDetection { get; }
#endif

    /// <summary>
    /// The maximum number of nested recursive parser invocations, or <c>0</c> for no limit.
    /// </summary>
#if PARLOT_STANDALONE
    // A generated parser with a limit passes it to EnterRecursion(int), and returns it from the context it creates. The
    // limit of a context created with one is in ColdState.
    public virtual int MaxRecursionDepth => _coldState?.MaxRecursionDepth ?? 0;
#else
    public int MaxRecursionDepth { get; }
#endif

    /// <summary>
    /// Whether new lines are treated as normal chars or white spaces. Default is <c>false</c>.
    /// </summary>
    /// <remarks>
    /// When <c>false</c>, new lines will be skipped like any other white space.
    /// Otherwise new lines need to be read explicitly by a rule.
    /// </remarks>
    public bool UseNewLines
    {
        // The bit of the white space skipped is the set's white space bit when it's set, see _skipMask
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (_skipMask & WhiteSpaceBits) != 0;
    }

    /// <summary>
    /// The chars which end a line in the positions of the parse, <c>"\n"</c> by default, see <see cref="Cursor.NewLines"/>.
    /// </summary>
    /// <remarks>
    /// They only change how the lines and columns of positions, like the ones of errors, are counted, not what the parsers
    /// read: <see cref="UseNewLines"/> and the white space parsers select the new lines a grammar skips.
    /// </remarks>
    public string NewLines
    {
        get => Scanner.Cursor.NewLines;
        set => Scanner.Cursor.NewLines = value;
    }

    // The white space bits of the sets in Character._characterData, each followed by the bit of the set with new lines
    private const byte WhiteSpaceBits = (byte)(CharacterMask.WhiteSpace | CharacterMask.AsciiWhiteSpace | CharacterMask.SpaceTabCrLfWhiteSpace);

    /// <summary>
    /// The scanner used for the parsing session.
    /// </summary>
    public readonly Scanner Scanner;

    /// <summary>
    /// When enabled, explicit grammar errors and warnings are recorded in <see cref="Diagnostics"/>, and an error
    /// fails the parser that reported it instead of throwing a <see cref="ParseException"/>. Defaults to <c>false</c>.
    /// </summary>
    /// <remarks>
    /// When disabled, errors throw and warnings are ignored.
    /// </remarks>
    public bool CollectDiagnostics
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (_flags & CollectDiagnosticsFlag) != 0;
        set => SetFlag(CollectDiagnosticsFlag, value);
    }

    /// <summary>
    /// When enabled, grammar warnings are reported as errors: the parser that reported the warning fails, and
    /// the error is either recorded or thrown depending on <see cref="CollectDiagnostics"/>. Defaults to <c>false</c>.
    /// </summary>
    public bool TreatWarningsAsErrors
    {
        get => _coldState?.TreatWarningsAsErrors == true;
        set
        {
            if (value || _coldState is not null)
            {
                GetColdState().TreatWarningsAsErrors = value;
            }
        }
    }

    /// <summary>
    /// Grammar errors and warnings recorded during this parsing session, in the order they were reported.
    /// </summary>
    /// <remarks>
    /// Only populated when <see cref="CollectDiagnostics"/> is enabled. Diagnostics reported by an alternative
    /// of a choice are discarded when another alternative is used.
    /// </remarks>
    public IReadOnlyList<ParseDiagnostic> Diagnostics
        => (IReadOnlyList<ParseDiagnostic>?)_coldState?.Diagnostics ?? Array.Empty<ParseDiagnostic>();

    /// <summary>
    /// Records a diagnostic without allocating until one occurs.
    /// </summary>
    internal void AddDiagnostic(string message, TextPosition position, ParseDiagnosticSeverity severity)
    {
        (GetColdState().Diagnostics ??= new List<ParseDiagnostic>()).Add(new ParseDiagnostic(message, position, severity));
    }

    /// <summary>
    /// Tracks the best failed branch of a choice while other branches are tried.
    /// </summary>
    internal struct AlternativeDiagnostics
    {
        internal int Checkpoint;
        internal int FarthestOffset;
        internal ParseDiagnostic[]? Best;
    }

    /// <summary>
    /// Starts an ordered choice's diagnostic checkpoint.
    /// </summary>
    internal AlternativeDiagnostics BeginAlternatives() => new()
    {
        Checkpoint = _coldState?.Diagnostics?.Count ?? 0,
        FarthestOffset = -1
    };

    /// <summary>
    /// Drops a failed branch's diagnostics, saving the branch whose errors reach furthest for total failure.
    /// </summary>
    /// <remarks>
    /// A failed branch that only reported warnings is not retained, since none of its input is used.
    /// </remarks>
    internal void RejectAlternative(ref AlternativeDiagnostics alternatives)
    {
        if (_coldState?.Diagnostics is not { } diagnostics || diagnostics.Count == alternatives.Checkpoint)
        {
            return;
        }

        var farthest = -1;
        for (var i = alternatives.Checkpoint; i < diagnostics.Count; i++)
        {
            if (diagnostics[i].Severity == ParseDiagnosticSeverity.Error)
            {
                farthest = Math.Max(farthest, diagnostics[i].Position.Offset);
            }
        }

        if (farthest > alternatives.FarthestOffset)
        {
            alternatives.FarthestOffset = farthest;
            var best = new ParseDiagnostic[diagnostics.Count - alternatives.Checkpoint];
            diagnostics.CopyTo(alternatives.Checkpoint, best, 0, best.Length);
            alternatives.Best = best;
        }

        diagnostics.RemoveRange(alternatives.Checkpoint, diagnostics.Count - alternatives.Checkpoint);
    }

    /// <summary>
    /// Restores the best failed branch when none of the alternatives matched.
    /// </summary>
    internal void RestoreAlternatives(in AlternativeDiagnostics alternatives)
    {
        if (alternatives.Best is { } best)
        {
            (GetColdState().Diagnostics ??= new List<ParseDiagnostic>()).AddRange(best);
        }
    }

    /// <summary>
    /// Removes the diagnostics of a branch that matched, and returns them, for a choice which tries the next branches
    /// before it knows which one it uses.
    /// </summary>
    internal ParseDiagnostic[]? TakeAlternative(in AlternativeDiagnostics alternatives)
    {
        if (_coldState?.Diagnostics is not { } diagnostics || diagnostics.Count == alternatives.Checkpoint)
        {
            return null;
        }

        var taken = new ParseDiagnostic[diagnostics.Count - alternatives.Checkpoint];
        diagnostics.CopyTo(alternatives.Checkpoint, taken, 0, taken.Length);
        diagnostics.RemoveRange(alternatives.Checkpoint, taken.Length);

        return taken;
    }

    /// <summary>
    /// Adds the diagnostics <see cref="TakeAlternative"/> returned for the branch a choice uses.
    /// </summary>
    internal void RestoreAlternative(ParseDiagnostic[]? diagnostics)
    {
        if (diagnostics is not null)
        {
            (GetColdState().Diagnostics ??= new List<ParseDiagnostic>()).AddRange(diagnostics);
        }
    }

    /// <summary>
    /// Tracks parser-position pairs to detect infinite recursion at the same position.
    /// </summary>
    /// <remarks>
    /// The pairs are pushed and popped in LIFO order since they follow the parsers' call stack, so they are
    /// kept in a plain stack rather than a hash set. A stack doesn't need to rehash its content while it grows,
    /// which was allocating several intermediate tables for deeply nested grammars, and a lookup is a vectorized
    /// scan over the recorded positions since two entries rarely share the same one.
    /// </remarks>
#if PARLOT_STANDALONE
    // Generated parsers detect the cycles of their deferred parsers with fields of their own context, and pass their recursion
    // limit to EnterRecursion(int). The state of loop detection and the limit, kept for the callbacks, are then stored in
    // ColdState rather than in the context that each generated parse allocates. The algorithms are the same.
    private int[]? _activePositions { get => _coldState?.ActivePositions; set => GetColdState().ActivePositions = value; }
    private object[]? _activeParsers { get => _coldState?.ActiveParsers; set => GetColdState().ActiveParsers = value; }
    private int _activeCount { get => _coldState?.ActiveCount ?? 0; set => GetColdState().ActiveCount = value; }
#else
    private int[]? _activePositions;
    private object[]? _activeParsers;
    private int _activeCount;
#endif

    /// <summary>
    /// The cancellation token used to stop the parsing operation.
    /// </summary>
    public readonly CancellationToken CancellationToken;

    // A byte is enough since only its low bits are tested, and it wraps around at a multiple of the check interval
    private byte _cancellationCheckCount;

    // The 4 KB page of the stack on which it was last checked, see EnsureSufficientStack(). Its low byte is enough, and doesn't
    // make the context larger.
    private byte _checkedStackPage;

    // The levels of recursion entered. A field even in the context of the generated parsers, which keeps the state
    // they don't use in ColdState: a parse with a limit would otherwise allocate it.
    private int _recursionDepth;

    // TODO: For backward compatibility only, remove in future versions
    public ParseContext(Scanner scanner, bool useNewLines)
        : this(scanner, useNewLines, false, CancellationToken.None)
    {
    }

    // TODO: For backward compatibility only, remove in future versions
    public ParseContext(Scanner scanner, CancellationToken cancellationToken)
        : this(scanner, false, false, cancellationToken)
    {
    }

    public ParseContext(Scanner scanner, bool useNewLines = false, bool disableLoopDetection = false, CancellationToken cancellationToken = default)
        : this(scanner, 0, useNewLines, disableLoopDetection, cancellationToken)
    {
    }

    public ParseContext(
        Scanner scanner,
        int maxRecursionDepth,
        bool useNewLines = false,
        bool disableLoopDetection = false,
        CancellationToken cancellationToken = default)
    {
        ThrowHelper.ThrowIfNegative(maxRecursionDepth, nameof(maxRecursionDepth));

        // Half a wrap away from where the context is created, such that the first recursive parser entered normally checks the
        // stack
        _checkedStackPage = unchecked((byte)(StackPage() + 128));

        Scanner = scanner ?? throw new ArgumentNullException(nameof(scanner));
        _skipMask = useNewLines ? (byte)CharacterMask.WhiteSpace : (byte)CharacterMask.WhiteSpaceOrNewLine;
        CancellationToken = cancellationToken;
        _flags = cancellationToken.CanBeCanceled ? CancellableFlag : (byte)0;
#if PARLOT_STANDALONE
        if (disableLoopDetection)
        {
            GetColdState().DisableLoopDetection = true;
        }

        if (maxRecursionDepth > 0)
        {
            GetColdState().MaxRecursionDepth = maxRecursionDepth;
        }
#else
        DisableLoopDetection = disableLoopDetection;
        MaxRecursionDepth = maxRecursionDepth;
#endif

        if (maxRecursionDepth > 0)
        {
            _flags |= LimitRecursionFlag;
        }
    }

    /// <summary>
    /// Delegate that is executed whenever a parser is invoked.
    /// </summary>
    public Action<object, ParseContext>? OnEnterParser
    {
        get => _coldState?.OnEnterParser;
        set
        {
            if (value is not null || _coldState is not null)
            {
                GetColdState().OnEnterParser = value;
            }

            SetFlag(EnterHookFlag, value is not null);
        }
    }

    /// <summary>
    /// Delegate that is executed whenever a parser is left.
    /// </summary>
    public Action<object, ParseContext>? OnExitParser
    {
        get => _coldState?.OnExitParser;
        set
        {
            if (value is not null || _coldState is not null)
            {
                GetColdState().OnExitParser = value;
            }

            SetFlag(ExitHookFlag, value is not null);
        }
    }

    // The state that string parsing doesn't use is kept apart, the context is allocated for each parse
    private ColdState? _coldState;

    private sealed class ColdState
    {
        public Action<object, ParseContext>? OnEnterParser;
        public Action<object, ParseContext>? OnExitParser;

        public StreamRefillSource? RefillSource;

        // Recorded when CollectDiagnostics is set, see AddDiagnostic
        public List<ParseDiagnostic>? Diagnostics;
        public bool TreatWarningsAsErrors;

        // Backtrack points of the active parsers, as absolute offsets. Pushed and popped in LIFO order.
        public int[]? Pins;
        public int PinCount;

        // The offset of the last Commit(), no parser can read the text before it again
        public int CommitOffset;

        // The failure recorded when the token being read started, see RetryToken
        public int TokenRecordedFailure;

        // The reason recorded before the token, and its offset, which a token read again doesn't change
        public object? TokenRecordedReason;
        public int TokenRecordedReasonOffset;

        // The white space a choice recorded when the token being read started, see RetryToken
        public long TokenSkippedWhiteSpace;

        // The number of diagnostics recorded when the token being read started, see RetryToken
        public int TokenDiagnosticCount;

#if PARLOT_STANDALONE
        // Loop detection and recursion limit, see _activePositions and MaxRecursionDepth
        public int[]? ActivePositions;
        public object[]? ActiveParsers;
        public int ActiveCount;
        public bool DisableLoopDetection;
        public int MaxRecursionDepth;
#endif
    }

    private ColdState GetColdState() => _coldState ??= new ColdState();

    // What a parse does besides reading a string, so that EnterParser, ExitParser and the compacting checks of a
    // string parse each test a single byte.
    private byte _flags;
    private const byte CancellableFlag = 1;
    private const byte EnterHookFlag = 2;
    private const byte ExitHookFlag = 4;
    private const byte EnterParserMask = CancellableFlag | EnterHookFlag;

    // Compacting stream state, see docs/streaming.md. CompactingFlag is set between tokens and InTokenFlag while a token is read.
    // The rest of the compacting state is in _coldState.
    private const byte CompactingFlag = 8;
    private const byte InTokenFlag = 16;
    private const byte CompactingMask = CompactingFlag | InTokenFlag;

    // Why a Deferred parser tracks its invocations even when it can't be invoked again at the position where it is active:
    // the recursion is limited, or the white space parser can invoke a deferred parser.
    private const byte LimitRecursionFlag = 32;
    private const byte ReentrantWhiteSpaceFlag = 64;
    private const byte DeferredTrackingMask = LimitRecursionFlag | ReentrantWhiteSpaceFlag;

    // Errors are recorded rather than thrown, see CollectDiagnostics
    private const byte CollectDiagnosticsFlag = 128;

    /// <summary>
    /// Whether the input is streamed through a compacting buffer, or <see cref="CollectDiagnostics"/> is set: the choices then
    /// take a path which pins their position and tracks the diagnostics of their alternatives, so a string parse tests a
    /// single byte.
    /// </summary>
    internal bool IsCompactingOrCollectingDiagnostics
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (_flags & (CompactingFlag | CollectDiagnosticsFlag)) != 0;
    }

    /// <summary>
    /// Whether a <see cref="Deferred{T}"/> parser that can't be invoked again at the position where it is active still tracks
    /// its invocations, as <see cref="MaxRecursionDepth"/> is set or <see cref="HasReentrantWhiteSpaceParser"/>.
    /// </summary>
    internal bool TracksDeferredParsers
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (_flags & DeferredTrackingMask) != 0;
    }

    /// <summary>
    /// Whether <see cref="WhiteSpaceParser"/> can invoke a deferred parser before it reads anything. The parsers that skip white
    /// space invoke it where they are invoked, so the deferred parsers can't tell whether it invokes them again at the position
    /// where they are active.
    /// </summary>
    internal bool HasReentrantWhiteSpaceParser => (_flags & ReentrantWhiteSpaceFlag) != 0;

#if !PARLOT_STANDALONE
    /// <summary>
    /// Sets <see cref="WhiteSpaceParser"/>, with the chars it can start with, and whether it can invoke a deferred parser, which
    /// the caller already knows.
    /// </summary>
    internal void SetWhiteSpaceParser(CustomWhiteSpace? whiteSpace, bool reentrant)
    {
        if (!ReferenceEquals(_whiteSpace, whiteSpace))
        {
            _whiteSpace = whiteSpace;

            // The white spaces skipped by the previous parser are not the ones this one skips
            _cacheOffset = -1;
        }

        SetFlag(ReentrantWhiteSpaceFlag, reentrant);
    }

    /// <summary>
    /// <see cref="WhiteSpaceParser"/>, with the chars it can start with.
    /// </summary>
    internal CustomWhiteSpace? CustomWhiteSpace => _whiteSpace;
#endif

    private void SetFlag(byte flag, bool value)
    {
        _flags = value ? (byte)(_flags | flag) : (byte)(_flags & ~flag);
    }

    /// <summary>
    /// The parser that is used to parse whitespaces and comments.
    /// </summary>
    /// <remarks>
    /// The parsers that skip white space invoke it only before the chars it can start with, when it tells them with
    /// <see cref="Rewriting.ISeekable"/>, and at the end of the text. A parser that can succeed without reading, like
    /// <c>Capture(ZeroOrMany(comment))</c>, tells the chars of <c>comment</c>.
    /// </remarks>
    public Parser<TextSpan>? WhiteSpaceParser
    {
#if PARLOT_STANDALONE
        get => _whiteSpaceParser;
#else
        get => _whiteSpace?.Parser;
#endif
        set
        {
#if PARLOT_STANDALONE
            if (!ReferenceEquals(_whiteSpaceParser, value))
            {
                _whiteSpaceParser = value;
#else
            if (!ReferenceEquals(_whiteSpace?.Parser, value))
            {
                _whiteSpace = CustomWhiteSpace.Of(value);
#endif

                // The white spaces skipped by the previous parser are not the ones this one skips
                _cacheOffset = -1;
            }

#if !PARLOT_STANDALONE
            // Generated parsers don't use Deferred
            SetFlag(ReentrantWhiteSpaceFlag, value is not null && LoopAnalysis.CanReachDeferred(value));
#endif
        }
    }

#if PARLOT_STANDALONE
    private Parser<TextSpan>? _whiteSpaceParser;
#else
    // WhiteSpaceParser with the chars it can start with, which a generated parser doesn't know
    private CustomWhiteSpace? _whiteSpace;
#endif

    /// <summary>
    /// The chars that are white space. Default is <see cref="WhiteSpaceSet.Default"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The set applies to <see cref="SkipWhiteSpace"/>, thus to every <c>Terms</c> parser, and to <c>Literals.WhiteSpace</c>
    /// and <c>NonWhiteSpace</c>, including when they are used in <see cref="WhiteSpaceParser"/>. Skipping white space then reads
    /// a single table lookup per char, as with the default set, whereas a <see cref="WhiteSpaceParser"/> is a parser invocation.
    /// </para>
    /// <para>A grammar can also select it for a parser with <see cref="ParserExtensions.WithWhiteSpaceSet{T}(Parser{T}, WhiteSpaceSet)"/>.</para>
    /// </remarks>
    public WhiteSpaceSet WhiteSpaceSet
    {
        get => WhiteSpaceMask switch
        {
            (byte)CharacterMask.WhiteSpace => WhiteSpaceSet.Default,
            (byte)CharacterMask.AsciiWhiteSpace => WhiteSpaceSet.Ascii,
            _ => WhiteSpaceSet.SpaceTabCrLf,
        };
        set
        {
            var mask = Character.GetWhiteSpaceMask(value);

            if (WhiteSpaceMask != mask)
            {
                _skipMask = UseNewLines ? mask : (byte)(mask << 1);

                // The white spaces skipped with the previous set are not the ones this one skips
                _cacheOffset = -1;
            }
        }
    }

    // The bit of the white space set in Character._characterData that SkipWhiteSpace skips: the set's white space when
    // UseNewLines is set, its white space or new lines otherwise. Neither the set nor UseNewLines is stored otherwise, the
    // context would grow.
    internal byte _skipMask = (byte)CharacterMask.WhiteSpaceOrNewLine;

    // The bit of the white space set without new lines
    internal byte WhiteSpaceMask
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => UseNewLines ? _skipMask : (byte)(_skipMask >> 1);
    }

    // The bit of the white space set with new lines, the one after the bit without them
    internal byte WhiteSpaceOrNewLineMask
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => UseNewLines ? (byte)(_skipMask << 1) : _skipMask;
    }

    /// <summary>
    /// Records the failure of what a parser read and then rejected, as generated code does: only the start of what it read
    /// tells about the input, at <paramref name="start"/> or after the white space there. <paramref name="recorded"/> is
    /// the failure recorded before the rejected text was read.
    /// </summary>
    /// <remarks>
    /// Not inlined, so that only this failure path pays for it. The caller moves the cursor where it needs it: it is left at
    /// <paramref name="start"/>, or after the white space there when it had to be read again. A <paramref name="reason"/> is
    /// recorded with the failure, see <see cref="Cursor.RecordFailure(int, object)"/>.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void RecordRejected(int start, int recorded, bool skipWhiteSpace, object? reason = null)
    {
        var cursor = Scanner.Cursor;
        cursor.ResetPosition(start);
        cursor.RestoreRecordedFailure(recorded);

        var valueStart = start;

        if (skipWhiteSpace)
        {
            valueStart = SkippedWhiteSpaceEnd(start);

            if (valueStart < 0)
            {
                SkipWhiteSpace();
                valueStart = cursor.Offset;
            }
        }

        cursor.RecordFailure(valueStart, reason);
    }

    /// <summary>
    /// Whether <see cref="SkipWhiteSpace"/> can skip something at a char, the shortcut of the parsers skipping white space.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
#if PARLOT_STANDALONE
    internal bool MaySkipWhiteSpace(char ch) => _whiteSpaceParser is not null || Character.HasMask(ch, _skipMask);
#else
    internal bool MaySkipWhiteSpace(char ch) => _whiteSpace is null ? Character.HasMask(ch, _skipMask) : _whiteSpace.MayStartWith(ch);
#endif

    // The offset white space was last skipped from, and the offset it ended at
    private int _cacheOffset = -1;
    private int _cacheEndOffset;

    // The white space a choice skipped before it invoked its alternatives, from _skippedStart to _skippedEnd, where the
    // NoNewLineBefore parsers they invoke first look for their new lines: see EnterSkippedWhiteSpace(). _skippedEnd is -1 when
    // there is none. When the choice searched it already, _skippedStart is NoNewLineSkipped or NewLineSkipped.
    private int _skippedStart;
    private int _skippedEnd = -1;

    private const int NoNewLineSkipped = -1;
    private const int NewLineSkipped = -2;

    /// <summary>
    /// Records the white space a choice skipped, from <paramref name="start"/> to the cursor, before it invokes alternatives
    /// whose <c>NoNewLineBefore</c> parsers look for a new line in it, and returns the white space recorded before,
    /// which <see cref="ExitSkippedWhiteSpace(long)"/> restores once they are tried.
    /// </summary>
    /// <remarks>
    /// Such a parser invoked where the white space ends searches it rather than skipping the white space after it, which
    /// isn't there, see <see cref="SkipWhiteSpaceAndFindNewLineBefore(string)"/>. The choice only invokes alternatives for
    /// which this is the white space they would skip, see <c>LeadingWhiteSpace.CanSkipBeforeReaders</c>. When the choice
    /// skipped none, the white space recorded before is kept: there is none before the cursor either way.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal long EnterSkippedWhiteSpace(int start) => RecordSkippedWhiteSpace(start, start);

    /// <summary>
    /// <see cref="EnterSkippedWhiteSpace(int)"/>, for white space the choice searched already, with the new lines of all the
    /// parsers which look for them: whether it contains one is <paramref name="newLine"/>. A compacting buffer can release the
    /// white space then.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal long EnterSkippedWhiteSpace(int start, bool newLine) => RecordSkippedWhiteSpace(start, newLine ? NewLineSkipped : NoNewLineSkipped);

    // recorded: the start of the white space, or whether it contains a new line
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long RecordSkippedWhiteSpace(int start, int recorded)
    {
        var previous = PackSkippedWhiteSpace();
        var end = Scanner.Cursor.Offset;

        if (end != start)
        {
            _skippedStart = recorded;
            _skippedEnd = end;
        }

        return previous;
    }

    // The recorded white space as one value, unchecked since generated consumers can compile with checked arithmetic
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private long PackSkippedWhiteSpace() => unchecked(((long)_skippedStart << 32) | (uint)_skippedEnd);

    /// <summary>
    /// Restores the white space recorded before <see cref="EnterSkippedWhiteSpace(int)"/>, which returned it.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void ExitSkippedWhiteSpace(long previous)
    {
        _skippedStart = unchecked((int)(previous >> 32));
        _skippedEnd = unchecked((int)previous);
    }

    // Where the white space at an offset ends when it is the last one that was skipped, as before a single token, and -1
    // otherwise: where SkipWhiteSpace() would move the cursor, for a failure path which only needs the offset.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int SkippedWhiteSpaceEnd(int start) => start == _cacheOffset ? _cacheEndOffset : -1;

    /// <summary>
    /// Where <see cref="SkipWhiteSpace"/> would move the cursor, which stays where it is: where the value of a parser
    /// starts when what it reads first skips white space, for a parser which reports a value it rejects there and can't
    /// skip the white space itself, since the parser reads from where it is invoked (a capture holds the white space, a
    /// lookahead leaves the cursor before it).
    /// </summary>
    /// <remarks>
    /// The white space stays buffered while it is read, for the parser to read it again. Invoke it when
    /// <see cref="MaySkipWhiteSpace(char)"/> tells that there is some to skip. Not inlined: tokens skip the white space
    /// themselves, only the other parsers pay for it.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal int WhiteSpaceEnd()
    {
        var cursor = Scanner.Cursor;
        var start = cursor.Offset;

        if (start == _cacheOffset)
        {
            return _cacheEndOffset;
        }

        // Moving the cursor back over white space is not a failure where it ends
        var recorded = cursor.RecordedFailure;
        var pin = Pin();

        SkipWhiteSpace();

        var end = cursor.Offset;

        cursor.ResetPosition(start);
        cursor.RestoreRecordedFailure(recorded);
        Unpin(pin);

        return end;
    }

    /// <summary>
    /// The char after the white space at the cursor, which stays where it is: the char a choice selects its alternatives
    /// with when it invokes them before the white space, since one of them looks for a new line in it.
    /// </summary>
    /// <param name="end">Where the white space ends, which the choice records as where it failed when no alternative matches,
    /// like a choice which skips the white space before its alternatives.</param>
    /// <remarks>
    /// It is <see cref="Cursor.Current"/> after <see cref="SkipWhiteSpace"/>, NUL at the end of the input. The white space
    /// stays cached for the alternatives, which skip it.
    /// </remarks>
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal char CharAfterWhiteSpace(out int end)
    {
        var cursor = Scanner.Cursor;
        var start = cursor.Offset;

        if (start == _cacheOffset)
        {
            end = _cacheEndOffset;
            return cursor.PeekNext(end - start);
        }

        // Moving the cursor back over white space is not a failure where it ends
        var recorded = cursor.RecordedFailure;
        var pin = Pin();

        SkipWhiteSpace();

        var current = cursor.Current;
        end = cursor.Offset;

        cursor.ResetPosition(start);
        cursor.RestoreRecordedFailure(recorded);
        Unpin(pin);

        return current;
    }

    public void SkipWhiteSpace()
    {
        var offset = Scanner.Cursor.Offset;

        if (offset == _cacheOffset)
        {
            // Forward, over the white space which was skipped before: not a failure where it starts
            Scanner.Cursor.MoveTo(_cacheEndOffset);
            return;
        }

#if !PARLOT_STRING_ONLY
        if ((_flags & CompactingFlag) != 0)
        {
            SkipWhiteSpaceCompacting(offset);
            return;
        }
#endif

#if PARLOT_STANDALONE
        if (_whiteSpaceParser is null)
        {
            SkipWhiteSpaceOfSet();
        }
        else
        {
            ParseResult<TextSpan> _ = default;
            _whiteSpaceParser.Parse(this, ref _);
        }
#else
        if (_whiteSpace is null)
        {
            SkipWhiteSpaceOfSet();
        }
        else
        {
            // The parser isn't invoked before a char it can't read, the shortcut of the white space sets. It is at the end
            // of the text, NUL, where a stream tells whether more text follows.
            if (!_whiteSpace.MayStartWith(Scanner.Cursor.Current))
            {
                return;
            }

            ParseResult<TextSpan> _ = default;
            _whiteSpace.Parser.Parse(this, ref _);
        }
#endif

        _cacheOffset = offset;
        _cacheEndOffset = Scanner.Cursor.Offset;
    }

    // Skips the white space of the set, with the scanner's constant mask loops for the default set
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void SkipWhiteSpaceOfSet()
    {
        if (_skipMask == (byte)CharacterMask.WhiteSpaceOrNewLine)
        {
            Scanner.SkipWhiteSpaceOrNewLine();
        }
        else if (_skipMask == (byte)CharacterMask.WhiteSpace)
        {
            Scanner.SkipWhiteSpace();
        }
        else
        {
            Scanner.SkipWhiteSpace(_skipMask);
        }
    }

    /// <summary>
    /// Skips the white space and comments at the cursor, as <see cref="SkipWhiteSpace"/> does, and returns whether they contain
    /// a new line: one of <paramref name="newLines"/>, or of <see cref="WhiteSpaceSet"/> when it is <see langword="null"/>. The
    /// cursor is after them either way. Used by <see cref="NoNewLineBefore{T}"/> and <see cref="NewLineAhead"/>.
    /// </summary>
    /// <remarks>
    /// When it finds no new line and the white space reaches the end of the buffer, it marks <see cref="Cursor.HitEnd"/>:
    /// more text could hold one. In compacting mode the white space is read as a token, so that it stays buffered while it's
    /// searched and is read again with more text when it reaches the end of the buffer.
    /// </remarks>
    internal bool SkipWhiteSpaceAndFindNewLine(string? newLines)
    {
#if !PARLOT_STRING_ONLY
        if ((_flags & CompactingFlag) != 0)
        {
            return SkipWhiteSpaceAndFindNewLineCompacting(newLines);
        }
#endif

        var cursor = Scanner.Cursor;

        if (!MaySkipWhiteSpace(cursor.Current))
        {
            if (cursor.Eof)
            {
                cursor.MarkHitEnd();
            }

            return false;
        }

        var start = cursor.Offset;

        SkipWhiteSpace();

        var end = cursor.Offset;

        if (end > start)
        {
            if (ContainsNewLine(cursor.GetSpan(start, end - start), newLines))
            {
                return true;
            }
        }

        if (cursor.Eof)
        {
            cursor.MarkHitEnd();
        }

        return false;
    }

    /// <summary>
    /// <see cref="SkipWhiteSpaceAndFindNewLine(string)"/>, or, where the white space a choice skipped before it invoked this
    /// parser ends, whether that white space contains a new line, see <see cref="EnterSkippedWhiteSpace(int)"/>. Used by
    /// <c>NoNewLineBefore</c>.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal bool SkipWhiteSpaceAndFindNewLineBefore(string? newLines)
    {
        return Scanner.Cursor.Offset == _skippedEnd ? FindNewLineInSkippedWhiteSpace(newLines) : SkipWhiteSpaceAndFindNewLine(newLines);
    }

    // The choice only leaves the white space to search with a string: it searches a compacting buffer itself
    private bool FindNewLineInSkippedWhiteSpace(string? newLines)
    {
        var cursor = Scanner.Cursor;
        var found = _skippedStart >= 0
            ? ContainsNewLine(cursor.GetSpan(_skippedStart, _skippedEnd - _skippedStart), newLines)
            : _skippedStart == NewLineSkipped;

        // More text could hold one, like for the white space SkipWhiteSpaceAndFindNewLine() skips
        if (!found && cursor.Eof)
        {
            cursor.MarkHitEnd();
        }

        return found;
    }

    // Whether the white space contains one of the new lines, or one of WhiteSpaceSet's when they are null
    private bool ContainsNewLine(ReadOnlySpan<char> whiteSpace, string? newLines)
    {
        return Character.ContainsNewLine(whiteSpace, newLines, WhiteSpaceMask);
    }

#if !PARLOT_STRING_ONLY
    private bool SkipWhiteSpaceAndFindNewLineCompacting(string? newLines)
    {
        var cursor = Scanner.Cursor;
        var start = BeginToken();

        try
        {
            while (true)
            {
                bool found;

                try
                {
                    found = SkipWhiteSpaceAndFindNewLine(newLines);
                }
                catch (ParseException) when (cursor.HitEnd)
                {
                    // A comment of the white space parser might be complete with more text
                    found = false;
                }

                if (!RetryToken(start))
                {
                    return found;
                }
            }
        }
        finally
        {
            EndToken();
        }
    }
#endif

    /// <summary>
    /// Whether the input is streamed through a compacting buffer and no token is being read.
    /// </summary>
    /// <remarks>
    /// <para>
    /// In this mode <see cref="Cursor.Buffer"/> only holds the text that can still be read, and it's replaced when more is needed.
    /// Parsers that read the cursor directly must then run through <see cref="ParseToken{T}(Parser{T}, ref ParseResult{T})"/>,
    /// and parsers that move the cursor back to a position to read it again must keep it buffered with <see cref="Pin"/>.
    /// </para>
    /// <para>It is <see langword="false"/> while a token is read, and when the input is a <see cref="string"/>.</para>
    /// </remarks>
    public bool IsCompacting
    {
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        get => (_flags & CompactingFlag) != 0;
    }

    internal void StartCompacting(StreamRefillSource source)
    {
        var state = GetColdState();
        state.RefillSource = source;
        state.Pins ??= new int[InitialActiveParsersCapacity];
        state.PinCount = 0;
        state.CommitOffset = 0;
        _flags = (byte)((_flags & ~CompactingMask) | CompactingFlag);
    }

    internal void StopCompacting()
    {
        _flags &= unchecked((byte)~CompactingMask);

        if (_coldState is not null)
        {
            _coldState.RefillSource = null;
        }
    }

    /// <summary>
    /// Verifies that a parse in compacting mode only read the end of the buffer through tokens.
    /// </summary>
    /// <param name="success">Whether the parse succeeded. A failed parse can leave the cursor at its discarded start.</param>
    internal void CheckCompactingEnd(bool success)
    {
        if ((_flags & CompactingMask) != 0)
        {
            if (success)
            {
                ThrowIfDiscarded(Scanner.Cursor);
            }

            ThrowIfReadPastBuffer(Scanner.Cursor);
        }
    }

    private static void ThrowIfReadPastBuffer(Cursor cursor)
    {
        if (cursor.HitEnd)
        {
            throw new InvalidOperationException(
                "A parser read the end of the stream buffer outside of a token. Parsers reading the cursor must start with 'if (context.IsCompacting) return context.ParseToken(this, ref result);'.");
        }
    }

    /// <summary>
    /// Parses a token, a parser that reads the cursor directly, when the input is streamed through a compacting buffer.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Parsers that read the cursor should start with
    /// <c>if (context.IsCompacting) return context.ParseToken(this, ref result);</c>.
    /// The token is then parsed from the current buffer, and parsed again from the same position with more text
    /// when it read to the end of the buffer (<see cref="Cursor.HitEnd"/>). Its result is thus the same as when parsing a string.
    /// </para>
    /// <para>The text of the token is kept in the buffer while it's read, so a token should be small compared to the input.</para>
    /// </remarks>
    /// <param name="parser">The parser to invoke.</param>
    /// <param name="result">The result of the parser.</param>
    /// <returns>The value returned by <paramref name="parser"/>.</returns>
    public bool ParseToken<T>(Parser<T> parser, ref ParseResult<T> result)
    {
        ThrowHelper.ThrowIfNull(parser, nameof(parser));

        var cursor = Scanner.Cursor;
        var start = BeginToken();

        try
        {
            while (true)
            {
                bool success;

                try
                {
                    success = parser.Parse(this, ref result);
                }
                catch (ParseException) when (cursor.HitEnd)
                {
                    // The error might be caused by the end of the buffer, the token is read again with more text
                    success = false;
                }

                if (!RetryToken(start))
                {
                    return success;
                }
            }
        }
        finally
        {
            EndToken();
        }
    }

    // A token is read between BeginToken and EndToken, and read again from its start while RetryToken returns true.
    // Generated parsers use these directly, see SourceGenerationContext.GenerateToken.
    internal int BeginToken()
    {
        var cursor = Scanner.Cursor;

        ThrowIfDiscarded(cursor);
        ThrowIfReadPastBuffer(cursor);

        if (cursor.Remaining == 0 && !cursor.IsFinal)
        {
            Refill(cursor.Offset);
        }

        _flags = (byte)((_flags & ~CompactingFlag) | InTokenFlag);
        cursor.ResetHitEnd();
        _coldState!.TokenRecordedFailure = cursor.RecordedFailure;
        _coldState.TokenRecordedReason = cursor.RecordedReason;
        _coldState.TokenRecordedReasonOffset = cursor.RecordedReasonOffset;
        _coldState.TokenSkippedWhiteSpace = PackSkippedWhiteSpace();
        _coldState.TokenDiagnosticCount = _coldState.Diagnostics?.Count ?? 0;

        return cursor.Offset;
    }

    // Whether the token read to the end of the buffer, in which case it's moved back to its start with more text
    internal bool RetryToken(int start)
    {
        var cursor = Scanner.Cursor;

        if (!cursor.HitEnd)
        {
            return false;
        }

        // Not a failure: the token is read again, and records its own failures and diagnostics. The ones its parsers
        // recorded so far are forgotten, like the delimiter of TextBefore or an unterminated comment at the end of the buffer.
        cursor.ResetPosition(start);
        cursor.RestoreRecordedFailure(_coldState!.TokenRecordedFailure);
        cursor.RestoreRecordedReason(_coldState.TokenRecordedReason, _coldState.TokenRecordedReasonOffset);

        if (_coldState.Diagnostics is { } diagnostics && diagnostics.Count > _coldState.TokenDiagnosticCount)
        {
            diagnostics.RemoveRange(_coldState.TokenDiagnosticCount, diagnostics.Count - _coldState.TokenDiagnosticCount);
        }

        Refill(start);
        cursor.ResetHitEnd();

        // A generated choice of the token which threw doesn't restore the white space recorded before it
        ExitSkippedWhiteSpace(_coldState.TokenSkippedWhiteSpace);

        return true;
    }

    internal void EndToken()
    {
        _flags = (byte)((_flags & ~InTokenFlag) | CompactingFlag);
    }

    private void SkipWhiteSpaceCompacting(int offset)
    {
        var cursor = Scanner.Cursor;

        ThrowIfDiscarded(cursor);
        ThrowIfReadPastBuffer(cursor);

        var whiteSpaceParser = WhiteSpaceParser;

        if (whiteSpaceParser is null)
        {
            // White spaces are read one char at a time so they are skipped from where the buffer ended
            while (true)
            {
                cursor.ResetHitEnd();

                SkipWhiteSpaceOfSet();

                if (!cursor.HitEnd)
                {
                    break;
                }

                Refill(cursor.Offset);
            }
        }
        else
        {
#if !PARLOT_STANDALONE
            // Between tokens the cursor isn't at the end of the buffer, but when it is the char is NUL and the parser is
            // invoked, see SkipWhiteSpace()
            if (!_whiteSpace!.MayStartWith(cursor.Current))
            {
                return;
            }
#endif

            // A custom parser, which can parse comments, is read as a token
            ParseResult<TextSpan> _ = default;
            ParseToken(whiteSpaceParser, ref _);
        }

        _cacheOffset = offset;
        _cacheEndOffset = cursor.Offset;
    }

    private void Refill(int floor)
    {
        var state = _coldState!;
        var pins = state.Pins!;

        for (var i = 0; i < state.PinCount; i++)
        {
            if (pins[i] < floor)
            {
                floor = pins[i];
            }
        }

        // The char before the floor stays buffered, so a parser can tell whether its text is at the start of the input or of a line
        // (see TextScanner). The char before each position the parser can be at is buffered since all refills keep it.
        if (floor > Scanner.Cursor.BufferStart)
        {
            floor--;
        }

        state.RefillSource!.Refill(Scanner.Cursor, floor, CancellationToken);

        // The skipped white spaces might continue in the new text
        _cacheOffset = -1;
    }

    private void ThrowIfDiscarded(Cursor cursor)
    {
        if (cursor.IsDiscarded || cursor.Offset < _coldState!.CommitOffset)
        {
            ThrowDiscarded();
        }
    }

    private void ThrowDiscarded()
    {
        throw new ParseException(
            "The parser moved back to text which was discarded from the stream buffer. Backtracking parsers must keep their position with ParseContext.Pin(), and no parser can backtrack before a Commit().",
            Scanner.Cursor.Position);
    }

    /// <summary>
    /// Keeps the text from the current position buffered when the input is streamed through a compacting buffer,
    /// such that the parser can move the cursor back to it and read it again.
    /// </summary>
    /// <remarks>
    /// Pins follow the parsers' call stack: a parser releases its pin with <see cref="Unpin(int)"/> before it returns.
    /// Parsers that only move back to report a failure don't need one, their caller pins the position it reads again from.
    /// </remarks>
    /// <returns>A value to pass to <see cref="Unpin(int)"/>, which is <c>-1</c> when the text doesn't need to be pinned.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Pin()
    {
        if ((_flags & CompactingFlag) == 0)
        {
            return -1;
        }

        return PinNotInlined(Scanner.Cursor.Offset);
    }

    private int PinNotInlined(int offset)
    {
        var state = _coldState!;
        var count = state.PinCount;

        if (count == state.Pins!.Length)
        {
            Array.Resize(ref state.Pins, count * 2);
        }

        state.Pins![count] = offset;
        state.PinCount = count + 1;

        return count;
    }

    // Moves a pin to the current position, releasing the text before it, like Unpin(pin) then Pin()
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void MovePin(int pin)
    {
        if (pin >= 0)
        {
            _coldState!.Pins![pin] = Scanner.Cursor.Offset;
        }
    }

    // Pins a position the cursor already moved past, which is still buffered since no text was read after it
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int PinAt(int offset)
    {
        if ((_flags & CompactingFlag) == 0)
        {
            return -1;
        }

        return PinNotInlined(offset);
    }

    // Moves a pin to a position the cursor already moved past, which is still buffered since no text was read after it
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void MovePin(int pin, int offset)
    {
        if (pin >= 0)
        {
            _coldState!.Pins![pin] = offset;
        }
    }

    /// <summary>
    /// Releases a pin returned by <see cref="Pin"/>, and the pins created after it.
    /// </summary>
    /// <param name="pin">The value returned by <see cref="Pin"/>.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void Unpin(int pin)
    {
        if (pin >= 0)
        {
            _coldState!.PinCount = pin;
        }
    }

    // Releases the text before the current position when the input is streamed through a compacting buffer, see Commit<T>
    internal void Commit()
    {
        if ((_flags & CompactingFlag) == 0)
        {
            return;
        }

        var state = _coldState!;
        var offset = Scanner.Cursor.Offset;
        var pins = state.Pins!;

        if (offset > state.CommitOffset)
        {
            state.CommitOffset = offset;
        }

        for (var i = 0; i < state.PinCount; i++)
        {
            if (pins[i] < offset)
            {
                pins[i] = offset;
            }
        }
    }

    /// <summary>
    /// Called whenever a parser is invoked.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EnterParser<T>(Parser<T> parser)
    {
        if ((_flags & EnterParserMask) != 0)
        {
            EnterParserSlow(parser);
        }
    }

    private void EnterParserSlow(object parser)
    {
        CheckCancellation();
        _coldState?.OnEnterParser?.Invoke(parser, this);
    }

    /// <summary>
    /// Checks whether cancellation was requested.
    /// </summary>
    /// <remarks>
    /// This method is intentionally throttled to reduce overhead when parsing hot paths.
    /// It still checks cancellation regularly and will throw <see cref="OperationCanceledException" />.
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void CheckCancellation()
    {
        // Fast path when no cancellation token was provided.
        if (!CancellationToken.CanBeCanceled)
        {
            return;
        }

        // Throttle checks: cancellation is cooperative and doesn't need to be checked on every single parser call.
        // This keeps cancellation responsive while reducing overhead for large inputs.
        const int mask = 0x3F; // check ~every 64 calls

        // Unchecked since the byte wraps around, and generated parsers embed this file in assemblies which can check for overflows
        if ((unchecked(_cancellationCheckCount++) & mask) == 0)
        {
            CancellationToken.ThrowIfCancellationRequested();
        }
    }

    /// <summary>
    /// Called whenever a parser exits.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ExitParser<T>(Parser<T> parser)
    {
        if ((_flags & ExitHookFlag) != 0)
        {
            _coldState!.OnExitParser!.Invoke(parser, this);
        }
    }

    /// <summary>
    /// Records entry into a recursive parser and throws when <see cref="MaxRecursionDepth"/> is exceeded.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void EnterRecursion()
    {
        var maxRecursionDepth = MaxRecursionDepth;

        if (maxRecursionDepth == 0)
        {
            return;
        }

        EnterRecursion(maxRecursionDepth);
    }

    /// <summary>
    /// Records entry into a recursive parser and throws when <paramref name="maxRecursionDepth"/>, which isn't <c>0</c>, is
    /// exceeded. The generated parsers pass the limit of their attribute, which the context doesn't store.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnterRecursion(int maxRecursionDepth)
    {
        if (_recursionDepth >= maxRecursionDepth)
        {
            ThrowRecursionDepthExceeded(maxRecursionDepth);
        }

        _recursionDepth++;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowRecursionDepthExceeded(int maxRecursionDepth)
    {
        throw new ParseException($"The maximum parser recursion depth of {maxRecursionDepth} was exceeded.", Scanner.Cursor.Position) { IsNestedTooDeeply = true };
    }

    /// <summary>
    /// Throws a <see cref="ParseException"/> when the stack of the thread is too deep to enter a recursive parser safely,
    /// such that deeply nested input fails the parse instead of overflowing the stack. Called on each entry into a
    /// <c>Deferred</c> parser, through which grammars recurse, whether <see cref="MaxRecursionDepth"/> is set or not.
    /// <c>Unary</c> and prefix operators read their chains in a loop, so they don't recurse.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The runtime's check costs too much to make on each entry, and a number of entries doesn't bound the stack they take,
    /// which depends on the grammar. So it is made when the stack is neither on the page of the last check nor on a page next
    /// to it: never more than 8 KB deeper than a check which passed, plus the level being entered.
    /// </para>
    /// <para>
    /// Both neighbours, so that a parser which recurses back and forth across the edge of a page isn't checked each time. Only
    /// the low byte of the page is kept, which repeats every 1 MB: between two entries the stack can't grow that much. It can
    /// match by chance on another thread, like the one of an asynchronous parse, which is then checked once it recurses 8 KB
    /// deeper.
    /// </para>
    /// </remarks>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void EnsureSufficientStack()
    {
        var page = StackPage();

#if !NETSTANDARD2_1
        // Unsigned, to compare with both neighbours at once
        if (unchecked((byte)(page - _checkedStackPage + 1)) > 2)
#endif
        {
            CheckStack(page);
        }
    }

#if !PARLOT_STANDALONE
    // For Deferred<T>. Inlined there, the local whose address the check takes would be part of the frame of Parse() and would
    // keep it from tail calling: less nesting would fit in the stack. The generated parsers inline the check, a call costs them
    // more than that.
    [MethodImpl(MethodImplOptions.NoInlining)]
    internal void EnsureSufficientStackNotInlined() => EnsureSufficientStack();
#endif

    // The low byte of the number of the 4 KB page of the stack that the caller is on
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte StackPage()
    {
#if NETSTANDARD2_1
        // Generated parsers only: .NET Standard 2.1 has no Unsafe type to tell where the stack is, so each entry is checked
        return 0;
#else
        // The offset of a local from the null reference of an empty span is its address, without unsafe code, which the
        // assemblies that the generated parsers embed this file in don't have to allow
        byte local = 0;
        nint address = Unsafe.ByteOffset(ref MemoryMarshal.GetReference(default(Span<byte>)), ref local);

        return unchecked((byte)(address >> 12));
#endif
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CheckStack(byte page)
    {
#if NETCOREAPP2_0_OR_GREATER || NETSTANDARD2_1_OR_GREATER
        if (!RuntimeHelpers.TryEnsureSufficientExecutionStack())
        {
            ThrowInsufficientStack();
        }
#else
        try
        {
            RuntimeHelpers.EnsureSufficientExecutionStack();
        }
        catch (InsufficientExecutionStackException)
        {
            ThrowInsufficientStack();
        }
#endif

        // Only a page which passed is kept: a context used again where the check failed checks again
        _checkedStackPage = page;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ThrowInsufficientStack()
    {
        throw new ParseException("The input is nested too deeply to be parsed on the remaining stack.", Scanner.Cursor.Position) { IsNestedTooDeeply = true };
    }

    /// <summary>
    /// Records exit from a recursive parser.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void ExitRecursion()
    {
        if (_recursionDepth > 0)
        {
            _recursionDepth--;
        }
    }

    /// <summary>
    /// Records exit from <paramref name="levels"/> recursive parsers, like as many calls to <see cref="ExitRecursion()"/>.
    /// </summary>
    /// <remarks>
    /// The chains of operators call it in a <see langword="finally"/> block instead of looping there: the JIT compiles a method
    /// with a loop in a handler fully optimized at once, without the profile of its calls.
    /// </remarks>
    internal void ExitRecursion(int levels)
    {
        var depth = _recursionDepth;

        if (depth > 0 && levels > 0)
        {
            _recursionDepth = depth > levels ? depth - levels : 0;
        }
    }

    /// <summary>
    /// Checks if a parser is already active at the current position.
    /// </summary>
    /// <param name="parser">The parser to check.</param>
    /// <returns>True if the parser is already active at the current position, false otherwise.</returns>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public bool IsParserActiveAtPosition(object parser)
    {
        return IndexOfActiveParser(parser, Scanner.Cursor.Offset) >= 0;
    }

    /// <summary>
    /// Returns the index of an active parser at the specified position, or <c>-1</c> when it's not active.
    /// </summary>
    private int IndexOfActiveParser(object parser, int position)
    {
        var count = _activeCount;

        if (count == 0)
        {
            return -1;
        }

        // Scan the recorded positions first, the parsers are only compared when a position matches.
        // A parser that consumed something has a different position, so matches are rare.

        var positions = _activePositions!.AsSpan(0, count);
        var parsers = _activeParsers!;
        var start = 0;

        while (true)
        {
            var found = positions.IndexOf(position);

            if (found < 0)
            {
                return -1;
            }

            var index = start + found;

            if (ReferenceEquals(parsers[index], parser))
            {
                return index;
            }

            positions = positions.Slice(found + 1);
            start = index + 1;
        }
    }

    /// <summary>
    /// Marks a parser as active at the current position.
    /// </summary>
    /// <param name="parser">The parser to mark as active.</param>
    /// <returns>True if the parser was added (not previously active at this position), false if it was already active at this position.</returns>
    public bool PushParserAtPosition(object parser)
    {
        var position = Scanner.Cursor.Offset;

        if (IndexOfActiveParser(parser, position) >= 0)
        {
            return false;
        }

        var count = _activeCount;

        if (_activePositions is null)
        {
            _activePositions = new int[InitialActiveParsersCapacity];
            _activeParsers = new object[InitialActiveParsersCapacity];
        }
        else if (count == _activePositions.Length)
        {
            // Both arrays are allocated before either field is assigned, such that a failed
            // allocation can't leave them with different lengths
            var positions = new int[count * 2];
            var parsers = new object[count * 2];

            Array.Copy(_activePositions, positions, count);
            Array.Copy(_activeParsers!, parsers, count);

            _activePositions = positions;
            _activeParsers = parsers;
        }

        _activePositions[count] = position;
        _activeParsers![count] = parser;
        _activeCount = count + 1;

        return true;
    }

    // Kept small since most grammars only nest a few parsers, the arrays grow for the deeper ones
    private const int InitialActiveParsersCapacity = 8;

    /// <summary>
    /// Marks a parser as inactive at the current position.
    /// </summary>
    /// <param name="parser">The parser to mark as inactive.</param>
    /// <param name="position">The position offset where the parser was entered.</param>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public void PopParserAtPosition(object parser, int position)
    {
        var count = _activeCount;

        if (count == 0)
        {
            return;
        }

        // Parsers are entered and left in LIFO order, so the entry to remove is the last one

        var last = count - 1;

        if (_activePositions![last] == position && ReferenceEquals(_activeParsers![last], parser))
        {
            // Released so the context doesn't keep the parsers it is done with alive
            _activeParsers[last] = null!;
            _activeCount = last;
            return;
        }

        RemoveActiveParserNotInlined(parser, position);
    }

    private void RemoveActiveParserNotInlined(object parser, int position)
    {
        // A custom parser could leave entries out of order, in which case the entry is looked up.
        // An entry can't be recorded twice since PushParserAtPosition rejects duplicates.

        var index = IndexOfActiveParser(parser, position);

        if (index < 0)
        {
            return;
        }

        var remaining = _activeCount - index - 1;

        Array.Copy(_activePositions!, index + 1, _activePositions!, index, remaining);
        Array.Copy(_activeParsers!, index + 1, _activeParsers!, index, remaining);

        _activeCount--;

        // Released so the context doesn't keep the parsers it is done with alive
        _activeParsers![_activeCount] = null!;
    }
}

/// <summary>
/// Provides the text of a stream parsed through a compacting buffer, see <see cref="ParseContext.IsCompacting"/>.
/// </summary>
internal abstract class StreamRefillSource
{
    /// <summary>
    /// Replaces the buffer of <paramref name="cursor"/> with the text from <paramref name="floor"/> followed by more text,
    /// or marks it final when the input is exhausted.
    /// </summary>
    /// <param name="cursor">The cursor to refill.</param>
    /// <param name="floor">The absolute offset of the first char to keep.</param>
    /// <param name="cancellationToken">The token to observe while reading.</param>
    public abstract void Refill(Cursor cursor, int floor, CancellationToken cancellationToken);
}
