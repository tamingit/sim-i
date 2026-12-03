// A display file open in a running program: writes its record formats as 5250 screens, reads
// what the user does back into the program's fields and indicators, and keeps its subfiles.
// Screens are drawn into a ScreenImage first, so a window can go over what's under it: the
// file's own records, or (an ASSUME file's window) what the job last showed.

using System.Globalization;
using SimI.Rpg;
using static SimI.Stream5250;

namespace SimI.Dds;

/// <summary>
/// What a screen shows, position by position: each byte (EBCDIC, or a display attribute
/// 0x20 to 0x3F) and whether anything was put there. Input fields are in it as their text.
/// </summary>
internal sealed class ScreenImage(int rows, int columns)
{
    private readonly byte[] _cells = new byte[rows * columns];
    private readonly bool[] _written = new bool[rows * columns];

    public int Rows { get; } = rows;
    public int Columns { get; } = columns;
    public bool Wide => Columns > 80;

    public ScreenImage Copy()
    {
        var copy = new ScreenImage(Rows, Columns);
        _cells.CopyTo(copy._cells, 0);
        _written.CopyTo(copy._written, 0);
        return copy;
    }

    private bool On(int row, int column) => row >= 1 && row <= Rows && column >= 1 && column <= Columns;

    public bool IsWritten(int row, int column) => On(row, column) && _written[(row - 1) * Columns + column - 1];

    public void Put(int row, int column, byte value)
    {
        if (!On(row, column)) return;
        _cells[(row - 1) * Columns + column - 1] = value;
        _written[(row - 1) * Columns + column - 1] = true;
    }

    /// <summary>Text from (row, column), up to <paramref name="last"/>. Bytes below 0x20 would be 5250 orders: they show as blanks.</summary>
    public void Put(int row, int column, byte[] text, int last)
    {
        for (var i = 0; i < text.Length && column + i <= Math.Min(last, Columns); i++) Put(row, column + i, text[i] < 0x20 ? (byte)0x40 : text[i]);
    }

    /// <summary>What's at (row, column): a byte, or 0 where nothing was put.</summary>
    public byte At(int row, int column) => IsWritten(row, column) ? _cells[(row - 1) * Columns + column - 1] : (byte)0;

    /// <summary>The image as 5250 orders: an SBA and the bytes for each run of written positions.</summary>
    public byte[] Orders() => Orders((_, _) => true);

    /// <summary>The written positions <paramref name="include"/> picks, as 5250 orders.</summary>
    public byte[] Orders(Func<int, int, bool> include)
    {
        var orders = new List<byte>();
        for (var row = 1; row <= Rows; row++)
        {
            var column = 1;
            while (column <= Columns)
            {
                if (!IsWritten(row, column) || !include(row, column))
                {
                    column++;
                    continue;
                }
                orders.AddRange(Sba(row, column));
                while (column <= Columns && IsWritten(row, column) && include(row, column)) orders.Add(_cells[(row - 1) * Columns + column++ - 1]);
            }
        }
        return [.. orders];
    }
}

internal sealed class DisplaySession(
    DisplayFile file, FileDecl declaration, Func<string, Cell?> variable, Func<FileDecl, int, Cell> indicator, string user, JobState job,
    Func<string, string?, string?>? messages = null)
{
    /// <summary>A message's text from its message file (or the default ones); its id when there's no such message.</summary>
    private string MessageText(string id, string? messageFile) => messages?.Invoke(id, messageFile) ?? id;
    private sealed class Row(Dictionary<string, object> values)
    {
        public Dictionary<string, object> Values { get; } = values;
        public bool Changed { get; set; }
    }

    private sealed class Subfile
    {
        public SortedDictionary<int, Row> Rows { get; } = [];

        /// <summary>The index, among the records in order, of the first one on the page shown.</summary>
        public int Top { get; set; }
    }

    /// <summary>
    /// An input field on the screen: where it is, its record, and the subfile record it belongs to, if any.
    /// <paramref name="Part"/> is a line of a continued field (CNTFLD) or a choice of a multiple
    /// choice field shown as separate fields, from 1; 0 when the field is one field.
    /// <paramref name="Structured"/>: sent with the enhanced interface (DEFINE SELECTION FIELD, or a continued entry field).
    /// </summary>
    private sealed record Target(int Row, int Column, DisplayField Field, string? Subfile, int Number, string Record, int Part = 0, bool Structured = false);

    /// <summary>
    /// The orders of an input field, built once the screen's fields are known: where its data
    /// starts, for numbering the fields as the display does (FLDCSRPRG names the next one by its
    /// number), and its orders given the number of the field after it (0: none).
    /// </summary>
    private sealed record InputField(int Row, int Column, string? Name, string? Next, string? Subfile, int Number, Func<int, byte[]> Orders);

    /// <summary>A named field on the screen, for RTNCSRLOC: where it is, and its record.</summary>
    private sealed record Placed(int Row, int Column, int Width, string Record, string Field);

    private readonly Dictionary<string, Subfile> _subfiles = [];
    private readonly List<string> _shown = [];

    /// <summary>Records whose input fields a later record's PROTECT protected.</summary>
    private readonly HashSet<string> _protected = [];

    /// <summary>Where windows the program or the cursor places are, as last written.</summary>
    private readonly Dictionary<string, Window> _windows = [];

    /// <summary>Subfiles shown one line a record (SFLDROP until the key is pressed), by their control record.</summary>
    private readonly HashSet<string> _truncated = [];

    /// <summary>The field in error after a check of what was typed, and its message.</summary>
    private (Target Target, string Message)? _invalid;
    private readonly List<Target> _targets = [];
    private readonly List<Placed> _placed = [];
    private byte[]? _invited;

    public DisplayFile File { get; } = file;

    /// <summary>The AID byte of the key the user last pressed, for the INFDS.</summary>
    public int LastAid { get; private set; } = DisplayFile.Enter;

    /// <summary>Where the cursor was when the user last pressed a key.</summary>
    public (int Row, int Column) LastCursor { get; private set; }

    private bool On(int number) => Values.ToBool(indicator(declaration, number).Get());

    private Subfile SubfileOf(string record) => _subfiles.TryGetValue(record, out var s) ? s : _subfiles[record] = new Subfile();

    private Cell NumberField(string record) =>
        declaration.Subfiles.TryGetValue(record, out var name) && variable(name) is { } cell
            ? cell
            : throw new RpgError(1221, $"subfile {record} needs SFILE({record}:field) on the file, and the field declared");

    private Cell Variable(DisplayField field) => variable(field.Name!) ?? throw new RpgError(100, $"{field.Name} isn't defined");

    // ---- operations ----

    /// <summary>WRITE, or EXFMT with <paramref name="read"/>: shows the record, or adds a record to a subfile.</summary>
    public void Write(string name, IWorkstation workstation, bool read = false)
    {
        var format = File.Records[name];
        if (format.Subfile)
        {
            if (read) throw new RpgError(1221, $"EXFMT is for the subfile's control record, not {name}");
            var number = (int)Values.ToDecimal(NumberField(name).Get());
            var subfile = SubfileOf(name);
            if (number < 1 || subfile.Rows.ContainsKey(number)) throw new RpgError(1021, $"subfile {name} can't take record number {number}: it's below 1 or already there");
            subfile.Rows[number] = Snapshot(format);
            subfile.Rows[number].Changed = format.NextChange?.Holds(On) == true;
            return;
        }
        if (format.Controls is { } controlled)
        {
            var subfile = SubfileOf(controlled);
            if (format.Clear?.Holds(On) == true) subfile.Rows.Clear();
            // SFLINZ: SFLSIZ records with every field blank or zero.
            if (format.Initialize?.Holds(On) == true && File.Records.TryGetValue(controlled, out var initialized))
            {
                subfile.Rows.Clear();
                for (var n = 1; n <= Math.Max(format.SubfileSize, format.PageSize); n++)
                    subfile.Rows[n] = new Row(initialized.Fields.Where(f => f.Name is not null).ToDictionary(f => f.Name!, f => f.Numeric ? 0m : (object)""));
            }
            if (format.Clear?.Holds(On) == true || format.Initialize?.Holds(On) == true)
            {
                if (format.FoldKey is { Folded: false }) _truncated.Add(name);
                else _truncated.Remove(name);
            }
            subfile.Top = 0;
            // SFLRCDNBR: the page with that record on it.
            if (format.Fields.FirstOrDefault(f => f.RecordNumber) is { Name: not null } positioner && format.PageSize > 0)
            {
                var wanted = (int)Values.ToDecimal(Variable(positioner).Get());
                var index = subfile.Rows.Keys.ToList().FindIndex(k => k >= wanted);
                if (wanted > 0 && index > 0) subfile.Top = index - index % format.PageSize;
            }
        }
        // Writing it again with PUTOVR on: only what changed goes, so the screen isn't cleared.
        var again = _shown.Count > 0 && _shown[^1] == name && format.PutOverride?.Holds(On) == true && job.Screen?.Columns == File.Columns;
        if (format.Window is not null)
        {
            // A window goes over the screen, in place of the file's other windows.
            _shown.RemoveAll(n => File.Records[n].Window is not null);
        }
        else
        {
            if (!format.Overlay) _shown.Clear();
            else _shown.RemoveAll(n => File.Records[n].Window is not null);
        }
        _shown.Remove(name);
        _protected.Remove(name);
        // PROTECT: what's on the screen under the record takes no more input.
        if (format.Protect?.Holds(On) == true) _protected.UnionWith(_shown.Where(n => n != name));
        _shown.Add(name);
        if (format.WindowPlace is { } place) _windows[name] = PlaceWindow(format.Window!, place);
        var alarm = format.Alarm?.Holds(On) == true;
        _invited = null;
        if (read)
        {
            Await(Paint(true, null, alarm, again), format, screen => workstation.Exchange(screen));
        }
        else if (format.Invite)
        {
            // Sent when READ waits for the reply.
            _invited = Paint(true, null, alarm, again);
        }
        else
        {
            workstation.Send(Paint(false, null, alarm, again));
        }
    }

    /// <summary>
    /// Where a window the program places goes: at the line and position its fields hold (the
    /// border's top left), or for *DFT, under the cursor if it fits, else over it.
    /// </summary>
    private Window PlaceWindow(Window window, (string? Row, string? Column) place)
    {
        int row, column;
        if (place.Row is { } rowField && place.Column is { } columnField)
        {
            row = (int)Values.ToDecimal(variable(rowField)?.Get() ?? 1m);
            column = (int)Values.ToDecimal(variable(columnField)?.Get() ?? 1m);
        }
        else
        {
            var (cursorRow, cursorColumn) = LastCursor.Row > 0 ? LastCursor : (1, 1);
            row = cursorRow + window.Lines + 2 <= File.Rows - 1 ? cursorRow + 1 : Math.Max(1, cursorRow - window.Lines - 2);
            column = cursorColumn;
        }
        row = Math.Clamp(row, 1, Math.Max(1, File.Rows - window.Lines - 2));
        column = Math.Clamp(column, 1, Math.Max(1, File.Columns - window.Positions - 3));
        return window with { Row = row, Column = column };
    }

    private Window WindowOf(RecordFormat format) => _windows.TryGetValue(format.Name, out var placed) ? placed : format.Window!;

    /// <summary>READ of a record: waits for the user on what WRITE put there.</summary>
    public void Read(string name, IWorkstation workstation)
    {
        var format = File.Records[name];
        if (format.Subfile) throw new RpgError(1221, $"READ is for the subfile's control record, not {name}: use READC");
        if (!_shown.Contains(name)) throw new RpgError(1221, $"{name} has to be written before it's read");
        ReadFile(workstation, format);
    }

    /// <summary>
    /// READ of the file: the reply to the record last written. With WAITRCD on the file, when nobody
    /// presses a key in that many seconds it ends with status 1331.
    /// </summary>
    public void ReadFile(IWorkstation workstation, RecordFormat? format = null)
    {
        if (_shown.Count == 0) throw new RpgError(1221, $"nothing of {File.Name} has been written to read");
        format ??= File.Records[_shown[^1]];
        var screen = _invited ?? HostRecord(0x03, Join(WriteToDisplay(true), ReadMdtFields));
        _invited = null;
        Func<byte[], ReceivedInput?> exchange = File.WaitRecord > 0
            ? s => workstation.Exchange(s, TimeSpan.FromSeconds(File.WaitRecord))
            : s => workstation.Exchange(s);
        Await(screen, format, exchange);
    }

    /// <summary>READC: the next subfile record the user changed, into the program's fields. False when there's none.</summary>
    public bool ReadChanged(string name)
    {
        foreach (var (number, row) in SubfileOf(name).Rows)
        {
            if (!row.Changed) continue;
            row.Changed = false;
            Load(name, number, row);
            return true;
        }
        return false;
    }

    /// <summary>CHAIN: the subfile record of that number, into the program's fields. False when there's none.</summary>
    public bool Chain(string name, int number)
    {
        if (!File.Records[name].Subfile) throw new RpgError(1221, $"CHAIN is supported on subfile records, and {name} isn't one");
        if (!SubfileOf(name).Rows.TryGetValue(number, out var row)) return false;
        Load(name, number, row);
        return true;
    }

    /// <summary>UPDATE: the program's fields, back into the subfile record last read.</summary>
    public void Update(string name)
    {
        var format = File.Records[name];
        if (!format.Subfile) throw new RpgError(1221, $"UPDATE is supported on subfile records, and {name} isn't one");
        var number = (int)Values.ToDecimal(NumberField(name).Get());
        var rows = SubfileOf(name).Rows;
        if (!rows.ContainsKey(number)) throw new RpgError(1221, $"subfile {name} has no record {number} to update");
        rows[number] = Snapshot(format);
        rows[number].Changed = format.NextChange?.Holds(On) == true;
    }

    /// <summary>CLEAR of a record format: clears its fields. False when the file has no such record.</summary>
    public bool ClearRecord(string name)
    {
        if (!File.Records.TryGetValue(name, out var format)) return false;
        foreach (var field in format.Fields.Where(f => f.Name is not null)) variable(field.Name!)?.Clear();
        return true;
    }

    private Row Snapshot(RecordFormat format) =>
        new(format.Fields.Where(f => f.Name is not null).ToDictionary(f => f.Name!, f => Variable(f).Get()));

    private void Load(string name, int number, Row row)
    {
        foreach (var (field, value) in row.Values) variable(field)?.Set(value);
        NumberField(name).Set((decimal)number);
    }

    // ---- reading ----

    private void Await(byte[] screen, RecordFormat format, Func<byte[], ReceivedInput?> exchange)
    {
        var keys = format.Keys.Concat(File.Keys).ToList();
        while (true)
        {
            var input = exchange(screen) ?? throw new RpgError(1331, $"Wait time for {File.Name} ran out (WAITRCD {File.WaitRecord} seconds).");
            var key = keys.FirstOrDefault(k => k.Aid == input.Aid && k.When.Holds(On));
            var roll = input.Aid is DisplayFile.RollUp or DisplayFile.RollDown;
            // SFLDROP or SFLFOLD's key, when the program hasn't the key for itself: the subfile shows one line a record, or all of them.
            if (key is null && _shown.FirstOrDefault(n => File.Records[n].FoldKey?.Aid == input.Aid) is { } folding)
            {
                Apply(input);
                if (!_truncated.Remove(folding)) _truncated.Add(folding);
                screen = Paint(true, null, false, false);
                continue;
            }
            if (input.Aid != DisplayFile.Enter && key is null && !roll)
            {
                screen = HostRecord(0x03, Join(WriteToDisplay(true, Message("Function key not allowed.", job.Screen?.Rows ?? File.Rows)), ReadMdtFields));
                continue;
            }
            if (key is not { Attention: true })
            {
                Apply(input);
                // What was typed is checked (VALUES, RANGE, COMP, CHECK) before the program has it.
                if (Check(input) is { } invalid)
                {
                    _invalid = invalid;
                    screen = Paint(true, invalid.Message, false, false);
                    _invalid = null;
                    continue;
                }
                Changes(input);
            }
            if (roll)
            {
                // The subfile pages by itself while it has records that way; past them, it's the program's key, if it has one.
                var control = format.Controls is not null ? format : _shown.Select(n => File.Records[n]).FirstOrDefault(r => r.Controls is not null);
                if (control is not null && Page(control, input.Aid == DisplayFile.RollUp))
                {
                    screen = Paint(true, null, false, false);
                    continue;
                }
                if (key is null)
                {
                    screen = Paint(true, "Roll up or down past the first or last record in file.", false, false);
                    continue;
                }
            }
            foreach (var k in keys.Where(k => k.Indicator > 0)) indicator(declaration, k.Indicator).Set(false);
            if (key is { Indicator: > 0 }) indicator(declaration, key.Indicator).Set(true);
            LastAid = input.Aid;
            LastCursor = (input.CursorRow, input.CursorColumn);
            ReturnCursor(format, input);
            return;
        }
    }

    /// <summary>The first field whose typing fails its checks, and the message for it; null when all pass.</summary>
    private (Target Target, string Message)? Check(ReceivedInput input)
    {
        foreach (var target in _targets)
        {
            var field = target.Field;
            if (field.Selection is not null)
            {
                if (SelectionProblem(target, input) is { } wrong) return (target, wrong);
                continue;
            }
            if (target.Part > 1) continue;
            var text = TextOf(target, input);
            string? problem = null;
            if (text is null)
            {
                if (field.MandatoryEnter) problem = "Data must be entered in this field.";
            }
            else
            {
                var typed = field.LowerCase ? text : text.ToUpperInvariant();
                if (field.MandatoryEnter && typed.Trim().Length == 0) problem = "Data must be entered in this field.";
                else if (field.MandatoryFill && typed.Trim().Length > 0 && typed.TrimEnd().Length < field.Length) problem = "Field must be filled completely.";
                else if (field.ValidName && typed.Trim().Length > 0 && !Machine.IsName(typed.Trim())) problem = "Name not valid.";
                else if (!Allowed(field, typed)) problem = "Value entered for field is not valid.";
            }
            if (problem is not null) return (target, field.CheckMessage is { } own ? MessageText(own.Id, own.File) : problem);
        }
        return null;
    }

    /// <summary>Whether what's typed is one of VALUES, in RANGE, and meets COMP.</summary>
    private static bool Allowed(DisplayField field, string typed)
    {
        if (field.AllowedValues.Count == 0 && field.Range is null && field.Compare is null) return true;
        int Order(string value)
        {
            if (field.Numeric)
            {
                var number = decimal.TryParse(value, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0m;
                return DisplayFile.ParseInput(typed, field).CompareTo(number);
            }
            return string.CompareOrdinal(typed.TrimEnd(), value.TrimEnd());
        }
        if (field.AllowedValues.Count > 0 && !field.AllowedValues.Any(v => Order(v) == 0)) return false;
        if (field.Range is var (low, high) && (Order(low) < 0 || Order(high) > 0)) return false;
        if (field.Compare is var (op, value))
        {
            var order = Order(value);
            var holds = op switch { "EQ" => order == 0, "NE" => order != 0, "LT" => order < 0, "NL" or "GE" => order >= 0, "GT" => order > 0, _ => order <= 0 };
            if (!holds) return false;
        }
        return true;
    }

    /// <summary>CHANGE(nn): on when the user changed the field (or, on a record, any of its fields); off when not.</summary>
    private void Changes(ReceivedInput input)
    {
        var changed = _targets.Where(t => t.Field.Selection is not null ? input.FieldAt(t.Row, t.Column) is not null : TextOf(t, input) is not null).ToList();
        foreach (var name in _shown)
        {
            var format = File.Records[name];
            if (format.ChangeIndicator > 0) indicator(declaration, format.ChangeIndicator).Set(changed.Any(t => t.Record == name || t.Subfile is not null && format.Controls == t.Subfile));
        }
        foreach (var field in _targets.Select(t => t.Field).Where(f => f.ChangeIndicator > 0).Distinct())
            indicator(declaration, field.ChangeIndicator).Set(changed.Any(t => t.Field == field));
    }

    /// <summary>RTNCSRLOC: the record and field the cursor was on, into the record's two fields.</summary>
    private void ReturnCursor(RecordFormat format, ReceivedInput input)
    {
        if (format.ReturnCursor is not var (recordField, fieldField)) return;
        var at = _placed.LastOrDefault(p => p.Row == input.CursorRow && input.CursorColumn >= p.Column && input.CursorColumn < p.Column + Math.Max(p.Width, 1));
        variable(recordField)?.Set(at?.Record ?? "");
        variable(fieldField)?.Set(at?.Field ?? "");
    }

    private bool Page(RecordFormat control, bool down)
    {
        var subfile = SubfileOf(control.Controls!);
        var size = Math.Max(control.PageSize, 1);
        if (control.Display?.Holds(On) != true) return false;
        if (down)
        {
            if (subfile.Top + size >= subfile.Rows.Count) return false;
            subfile.Top += size;
            return true;
        }
        if (subfile.Top == 0) return false;
        subfile.Top = Math.Max(0, subfile.Top - size);
        return true;
    }

    /// <summary>Moves what the user typed into the program's fields, or into the subfile records, marking those changed.</summary>
    private void Apply(ReceivedInput input)
    {
        foreach (var target in _targets)
        {
            var field = target.Field;
            if (field.Selection is not null)
            {
                ApplySelection(target, input);
                continue;
            }
            // A continued field shown a field a line comes back whole with its first line.
            if (target.Part > 1) continue;
            var text = TextOf(target, input);
            if (text is null)
            {
                // An input-only field nobody typed in comes back empty.
                // ...or, with DFT, its default.
                if (field.Usage == 'I' && target.Subfile is null)
                {
                    if (field.Default is { } shown) Variable(field).Set(field.Numeric ? DisplayFile.ParseInput(shown, field) : shown);
                    else Variable(field).Clear();
                }
                continue;
            }
            object value = field.Numeric ? DisplayFile.ParseInput(text, field) : field.LowerCase ? text : text.ToUpperInvariant();
            // CHECK(RB) or CHECK(RZ): right-adjusted, filled with blanks or zeros.
            if (!field.Numeric && field.RightAdjust is { } fill) value = ((string)value).Trim().PadLeft(field.Length, fill);
            if (target.Subfile is null)
            {
                Variable(field).Set(value);
            }
            else if (SubfileOf(target.Subfile).Rows.TryGetValue(target.Number, out var row))
            {
                row.Values[field.Name!] = value;
                row.Changed = true;
            }
        }
    }

    /// <summary>
    /// What the user typed in a field, or null when it wasn't sent. A continued field shown a
    /// field a line (CNTFLD without the enhanced interface) is its lines together, each line not
    /// sent as it was; the enhanced interface sends it as one field.
    /// </summary>
    private string? TextOf(Target target, ReceivedInput input)
    {
        if (target.Part == 0 || target.Field.Lines <= 1) return input.FieldAt(target.Row, target.Column);
        var field = target.Field;
        var lines = Enumerable.Range(0, field.Lines).Select(i => input.FieldAt(target.Row + i, target.Column)).ToList();
        if (lines.All(l => l is null)) return null;
        var current = Format(field, CurrentValue(target)).PadRight(field.Length);
        var width = field.ContinuedWidth;
        return string.Concat(lines.Select((line, i) =>
        {
            var length = Math.Min(width, field.Length - i * width);
            return (line ?? current.Substring(i * width, length)).PadRight(length)[..length];
        }));
    }

    /// <summary>The field's value as the program left it: its variable, or its subfile record's.</summary>
    private object CurrentValue(Target target) =>
        target.Subfile is null ? Variable(target.Field).Get()
        : SubfileOf(target.Subfile).Rows.TryGetValue(target.Number, out var row) ? row.Values.GetValueOrDefault(target.Field.Name!, target.Field.Numeric ? 0m : "")
        : target.Field.Numeric ? 0m : "";

    private void SetValue(Target target, object value)
    {
        if (target.Subfile is null)
        {
            Variable(target.Field).Set(value);
        }
        else if (SubfileOf(target.Subfile).Rows.TryGetValue(target.Number, out var row))
        {
            row.Values[target.Field.Name!] = value;
            row.Changed = true;
        }
    }

    /// <summary>
    /// What the user chose in a selection field, into its field (the choice's number, or how
    /// many are chosen) and a multiple choice field's CHCCTL fields (1 chosen, 0 not). The
    /// enhanced interface sends X'1F' plus the choice's place among those shown (X'0000' for
    /// none), or a byte for each choice, X'F1' when it's chosen (15-67).
    /// </summary>
    private void ApplySelection(Target target, ReceivedInput input)
    {
        var field = target.Field;
        var shown = field.Choices.Where(c => c.When.Holds(On)).ToList();
        if (field.Selection != SelectionKind.Multiple)
        {
            if (target.Structured)
            {
                if (input.BytesAt(target.Row, target.Column) is not { Length: >= 2 } bytes) return;
                var place = (bytes[0] << 8 | bytes[1]) - 0x1f;
                SetValue(target, (decimal)(place >= 1 && place <= shown.Count ? shown[place - 1].Number : 0));
            }
            else if (input.FieldAt(target.Row, target.Column) is { } typed)
            {
                SetValue(target, (decimal)(int.TryParse(typed.Trim(), out var chosen) ? chosen : 0));
            }
            return;
        }
        void Choose(SelectionChoice choice, bool chosen)
        {
            if (Control(field, choice.Number) != 2 && field.ChoiceControls.TryGetValue(choice.Number, out var name)) variable(name)?.Set(chosen ? 1m : 0m);
        }
        if (target.Structured)
        {
            if (input.BytesAt(target.Row, target.Column) is not { } bytes) return;
            for (var i = 0; i < shown.Count; i++) Choose(shown[i], i < bytes.Length && bytes[i] == 0xf1);
        }
        else if (input.FieldAt(target.Row, target.Column) is { } typed && target.Part >= 1 && target.Part <= shown.Count)
        {
            Choose(shown[target.Part - 1], typed.Trim().Length > 0);
        }
        else return;
        SetValue(target, (decimal)shown.Count(c => Control(field, c.Number) == 1));
    }

    /// <summary>A number typed for a single choice field without the enhanced interface that isn't one of its choices, or is one not available.</summary>
    private string? SelectionProblem(Target target, ReceivedInput input)
    {
        if (target.Structured || target.Field.Selection == SelectionKind.Multiple || input.FieldAt(target.Row, target.Column) is not { } typed) return null;
        if (typed.Trim().Length == 0) return null;
        var field = target.Field;
        return int.TryParse(typed.Trim(), out var chosen)
            && (chosen == 0 || field.Choices.Any(c => c.Number == chosen && c.When.Holds(On) && Control(field, c.Number) != 2))
            ? null
            : "Value entered for field is not valid.";
    }

    // ---- painting ----

    /// <summary>Where a record's positions are on the screen: added to its lines and positions, and how far it may go.</summary>
    private readonly record struct Area(int Row, int Column, int LastRow, int LastColumn);

    /// <summary>
    /// The whole screen: every record shown, in the order written, then the window on top. A window
    /// with none of the file's own records under it goes over what the job last showed.
    /// <paramref name="again"/> (PUTOVR) leaves the screen uncleared.
    /// </summary>
    private byte[] Paint(bool read, string? message, bool alarm, bool again)
    {
        _targets.Clear();
        _placed.Clear();
        var inputs = new List<InputField>();
        (int Row, int Column)? cursor = null;
        (int Row, int Column)? firstInput = null;
        var windows = _shown.Where(n => File.Records[n].Window is not null).ToList();
        var full = _shown.Where(n => File.Records[n].Window is null).ToList();
        var image = windows.Count > 0 && full.Count == 0 && job.Screen is { } under ? under.Copy() : new ScreenImage(File.Rows, File.Columns);
        var screenArea = new Area(0, 0, image.Rows, image.Columns);
        foreach (var name in full) PaintRecord(File.Records[name], image, screenArea, windows.Count == 0, inputs, ref cursor, ref firstInput, ref message);
        for (var i = 0; i < windows.Count; i++)
        {
            var format = File.Records[windows[i]];
            var w = WindowOf(format);
            Frame(image, w);
            PaintRecord(format, image, new Area(w.Row, w.Column + 1, w.Row + w.Lines, w.Column + 1 + w.Positions), i == windows.Count - 1,
                inputs, ref cursor, ref firstInput, ref message);
        }
        // CSRLOC: the cursor where the program's fields say.
        foreach (var name in _shown)
        {
            if (File.Records[name].CursorLocation is var (when, rowField, columnField) && when.Holds(On)
                && variable(rowField)?.Get() is { } r && variable(columnField)?.Get() is { } col && Values.ToDecimal(r) > 0 && Values.ToDecimal(col) > 0)
                cursor = ((int)Values.ToDecimal(r), (int)Values.ToDecimal(col));
        }
        // The message line, cleared when the screen isn't.
        if (message is not null || again)
        {
            var text = (message ?? "").Length > image.Columns - 3 ? message![..(image.Columns - 3)] : message ?? "";
            image.Put(image.Rows, 1, message is null ? Normal : Highlight);
            image.Put(image.Rows, 2, Text(text.PadRight(image.Columns - 2)), image.Columns - 1);
            image.Put(image.Rows, image.Columns, Normal);
        }
        job.Screen = image.Copy();
        var at = cursor ?? firstInput;
        var control = (byte)((read ? 0x18 : 0x00) | (alarm ? 0x04 : 0x00));
        byte[] clear = again ? [] : image.Wide ? [Esc, 0x20, 0x00] : ClearUnit;
        // With the enhanced interface, a window is a CREATE WINDOW: what's under it first, then the
        // window (which clears its inside), then what's in it. One at column 1 has no room for its
        // border's attribute, so it's drawn with characters as for any display.
        var created = job.Enhanced ? windows.Select(n => WindowOf(File.Records[n])).Where(w => w.Column >= 2).ToList() : [];
        var orders = created.Count == 0 ? image.Orders() : Join([image.Orders((r, c) => !created.Any(w => Covers(w, r, c))),
            .. created.Select(w => Join(Sba(w.Row, w.Column - 1), CreateWindow(w), image.Orders((r, c) => Inside(w, image, r, c))))]);
        return HostRecord(read ? 0x03 : 0x02, Join(clear,
            [Esc, 0x11, 0x00, control], Header(image.Rows), orders, InputOrders(inputs), at is { } c ? Ic(c.Row, c.Column) : [],
            read ? ReadMdtFields : []));
    }

    /// <summary>
    /// The input fields' orders. With the enhanced interface, FLDCSRPRG's field is named by its
    /// number: the display numbers its fields in the order they are on the screen, from 1.
    /// </summary>
    private byte[] InputOrders(List<InputField> inputs)
    {
        var numbered = inputs.OrderBy(i => i.Row).ThenBy(i => i.Column).ToList();
        int NumberOf(InputField from)
        {
            if (!job.Enhanced || from.Next is not { } next) return 0;
            var to = numbered.FindIndex(i => i.Name == next && i.Subfile == from.Subfile && i.Number == from.Number);
            if (to < 0) to = numbered.FindIndex(i => i.Name == next);
            return to is >= 0 and < 255 ? to + 1 : 0;
        }
        return Join([.. inputs.Select(i => i.Orders(NumberOf(i)))]);
    }

    /// <summary>
    /// The positions CREATE WINDOW draws, for a window whose border's top left corner is at
    /// (Row, Column): the border's attribute is the position before it, and the attribute after
    /// the right border is 4 positions past the inside.
    /// </summary>
    private static bool Covers(Window w, int row, int column) =>
        row >= w.Row && row <= w.Row + w.Lines + 1 && column >= w.Column - 1 && column <= w.Column + w.Positions + 4;

    /// <summary>
    /// The inside of a window CREATE WINDOW drew: its lines, from the attribute after the left
    /// border to the last position before the right one. The attribute position goes only when a
    /// field's attribute is there, not the border character this image has.
    /// </summary>
    private static bool Inside(Window w, ScreenImage image, int row, int column) =>
        row > w.Row && row <= w.Row + w.Lines && column >= w.Column + 1 && column <= w.Column + w.Positions + 1
        && (column > w.Column + 1 || (image.At(row, column) & 0xe0) == 0x20);

    /// <summary>
    /// CREATE WINDOW (WDSF type X'51', 15-35 to 15-41): *RSTCSR keeps the cursor inside; the
    /// border's attribute and characters from WDWBORDER, else the display's own; the title from WDWTITLE.
    /// </summary>
    private static byte[] CreateWindow(Window w)
    {
        var minors = new List<byte[]>();
        if (w.BorderColor is not null || w.BorderAttributes.Count > 0 || w.OwnCharacters)
        {
            var border = Attribute([.. w.BorderAttributes], w.BorderColor ?? "BLU", false);
            minors.Add(Minor(0x01, [(byte)(w.OwnCharacters ? 0x80 : 0x00), border, border], w.OwnCharacters ? Text(w.BorderCharacters) : new byte[8]));
        }
        if (w.Title is { Length: > 0 } title)
        {
            // Centered (the default) or a footer; no attribute unless WDWTITLE gives a color.
            var attribute = w.TitleColor is { } color ? Attribute([], color, false) : (byte)0;
            minors.Add(Minor(0x10, [(byte)(w.TitleBottom ? 0x20 : 0x00), attribute, attribute, 0x00], Text(title)));
        }
        return Wdsf(0x51, [[(byte)(w.RestrictCursor ? 0x80 : 0x00), 0x00, 0x00, (byte)w.Lines, (byte)w.Positions], .. minors]);
    }

    /// <summary>A window's border, with its title, and its inside cleared.</summary>
    private static void Frame(ScreenImage image, Window w)
    {
        var border = Attribute([.. w.BorderAttributes], w.BorderColor ?? "BLU", false);
        var chars = Text(w.BorderCharacters);
        var (top, left, right) = (w.Row, w.Column, w.Column + w.Positions + 3);
        for (var row = top; row <= top + w.Lines + 1; row++)
        {
            var edge = row == top || row == top + w.Lines + 1;
            var (first, middle, last) = row == top ? (chars[0], chars[1], chars[2]) : row == top + w.Lines + 1 ? (chars[5], chars[6], chars[7]) : (chars[3], (byte)0x40, chars[4]);
            image.Put(row, left, border);
            image.Put(row, left + 1, first);
            if (edge)
            {
                for (var c = left + 2; c < right; c++) image.Put(row, c, middle);
            }
            else
            {
                image.Put(row, left + 2, Normal);
                for (var c = left + 3; c < right - 1; c++) image.Put(row, c, 0x40);
                image.Put(row, right - 1, border);
            }
            image.Put(row, right, last);
            image.Put(row, right + 1, Normal);
        }
        if (w.Title is { Length: > 0 } title)
        {
            var text = title.Length > w.Positions - 2 ? title[..(w.Positions - 2)] : title;
            var row = w.TitleBottom ? top + w.Lines + 1 : top;
            var start = left + 2 + (w.Positions + 1 - text.Length) / 2;
            image.Put(row, start - 1, Attribute([], w.TitleColor ?? "WHT", false));
            image.Put(row, start, Text(text), right - 2);
            image.Put(row, start + text.Length, border);
        }
    }

    private void PaintRecord(RecordFormat format, ScreenImage image, Area area, bool active, List<InputField> inputs,
        ref (int Row, int Column)? cursor, ref (int Row, int Column)? firstInput, ref string? message)
    {
        if (format.Controls is not { } controlled)
        {
            Fields(format, format.Name, area, 0, f => Variable(f).Get(), null, 0, image, active, inputs, ref cursor, ref firstInput, ref message);
            return;
        }
        if (format.DisplayControl?.Holds(On) == true)
            Fields(format, format.Name, area, 0, f => Variable(f).Get(), null, 0, image, active, inputs, ref cursor, ref firstInput, ref message);
        // SFLMSG and SFLMSGID: a message for the subfile, on the message line.
        foreach (var (when, id, messageFile, text) in format.Messages)
        {
            if (when.Holds(On)) message ??= text ?? MessageText(id!, messageFile);
        }
        if (!File.Records.TryGetValue(controlled, out var record)) return;
        // A message subfile (SFLMSGRCD): the messages sent to the program message queue SFLPGMQ names.
        if (record.MessageLine > 0)
        {
            if (format.Display?.Holds(On) != true) return;
            var queue = format.Fields.FirstOrDefault(f => f.MessageQueue && f.Length >= 10) is { Name: { } queueField } ? Values.ToText(variable(queueField)?.Get() ?? "").Trim() : "";
            var pending = job.ProgramMessages.Where(m => queue.Length == 0 || queue == "*" || m.Queue == "*" || m.Queue.Equals(queue, StringComparison.OrdinalIgnoreCase)).Select(m => m.Text).ToList();
            var line = area.Row + record.MessageLine;
            for (var i = 0; i < Math.Max(format.PageSize, 1) && i < pending.Count && line + i <= image.Rows; i++)
            {
                var text = pending[i].Length > image.Columns - 3 ? pending[i][..(image.Columns - 3)] : pending[i];
                image.Put(line + i, 1, Highlight);
                image.Put(line + i, 2, Text(text.PadRight(image.Columns - 3)), image.Columns - 1);
                image.Put(line + i, image.Columns, Normal);
            }
            return;
        }
        var subfile = SubfileOf(controlled);
        if (format.Display?.Holds(On) != true || subfile.Rows.Count == 0) return;
        var visible = record.Fields.Where(f => !f.Hidden).ToList();
        if (visible.Count == 0) return;
        var firstRow = visible.Min(f => f.Row);
        var height = visible.Max(f => f.Row) - firstRow + 1;
        var numbers = subfile.Rows.Keys.ToList();
        var size = Math.Max(format.PageSize, 1);
        // SFLDROP, truncated: each record shows its first line only, so a page has more of them.
        var truncated = _truncated.Contains(format.Name) && height > 1;
        if (truncated)
        {
            size *= height;
            height = 1;
            record = new RecordFormat(record.Name) { Subfile = true };
            record.Fields.AddRange(File.Records[controlled].Fields.Where(f => f.Hidden || f.Row == firstRow));
        }
        for (var i = 0; i < size && subfile.Top + i < numbers.Count; i++)
        {
            var number = numbers[subfile.Top + i];
            var row = subfile.Rows[number];
            Fields(record, controlled, area, i * height, f => row.Values.GetValueOrDefault(f.Name!, f.Numeric ? 0m : ""), controlled, number, image, active,
                inputs, ref cursor, ref firstInput, ref message);
        }
        if (format.End is { } end)
        {
            // More... or Bottom, at the right on the line after the subfile's page.
            var last = subfile.Top + size >= numbers.Count && end.Holds(On);
            var text = last ? "Bottom" : "More...";
            var line = area.Row + firstRow + size * height;
            var right = area.Column > 0 ? area.LastColumn : image.Columns - 1;
            if (line <= (area.Column > 0 ? area.LastRow : image.Rows))
            {
                var start = right - text.Length + 1;
                if (!image.IsWritten(line, start - 1)) image.Put(line, start - 1, Highlight);
                image.Put(line, start, Text(text), right);
                if (!image.IsWritten(line, right + 1)) image.Put(line, right + 1, Normal);
            }
        }
    }

    private void Fields(RecordFormat format, string recordName, Area area, int offset, Func<DisplayField, object> value, string? subfile, int number,
        ScreenImage image, bool active, List<InputField> inputs, ref (int Row, int Column)? cursor, ref (int Row, int Column)? firstInput, ref string? message)
    {
        var lastRow = area.LastRow;
        var lastColumn = area.Column > 0 ? area.LastColumn : image.Columns;
        foreach (var field in format.Fields)
        {
            if (field.Hidden || !field.When.Holds(On)) continue;
            var (row, column) = (area.Row + field.Row + offset, area.Column + field.Column);
            if (row > lastRow || row > image.Rows || column > lastColumn) continue;
            var attributes = field.Attributes.Where(a => a.When.Holds(On)).Select(a => a.Attribute).ToHashSet();
            if (field.Errors.FirstOrDefault(e => e.When.Holds(On)) is { Text: { } error })
            {
                message ??= error;
                attributes.Add("RI");
                attributes.Add("PC");
            }
            else if (field.ErrorIds.FirstOrDefault(e => e.When.Holds(On)) is { Id: { } errorId } withId)
            {
                message ??= MessageText(errorId, withId.File);
                attributes.Add("RI");
                attributes.Add("PC");
            }
            // The field whose typing failed its checks.
            if (_invalid is var (bad, _) && bad.Field == field && bad.Subfile == subfile && bad.Number == number)
            {
                attributes.Add("RI");
                attributes.Add("PC");
            }
            // DSPATR(&field): the attribute a program-to-system field holds (x'20' to x'3F'; x'80' on as well protects it).
            byte? programAttribute = null;
            var programProtect = false;
            foreach (var (when, name) in field.AttributeFields)
            {
                if (!when.Holds(On) || format.Fields.FirstOrDefault(f => f.Name == name) is not { } holder) continue;
                var held = Values.ToText(value(holder));
                if (held.Length == 0) continue;
                var b = Ebcdic.ToByte(held[0]);
                if ((b & 0x60) != 0x20) continue;
                programAttribute = (byte)((b & 0x1f) | 0x20);
                programProtect = (b & 0x80) != 0;
            }
            var input = active && field.Input && !attributes.Contains("PR") && !programProtect && !_protected.Contains(recordName);
            if (field.Selection is not null)
            {
                if (field.Name is not null) _placed.Add(new Placed(row, column, field.Width, recordName, field.Name));
                if (PaintSelection(field, recordName, row, column, Math.Min(lastRow, image.Rows), lastColumn, value, subfile, number, image, input, inputs) is { } first)
                {
                    if (attributes.Contains("PC")) cursor ??= first;
                    firstInput ??= first;
                }
                continue;
            }
            var text = field.Text ?? SystemText(field) ?? MessageOf(field, value) ?? Format(field, value(field));
            if (column + text.Length - 1 > lastColumn) text = text[..Math.Max(0, lastColumn - column + 1)];
            var attribute = programAttribute ?? Attribute(attributes, field.Colors.LastOrDefault(c => c.When.Holds(On)).Color, field.Input && !attributes.Contains("PR"));
            if (field.Lines > 1 && column > 1)
            {
                if (field.Name is not null) _placed.Add(new Placed(row, column, field.ContinuedWidth, recordName, field.Name));
                if (input && field.Usage == 'I') text = (field.Default ?? "").PadRight(field.Length)[..field.Length];
                PaintContinued(field, recordName, row, column, Math.Min(lastRow, image.Rows), text, attribute, subfile, number, image, input, inputs);
                if (input)
                {
                    if (attributes.Contains("PC")) cursor ??= (row, column);
                    firstInput ??= (row, column);
                }
                continue;
            }
            // The attribute goes in the position before the field.
            var (attributeRow, attributeColumn) = column > 1 ? (row, column - 1) : (row - 1, image.Columns);
            if (field.Name is not null) _placed.Add(new Placed(row, column, text.Length, recordName, field.Name));
            if (attributeRow < 1) continue;
            image.Put(attributeRow, attributeColumn, attribute);
            if (input && field.Usage == 'I') text = (field.Default ?? "").PadRight(text.Length)[..text.Length];
            image.Put(row, column, Text(text), lastColumn);
            if (input)
            {
                var ffw = field.Numeric ? 0x4300 : field.LowerCase ? 0x4000 : 0x4020;
                var data = field.Usage == 'B' ? Sanitized(Text(text)) : [];
                var entry = EntryFcw(field, attribute);
                var length = text.Length;
                inputs.Add(new InputField(row, column, field.Name, field.CursorNext, subfile, number,
                    next => Join(Sba(attributeRow, attributeColumn), Sf(ffw, Fcws(entry, next), attribute, length), data)));
                _targets.Add(new Target(row, column, field, subfile, number, recordName));
                if (attributes.Contains("PC")) cursor ??= (row, column);
                firstInput ??= (row, column);
            }
            else if (attribute != Normal && column + text.Length <= image.Columns && !image.IsWritten(row, column + text.Length))
            {
                image.Put(row, column + text.Length, Normal);
            }
        }
    }

    /// <summary>The FCWs of an entry field: ENTFLDATR's (X'89nn') and FLDCSRPRG's (X'88nn', the next field's number), when there are any.</summary>
    private static List<int> Fcws(int? entry, int next, int? continued = null)
    {
        List<int> fcws = [];
        if (continued is int part) fcws.Add(part);
        if (entry is int highlight) fcws.Add(highlight);
        if (next > 0) fcws.Add(0x8800 | next);
        return fcws;
    }

    /// <summary>
    /// ENTFLDATR, with the enhanced interface: the highlighted entry field FCW (X'89nn', 15-32),
    /// with the attribute the field shows while the cursor is in it, for any display (bits 0-1 B'00').
    /// Without a color or display attribute, the field's own in reverse image.
    /// </summary>
    private int? EntryFcw(DisplayField field, byte attribute)
    {
        if (!job.Enhanced || field.EntryAttributes is not var (color, attributes)) return null;
        var shown = color is null && attributes.Count == 0 ? (byte)(attribute | 0x01) : Attribute([.. attributes], color, false);
        // Reverse image, underlined and highlighted together would be nondisplay.
        if (shown == 0x27) shown = 0x25;
        return 0x8900 | (shown & 0x1f);
    }

    /// <summary>
    /// A continued field (CNTFLD): a line of the field's width each, at the same position. With
    /// the enhanced interface, one continued entry field (FCWs X'8601' first, X'8603' middle,
    /// X'8602' last, 15-29), which the display sends back as one; otherwise a field a line.
    /// </summary>
    private void PaintContinued(DisplayField field, string recordName, int row, int column, int lastRow, string text, byte attribute,
        string? subfile, int number, ScreenImage image, bool input, List<InputField> inputs)
    {
        var width = field.ContinuedWidth;
        text = text.PadRight(field.Length)[..field.Length];
        var lines = Enumerable.Range(0, field.Lines).Where(i => row + i <= lastRow)
            .Select(i => (Row: row + i, Text: text.Substring(i * width, Math.Min(width, field.Length - i * width)))).ToList();
        foreach (var line in lines)
        {
            image.Put(line.Row, column - 1, attribute);
            image.Put(line.Row, column, Text(line.Text), image.Columns);
            if (!input && attribute != Normal && !image.IsWritten(line.Row, column + line.Text.Length)) image.Put(line.Row, column + line.Text.Length, Normal);
        }
        if (!input) return;
        var ffw = field.LowerCase ? 0x4000 : 0x4020;
        byte[] Data(string shown) => field.Usage == 'B' ? Sanitized(Text(shown)) : [];
        if (job.Enhanced && lines.Count > 1)
        {
            var entry = EntryFcw(field, attribute);
            inputs.Add(new InputField(row, column, field.Name, field.CursorNext, subfile, number, next => Join([.. lines.Select((line, i) =>
                Join(Sba(line.Row, column - 1),
                    Sf(ffw, i == 0 ? Fcws(entry, next, 0x8601) : Fcws(null, 0, i == lines.Count - 1 ? 0x8602 : 0x8603), attribute, line.Text.Length),
                    Data(line.Text)))])));
            _targets.Add(new Target(row, column, field, subfile, number, recordName, Structured: true));
            return;
        }
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            inputs.Add(new InputField(line.Row, column, null, null, subfile, number, _ => Join(Sba(line.Row, column - 1), Sf(ffw, attribute, line.Text.Length), Data(line.Text))));
            _targets.Add(new Target(line.Row, column, field, subfile, number, recordName, Part: i + 1));
        }
    }

    // ---- selection fields ----

    /// <summary>
    /// The display attributes the IBM i gives a selection field's choices on a display without
    /// GUI-like characters (the choice presentation minor structure, 15-61): the selection
    /// cursor's, then available, selected and unavailable choices', and the indicators'.
    /// </summary>
    private static readonly byte[] Presentation = [0xe0, 0x00, 0x21, 0x00, 0x21, 0x00, 0x3b, 0x22, 0x20, 0x20, 0x20, 0x20, 0x3a, 0x24, 0x20, 0x20, 0x3a];

    /// <summary>The choices shown (their option indicators on), and whether each is selected or not available (CHCCTL 2).</summary>
    private List<(SelectionChoice Choice, bool Selected, bool Unavailable)> ChoicesOf(DisplayField field, Func<DisplayField, object> value)
    {
        var chosen = field.Selection == SelectionKind.Multiple ? -1 : (int)Values.ToDecimal(value(field));
        return [.. field.Choices.Where(c => c.When.Holds(On)).Select(c =>
        {
            var control = Control(field, c.Number);
            return (c, field.Selection == SelectionKind.Multiple ? control == 1 : c.Number == chosen && control != 2, control == 2);
        })];
    }

    /// <summary>A choice's CHCCTL field: 0 available, 1 selected, 2 not available; 0 without one.</summary>
    private int Control(DisplayField field, int choice) =>
        field.ChoiceControls.TryGetValue(choice, out var name) && variable(name)?.Get() is { } held ? (int)Values.ToDecimal(held) : 0;

    /// <summary>
    /// How the choices are arranged: *NUMCOL columns or *NUMROW rows, filled a row at a time;
    /// without either, push buttons in a row and other choices in a column.
    /// </summary>
    private static (int Rows, int Columns) Arrangement(DisplayField field, int count)
    {
        count = Math.Max(count, 1);
        if (field.ChoiceColumns > 0)
        {
            var columns = Math.Min(field.ChoiceColumns, count);
            return ((count + columns - 1) / columns, columns);
        }
        if (field.ChoiceRows > 0)
        {
            var rows = Math.Min(field.ChoiceRows, count);
            var columns = (count + rows - 1) / rows;
            return ((count + columns - 1) / columns, columns);
        }
        return field.Selection == SelectionKind.PushButtons ? (1, count) : (count, 1);
    }

    /// <summary>
    /// A selection field: with the enhanced interface a DEFINE SELECTION FIELD, which the display
    /// draws and handles; otherwise numbered choices with a field for the number (or for push
    /// buttons that are keys, Fn=text), or a field before each choice of a multiple choice field.
    /// Returns where its input starts, when it takes input.
    /// </summary>
    private (int Row, int Column)? PaintSelection(DisplayField field, string recordName, int row, int column, int lastRow, int lastColumn,
        Func<DisplayField, object> value, string? subfile, int number, ScreenImage image, bool input, List<InputField> inputs)
    {
        var choices = ChoicesOf(field, value);
        if (choices.Count == 0) return null;
        var (rows, columns) = Arrangement(field, choices.Count);
        if (input && job.Enhanced && column >= 2)
            return DefineSelectionField(field, recordName, row, column, choices, rows, columns, subfile, number, inputs);
        return field.Selection == SelectionKind.Multiple
            ? PlainMultipleChoice(field, recordName, row, column, lastRow, lastColumn, choices, columns, subfile, number, image, input, inputs)
            : PlainSingleChoice(field, recordName, row, column, lastRow, lastColumn, value, choices, columns, subfile, number, image, input, inputs);
    }

    /// <summary>
    /// DEFINE SELECTION FIELD (WDSF type X'50', 15-44 to 15-67), as the IBM i sends it to a
    /// display without GUI-like characters: a single choice field takes the choice's number
    /// (single digits, or double when a choice's number is over 9), a multiple choice field has
    /// an indicator before each choice, and push buttons a push button indicator around each.
    /// The indicator starts where the field's attribute would be; the choices come after it.
    /// </summary>
    private (int Row, int Column) DefineSelectionField(DisplayField field, string recordName, int row, int column,
        List<(SelectionChoice Choice, bool Selected, bool Unavailable)> choices, int rows, int columns, string? subfile, int number, List<InputField> inputs)
    {
        var kind = field.Selection!.Value;
        var single = kind == SelectionKind.Single;
        var digits = choices.Any(c => c.Choice.Number > 9) ? 2 : 1;
        var prefix = kind switch { SelectionKind.Single => digits + 1, SelectionKind.Multiple => 2, _ => 0 };
        // The address is the first choice's leading attribute.
        var address = column - 1 + prefix;
        var longest = choices.Max(c => c.Choice.Text.Length);
        var textSize = kind switch { SelectionKind.Single => digits + 2 + longest, SelectionKind.PushButtons => longest + 2, _ => longest };
        var mnemonics = choices.Any(c => c.Choice.Mnemonic is not null);
        // Indicators (bits 0-3) and selection technique (bits 5-7) for a display that can't
        // underscore a mnemonic, and one that can: numeric for single choice, as the IBM i does.
        var indicators = kind switch { SelectionKind.Single => 0x80, SelectionKind.Multiple => 0x00, _ => 0x30 };
        var technique = single ? (digits == 2 ? 0x05 : 0x04) : mnemonics ? 0x02 : 0x07;
        var underscored = single || !mnemonics ? technique : 0x01;
        byte[] major =
        [
            // Auto-enter on selection (bits 4-5 B'01'), auto-select (bit 6).
            (byte)((field.AutoEnter ? 0x04 : 0) | (field.AutoSelect ? 0x02 : 0)),
            // A blank after the number's separator, an asterisk on an unavailable choice on a monochrome display, *RSTCSR.
            (byte)(0x60 | (field.ChoiceRestrictCursor ? 0x04 : 0)),
            0x00,
            (byte)(kind switch { SelectionKind.Single => 0x11, SelectionKind.Multiple => 0x12, _ => 0x41 }),
            // A GUI display's: radio buttons, check boxes or push buttons, with the mnemonic underscored.
            (byte)((kind == SelectionKind.PushButtons ? 0x20 : 0x00) | (mnemonics ? 0x01 : 0x07)),
            (byte)(indicators | underscored),
            (byte)(indicators | technique),
            0x00, 0x00,
            (byte)textSize, (byte)rows, (byte)columns, (byte)field.ChoiceGutter,
            // The numeric separator and the country's selection character: the display's (. and /).
            0x00, 0x00, 0x00,
        ];
        var minors = new List<byte[]> { Minor(0x01, Presentation) };
        foreach (var (choice, selected, unavailable) in choices)
        {
            var aid = kind == SelectionKind.PushButtons ? choice.Aid : null;
            var flags = (unavailable ? 0x80 : selected ? 0x40 : 0) | (choice.Mnemonic is null ? 0 : 0x08) | (aid is null ? 0 : 0x04) | (single ? digits : 0);
            // For every display without GUI-like characters (bits 0-2).
            List<byte> data = [(byte)flags, 0x00, 0xe0];
            if (choice.Mnemonic is int mnemonic) data.Add((byte)mnemonic);
            if (aid is int key) data.Add((byte)key);
            if (single) data.AddRange(Text(choice.Number.ToString(CultureInfo.InvariantCulture).PadLeft(digits)));
            data.AddRange(Text(choice.Text));
            minors.Add(Minor(0x10, [.. data]));
        }
        var orders = Join(Sba(row, address), Wdsf(0x50, [major, .. minors]));
        // The display sends the field's data after the address of its first choice's text.
        inputs.Add(new InputField(row, address + 1, field.Name, null, subfile, number, _ => orders));
        _targets.Add(new Target(row, address + 1, field, subfile, number, recordName, Structured: true));
        return (row, address + 1);
    }

    /// <summary>A single choice field or push buttons on a display without the enhanced interface: a field for the choice's number, then the choices.</summary>
    private (int Row, int Column)? PlainSingleChoice(DisplayField field, string recordName, int row, int column, int lastRow, int lastColumn,
        Func<DisplayField, object> value, List<(SelectionChoice Choice, bool Selected, bool Unavailable)> choices, int columns,
        string? subfile, int number, ScreenImage image, bool input, List<InputField> inputs)
    {
        var digits = choices.Any(c => c.Choice.Number > 9) ? 2 : 1;
        var keys = field.Selection == SelectionKind.PushButtons && choices.All(c => c.Choice.Aid is not null);
        var labels = choices.Select(c => field.Selection == SelectionKind.PushButtons && c.Choice.Aid is int aid
            ? $"{KeyName(aid)}={c.Choice.Text}"
            : $"{c.Choice.Number.ToString(CultureInfo.InvariantCulture).PadLeft(digits)}. {c.Choice.Text}").ToList();
        (int Row, int Column)? at = null;
        var start = column;
        if (!keys && column > 1)
        {
            var chosen = (int)Values.ToDecimal(value(field));
            var shown = chosen > 0 ? chosen.ToString(CultureInfo.InvariantCulture).PadLeft(digits) : new string(' ', digits);
            var attribute = input ? Attribute([], null, true) : Normal;
            image.Put(row, column - 1, attribute);
            image.Put(row, column, Text(shown), lastColumn);
            image.Put(row, column + digits, Normal);
            if (input)
            {
                inputs.Add(new InputField(row, column, field.Name, field.CursorNext, subfile, number,
                    _ => Join(Sba(row, column - 1), Sf(0x4300, attribute, digits), Text(shown))));
                _targets.Add(new Target(row, column, field, subfile, number, recordName));
                at = (row, column);
            }
            start = column + digits + 2;
        }
        Labels(labels, choices.Select(c => c.Unavailable).ToList(), row, start, lastRow, lastColumn, columns, field.ChoiceGutter, image);
        return at;
    }

    /// <summary>A multiple choice field on a display without the enhanced interface: a field before each choice, where anything but a blank chooses it.</summary>
    private (int Row, int Column)? PlainMultipleChoice(DisplayField field, string recordName, int row, int column, int lastRow, int lastColumn,
        List<(SelectionChoice Choice, bool Selected, bool Unavailable)> choices, int columns,
        string? subfile, int number, ScreenImage image, bool input, List<InputField> inputs)
    {
        (int Row, int Column)? at = null;
        var step = choices.Max(c => c.Choice.Text.Length) + 3 + field.ChoiceGutter;
        for (var i = 0; i < choices.Count; i++)
        {
            var (choice, selected, unavailable) = choices[i];
            var (line, x) = (row + i / columns, column + i % columns * step);
            if (line > lastRow || x < 2 || x + 2 > lastColumn) continue;
            var takes = input && !unavailable;
            var attribute = takes ? Attribute([], null, true) : Normal;
            var mark = selected ? "/" : " ";
            image.Put(line, x - 1, attribute);
            image.Put(line, x, Text(mark), lastColumn);
            image.Put(line, x + 1, unavailable ? (byte)0x3a : Normal);
            image.Put(line, x + 2, Text(choice.Text), lastColumn);
            if (unavailable && x + 2 + choice.Text.Length <= lastColumn) image.Put(line, x + 2 + choice.Text.Length, Normal);
            if (!takes) continue;
            var part = i + 1;
            inputs.Add(new InputField(line, x, null, null, subfile, number, _ => Join(Sba(line, x - 1), Sf(0x4000, attribute, 1), Text(mark))));
            _targets.Add(new Target(line, x, field, subfile, number, recordName, Part: part));
            at ??= (line, x);
        }
        return at;
    }

    /// <summary>Choices' labels in columns, a row at a time; unavailable ones in blue.</summary>
    private static void Labels(List<string> labels, List<bool> unavailable, int row, int start, int lastRow, int lastColumn, int columns, int gutter, ScreenImage image)
    {
        var step = labels.Max(l => l.Length) + 1 + gutter;
        for (var i = 0; i < labels.Count; i++)
        {
            var (line, x) = (row + i / columns, start + i % columns * step);
            if (line > lastRow || x < 2 || x > lastColumn) continue;
            if (!image.IsWritten(line, x - 1) || unavailable[i]) image.Put(line, x - 1, unavailable[i] ? (byte)0x3a : Normal);
            image.Put(line, x, Text(labels[i]), lastColumn);
            if (unavailable[i] && x + labels[i].Length <= lastColumn) image.Put(line, x + labels[i].Length, Normal);
        }
    }

    /// <summary>F1 to F24 for a function key's AID byte.</summary>
    private static string KeyName(int aid) => $"F{(aid >= 0xb1 ? aid - 0xb0 + 12 : aid - 0x30)}";

    /// <summary>MSGID or MSGCON: the message's text, as long as the field; null for a field without.</summary>
    private string? MessageOf(DisplayField field, Func<DisplayField, object> value)
    {
        if (field.MessageText is not var (id, idField, messageFile)) return null;
        var messageId = id ?? Values.ToText(variable(idField!)?.Get() ?? "").Trim();
        if (messageId.Length == 0) return new string(' ', Math.Max(field.Length, 0));
        var text = MessageText(messageId, messageFile);
        var length = field.Length > 0 ? field.Length : text.Length;
        return text.Length >= length ? text[..length] : text.PadRight(length);
    }

    /// <summary>Bytes below 0x20 would be 5250 orders inside a field's data: blanks instead.</summary>
    private static byte[] Sanitized(byte[] text) => [.. text.Select(b => b < 0x20 ? (byte)0x40 : b)];

    /// <summary>A message on the last row, highlighted.</summary>
    private static byte[] Message(string message, int row) =>
        Join(Sba(row, 2), [Highlight], Text(message.Length > 77 ? message[..77] : message));

    private static byte Attribute(HashSet<string> attributes, string? color, bool input)
    {
        if (attributes.Contains("ND")) return 0x27;
        var value = color switch
        {
            "WHT" => 0x22,
            "RED" => 0x28,
            "TRQ" => 0x30,
            "YLW" => 0x32,
            "PNK" => 0x38,
            "BLU" => 0x3a,
            _ => 0x20,
        };
        if (color is null or "GRN" && (attributes.Contains("HI") || attributes.Contains("BL"))) value |= 0x02;
        if (color is "RED" && attributes.Contains("BL")) value |= 0x02;
        if (attributes.Contains("RI")) value |= 0x01;
        // Input fields are underlined unless the DDS says how they look.
        if (attributes.Contains("UL") || input && !attributes.Overlaps(["HI", "RI", "BL"]) && color is null) value |= 0x04;
        // Highlighted, reversed and underlined together would be nondisplay.
        return (byte)(value == 0x27 ? 0x26 : value);
    }

    private string? SystemText(DisplayField field) => field.System switch
    {
        null => null,
        "DATE" => field.EditCode is null
            ? DateTime.Now.ToString(field.FourDigitYear ? "MMddyyyy" : "MMddyy")
            : DateTime.Now.ToString(field.FourDigitYear ? "MM'/'dd'/'yyyy" : "MM'/'dd'/'yy"),
        "TIME" => DateTime.Now.ToString("HH':'mm':'ss"),
        "USER" => user.PadRight(10),
        _ => "SIMI",
    };

    internal static string Format(DisplayField field, object value)
    {
        if (!field.Numeric)
        {
            var text = Values.ToText(value);
            return text.Length >= field.Length ? text[..field.Length] : text.PadRight(field.Length);
        }
        if (field.EditWord is { } word) return Interpreter.EditWord(Values.ToDecimal(value), field.Decimals, word);
        var edited = Values.Edit(Values.ToDecimal(value), field.Length, field.Decimals, field.EditCode ?? 'X');
        if (field.EditCurrency is { } currency)
        {
            // The symbol just before the first character of the number.
            var first = edited.Length - edited.TrimStart().Length;
            edited = new string(' ', first) + currency + edited[first..];
        }
        if (field.EditFill is '*') edited = new string('*', edited.Length - edited.TrimStart().Length) + edited.TrimStart();
        return edited;
    }
}
