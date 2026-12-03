// Keys in a selection field (IBM 5494 Functions Reference SC30-3533-04, pages 15-84 to
// 15-87), as a 5494 handles them for a display without a pointer device: the selection
// cursor moves from choice to choice, and a slash, the space bar, a mnemonic or a number
// selects. A selection changes only the field's state and how it is drawn; what goes to
// the host is the field's inbound data (Reply.cs).

namespace SimI.Tests.Client;

public static partial class Keyboard
{
    /// <summary>The selection field and choice the cursor is on, if it is on one.</summary>
    private static (FieldEntry Entry, SelectionField Field, int Choice)? SelectionAtCursor(Screen screen)
    {
        foreach (var entry in screen.Fields)
        {
            if (entry.Selection is not { } field) continue;
            var choice = Enhanced.ChoiceAt(screen, field, screen.Cursor);
            if (choice >= 0) return (entry, field, choice);
        }
        return null;
    }

    /// <summary>A cursor anywhere on a choice moves to its first character, where the selection cursor sits.</summary>
    private static void SnapToChoice(Screen screen)
    {
        if (SelectionAtCursor(screen) is var (_, field, choice)) screen.Cursor = field.Choices[choice].CursorIndex;
    }

    /// <summary>Handles a key the cursor's selection field takes. Returns false to let the key do its usual job.</summary>
    private static bool SelectionKey(Screen screen, Key key, KeyResult output)
    {
        if (SelectionAtCursor(screen) is not var (entry, field, index)) return false;
        var choice = field.Choices[index];
        switch (key)
        {
            case CharacterKey character:
                SelectionCharacter(screen, entry, field, index, character.Char, output);
                return true;
            case FunctionKey { Name: var name } when AidCodes.TryGetValue(name, out var aid):
                // With auto-select, Enter selects the choice under the cursor first (15-50).
                if (aid == Aid("Enter") && field.AutoSelect && choice.State == Choice.Available)
                {
                    SetChoice(entry, field, index, select: true);
                }
                return false;
            case FunctionKey { Name: "Delete" }:
                if (choice.State == Choice.Selected)
                {
                    SetChoice(entry, field, index, select: false);
                    field.NumericCleared = field.Numeric;
                    output.Changed = true;
                    AutoEnterAfter(screen, field, choice, select: false, output);
                }
                return true;
            case FunctionKey { Name: "Up" }:
                if (choice.RollDownOnUp) AidKey(screen, Aid("RollDown"), output);
                else MoveSelection(screen, field, index, -1, 0, output);
                return true;
            case FunctionKey { Name: "Down" }:
                if (choice.RollUpOnDown) AidKey(screen, Aid("RollUp"), output);
                else MoveSelection(screen, field, index, 1, 0, output);
                return true;
            case FunctionKey { Name: "Left" or "Backspace" }:
                if (choice.RollLeftOnLeft) AidKey(screen, RollLeft, output);
                else MoveSelection(screen, field, index, 0, -1, output);
                return true;
            case FunctionKey { Name: "Right" }:
                if (choice.RollRightOnRight) AidKey(screen, RollRight, output);
                else MoveSelection(screen, field, index, 0, 1, output);
                return true;
            case FunctionKey { Name: "Tab" or "FieldExit" or "FieldPlus" or "FieldMinus" }:
                if (field.AdvanceByChoice && NextChoice(field, index, 1) is int next)
                {
                    MoveCursor(screen, field.Choices[next].CursorIndex, output);
                }
                else
                {
                    // The cursor leaves from the first choice, wherever it was in the field (15-87).
                    MoveCursor(screen, ForwardTarget(screen, entry) ?? screen.Cursor, output);
                }
                return true;
            case FunctionKey { Name: "Backtab" }:
                if (field.AdvanceByChoice && NextChoice(field, index, -1) is int previous)
                {
                    MoveCursor(screen, field.Choices[previous].CursorIndex, output);
                }
                else
                {
                    MoveCursor(screen, BackwardTarget(screen, entry, entry.Start) ?? screen.Cursor, output);
                }
                return true;
            case FunctionKey { Name: "Dup" or "EraseEof" }:
                OperatorErrorPosted(screen, OperatorError.CursorProtected, output);
                return true;
            default:
                // Insert, Home, End, New Line, Reset, Erase Input, a click: as anywhere else.
                return false;
        }
    }

    private static void SelectionCharacter(Screen screen, FieldEntry entry, SelectionField field, int index, string input, KeyResult output)
    {
        var choice = field.Choices[index];
        var b = ToEbcdic(input);
        // Slash, or the country's own selection character, selects the choice under the cursor.
        if (input == "/" || (b is byte typed && field.CountryCharacter != 0 && typed == field.CountryCharacter))
        {
            Select(screen, entry, field, index, output);
            return;
        }
        // The space bar selects, or deselects a selected choice.
        if (input == " ")
        {
            if (choice.State == Choice.Selected)
            {
                SetChoice(entry, field, index, select: false);
                field.NumericCleared = field.Numeric;
                output.Changed = true;
                AutoEnterAfter(screen, field, choice, select: false, output);
            }
            else
            {
                Select(screen, entry, field, index, output);
            }
            return;
        }
        if (field.Numeric && input.Length == 1 && char.IsAsciiDigit(input[0]))
        {
            NumericKey(screen, entry, field, Ebcdic.Encode(input)[0], output);
            return;
        }
        // A mnemonic: the choice whose mnemonic it is, whatever the case (15-84).
        if (b is byte key && field.Technique != 0x7)
        {
            var match = field.Choices.FindIndex(c =>
                c.AcceptsCursor && c.Mnemonic is int at && at < c.Text.Length && SameLetter(c.Text[at], key));
            if (match >= 0)
            {
                MoveCursor(screen, field.Choices[match].CursorIndex, output);
                field.DrawnCursor = match;
                Select(screen, entry, field, match, output);
                return;
            }
        }
        OperatorErrorPosted(screen, OperatorError.DataNotAllowed, output);
    }

    private static bool SameLetter(byte a, byte b) =>
        string.Equals(Ebcdic.Decode([a]), Ebcdic.Decode([b]), StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A digit in a numeric selection field (15-85). A single-digit field selects the choice
    /// with that number. A double-digit field takes a choice numbered " n" at once, or waits
    /// on the first choice beginning with the digit for a second one.
    /// </summary>
    private static void NumericKey(Screen screen, FieldEntry entry, SelectionField field, byte digit, KeyResult output)
    {
        var doubleDigit = field.Technique == SelectionField.DoubleDigit;
        var digits = doubleDigit ? 2 : 1;
        int Find(Func<byte[], bool> test) => field.Choices.FindIndex(c => c.AcceptsCursor && test(Enhanced.NumberOf(field, c, digits)));
        void Go(int choice, byte? pending, bool select)
        {
            MoveCursor(screen, field.Choices[choice].CursorIndex, output);
            field.DrawnCursor = choice;
            field.NumericCleared = false;
            if (select) Select(screen, entry, field, choice, output);
            field.PendingDigit = pending;
            field.Dirty = true;
        }
        if (!doubleDigit)
        {
            var match = Find(n => n[0] == digit);
            if (match < 0) OperatorErrorPosted(screen, OperatorError.DataNotAllowed, output);
            else Go(match, null, select: true);
            return;
        }
        if (field.PendingDigit is byte first)
        {
            var both = Find(n => n[0] == first && n[1] == digit);
            if (both >= 0)
            {
                Go(both, null, select: true);
                return;
            }
        }
        var single = Find(n => n[0] == Blank && n[1] == digit);
        if (single >= 0)
        {
            Go(single, digit, select: true);
            return;
        }
        var start = Find(n => n[0] == digit);
        if (start >= 0) Go(start, digit, select: false);
        else if (digit != 0xf0) OperatorErrorPosted(screen, OperatorError.DataNotAllowed, output);
    }

    /// <summary>Selects a choice, or posts an operator error for an unavailable one; then any auto-enter.</summary>
    private static void Select(Screen screen, FieldEntry entry, SelectionField field, int index, KeyResult output)
    {
        var choice = field.Choices[index];
        if (choice.State == Choice.Unavailable)
        {
            OperatorErrorPosted(screen, OperatorError.DataNotAllowed, output);
            return;
        }
        SetChoice(entry, field, index, select: true);
        output.Changed = true;
        AutoEnterAfter(screen, field, choice, select: true, output);
    }

    /// <summary>Selects or deselects; in a single choice field a selection deselects the others. Sets the field MDT.</summary>
    private static void SetChoice(FieldEntry entry, SelectionField field, int index, bool select)
    {
        if (select && !field.Multiple)
        {
            foreach (var other in field.Choices.Where(c => c.State == Choice.Selected)) other.State = Choice.Available;
        }
        var choice = field.Choices[index];
        if (choice.State != Choice.Unavailable) choice.State = select ? Choice.Selected : Choice.Available;
        entry.Ffw |= FieldFormat.FfwModified;
        field.Dirty = true;
    }

    /// <summary>
    /// Auto-enter (15-50): a selection, or with B'10' a deselection too, sends Enter, or the
    /// AID the choice names. Not in a double-digit field, nor in a single-digit one with B'11'.
    /// </summary>
    private static void AutoEnterAfter(Screen screen, SelectionField field, Choice choice, bool select, KeyResult output)
    {
        var doubleDigit = field.Technique == SelectionField.DoubleDigit;
        var singleDigit = field.Technique == SelectionField.SingleDigit;
        var enter = field.AutoEnter switch
        {
            1 => select && !doubleDigit,
            2 => !doubleDigit,
            3 => select && !doubleDigit && !singleDigit,
            _ => false,
        };
        if (!enter || screen.KeyboardState != KeyboardState.Unlocked) return;
        AidKey(screen, select && choice.Aid is int aid ? aid : Aid("Enter"), output);
    }

    /// <summary>The next or previous choice that takes the cursor, in the order the host sent them.</summary>
    private static int? NextChoice(SelectionField field, int index, int direction)
    {
        for (var i = index + direction; i >= 0 && i < field.Choices.Count; i += direction)
        {
            if (field.Choices[i].AcceptsCursor) return i;
        }
        return null;
    }

    /// <summary>
    /// A cursor key on a choice: to the nearest choice that way, or out of the field when
    /// there is none, unless the field keeps the cursor in (15-47).
    /// </summary>
    private static void MoveSelection(Screen screen, SelectionField field, int index, int rows, int columns, KeyResult output)
    {
        var from = field.Choices[index];
        var width = screen.Columns;
        int row = from.Lead / width, column = from.Lead % width;
        var best = -1;
        var bestScore = int.MaxValue;
        for (var i = 0; i < field.Choices.Count; i++)
        {
            var c = field.Choices[i];
            if (i == index || !c.AcceptsCursor) continue;
            int r = c.Lead / width, k = c.Lead % width;
            int score;
            if (rows != 0)
            {
                if (Math.Sign(r - row) != rows) continue;
                score = Math.Abs(r - row) * 1000 + Math.Abs(k - column);
            }
            else
            {
                if (r != row || Math.Sign(k - column) != columns) continue;
                score = Math.Abs(k - column);
            }
            if (score < bestScore)
            {
                best = i;
                bestScore = score;
            }
        }
        if (best >= 0)
        {
            MoveCursor(screen, field.Choices[best].CursorIndex, output);
            return;
        }
        if (field.KeepCursorInside)
        {
            output.Changed = true;
            return;
        }
        // Out of the field: the cell beyond the choice's edge that way.
        var target = columns < 0
            ? from.Lead - from.Prefix - 1
            : columns > 0
                ? from.Lead + from.Width + 2
                : screen.Cursor + rows * width;
        MoveCursor(screen, ((target % screen.Size) + screen.Size) % screen.Size, output);
    }
}
