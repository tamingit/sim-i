// The enhanced 5250 user interface (IBM 5494 Functions Reference SC30-3533-04, pages 15-24
// to 15-95): windows, selection fields and scroll bar fields, presented as a 5494 presents
// them on a display with no GUI-like characters, no mnemonic underscores and no pointer
// device. Everything is drawn into the regeneration buffer with characters and attribute
// bytes, where the host expects it, so READ SCREEN, saved screens and the cursor address
// sent inbound match the host's layout. Snapshots also list the windows, so a renderer
// can show them as windows.
//
// The QUERY reply declares these only when the connection asks for them
// (ConnectionConfig.Enhanced); the engine processes them whenever they arrive.

namespace SimI.Tests.Client;

/// <summary>A window CREATE WINDOW drew. Its border is in the buffer; this keeps where it is.</summary>
public sealed class WindowEntry
{
    /// <summary>Buffer index of the upper-left border attribute: the display address when it was created.</summary>
    public required int Address { get; init; }

    /// <summary>Rows inside the window.</summary>
    public required int Depth { get; init; }

    /// <summary>Columns inside the window.</summary>
    public required int Width { get; init; }

    public bool RestrictCursor { get; init; }
    public bool PullDown { get; init; }
    public string? Title { get; init; }

    /// <summary>The structured field after its class and type, kept so a saved screen can rebuild it.</summary>
    public byte[] Definition { get; init; } = [];
}

/// <summary>A window as a renderer sees it: the cells of its border, from border character to border character.</summary>
/// <param name="Row">The top border row, 1-based.</param>
/// <param name="Column">The left border character's column, 1-based.</param>
/// <param name="Rows">From the top border row to the bottom one.</param>
/// <param name="Columns">From the left border character to the right one.</param>
public sealed record SnapshotWindow(int Row, int Column, int Rows, int Columns, string? Title);

/// <summary>One choice of a selection field, and where it is drawn.</summary>
public sealed class Choice
{
    public const int Available = 0;
    public const int Selected = 1;
    public const int Unavailable = 2;

    public int State { get; set; }

    /// <summary>A menu bar choice that starts a new row.</summary>
    public bool NewRow { get; init; }

    /// <summary>The offset of the mnemonic in the choice text, if any.</summary>
    public int? Mnemonic { get; init; }

    /// <summary>The AID an auto-enter selection of this choice sends instead of Enter.</summary>
    public int? Aid { get; init; }

    /// <summary>The single- or double-digit number of a numeric selection field.</summary>
    public byte[]? Numeric { get; init; }

    /// <summary>The cursor skips this choice.</summary>
    public bool NoCursor { get; init; }

    /// <summary>Cursor Up, Down, Left or Right on this choice asks the host to scroll (cursor-sensitive scrolling).</summary>
    public bool RollDownOnUp { get; init; }

    public bool RollUpOnDown { get; init; }
    public bool RollLeftOnLeft { get; init; }
    public bool RollRightOnRight { get; init; }
    public bool NoPushButton { get; init; }
    public byte[] Text { get; init; } = [];

    /// <summary>An empty choice: a gap the cursor can't land on.</summary>
    public bool Empty => Text.Length == 0;

    public bool AcceptsCursor => !Empty && !NoCursor && Lead >= 0;

    /// <summary>Buffer index of the leading choice text attribute; -1 when it isn't drawn.</summary>
    public int Lead { get; set; } = -1;

    /// <summary>Cells of choice text after the leading attribute.</summary>
    public int Width { get; set; }

    /// <summary>Cells before the leading attribute: the indicator and its attribute.</summary>
    public int Prefix { get; set; }

    /// <summary>The selection cursor's position on this choice: the first cell of its text.</summary>
    public int CursorIndex => Lead + 1;
}

/// <summary>A selection field from DEFINE SELECTION FIELD, as a non-GUI display presents it.</summary>
public sealed class SelectionField
{
    // Types of selection field (major structure byte 8).
    public const int MenuBar = 0x01;
    public const int PushButtons = 0x41;
    public const int PushButtonsInPullDown = 0x51;

    // Indicators for a non-GUI display (byte 11, bits 0-3).
    public const int IndicatorLeft = 0x0;
    public const int PushButtonIndicator = 0x3;
    public const int PushButtonOverlap = 0x5;
    public const int NumericField = 0x8;
    public const int NoIndicators = 0xf;

    // Selection techniques (byte 11, bits 5-7).
    public const int SingleDigit = 0x4;
    public const int DoubleDigit = 0x5;

    /// <summary>Buffer index of the upper-left choice's leading attribute: the display address at definition.</summary>
    public required int Address { get; init; }

    /// <summary>The structured field after its class and type, kept so a saved screen can rebuild it.</summary>
    public required byte[] Definition { get; init; }

    public int Flag1 { get; init; }
    public int Flag2 { get; init; }
    public int Flag3 { get; init; }
    public int Type { get; init; }
    public int Indicators { get; init; }
    public int Technique { get; init; }
    public int TextSize { get; init; }
    public int Rows { get; init; }
    public int Columns { get; init; }
    public int Padding { get; init; }
    public byte NumericSeparator { get; init; } = 0x4b;
    public byte CountryCharacter { get; init; }
    public bool ScrollBar { get; init; }
    public long TotalRows { get; init; }
    public long SliderPosition { get; init; }

    /// <summary>The choice presentation display attributes, by the manual's byte number (0 for the default).</summary>
    public byte[] Presentation { get; init; } = new byte[20];

    public byte EmptyIndicator { get; init; }
    public byte SelectedIndicator { get; init; }

    /// <summary>The scroll bar indicators minor structure, by byte number (0 for the default).</summary>
    public byte[] ScrollIndicators { get; init; } = new byte[12];

    /// <summary>The menu bar separator minor structure, if any.</summary>
    public byte[]? Separator { get; init; }

    public List<Choice> Choices { get; init; } = [];

    /// <summary>The leading attribute of each column of choices, for a field of several rows.</summary>
    public int[] ColumnLeads { get; set; } = [];

    /// <summary>A numeric field's indicator was cleared by deselecting: it shows nothing until the cursor moves.</summary>
    public bool NumericCleared { get; set; }

    /// <summary>The first digit typed into a double-digit field, waiting for the second.</summary>
    public byte? PendingDigit { get; set; }

    /// <summary>The choice the selection cursor was on when last drawn, or -1.</summary>
    public int DrawnCursor { get; set; } = -2;

    /// <summary>Choices or their states changed since the field was last drawn.</summary>
    public bool Dirty { get; set; } = true;

    public bool Multiple => (Type & 0x0f) == 0x02;
    public bool Numeric => Indicators == NumericField;
    public bool IsMenuBar => Type == MenuBar;
    public bool IsPushButtons => Type is PushButtons or PushButtonsInPullDown;

    /// <summary>A menu bar or a field of one row: choices follow each other unpadded.</summary>
    public bool SingleRow => IsMenuBar || Rows <= 1;

    /// <summary>Choice positions a multiple choice field returns a byte for.</summary>
    public int Slots => Math.Max(1, IsMenuBar ? Columns : Rows * Columns);

    public int AutoEnter => (Flag1 >> 2) & 0x03;
    public bool AutoSelect => (Flag1 & 0x02) != 0 || Technique is SingleDigit or DoubleDigit;
    public bool AdvanceByChoice => (Flag2 & 0x08) != 0;
    public bool KeepCursorInside => (Flag2 & 0x04) != 0;
    public bool ClearOnUnlock => (Flag3 & 0x80) != 0;
}

/// <summary>A scroll bar field from DEFINE SCROLL BAR FIELD: characters only, 4 bytes of inbound data.</summary>
public sealed class ScrollBarField
{
    public required int Address { get; init; }
    public required byte[] Definition { get; init; }
    public bool Horizontal { get; init; }
    public long Total { get; init; }
    public long Position { get; init; }

    /// <summary>Rows of a vertical scroll bar, or columns of a horizontal one (its attributes included).</summary>
    public int Size { get; init; }

    public byte[] Indicators { get; init; } = new byte[12];
}

public static class Enhanced
{
    private const byte Class5250 = 0xd9;
    private const byte Normal = 0x20;
    private const byte Blank = 0x40;

    public static class Type
    {
        public const int DefineSelectionField = 0x50;
        public const int CreateWindow = 0x51;
        public const int UnrestrictedCursor = 0x52;
        public const int DefineScrollBar = 0x53;
        public const int WriteData = 0x54;
        public const int MouseButtons = 0x55;
        public const int RemoveSelectionField = 0x58;
        public const int RemoveWindow = 0x59;
        public const int RemoveScrollBar = 0x5b;
        public const int RemoveAll = 0x5f;
        public const int GridLines = 0x60;
        public const int ClearGridLines = 0x61;
    }

    /// <summary>The 5494 holds 128 windows on a screen (negative response 1005 013E).</summary>
    public const int WindowLimit = 128;

    private static string Hex(int b) => $"0x{b:x2}";

    /// <summary>
    /// One WRITE TO DISPLAY STRUCTURED FIELD order's structured field: length, class, type,
    /// then its data. One the engine doesn't handle is skipped, with an event that says so.
    /// </summary>
    internal static void Apply(Screen screen, byte[] field, ApplyResult result)
    {
        if (field.Length < 4)
        {
            throw new StreamError(NegativeResponse.StructuredFieldNotValid, $"structured field of {field.Length} bytes");
        }
        int cls = field[2], type = field[3];
        var data = field[4..];
        if (cls != Class5250)
        {
            result.Events.Add(new ScreenEvent.Unsupported($"WDSF structured field {Hex(cls)} {Hex(type)}"));
            return;
        }
        switch (type)
        {
            case Type.CreateWindow:
                CreateWindow(screen, data);
                break;
            case Type.UnrestrictedCursor:
                screen.RestrictedWindow = null;
                break;
            case Type.RemoveWindow:
                RemoveWindow(screen, data);
                break;
            case Type.RemoveAll:
                // Windows go; on a non-GUI display selection fields and scroll bars are only
                // characters, which the host follows with CLEAR FORMAT TABLE or SOH.
                screen.Windows.Clear();
                screen.RestrictedWindow = null;
                break;
            case Type.RemoveSelectionField:
            case Type.RemoveScrollBar:
                // A non-GUI display has no construct to remove: the 5494 ignores these.
                break;
            case Type.DefineSelectionField:
                DefineSelectionField(screen, data, result);
                break;
            case Type.DefineScrollBar:
                DefineScrollBar(screen, data);
                break;
            case Type.WriteData:
                WriteData(screen, data);
                break;
            case Type.MouseButtons:
                // Only for a display with a pointer device, which the QUERY reply doesn't declare.
                result.Ignored.Add("Skipped PROGRAMMABLE MOUSE BUTTONS: no pointer device is declared");
                break;
            default:
                result.Events.Add(new ScreenEvent.Unsupported($"WDSF structured field {Hex(cls)} {Hex(type)}"));
                break;
        }
    }

    // ---- Windows (15-34 to 15-43) ----

    private static void CreateWindow(Screen screen, byte[] data)
    {
        var window = ParseWindow(screen.Address, data);
        if (screen.Windows.Count >= WindowLimit
            && !screen.Windows.Any(w => w.Address == window.Address && w.Depth == window.Depth && w.Width == window.Width))
        {
            throw new StreamError(NegativeResponse.WindowLimit, $"more than {WindowLimit} windows");
        }
        DrawWindow(screen, window, data);
        // A window of the same place and size replaces the one before it.
        screen.Windows.RemoveAll(w => w.Address == window.Address && w.Depth == window.Depth && w.Width == window.Width);
        screen.Windows.Add(window);
        // Another CREATE WINDOW lifts an earlier restriction (15-36).
        screen.RestrictedWindow = window.RestrictCursor ? window : null;
    }

    /// <summary>Reads CREATE WINDOW's data without drawing it: a saved screen already holds the border.</summary>
    internal static WindowEntry ParseWindow(int address, byte[] data)
    {
        if (data.Length < 5)
        {
            throw new StreamError(NegativeResponse.StructuredFieldNotValid, $"CREATE WINDOW of {data.Length + 4} bytes");
        }
        if (address < 0) throw new StreamError(NegativeResponse.AddressNotValid, "CREATE WINDOW at row 1, column 0");
        int flags = data[0], depth = data[3], width = data[4];
        if (depth < 1 || width < 1)
        {
            throw new StreamError(NegativeResponse.StructuredFieldNotValid, $"window of {depth} rows and {width} columns");
        }
        string? title = null;
        foreach (var (type, minor) in Minors(data, 5))
        {
            // The title, not a footer: flag bit 2 off.
            if (type == 0x10 && minor.Length >= 6 && (minor[2] & 0x20) == 0)
            {
                title ??= Ebcdic.Decode(minor.AsSpan(6)).Trim();
            }
        }
        return new WindowEntry
        {
            Address = address,
            Depth = depth,
            Width = width,
            RestrictCursor = (flags & 0x80) != 0,
            PullDown = (flags & 0x40) != 0,
            Title = string.IsNullOrEmpty(title) ? null : title,
            Definition = data,
        };
    }

    /// <summary>
    /// Draws a window as the 5494 does on a display without GUI-like characters (15-39 to
    /// 15-41): on each row the border attribute, a border character and a normal attribute
    /// on the left, the cleared inside, then the border attribute, a border character and the
    /// attribute that was in effect there before on the right.
    /// </summary>
    private static void DrawWindow(Screen screen, WindowEntry window, byte[] data)
    {
        var columns = screen.Columns;
        var top = window.Address / columns;
        var left = window.Address % columns;
        int depth = window.Depth, width = window.Width;
        var before = Display.AttributesInEffect(screen.Buffer);
        var attribute = (byte)0x3a; // blue, on a colour display
        // Upper left, top, upper right, left, right, lower left, bottom, lower right.
        var chars = Ebcdic.Encode("...:::.:");
        var minors = Minors(data, 5).ToList();
        if (minors.FirstOrDefault() is { Type: 0x01, Data: var border })
        {
            if (border.Length > 4 && Display.IsAttribute(border[4])) attribute = border[4];
            for (var i = 0; i < 8 && 5 + i < border.Length; i++)
            {
                if (border[5 + i] != 0) chars[i] = border[5 + i];
            }
        }
        void Put(int row, int column, byte b)
        {
            if (row >= 0 && row < screen.Rows && column >= 0 && column < columns) screen.Buffer[row * columns + column] = b;
        }
        byte Underneath(int row, int column) =>
            row < screen.Rows && column < columns ? before[row * columns + column] : Normal;

        var right = left + width + 3; // the right border attribute
        var bottom = top + depth + 1;
        for (var row = top; row <= bottom; row++)
        {
            var trailing = Underneath(row, right + 2);
            if (row == top && window.PullDown)
            {
                // A pull-down's top row is its menu bar's separator: only its corners are written.
                Put(row, left + 1, chars[3]);
                Put(row, right + 1, chars[4]);
                continue;
            }
            Put(row, left, attribute);
            if (row == top || row == bottom)
            {
                var (corner, edge, corner2) = row == top ? (chars[0], chars[1], chars[2]) : (chars[5], chars[6], chars[7]);
                Put(row, left + 1, corner);
                for (var column = left + 2; column <= right; column++) Put(row, column, edge);
                Put(row, right + 1, corner2);
            }
            else
            {
                Put(row, left + 1, chars[3]);
                Put(row, left + 2, Normal);
                for (var column = left + 3; column < right; column++) Put(row, column, 0x00);
                Put(row, right, attribute);
                Put(row, right + 1, chars[4]);
            }
            Put(row, right + 2, trailing);
        }
        foreach (var (type, minor) in minors)
        {
            if (type != 0x10 || minor.Length < 6) continue;
            var footer = (minor[2] & 0x20) != 0;
            if (window.PullDown && !footer) continue; // a pull-down has no title
            var row = footer ? bottom : top;
            var colour = minor[4];
            var text = minor.AsSpan(6).ToArray();
            var withAttributes = Display.IsAttribute(colour);
            // Between the corners: the inside, the inner attribute columns and nothing more.
            var room = width + 2;
            var textRoom = room - (withAttributes ? 2 : 0);
            if (text.Length > textRoom) text = text[..Math.Max(0, textRoom)];
            var length = text.Length + (withAttributes ? 2 : 0);
            var start = ((minor[2] >> 6) & 0x03) switch
            {
                1 => left + 2 + room - length, // right justified
                2 => left + 2, // left justified
                _ => left + 2 + (room - length) / 2, // centred
            };
            var column = start;
            if (withAttributes) Put(row, column++, colour);
            foreach (var b in text) Put(row, column++, b);
            if (withAttributes) Put(row, column, attribute);
        }
    }

    private static void RemoveWindow(Screen screen, byte[] data)
    {
        var pullDown = data.Length > 0 && (data[0] & 0x40) != 0;
        var index = screen.Windows.FindLastIndex(w => w.Address == screen.Address && w.PullDown == pullDown);
        if (index < 0) return; // no match: the 5494 does nothing
        var window = screen.Windows[index];
        screen.Windows.RemoveAt(index);
        // The screen isn't cleared: the host restores what was under the window.
        if (screen.RestrictedWindow == window) screen.RestrictedWindow = null;
    }

    /// <summary>The window's border cells for a snapshot, clipped to the screen.</summary>
    internal static SnapshotWindow Describe(Screen screen, WindowEntry window)
    {
        var columns = screen.Columns;
        var top = window.Address / columns;
        var column = window.Address % columns + 1; // the left border character, 0-based
        var rows = Math.Min(window.Depth + 2, screen.Rows - top);
        var width = Math.Min(window.Width + 4, columns - column);
        return new SnapshotWindow(top + 1, column + 1, Math.Max(1, rows), Math.Max(1, width), window.Title);
    }

    /// <summary>The inside of a window, as buffer rows and columns (0-based, inclusive).</summary>
    internal static (int Top, int Left, int Bottom, int Right) Inside(Screen screen, WindowEntry window)
    {
        var top = window.Address / screen.Columns + 1;
        var left = window.Address % screen.Columns + 3;
        return (top, left, Math.Min(screen.Rows - 1, top + window.Depth - 1), Math.Min(screen.Columns - 1, left + window.Width - 1));
    }

    // ---- Selection fields (15-44 to 15-87) ----

    private static void DefineSelectionField(Screen screen, byte[] data, ApplyResult result)
    {
        var field = ParseSelectionField(screen.Address, data);
        if (field is null)
        {
            // Defined for a display with a mouse only: another definition follows for this one.
            result.Ignored.Add("Skipped a selection field meant for a display with a mouse");
            return;
        }
        Layout(screen.Columns, field);
        // As with an SF order: insert mode off, keyboard locked, any waiting AID cleared (15-67).
        screen.InsertMode = false;
        screen.KeyboardLocked = true;
        screen.HeldAid = null;
        screen.ActiveField = null;
        screen.FieldExitPending = false;
        var start = field.Address + 1;
        var existing = screen.Fields.Find(f => f.Start == start && f.Selection is not null);
        if (existing is not null)
        {
            // Redefinition: the old choices are erased, then the new ones drawn.
            Erase(screen, existing.Selection!);
            existing.Selection = field;
            existing.Ffw = SelectionFfw(field);
        }
        else
        {
            screen.InsertField(new FieldEntry
            {
                Start = start,
                Length = 0,
                Ffw = SelectionFfw(field),
                Attribute = Normal,
                Selection = field,
            });
        }
        // A single choice field may have only one default selection; keep the last.
        if (!field.Multiple)
        {
            var selected = field.Choices.FindAll(c => c.State == Choice.Selected);
            foreach (var c in selected.SkipLast(1)) c.State = Choice.Available;
        }
        Draw(screen, field);
    }

    private static int SelectionFfw(SelectionField field) => 0x4000 | ((field.Flag1 & 0x01) != 0 ? FieldFormat.FfwModified : 0);

    /// <summary>Reads DEFINE SELECTION FIELD's data, or returns null when it is meant for a display with a mouse.</summary>
    internal static SelectionField? ParseSelectionField(int address, byte[] data)
    {
        if (data.Length < 16)
        {
            throw new StreamError(NegativeResponse.StructuredFieldNotValid, $"DEFINE SELECTION FIELD of {data.Length + 4} bytes");
        }
        if (address < 0) throw new StreamError(NegativeResponse.AddressNotValid, "selection field at row 1, column 0");
        int flag1 = data[0], flag2 = data[1];
        if (((flag1 >> 6) & 0x03) == 0x02) return null;
        // Byte 11: this display has no GUI-like characters and can't underscore a mnemonic.
        var nws = data[6];
        var indicators = nws >> 4;
        var technique = nws & 0x07;
        // The two settings depend on each other; a 5494 refuses a mismatch, the engine makes them agree.
        if (technique is SelectionField.SingleDigit or SelectionField.DoubleDigit) indicators = SelectionField.NumericField;
        else if (indicators == SelectionField.NumericField) technique = SelectionField.SingleDigit;
        var scrollBar = (flag2 & 0x80) != 0;
        var offset = 16;
        long total = 0, slider = 0;
        if (scrollBar && data.Length >= 24)
        {
            total = ReadInt(data, 16);
            slider = ReadInt(data, 20);
            offset = 24;
        }
        var minors = Minors(data, offset).ToList();
        // Minor structures are aimed at kinds of display: this one is a display that can't
        // underscore (flag bit 2). Should the host send none for it, the nearest kind is used.
        var audience = new[] { 0x20, 0x40, 0x80 }.FirstOrDefault(bit => minors.Any(m => m.Type == 0x10 && m.Data.Length > 4 && (m.Data[4] & bit) != 0));
        var presentation = new byte[20];
        byte empty = 0, selected = 0;
        var scroll = new byte[12];
        byte[]? separator = null;
        var choices = new List<Choice>();
        foreach (var (type, minor) in minors)
        {
            switch (type)
            {
                case 0x01 when minor.Length > 2 && ((minor[2] & 0x20) != 0 || (minor[2] & audience) != 0):
                    for (var i = 3; i < minor.Length && i < 19; i++) presentation[i + 1] = minor[i];
                    break;
                case 0x02:
                    if (minor.Length > 3) empty = minor[3];
                    if (minor.Length > 4) selected = minor[4];
                    break;
                case 0x03:
                    for (var i = 3; i < minor.Length && i < 11; i++) scroll[i + 1] = minor[i];
                    break;
                case 0x09:
                    separator = minor;
                    break;
                case 0x10 when minor.Length >= 5 && (minor[4] & audience) != 0:
                    choices.Add(ParseChoice(minor));
                    break;
            }
        }
        var field = new SelectionField
        {
            Address = address,
            Definition = data,
            Flag1 = flag1,
            Flag2 = flag2,
            Flag3 = data[2],
            Type = data[3],
            Indicators = indicators,
            Technique = technique,
            TextSize = Math.Max(1, (int)data[9]),
            Rows = Math.Max(1, (int)data[10]),
            Columns = Math.Max(1, (int)data[11]),
            Padding = data[12],
            NumericSeparator = data[13] != 0 ? data[13] : (byte)0x4b,
            CountryCharacter = data[14],
            ScrollBar = scrollBar,
            TotalRows = total,
            SliderPosition = slider,
            Presentation = presentation,
            EmptyIndicator = empty,
            SelectedIndicator = selected,
            ScrollIndicators = scroll,
            Separator = separator,
            Choices = choices,
        };
        if (choices.Count > field.Slots && !field.SingleRow) choices.RemoveRange(field.Slots, choices.Count - field.Slots);
        return field;
    }

    private static Choice ParseChoice(byte[] minor)
    {
        int flag1 = minor[2], flag2 = minor[3];
        var at = 5;
        int? mnemonic = null, aid = null;
        byte[]? numeric = null;
        if ((flag1 & 0x08) != 0 && at < minor.Length) mnemonic = minor[at++];
        if ((flag1 & 0x04) != 0 && at < minor.Length) aid = minor[at++];
        var digits = flag1 & 0x03;
        if (digits is 1 or 2 && at + digits <= minor.Length)
        {
            numeric = minor[at..(at + digits)];
            at += digits;
        }
        var state = (flag1 >> 6) & 0x03;
        return new Choice
        {
            State = state is Choice.Selected or Choice.Unavailable ? state : Choice.Available,
            NewRow = (flag1 & 0x20) != 0,
            Mnemonic = mnemonic,
            Aid = aid,
            Numeric = numeric,
            NoCursor = (flag2 & 0x80) != 0,
            RollDownOnUp = (flag2 & 0x40) != 0,
            RollUpOnDown = (flag2 & 0x20) != 0,
            RollLeftOnLeft = (flag2 & 0x10) != 0,
            RollRightOnRight = (flag2 & 0x08) != 0,
            NoPushButton = (flag2 & 0x04) != 0,
            Text = minor[Math.Min(at, minor.Length)..],
        };
    }

    /// <summary>Where each choice goes (15-56, 15-68 to 15-80).</summary>
    internal static void Layout(int columns, SelectionField field)
    {
        var overlap = field.Indicators == SelectionField.PushButtonOverlap ? 1 : 0;
        if (field.SingleRow)
        {
            var lead = field.Address;
            var row = 0;
            var first = true;
            foreach (var choice in field.Choices)
            {
                if (choice.NewRow && !first)
                {
                    row++;
                    lead = field.Address + row * columns;
                }
                var text = Rendered(field, choice, padded: false);
                if (choice.Empty && !field.IsMenuBar)
                {
                    // A single row field ignores empty choices.
                    choice.Lead = -1;
                    continue;
                }
                choice.Prefix = Prefix(field, 0);
                choice.Lead = lead;
                choice.Width = text.Length;
                lead += 1 + choice.Width + 1 - overlap + field.Padding + Prefix(field, 1);
                first = false;
            }
            field.ColumnLeads = [field.Address];
            return;
        }
        var leads = new int[field.Columns];
        leads[0] = field.Address;
        for (var k = 1; k < field.Columns; k++)
        {
            leads[k] = leads[k - 1] + 1 + field.TextSize + 1 - overlap + field.Padding + Prefix(field, k);
        }
        field.ColumnLeads = leads;
        for (var i = 0; i < field.Choices.Count; i++)
        {
            var choice = field.Choices[i];
            var row = i / field.Columns;
            var column = i % field.Columns;
            choice.Lead = row < field.Rows ? leads[column] + row * columns : -1;
            choice.Width = field.TextSize;
            choice.Prefix = Prefix(field, column);
        }
    }

    /// <summary>Cells to the left of a choice's leading attribute, in column `column` of choices.</summary>
    private static int Prefix(SelectionField field, int column) => field.Indicators switch
    {
        SelectionField.IndicatorLeft when !field.IsMenuBar && !field.IsPushButtons => 2,
        SelectionField.NumericField => field.Technique == SelectionField.DoubleDigit && column == 0 ? 3 : 2,
        _ => 0,
    };

    /// <summary>A choice's text as drawn: numbers or push button characters added, cut to the text size.</summary>
    internal static byte[] Rendered(SelectionField field, Choice choice, bool padded)
    {
        if (choice.Empty) return padded ? new byte[field.TextSize] : [];
        var text = new List<byte>();
        if (field.Numeric)
        {
            var digits = field.Technique == SelectionField.DoubleDigit ? 2 : 1;
            text.AddRange(NumberOf(field, choice, digits));
            text.Add(field.NumericSeparator);
            if ((field.Flag2 & 0x40) != 0) text.Add(Blank);
        }
        var push = field.IsPushButtons && field.Indicators is SelectionField.PushButtonIndicator or SelectionField.PushButtonOverlap;
        if (push) text.Add(choice.NoPushButton ? Blank : field.EmptyIndicator != 0 ? field.EmptyIndicator : (byte)0x4c);
        text.AddRange(choice.Text);
        if (push) text.Add(choice.NoPushButton ? Blank : field.SelectedIndicator != 0 ? field.SelectedIndicator : (byte)0x6e);
        if (text.Count > field.TextSize) text.RemoveRange(field.TextSize, text.Count - field.TextSize);
        while (padded && text.Count < field.TextSize) text.Add(Blank);
        return text.ToArray();
    }

    /// <summary>A choice's number in a numeric field: as the host gave it, else its place in the list.</summary>
    internal static byte[] NumberOf(SelectionField field, Choice choice, int digits)
    {
        if (choice.Numeric is { } numeric && numeric.Length == digits) return numeric;
        var n = (field.Choices.IndexOf(choice) + 1) % (digits == 2 ? 100 : 10);
        return Ebcdic.Encode(n.ToString(System.Globalization.CultureInfo.InvariantCulture).PadLeft(digits, ' '));
    }

    /// <summary>Blanks the cells a selection field covers, before a redefinition draws it again.</summary>
    private static void Erase(Screen screen, SelectionField field)
    {
        foreach (var choice in field.Choices.Where(c => c.Lead >= 0))
        {
            for (var cell = choice.Lead - choice.Prefix; cell <= choice.Lead + choice.Width + 1; cell++) PutIndex(screen, choice.Lead, cell, 0x00);
        }
    }

    /// <summary>Writes a cell on the same row as `anchor`, or nowhere if it would leave that row.</summary>
    private static void PutIndex(Screen screen, int anchor, int index, byte b)
    {
        if (anchor < 0 || index < 0 || index >= screen.Size || index / screen.Columns != anchor / screen.Columns) return;
        screen.Buffer[index] = b;
    }

    /// <summary>The choice the cursor is on, if it is on one of this field's choices.</summary>
    internal static int ChoiceAt(Screen screen, SelectionField field, int index)
    {
        for (var i = 0; i < field.Choices.Count; i++)
        {
            var choice = field.Choices[i];
            if (!choice.AcceptsCursor) continue;
            var row = choice.Lead / screen.Columns;
            if (index / screen.Columns != row) continue;
            if (index >= choice.Lead - choice.Prefix && index <= choice.Lead + choice.Width) return i;
        }
        return -1;
    }

    /// <summary>
    /// Draws a selection field (15-79 to 15-83): indicators, the leading choice text
    /// attribute (the selection cursor's attribute on the choice under it), the text, the
    /// ending attribute, a scroll bar and a menu bar separator.
    /// </summary>
    internal static void Draw(Screen screen, SelectionField field)
    {
        var cursor = ChoiceAt(screen, field, screen.Cursor);
        var indicators = field.Indicators == SelectionField.IndicatorLeft && !field.IsMenuBar && !field.IsPushButtons;
        byte Pick(int number, byte fallback) => Display.IsAttribute(field.Presentation[number]) ? field.Presentation[number] : fallback;
        for (var i = 0; i < field.Choices.Count; i++)
        {
            var choice = field.Choices[i];
            if (choice.Lead < 0) continue;
            var lead = choice.Lead;
            if (choice.Empty)
            {
                for (var cell = lead - choice.Prefix; cell <= lead + choice.Width + 1; cell++) PutIndex(screen, lead, cell, 0x00);
                if (choice.Prefix > 0) PutIndex(screen, lead, lead - choice.Prefix, Normal);
                PutIndex(screen, lead, lead, Normal);
                PutIndex(screen, lead, lead + choice.Width + 1, Normal);
                continue;
            }
            var unavailable = choice.State == Choice.Unavailable;
            var selected = choice.State == Choice.Selected;
            var marked = indicators || field.Numeric;
            if (indicators)
            {
                var attribute = unavailable
                    ? Pick(19, Normal)
                    : Pick(17, field.Multiple ? (byte)0x24 : Normal);
                var mark = selected
                    ? (field.SelectedIndicator != 0 ? field.SelectedIndicator : (byte)0x61)
                    : field.EmptyIndicator != 0 ? field.EmptyIndicator : field.Multiple ? Blank : (byte)0x4b;
                PutIndex(screen, lead, lead - 2, attribute);
                PutIndex(screen, lead, lead - 1, mark);
            }
            else if (field.Numeric)
            {
                PutIndex(screen, lead, lead - choice.Prefix, i == 0 ? Pick(17, 0x24) : Normal);
                var shown = i == 0 ? NumericIndicator(screen, field, cursor) : Enumerable.Repeat(Blank, choice.Prefix - 1).ToArray();
                for (var k = 0; k < choice.Prefix - 1; k++) PutIndex(screen, lead, lead - choice.Prefix + 1 + k, k < shown.Length ? shown[k] : Blank);
            }
            byte leading = i == cursor
                ? unavailable ? Pick(9, 0x3b) : selected ? Pick(7, marked ? (byte)0x21 : (byte)0x23) : Pick(5, 0x21)
                : unavailable ? Pick(15, 0x3a) : selected ? Pick(13, marked ? Normal : (byte)0x22) : Pick(11, Normal);
            PutIndex(screen, lead, lead, leading);
            var text = Rendered(field, choice, padded: !field.SingleRow);
            for (var k = 0; k < choice.Width; k++) PutIndex(screen, lead, lead + 1 + k, k < text.Length ? text[k] : Blank);
            if (!screen.IsRightBorderAttribute(lead + 1 + choice.Width)) PutIndex(screen, lead, lead + 1 + choice.Width, Normal);
        }
        if (field.ScrollBar && !field.SingleRow) DrawSelectionScrollBar(screen, field);
        if (field.Separator is { } separator) DrawSeparator(screen, field, separator);
        field.DrawnCursor = cursor;
        field.Dirty = false;
    }

    /// <summary>What a numeric field's indicator shows (15-73).</summary>
    private static byte[] NumericIndicator(Screen screen, SelectionField field, int cursor)
    {
        var digits = field.Technique == SelectionField.DoubleDigit ? 2 : 1;
        var blank = Enumerable.Repeat(Blank, digits).ToArray();
        if (cursor >= 0)
        {
            if (field.NumericCleared) return blank;
            if (field.PendingDigit is byte pending) return digits == 2 ? [pending, Blank] : [pending];
            return NumberOf(field, field.Choices[cursor], digits);
        }
        var chosen = field.Choices.Find(c => c.State == Choice.Selected);
        return chosen is null ? blank : NumberOf(field, chosen, digits);
    }

    private static void DrawSelectionScrollBar(Screen screen, SelectionField field)
    {
        var e = field.ColumnLeads[^1] + 1 + field.TextSize;
        var s = field.ScrollIndicators;
        byte Attr(int number, byte fallback) => Display.IsAttribute(s[number]) ? s[number] : fallback;
        byte Char(int number, string fallback) => s[number] != 0 ? s[number] : Ebcdic.Encode(fallback)[0];
        var shaft = ScrollShaft(field.Rows, field.TotalRows, field.SliderPosition, out var arrows);
        for (var row = 0; row < field.Rows; row++)
        {
            var at = e + row * screen.Columns;
            var end = row == 0 && arrows ? Char(8, "^") : row == field.Rows - 1 && arrows ? Char(9, "V") : (byte)0;
            var cell = end != 0 ? end : shaft[row - (arrows ? 1 : 0)] ? Char(11, "*") : Char(10, ":");
            PutIndex(screen, at, at, end != 0 ? Attr(5, 0x23) : Attr(7, 0x23));
            PutIndex(screen, at, at + 1, cell);
            if (!screen.IsRightBorderAttribute(at + 2)) PutIndex(screen, at, at + 2, Normal);
        }
    }

    /// <summary>The cells of a scroll bar's shaft, true where the slider is. A bar of 3 or 4 has no arrows.</summary>
    private static bool[] ScrollShaft(int size, long total, long position, out bool arrows)
    {
        arrows = size >= 5;
        var length = Math.Max(1, arrows ? size - 2 : size);
        var shaft = new bool[length];
        if (total <= 0)
        {
            Array.Fill(shaft, true);
            return shaft;
        }
        var visible = Math.Min(total, Math.Max(1, size));
        var slider = (int)Math.Clamp(Math.Round((double)length * visible / total), 1, length);
        var start = (int)Math.Clamp(Math.Round((double)length * position / total), 0, length - slider);
        for (var i = start; i < start + slider; i++) shaft[i] = true;
        return shaft;
    }

    private static void DrawSeparator(Screen screen, SelectionField field, byte[] minor)
    {
        if (minor.Length < 5) return;
        var lastRow = field.Choices.Where(c => c.Lead >= 0).Select(c => c.Lead / screen.Columns).DefaultIfEmpty(field.Address / screen.Columns).Max();
        var row = lastRow + 1;
        if (row >= screen.Rows) return;
        int start = minor[3] - 1, end = minor[4] - 1;
        var suppress = (minor[2] & 0x40) != 0;
        var colour = minor.Length > 6 ? minor[6] : (byte)0;
        var character = minor.Length > 7 && minor[7] != 0 ? minor[7] : (byte)0x60;
        var anchor = row * screen.Columns;
        for (var column = start; column <= end; column++)
        {
            var b = character;
            if (!suppress && column == start) b = Display.IsAttribute(colour) ? colour : (byte)0x3a;
            else if (!suppress && column == end) b = Normal;
            PutIndex(screen, anchor, anchor + column, b);
        }
    }

    /// <summary>Redraws the selection fields whose choices or selection cursor changed.</summary>
    internal static void Refresh(Screen screen)
    {
        foreach (var entry in screen.Fields)
        {
            if (entry.Selection is not { } field) continue;
            var cursor = ChoiceAt(screen, field, screen.Cursor);
            if (cursor != field.DrawnCursor)
            {
                // Moving the selection cursor fills a numeric field's indicator again (15-73).
                if (field.DrawnCursor != -2)
                {
                    field.NumericCleared = false;
                    field.PendingDigit = null;
                }
                field.Dirty = true;
            }
            if (field.Dirty) Draw(screen, field);
        }
    }

    /// <summary>
    /// A selection field's inbound data (15-67): for a single choice field two bytes, X'1F'
    /// plus the selected choice's number (X'0000' for none); for a multiple choice field a
    /// byte per choice position, X'F1' when selected. A scroll bar adds 4 zero bytes.
    /// </summary>
    internal static byte[] InboundData(SelectionField field)
    {
        var output = new List<byte>();
        if (field.Multiple)
        {
            for (var i = 0; i < field.Slots; i++)
            {
                output.Add(i < field.Choices.Count && field.Choices[i].State == Choice.Selected ? (byte)0xf1 : (byte)0x00);
            }
        }
        else
        {
            var chosen = field.Choices.FindIndex(c => c.State == Choice.Selected);
            var number = chosen < 0 ? 0 : chosen + 0x20;
            output.Add((byte)(number >> 8));
            output.Add((byte)(number & 0xff));
        }
        if (field.ScrollBar) output.AddRange(new byte[4]);
        return output.ToArray();
    }

    // ---- Scroll bar fields (15-88 to 15-92) ----

    private static void DefineScrollBar(Screen screen, byte[] data)
    {
        var bar = ParseScrollBar(screen.Address, data);
        var existing = screen.Fields.Find(f => f.Start == bar.Address && f.ScrollBar is not null);
        if (existing is not null)
        {
            existing.ScrollBar = bar;
        }
        else
        {
            screen.InsertField(new FieldEntry
            {
                Start = bar.Address,
                Length = 0,
                Ffw = 0x6000 | ((data[0] & 0x01) != 0 ? FieldFormat.FfwModified : 0),
                Attribute = Normal,
                ScrollBar = bar,
            });
        }
        DrawScrollBar(screen, bar);
    }

    internal static ScrollBarField ParseScrollBar(int address, byte[] data)
    {
        if (data.Length < 11)
        {
            throw new StreamError(NegativeResponse.StructuredFieldNotValid, $"DEFINE SCROLL BAR FIELD of {data.Length + 4} bytes");
        }
        if (address < 0) throw new StreamError(NegativeResponse.AddressNotValid, "scroll bar at row 1, column 0");
        var indicators = new byte[12];
        foreach (var (type, minor) in Minors(data, 11))
        {
            if (type != 0x03) continue;
            for (var i = 3; i < minor.Length && i < 11; i++) indicators[i + 1] = minor[i];
        }
        return new ScrollBarField
        {
            Address = address,
            Definition = data,
            Horizontal = (data[0] & 0x80) != 0,
            Total = ReadInt(data, 2),
            Position = ReadInt(data, 6),
            Size = data[10],
            Indicators = indicators,
        };
    }

    private static void DrawScrollBar(Screen screen, ScrollBarField bar)
    {
        var s = bar.Indicators;
        byte Attr(int number) => Display.IsAttribute(s[number]) ? s[number] : (byte)0x23;
        byte Char(int number, string fallback) => s[number] != 0 ? s[number] : Ebcdic.Encode(fallback)[0];
        if (bar.Horizontal)
        {
            // Attribute, left arrow, shaft, right arrow, normal attribute.
            var length = Math.Max(0, bar.Size - 4);
            var shaft = ScrollShaft(Math.Max(1, length), bar.Total, bar.Position, out _);
            PutIndex(screen, bar.Address, bar.Address, Attr(5));
            PutIndex(screen, bar.Address, bar.Address + 1, Char(8, "<"));
            for (var i = 0; i < length; i++) PutIndex(screen, bar.Address, bar.Address + 2 + i, shaft[Math.Min(i, shaft.Length - 1)] ? Char(11, "*") : Char(10, "-"));
            PutIndex(screen, bar.Address, bar.Address + 2 + length, Char(9, ">"));
            PutIndex(screen, bar.Address, bar.Address + 3 + length, Normal);
            return;
        }
        var cells = ScrollShaft(bar.Size, bar.Total, bar.Position, out var arrows);
        for (var row = 0; row < bar.Size; row++)
        {
            var at = bar.Address + row * screen.Columns;
            if (at >= screen.Size) break;
            var end = row == 0 && arrows ? Char(8, "^") : row == bar.Size - 1 && arrows ? Char(9, "V") : (byte)0;
            PutIndex(screen, at, at, end != 0 ? Attr(5) : Attr(7));
            PutIndex(screen, at, at + 1, end != 0 ? end : cells[row - (arrows ? 1 : 0)] ? Char(11, "*") : Char(10, ":"));
            if (!screen.IsRightBorderAttribute(at + 2)) PutIndex(screen, at, at + 2, Normal);
        }
    }

    // ---- Write Data (15-93) ----

    private static void WriteData(Screen screen, byte[] data)
    {
        if (data.Length < 2 || (data[0] & 0x80) == 0)
        {
            throw new StreamError(NegativeResponse.WriteDataLength, "WRITE DATA without its write flag");
        }
        var field = screen.Fields.Find(f => f.Start == screen.Address && f.Selection is null && f.ScrollBar is null);
        if (field is null || Screen.ContinuedPart(field) > 1)
        {
            throw new StreamError(NegativeResponse.WriteDataNotEntryField, $"WRITE DATA at {screen.Describe(Math.Max(0, screen.Address))}, not the start of an entry field");
        }
        var segments = screen.Segments(field);
        var text = data[2..];
        var room = segments.Sum(s => s.Length);
        if (text.Length > room) throw new StreamError(NegativeResponse.WriteDataLength, $"WRITE DATA of {text.Length} bytes for {room} positions");
        var at = 0;
        foreach (var segment in segments)
        {
            for (var i = 0; i < segment.Length; i++) screen.Buffer[segment.Start + i] = at < text.Length ? text[at++] : (byte)0x00;
        }
    }

    // ---- Helpers ----

    /// <summary>The minor structures from `offset`: each a length byte (counting itself), a type and data.</summary>
    private static IEnumerable<(int Type, byte[] Data)> Minors(byte[] data, int offset)
    {
        while (offset + 1 < data.Length)
        {
            int length = data[offset];
            if (length < 2 || offset + length > data.Length) yield break;
            yield return (data[offset + 1], data[offset..(offset + length)]);
            offset += length;
        }
    }

    private static long ReadInt(byte[] data, int at) =>
        ((long)data[at] << 24) | ((long)data[at + 1] << 16) | ((long)data[at + 2] << 8) | data[at + 3];
}
