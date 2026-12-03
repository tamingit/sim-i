// The operator's side of the display: keystrokes against the format table (IBM 5494
// Functions Reference SC30-3533-04, tables 15-6 and 15-7, and chapter 16). No I/O: an
// AID key that needs the host comes back as an action for the connection to send.
//
// Operator error codes follow the 5250 numbering (0005 cursor in a protected area, and
// so on). They are checked against ACS on the test system before anyone relies on them.

using System.Globalization;
using System.Text;

namespace SimI.Tests.Client;

/// <summary>A keystroke.</summary>
public abstract record Key
{
    /// <summary>The TS key type: character, function or cursor.</summary>
    public abstract string Type { get; }
}

/// <summary>A character typed into a field.</summary>
public sealed record CharacterKey(string Char) : Key
{
    public override string Type => "character";
}

/// <summary>A named key: an AID key, an edit key or a signal key (see <see cref="Keyboard.KeyNames"/>).</summary>
public sealed record FunctionKey(string Name) : Key
{
    public override string Type => "function";
}

/// <summary>Puts the cursor at a position, as a click does. 1-based.</summary>
public sealed record CursorKey(int Row, int Column) : Key
{
    public override string Type => "cursor";
}

public static class OperatorError
{
    public const int DataNotAllowed = 4;
    public const int CursorProtected = 5;
    public const int MandatoryEnterExit = 7;
    public const int AlphaOnly = 8;
    public const int NumericOnly = 9;
    public const int DigitsOnly = 10;
    public const int SignPosition = 11;
    public const int NoRoom = 12;
    public const int MandatoryFill = 14;
    public const int FieldMinus = 16;
    public const int ExitKeyRequired = 18;
    public const int DupNotAllowed = 19;
    public const int EnterNotAllowed = 20;
    public const int MandatoryEnter = 21;
    public const int LowOrderNotDigit = 26;
}

public abstract record KeyAction
{
    public abstract string Type { get; }

    /// <summary>An AID key with a READ pending: the connection sends the reply now.</summary>
    public sealed record Aid(int Code) : KeyAction
    {
        public override string Type => "aid";
    }

    public sealed record Attention : KeyAction
    {
        public override string Type => "attention";
    }

    public sealed record SystemRequest : KeyAction
    {
        public override string Type => "system-request";
    }

    /// <summary>Help in an error state: the error code goes to the host (the HLP flag).</summary>
    public sealed record Help(byte[] Code) : KeyAction
    {
        public override string Type => "help";

        public bool Equals(Help? other) => other is not null && Code.AsSpan().SequenceEqual(other.Code);

        public override int GetHashCode() => Code.Length;
    }
}

public sealed class KeyResult
{
    /// <summary>The screen or keyboard state changed, so a new snapshot is due.</summary>
    public bool Changed { get; set; }

    public bool Alarm { get; set; }
    public List<KeyAction> Actions { get; } = [];
}

public static partial class Keyboard
{
    public static readonly IReadOnlyList<string> FunctionKeys =
        Enumerable.Range(1, 24).Select(n => $"F{n}").ToArray();

    /// <summary>AID codes (table 16-1), by key name.</summary>
    public static readonly IReadOnlyDictionary<string, int> AidCodes = BuildAidCodes();

    /// <summary>Keys that send an attention identifier (AID) to the host.</summary>
    public static readonly IReadOnlySet<string> AidKeyNames = AidCodes.Keys.ToHashSet();

    public static readonly IReadOnlySet<string> EditKeyNames = new HashSet<string>
    {
        "FieldExit",
        "FieldPlus",
        "FieldMinus",
        "Dup",
        "EraseEof",
        "EraseInput",
        "Insert",
        "Delete",
        // Moves left and deletes the character there, within a field.
        "Backspace",
        "Home",
        "End",
        "Tab",
        "Backtab",
        "NewLine",
        "Left",
        "Right",
        "Up",
        "Down",
        "Reset",
    };

    public static readonly IReadOnlySet<string> SignalKeyNames = new HashSet<string> { "Attention", "SystemRequest" };

    /// <summary>Every key name a <see cref="FunctionKey"/> may carry.</summary>
    public static readonly IReadOnlySet<string> KeyNames =
        AidKeyNames.Concat(EditKeyNames).Concat(SignalKeyNames).ToHashSet();

    /// <summary>True for a known key name. Use it to validate key names from untrusted input.</summary>
    public static bool IsKeyName(string name) => KeyNames.Contains(name);

    private static Dictionary<string, int> BuildAidCodes()
    {
        var codes = new Dictionary<string, int>
        {
            ["Enter"] = 0xf1,
            ["Help"] = 0xf3,
            ["RollDown"] = 0xf4,
            ["RollUp"] = 0xf5,
            ["Print"] = 0xf6,
            ["RecordBackspace"] = 0xf8,
            ["Clear"] = 0xbd,
        };
        for (var i = 0; i < 24; i++) codes[$"F{i + 1}"] = i < 12 ? 0x31 + i : 0xb1 + i - 12;
        return codes;
    }

    private static int Aid(string name) => AidCodes[name];

    /// <summary>The Roll Left and Roll Right AIDs, which no key sends: a selection field does (15-86).</summary>
    public const int RollLeft = 0xd9;

    public const int RollRight = 0xda;

    /// <summary>Keys a field-exit-required field accepts while the cursor waits on its last position.</summary>
    private static readonly HashSet<string> FieldExitKeys =
        new[] { "FieldExit", "FieldPlus", "FieldMinus", "Tab", "Backtab", "Reset" }.Concat(AidKeyNames).ToHashSet();

    private const byte Blank = 0x40;
    private const byte DupCharacter = 0x1c;
    private const byte Minus = 0x60;
    private const byte Zero = 0xf0;

    private static string? NameOf(Key key) => key is FunctionKey f ? f.Name : null;

    /// <summary>Handles one keystroke in whatever state the keyboard is in.</summary>
    public static KeyResult HandleKey(Screen screen, Key key)
    {
        var output = new KeyResult();
        var name = NameOf(key);
        // Attn works in every state and changes nothing on the display (page 16-8).
        if (name == "Attention")
        {
            output.Actions.Add(new KeyAction.Attention());
            return output;
        }
        // A key that clears an error goes on in the state the keyboard was in before it.
        if (screen.KeyboardState == KeyboardState.Error && !ErrorStateKey(screen, name, output)) return output;
        switch (screen.KeyboardState)
        {
            case KeyboardState.Error:
                break; // Not reached: the error was cleared above.
            case KeyboardState.Locked:
                if (name == "SystemRequest")
                {
                    output.Actions.Add(new KeyAction.SystemRequest());
                }
                else if (name == "Reset")
                {
                    // Reset empties the type-ahead buffer (page 16-13); the host still has the keyboard.
                    output.Changed = screen.TypeAhead.Count > 0;
                    screen.TypeAhead = [];
                }
                else if (screen.TypeAhead.Count >= Screen.TypeAheadLimit)
                {
                    output.Alarm = true;
                }
                else
                {
                    screen.TypeAhead.Add(key);
                    output.Changed = true;
                }
                break;
            case KeyboardState.Unlocked:
                UnlockedKey(screen, key, output);
                break;
        }
        return output;
    }

    /// <summary>Processes keys typed ahead while the keyboard was locked, until it locks again.</summary>
    public static KeyResult DrainTypeAhead(Screen screen)
    {
        var output = new KeyResult();
        while (screen.KeyboardState == KeyboardState.Unlocked && screen.TypeAhead.Count > 0)
        {
            var key = screen.TypeAhead[0];
            screen.TypeAhead.RemoveAt(0);
            UnlockedKey(screen, key, output);
            output.Changed = true;
        }
        return output;
    }

    /// <summary>
    /// True when this AID sends field data: Enter, the Roll keys, and PF keys whose bit in
    /// SOH bytes 5–7 is off (page 15-13). The master MDT must also be on for data to go.
    /// </summary>
    public static bool AidSendsData(Screen screen, int aid)
    {
        if (aid == Aid("Enter") || aid == Aid("RollUp") || aid == Aid("RollDown")) return true;
        // Roll Left and Roll Right, which a selection field sends for cursor-sensitive scrolling (15-86).
        if (aid is RollLeft or RollRight) return true;
        var pf = aid >= 0x31 && aid <= 0x3c ? aid - 0x30 : aid >= 0xb1 && aid <= 0xbc ? aid - 0xb0 + 12 : 0;
        if (pf == 0) return false;
        var header = screen.Header;
        if (header.Length < 7) return true;
        // Our header array starts at the flag byte, so the manual's byte n is header[n - 1].
        var (mask, bit) = pf >= 17 ? (header[4], pf - 17) : pf >= 9 ? (header[5], pf - 9) : (header[6], pf - 1);
        return (mask & (1 << bit)) == 0;
    }

    /// <summary>
    /// A key in an operator or host error. Returns true when the key cleared the error and
    /// should now do its normal job.
    ///
    /// This follows ACS, not the 5494, which ignores every key but Reset, Help and Attn
    /// (page 16-3). In ACS any key except Help, Attn and SysReq clears the error, so Tab after
    /// 0005 moves to the next field and Page Down after a host error sends Roll Up at once.
    /// (tn5250's `uninhibited` option does this for fewer keys.)
    /// </summary>
    private static bool ErrorStateKey(Screen screen, string? name, KeyResult output)
    {
        var error = screen.Error;
        if (error is null) return true;
        // Between Help and the host's answer only Attn works (page 16-3), and Attn came first.
        if (error.Help || name == "SystemRequest")
        {
            output.Alarm = true;
            return false;
        }
        if (name == "Help")
        {
            output.Actions.Add(new KeyAction.Help(HelpCode(screen)));
            screen.Error = error with { Help = true };
            output.Changed = true;
            return false;
        }
        screen.ClearError();
        output.Changed = true;
        return name != "Reset";
    }

    /// <summary>
    /// The code sent with Help in an error state: the operator error as packed decimal
    /// (0010 is 00 10), or after a host error the dezoned, packed columns 2–5 of the error line.
    /// </summary>
    private static byte[] HelpCode(Screen screen)
    {
        int[] digits = screen.Error?.Kind == ErrorKind.Operator
            ? screen.Error.Code.ToString(CultureInfo.InvariantCulture).PadLeft(4, '0').Select(c => c - '0').ToArray()
            : screen.ReadErrorLine().AsSpan(1, 4).ToArray().Select(b => b & 0x0f).ToArray();
        return [(byte)((digits[0] << 4) | digits[1]), (byte)((digits[2] << 4) | digits[3])];
    }

    private static void UnlockedKey(Screen screen, Key key, KeyResult output)
    {
        UnlockedKeyCore(screen, key, output);
        // The selection cursor sits on a choice's first character; redraw what it moved over.
        SnapToChoice(screen);
        Enhanced.Refresh(screen);
    }

    private static void UnlockedKeyCore(Screen screen, Key key, KeyResult output)
    {
        var name = NameOf(key);
        if (screen.FieldExitPending)
        {
            // The cursor waits on the last position of a field exit required field.
            if (name is "Left" or "Backspace")
            {
                screen.FieldExitPending = false;
                output.Changed = true;
                return;
            }
            if (key is CursorKey || name is "Up" or "Down" or "Right")
            {
                screen.FieldExitPending = false;
            }
            else if (name is null || !FieldExitKeys.Contains(name))
            {
                OperatorErrorPosted(screen, OperatorError.ExitKeyRequired, output);
                return;
            }
        }
        if (SelectionKey(screen, key, output)) return;
        switch (key)
        {
            case CharacterKey character:
                TypeCharacter(screen, character.Char, output);
                return;
            case CursorKey cursor:
                if (screen.Index(cursor.Row, cursor.Column) is int index && InsideRestriction(screen, index))
                {
                    MoveCursor(screen, index, output);
                }
                return;
            case FunctionKey function when AidCodes.TryGetValue(function.Name, out var aid):
                AidKey(screen, aid, output);
                return;
            case FunctionKey function:
                EditKey(screen, function.Name, output);
                return;
        }
    }

    private static void EditKey(Screen screen, string name, KeyResult output)
    {
        switch (name)
        {
            case "SystemRequest":
                output.Actions.Add(new KeyAction.SystemRequest());
                return;
            case "Attention":
                return; // Handled before the keyboard state.
            case "FieldExit":
                FieldExit(screen, ExitVariant.Exit, output);
                return;
            case "FieldPlus":
                FieldExit(screen, ExitVariant.Plus, output);
                return;
            case "FieldMinus":
                FieldExit(screen, ExitVariant.Minus, output);
                return;
            case "Dup":
                Dup(screen, output);
                return;
            case "EraseEof":
                EraseToEnd(screen, output);
                return;
            case "EraseInput":
                EraseInput(screen, output);
                return;
            case "Insert":
                screen.InsertMode = !screen.InsertMode;
                output.Changed = true;
                return;
            case "Delete":
                DeleteCharacter(screen, output);
                return;
            case "Backspace":
                Backspace(screen, output);
                return;
            case "Reset":
                screen.InsertMode = false;
                screen.FieldExitPending = false;
                output.Changed = true;
                return;
            case "Home":
                // Already home, Home is Record Backspace (page 16-10); ACS sends it too.
                if (screen.Cursor == screen.HomePosition()) AidKey(screen, Aid("RecordBackspace"), output);
                else MoveCursor(screen, screen.HomePosition(), output);
                return;
            case "End":
                EndOfField(screen, output);
                return;
            case "Tab":
                FieldAdvance(screen, output);
                return;
            case "Backtab":
                FieldBackspace(screen, output);
                return;
            case "NewLine":
                NewLine(screen, output);
                return;
            case "Left":
                MoveCursor(screen, Step(screen, 0, -1), output);
                return;
            case "Right":
                MoveCursor(screen, Step(screen, 0, 1), output);
                return;
            case "Up":
                MoveCursor(screen, Step(screen, -1, 0), output);
                return;
            case "Down":
                MoveCursor(screen, Step(screen, 1, 0), output);
                return;
        }
    }

    /// <summary>
    /// The cursor moved one row or column, wrapping at the screen's edges, or at the edges
    /// of the window its CREATE WINDOW kept the cursor inside (15-36).
    /// </summary>
    private static int Step(Screen screen, int rows, int columns)
    {
        var size = screen.Size;
        if (screen.RestrictedWindow is not { } window)
        {
            return (screen.Cursor + rows * screen.Columns + columns + size) % size;
        }
        var (top, left, bottom, right) = Enhanced.Inside(screen, window);
        var row = Math.Clamp(screen.Cursor / screen.Columns, top, bottom);
        var column = Math.Clamp(screen.Cursor % screen.Columns, left, right);
        var width = right - left + 1;
        var height = bottom - top + 1;
        var cell = (row - top) * width + (column - left) + rows * width + columns;
        cell = ((cell % (width * height)) + width * height) % (width * height);
        return (top + cell / width) * screen.Columns + left + cell % width;
    }

    /// <summary>A click outside the window the cursor is kept inside goes nowhere.</summary>
    private static bool InsideRestriction(Screen screen, int index)
    {
        if (screen.RestrictedWindow is not { } window) return true;
        var (top, left, bottom, right) = Enhanced.Inside(screen, window);
        int row = index / screen.Columns, column = index % screen.Columns;
        return row >= top && row <= bottom && column >= left && column <= right;
    }

    private static void OperatorErrorPosted(Screen screen, int code, KeyResult output)
    {
        screen.Error = new ErrorState(ErrorKind.Operator, code, false);
        // An operator error empties the type-ahead buffer (page 16-14).
        screen.TypeAhead = [];
        output.Alarm = true;
        output.Changed = true;
    }

    /// <summary>
    /// An input field's positions as one run: the field itself, or every segment of a
    /// continued entry field in order, which the operator edits as a single field (15-26).
    /// The first segment's format word applies to them all.
    /// </summary>
    private sealed class Run
    {
        public required FieldEntry First { get; init; }
        public required List<FieldEntry> Segments { get; init; }
        public required int[] Cells { get; init; }
        public required FieldFormat Format { get; init; }

        public int Length => Cells.Length;
        public bool Bypass => (First.Ffw & FieldFormat.FfwBypass) != 0;

        /// <summary>Positions that take data: all of them, except the sign position of a signed numeric field.</summary>
        public int DataLength => Format.Shift == "signed-numeric" ? Cells.Length - 1 : Cells.Length;

        public int OffsetOf(int index) => Array.IndexOf(Cells, index);

        public byte[] Read(Screen screen) => Cells.Select(i => screen.Buffer[i]).ToArray();

        public void Write(Screen screen, byte[] data)
        {
            for (var k = 0; k < Cells.Length; k++) screen.Buffer[Cells[k]] = data[k];
        }

        /// <summary>Sets the MDT: on every segment of a continued entry field (15-27).</summary>
        public void Modify()
        {
            foreach (var segment in Segments) segment.Ffw |= FieldFormat.FfwModified;
        }
    }

    private static Run RunOf(Screen screen, FieldEntry field)
    {
        var segments = screen.Segments(field);
        return new Run
        {
            First = segments[0],
            Segments = segments,
            Cells = segments.SelectMany(s => Enumerable.Range(s.Start, s.Length)).ToArray(),
            Format = FieldFormat.Decode(segments[0].Ffw),
        };
    }

    /// <summary>The input field at the cursor, or an operator error if there is none.</summary>
    private static Run? InputFieldAtCursor(Screen screen, KeyResult output)
    {
        var field = screen.FieldAt(screen.Cursor);
        if (field is null || (field.Ffw & FieldFormat.FfwBypass) != 0)
        {
            OperatorErrorPosted(screen, OperatorError.CursorProtected, output);
            return null;
        }
        return RunOf(screen, field);
    }

    private static bool IsEmpty(byte b) => b is 0 or Blank;

    private static void TypeCharacter(Screen screen, string input, KeyResult output)
    {
        var run = InputFieldAtCursor(screen, output);
        if (run is null) return;
        var format = run.Format;
        // A string comparison, as in JavaScript: by UTF-16 code units.
        var lowercase = string.CompareOrdinal(input, "a") >= 0 && string.CompareOrdinal(input, "z") <= 0;
        var ch = format.Monocase && lowercase ? input.ToUpperInvariant() : input;
        var shiftError = CheckShift(format, ch);
        if (shiftError != 0)
        {
            OperatorErrorPosted(screen, shiftError, output);
            return;
        }
        if (ToEbcdic(ch) is not byte b)
        {
            output.Alarm = true;
            return;
        }
        var offset = run.OffsetOf(screen.Cursor);
        var last = run.Length - 1;
        if (format.Shift == "signed-numeric" && offset == last)
        {
            OperatorErrorPosted(screen, OperatorError.SignPosition, output);
            return;
        }
        var data = run.Read(screen);
        if (screen.InsertMode)
        {
            var end = run.DataLength - 1;
            if (!IsEmpty(data[end]))
            {
                OperatorErrorPosted(screen, OperatorError.NoRoom, output);
                return;
            }
            JsArrays.CopyWithin(data, offset + 1, offset, end);
        }
        data[offset] = b;
        run.Write(screen, data);
        run.Modify();
        screen.ActiveField = run.First.Start;
        output.Changed = true;
        if (offset < last)
        {
            // The next position, on the next segment of a continued entry field.
            screen.Cursor = run.Cells[offset + 1];
        }
        else if (format.FieldExitRequired)
        {
            screen.FieldExitPending = true;
        }
        else
        {
            Adjust(screen, run);
            LeaveField(screen, run, output);
        }
    }

    private static int CheckShift(FieldFormat format, string ch)
    {
        static bool Single(string s, string allowed) => s.Length == 1 && allowed.Contains(s[0]);
        switch (format.Shift)
        {
            case "alpha-only":
                // A letter (one code point, as /^[\p{L},.\- ]$/u matches), comma, period, minus or space.
                return IsSingleLetter(ch) || Single(ch, ",.- ") ? 0 : OperatorError.AlphaOnly;
            case "numeric-only":
                return Single(ch, "0123456789+,.- ") ? 0 : OperatorError.NumericOnly;
            case "digits-only":
            case "signed-numeric":
                return Single(ch, "0123456789") ? 0 : OperatorError.DigitsOnly;
            case "io":
                return OperatorError.DataNotAllowed;
            default:
                return 0;
        }
    }

    private static bool IsSingleLetter(string text)
    {
        if (text.Length == 0 || Rune.DecodeFromUtf16(text, out var rune, out var used) != System.Buffers.OperationStatus.Done)
        {
            return false;
        }
        return used == text.Length && Rune.IsLetter(rune);
    }

    /// <summary>The EBCDIC byte for a typed character, or null if CCSID 37 has no displayable one.</summary>
    private static byte? ToEbcdic(string ch)
    {
        if (ch.Length != 1) return null;
        var b = Ebcdic.Encode(ch)[0];
        if (b < 0x40 || b == 0xff || (b == Ebcdic.Substitute && ch != "?")) return null;
        return b;
    }

    /// <summary>Right-adjusts a field as its format word says; signed numeric fields always adjust.</summary>
    private static void Adjust(Screen screen, Run run)
    {
        var data = run.Read(screen);
        RightAdjust(data, run.Format, run.DataLength);
        run.Write(screen, data);
    }

    private static void RightAdjust(Span<byte> data, FieldFormat format, int length)
    {
        byte? fill = format.Adjust == "right-zero"
            ? Zero
            : format.Adjust == "right-blank" || format.Shift == "signed-numeric"
                ? Blank
                : null;
        if (fill is not byte value) return;
        var first = 0;
        while (first < length && IsEmpty(data[first])) first++;
        var end = length;
        while (end > first && IsEmpty(data[end - 1])) end--;
        var content = data[first..end].ToArray();
        JsArrays.Fill(data, value, 0, length - content.Length);
        content.CopyTo(data[(length - content.Length)..]);
    }

    /// <summary>After a field is finished: auto-enter sends Enter, otherwise the cursor goes to the next field.</summary>
    private static void LeaveField(Screen screen, Run run, KeyResult output)
    {
        screen.ActiveField = null;
        if (run.Format.AutoEnter)
        {
            AidKey(screen, Aid("Enter"), output);
            return;
        }
        if (ForwardTarget(screen, run.First) is int target) screen.Cursor = target;
    }

    private enum ExitVariant
    {
        Exit,
        Plus,
        Minus,
    }

    private static void FieldExit(Screen screen, ExitVariant variant, KeyResult output)
    {
        var run = InputFieldAtCursor(screen, output);
        if (run is null) return;
        var format = run.Format;
        var signed = format.Shift == "signed-numeric";
        if (variant == ExitVariant.Minus && !signed && format.Shift != "numeric-only")
        {
            OperatorErrorPosted(screen, OperatorError.FieldMinus, output);
            return;
        }
        if (format.MandatoryEnter && (run.First.Ffw & FieldFormat.FfwModified) == 0)
        {
            OperatorErrorPosted(screen, OperatorError.MandatoryEnterExit, output);
            return;
        }
        var length = run.DataLength;
        // With field exit required pending, the cursor sits on the last character typed: keep it.
        var from = run.OffsetOf(screen.Cursor) + (screen.FieldExitPending ? 1 : 0);
        // Work on a copy so an error leaves the field as it was.
        var work = run.Read(screen);
        if (format.Adjust == "mandatory-fill" && from > 0 && from < length)
        {
            if (work.AsSpan(0, from).ContainsAnyExcept((byte)0))
            {
                OperatorErrorPosted(screen, OperatorError.MandatoryFill, output);
                return;
            }
        }
        if (from < length) JsArrays.Fill(work, 0, from, length);
        RightAdjust(work, format, length);
        if (signed)
        {
            if (variant == ExitVariant.Minus) work[run.Length - 1] = Minus;
            else if (variant == ExitVariant.Plus) work[run.Length - 1] = Blank;
        }
        else if (variant == ExitVariant.Minus)
        {
            // Numeric only: the zone of the low-order digit becomes D.
            var low = run.Length - 1;
            while (low >= 0 && work[low] == 0) low--;
            if (low < 0 || work[low] < 0xf0 || work[low] > 0xf9)
            {
                OperatorErrorPosted(screen, OperatorError.LowOrderNotDigit, output);
                return;
            }
            work[low] = (byte)(0xd0 | (work[low] & 0x0f));
        }
        run.Write(screen, work);
        run.Modify();
        screen.FieldExitPending = false;
        output.Changed = true;
        LeaveField(screen, run, output);
    }

    private static void Dup(Screen screen, KeyResult output)
    {
        var run = InputFieldAtCursor(screen, output);
        if (run is null) return;
        var format = run.Format;
        if (!format.DupEnable)
        {
            OperatorErrorPosted(screen, OperatorError.DupNotAllowed, output);
            return;
        }
        var data = run.Read(screen);
        JsArrays.Fill(data, DupCharacter, run.OffsetOf(screen.Cursor), run.DataLength);
        run.Write(screen, data);
        run.Modify();
        output.Changed = true;
        if (format.FieldExitRequired)
        {
            screen.Cursor = run.Cells[^1];
            screen.FieldExitPending = true;
            screen.ActiveField = run.First.Start;
            return;
        }
        Adjust(screen, run);
        LeaveField(screen, run, output);
    }

    private static void EraseToEnd(Screen screen, KeyResult output)
    {
        var run = InputFieldAtCursor(screen, output);
        if (run is null) return;
        var data = run.Read(screen);
        JsArrays.Fill(data, 0, run.OffsetOf(screen.Cursor), run.Length);
        run.Write(screen, data);
        run.Modify();
        output.Changed = true;
    }

    /// <summary>
    /// Clears every modified input field; their MDT stays on (page 16-9). A modified
    /// selection field's choices are deselected (15-87).
    /// </summary>
    private static void EraseInput(Screen screen, KeyResult output)
    {
        foreach (var field in screen.Fields)
        {
            if ((field.Ffw & FieldFormat.FfwBypass) != 0 || (field.Ffw & FieldFormat.FfwModified) == 0) continue;
            if (field.Selection is { } selection)
            {
                foreach (var choice in selection.Choices.Where(c => c.State == Choice.Selected)) choice.State = Choice.Available;
                selection.Dirty = true;
                continue;
            }
            JsArrays.Fill(screen.Buffer, 0, field.Start, field.Start + field.Length);
        }
        screen.ActiveField = null;
        var first = NavigationFields(screen).FirstOrDefault();
        screen.Cursor = first is null ? 0 : screen.EntryPosition(first);
        output.Changed = true;
    }

    private static void DeleteCharacter(Screen screen, KeyResult output)
    {
        var run = InputFieldAtCursor(screen, output);
        if (run is null) return;
        var data = run.Read(screen);
        var end = run.DataLength;
        var offset = run.OffsetOf(screen.Cursor);
        if (offset < end)
        {
            // Later segments of a continued entry field shift back too.
            JsArrays.CopyWithin(data, offset, offset + 1, end);
            data[end - 1] = 0;
        }
        else
        {
            data[offset] = 0;
        }
        run.Write(screen, data);
        run.Modify();
        output.Changed = true;
    }

    private static void Backspace(Screen screen, KeyResult output)
    {
        var field = screen.FieldAt(screen.Cursor);
        if (field is null || (field.Ffw & FieldFormat.FfwBypass) != 0)
        {
            MoveCursor(screen, (screen.Cursor - 1 + screen.Size) % screen.Size, output);
            return;
        }
        var run = RunOf(screen, field);
        var offset = run.OffsetOf(screen.Cursor);
        if (offset == 0)
        {
            // At the start of a field, go to the last position of the previous one.
            var previous = PreviousInputField(screen, run.First.Start);
            if (previous is not null)
            {
                MoveCursor(screen, previous.IsEntry ? RunOf(screen, previous).Cells[^1] : screen.EntryPosition(previous), output);
            }
            return;
        }
        screen.Cursor = run.Cells[offset - 1];
        DeleteCharacter(screen, output);
    }

    private static void MoveCursor(Screen screen, int index, KeyResult output)
    {
        screen.Cursor = index;
        screen.FieldExitPending = false;
        output.Changed = true;
    }

    private static void EndOfField(Screen screen, KeyResult output)
    {
        var field = screen.FieldAt(screen.Cursor);
        if (field is null || (field.Ffw & FieldFormat.FfwBypass) != 0) return;
        var run = RunOf(screen, field);
        var data = run.Read(screen);
        var end = run.DataLength;
        while (end > 0 && IsEmpty(data[end - 1])) end--;
        MoveCursor(screen, run.Cells[Math.Min(end, run.Length - 1)], output);
    }

    /// <summary>True when a mandatory-fill field the operator is keying has some positions still empty.</summary>
    private static bool UnfinishedMandatoryFill(Screen screen, FieldEntry? field)
    {
        if (field is null) return false;
        var run = RunOf(screen, field);
        if (run.First.Start != screen.ActiveField || run.Format.Adjust != "mandatory-fill") return false;
        var data = run.Read(screen).AsSpan(0, run.DataLength);
        return data.ContainsAnyExcept((byte)0) && data.Contains((byte)0);
    }

    private static void FieldAdvance(Screen screen, KeyResult output)
    {
        var current = screen.FieldAt(screen.Cursor);
        if (UnfinishedMandatoryFill(screen, current))
        {
            OperatorErrorPosted(screen, OperatorError.MandatoryFill, output);
            return;
        }
        screen.ActiveField = null;
        int? target = current is not null && (current.Ffw & FieldFormat.FfwBypass) == 0
            ? ForwardTarget(screen, RunOf(screen, current).First)
            : NextInputField(screen, screen.Cursor) is { } next ? screen.EntryPosition(next) : null;
        MoveCursor(screen, target ?? screen.Cursor, output);
    }

    private static void FieldBackspace(Screen screen, KeyResult output)
    {
        var current = screen.FieldAt(screen.Cursor);
        var inInput = current is not null && (current.Ffw & FieldFormat.FfwBypass) == 0;
        var run = inInput ? RunOf(screen, current!) : null;
        if (run is not null && run.OffsetOf(screen.Cursor) > 0)
        {
            MoveCursor(screen, run.Cells[0], output);
            return;
        }
        if (UnfinishedMandatoryFill(screen, current))
        {
            OperatorErrorPosted(screen, OperatorError.MandatoryFill, output);
            return;
        }
        screen.ActiveField = null;
        MoveCursor(screen, BackwardTarget(screen, run?.First, screen.Cursor) ?? screen.Cursor, output);
    }

    private static void NewLine(Screen screen, KeyResult output)
    {
        var nextRow = (screen.Cursor / screen.Columns + 1) * screen.Columns;
        var inputs = NavigationFields(screen);
        var field = inputs.Find(f => f.Start >= nextRow) ?? inputs.FirstOrDefault();
        var target = field is not null ? screen.EntryPosition(field) : nextRow % screen.Size;
        screen.ActiveField = null;
        MoveCursor(screen, target, output);
    }

    /// <summary>
    /// The fields Tab, Backtab and New Line stop at: input fields and selection fields with a
    /// choice to stop on. A continued entry field counts once, at its first segment; scroll
    /// bars don't count.
    /// </summary>
    private static List<FieldEntry> NavigationFields(Screen screen) =>
        screen.Fields.FindAll(f =>
            (f.Ffw & FieldFormat.FfwBypass) == 0
            && f.ScrollBar is null
            && Screen.ContinuedPart(f) is 0 or 1
            && (f.Selection is null || f.Selection.Choices.Any(c => c.AcceptsCursor)));

    /// <summary>The first input field starting after `index`, wrapping to the first one.</summary>
    private static FieldEntry? NextInputField(Screen screen, int index)
    {
        var inputs = NavigationFields(screen);
        return inputs.Find(f => f.Start > index) ?? inputs.FirstOrDefault();
    }

    /// <summary>The last input field starting before `index`, wrapping to the last one.</summary>
    private static FieldEntry? PreviousInputField(Screen screen, int index)
    {
        var inputs = NavigationFields(screen);
        return inputs.FindLast(f => f.Start < index) ?? inputs.LastOrDefault();
    }

    /// <summary>
    /// Fields as cursor progression numbers them (15-30): every field from the top, bypass
    /// ones too, a continued entry field and a selection field counting once and scroll bars
    /// not at all. The first is number 1.
    /// </summary>
    private static List<FieldEntry> NumberedFields(Screen screen) =>
        screen.Fields.FindAll(f => f.ScrollBar is null && Screen.ContinuedPart(f) is 0 or 1);

    /// <summary>Cursor progression is ignored on a screen that resequences its fields.</summary>
    private static bool Resequenced(Screen screen) => (JsArrays.At(screen.Header, 2) ?? 0) != 0;

    /// <summary>
    /// Where a forward field exit from `first` goes: the field its cursor progression FCW
    /// (X'88nn') names, else the next input field.
    /// </summary>
    private static int? ForwardTarget(Screen screen, FieldEntry first)
    {
        if (!Resequenced(screen))
        {
            foreach (var fcw in first.Fcws)
            {
                if (fcw >> 8 != 0x88) continue;
                var number = fcw & 0xff;
                var numbered = NumberedFields(screen);
                if (number >= 1 && number <= numbered.Count) return screen.EntryPosition(numbered[number - 1]);
                break; // X'00' or a field that isn't there: ignored
            }
        }
        var next = NextInputField(screen, first.Start);
        return next is null ? null : screen.EntryPosition(next);
    }

    /// <summary>
    /// Where a backward field exit goes: the field whose cursor progression FCW names the one
    /// being left, else the previous input field (15-31).
    /// </summary>
    private static int? BackwardTarget(Screen screen, FieldEntry? first, int cursor)
    {
        if (first is not null && !Resequenced(screen))
        {
            var numbered = NumberedFields(screen);
            var number = numbered.IndexOf(first) + 1;
            var from = numbered.Find(f => f.Fcws.Any(w => w >> 8 == 0x88 && (w & 0xff) == number));
            if (number > 0 && from is not null) return screen.EntryPosition(from);
        }
        var previous = PreviousInputField(screen, first?.Start ?? cursor);
        return previous is null ? null : screen.EntryPosition(previous);
    }

    /// <summary>True for Enter and the command (PF) keys, which check the fields before they go (16-6, 16-8).</summary>
    private static bool ChecksFields(int aid) =>
        aid == Aid("Enter") || (aid >= 0x31 && aid <= 0x3c) || (aid >= 0xb1 && aid <= 0xbc);

    /// <summary>True when the cursor is in a right-adjust field the operator has begun keying.</summary>
    private static bool InActiveRightAdjust(Screen screen)
    {
        var field = screen.FieldAt(screen.Cursor);
        if (field is null) return false;
        var run = RunOf(screen, field);
        if (run.First.Start != screen.ActiveField) return false;
        return run.Format.Adjust is "right-zero" or "right-blank";
    }

    private static void AidKey(Screen screen, int aid, KeyResult output)
    {
        if (ChecksFields(aid))
        {
            // AID keys don't work in an active right-adjust field (page 16-5): Field Exit first.
            // ACS posts "Enter key not allowed in field" (0020) here.
            if (InActiveRightAdjust(screen))
            {
                OperatorErrorPosted(screen, OperatorError.EnterNotAllowed, output);
                return;
            }
            if (UnfinishedMandatoryFill(screen, screen.FieldAt(screen.Cursor)))
            {
                OperatorErrorPosted(screen, OperatorError.MandatoryFill, output);
                return;
            }
            if (screen.Modified)
            {
                var unentered = screen.Fields.Find(f =>
                    f.IsEntry
                    && (f.Ffw & FieldFormat.FfwBypass) == 0
                    && (f.Ffw & FieldFormat.FfwModified) == 0
                    && FieldFormat.Decode(f.Ffw).MandatoryEnter);
                if (unentered is not null)
                {
                    screen.Cursor = unentered.Start;
                    OperatorErrorPosted(screen, OperatorError.MandatoryEnter, output);
                    return;
                }
            }
        }
        screen.KeyboardLocked = true;
        screen.InsertMode = false;
        screen.FieldExitPending = false;
        screen.ActiveField = null;
        output.Changed = true;
        // With no READ pending the AID waits for one (page 16-5).
        if (screen.PendingRead is null) screen.HeldAid = aid;
        else output.Actions.Add(new KeyAction.Aid(aid));
    }
}
