using SimI.Tests.Client;

namespace SimI.Tests;

/// <summary>
/// The enhanced 5250 interface, through a real session whose client declares it in its QUERY
/// reply (the test client is GreenGlow's engine, which draws and handles it): windows as CREATE
/// WINDOW, selection fields as DEFINE SELECTION FIELD, and the FCWs of ENTFLDATR, FLDCSRPRG
/// and CNTFLD. The same display files on a client without it, as Sim i draws them itself.
/// </summary>
public class EnhancedScreenTests
{
    private static Key Click(int row, int column) => new CursorKey(row, column);

    private static async Task<TestClient> SignOnAsync(TelnetServer host, bool enhanced)
    {
        var client = await TestClient.ConnectAsync(host, null, enhanced);
        await client.WaitForTextAsync("Sign On");
        await client.PressAsync(Click(6, 53));
        await client.TypeAsync("PRTUSER");
        await client.PressAsync(Click(7, 53));
        await client.TypeAsync("Secret12");
        await client.EnterAsync();
        await client.WaitForTextAsync("IBM i Main Menu");
        return client;
    }

    private static async Task CommandAsync(TestClient client, string command)
    {
        await client.PressAsync(Click(20, 7));
        await client.TypeAsync(command);
        await client.EnterAsync();
    }

    /// <summary>A DDS line, with each part in its columns.</summary>
    private static string Dds(string keywords = "", string spec = " ", string name = "", string length = "", string type = " ",
        string decimals = "", string usage = " ", string row = "", string column = "", string when = "") =>
        $"     A {when,-9}{spec} {name,-10} {length,5}{type}{decimals,2}{usage}{row,3}{column,3}{keywords}";

    private static void Create(Machine machine, string name, string type, string source)
    {
        var member = new Member("QGPL", Machine.DefaultFile(type), name, type, source);
        Assert.DoesNotContain(machine.Save(member), d => d.Severity == Severity.Unsupported);
        Assert.True(machine.Compile(member).Ok);
    }

    /// <summary>A row of the screen, with attributes and nulls as the blanks they show as.</summary>
    private static string Line(TestClient client, int row)
    {
        var screen = client.Screen;
        var text = Ebcdic.Decode(screen.Buffer[((row - 1) * screen.Columns)..(row * screen.Columns)]);
        return System.Text.RegularExpressions.Regex.Replace(text, "[\u0000-\u001f\u0080-\u009f]", " ").TrimEnd();
    }

    private static byte Cell(TestClient client, int row, int column) => client.Screen.Buffer[(row - 1) * client.Screen.Columns + column - 1];

    // ---- windows ----

    private static void CreateConfirm(Machine machine)
    {
        Create(machine, "ASKD", "DSPF", string.Join('\n',
            Dds(spec: "R", name: "ENTRY"),
            Dds("'Entry'", row: "1", column: "2"),
            Dds(name: "NAME", length: "10", type: "A", usage: "B", row: "3", column: "2"),
            Dds("WINDOW(10 30 3 20)", spec: "R", name: "CONFIRM"),
            Dds("WDWTITLE((*TEXT 'Confirm'))"),
            Dds("OVERLAY"),
            Dds("'Sure?'", row: "1", column: "1"),
            Dds(name: "ANSWER", length: "1", type: "A", usage: "B", row: "2", column: "1")));
        Create(machine, "ASKPGM", "RPGLE", """
            **FREE
            dcl-f askd workstn;
            write entry;
            exfmt confirm;
            dsply ('answer ' + answer);
            *inlr = *on;
            """);
    }

    [Fact]
    public async Task AWindowIsACreateWindowWithTheFieldsWhereTheyWere()
    {
        using var machine = Machine.Open();
        CreateConfirm(machine);
        await using var host = await TelnetServer.StartAsync(machine: machine);
        await using var client = await SignOnAsync(host, enhanced: true);

        await CommandAsync(client, "CALL ASKPGM");
        await client.WaitForTextAsync("Sure?");
        // The border's corner at line 10, position 30: its attribute before it, 3 lines of 20 inside.
        Assert.Equal(new SnapshotWindow(10, 30, 5, 24, "Confirm"), Assert.Single(client.Screen.Windows));
        Assert.Contains("Confirm", Line(client, 10));
        // The record's fields are where they are on any display: line 1 position 1 is position 32.
        Assert.Equal(31, Line(client, 11).IndexOf("Sure?", StringComparison.Ordinal));
        await client.PressAsync(Click(12, 32));
        await client.TypeAsync("Y");
        await client.EnterAsync();
        await client.WaitForTextAsync("answer Y");
    }

    [Fact]
    public async Task WithoutTheEnhancedInterfaceAWindowIsDrawn()
    {
        using var machine = Machine.Open();
        CreateConfirm(machine);
        await using var host = await TelnetServer.StartAsync(machine: machine);
        await using var client = await SignOnAsync(host, enhanced: false);

        await CommandAsync(client, "CALL ASKPGM");
        await client.WaitForTextAsync("Sure?");
        Assert.Empty(client.Screen.Windows);
        Assert.Equal(31, Line(client, 11).IndexOf("Sure?", StringComparison.Ordinal));
    }

    // ---- selection fields ----

    private static void CreatePicker(Machine machine)
    {
        Create(machine, "PICKD", "DSPF", string.Join('\n',
            Dds("CF03(03)"),
            Dds(spec: "R", name: "PICK"),
            Dds("'Color'", row: "1", column: "2"),
            Dds(name: "COLOR", length: "2", type: "Y", decimals: "0", usage: "B", row: "3", column: "4"),
            Dds("SNGCHCFLD"),
            Dds("CHOICE(1 '>Red')"),
            Dds("CHOICE(2 '>Green')"),
            Dds("CHOICE(3 'Blue')"),
            Dds("'Toppings'", row: "7", column: "2"),
            Dds(name: "TOPPINGS", length: "2", type: "Y", decimals: "0", usage: "B", row: "8", column: "4"),
            Dds("MLTCHCFLD"),
            Dds("CHOICE(1 'Cheese')"),
            Dds("CHOICE(2 'Olives')"),
            Dds("CHOICE(3 'Onions')"),
            Dds("CHCCTL(1 &CTL1)"),
            Dds("CHCCTL(2 &CTL2)"),
            Dds("CHCCTL(3 &CTL3)"),
            Dds(name: "CTL1", length: "1", type: "Y", decimals: "0", usage: "H"),
            Dds(name: "CTL2", length: "1", type: "Y", decimals: "0", usage: "H"),
            Dds(name: "CTL3", length: "1", type: "Y", decimals: "0", usage: "H"),
            Dds(name: "BUTTON", length: "2", type: "Y", decimals: "0", usage: "B", row: "13", column: "2"),
            Dds("PSHBTNFLD"),
            Dds("PSHBTNCHC(1 'OK')"),
            Dds("PSHBTNCHC(2 'Exit' CF03)")));
        Create(machine, "PICKPGM", "RPGLE", """
            **FREE
            dcl-f pickd workstn;
            exfmt pick;
            if *in03;
              dsply 'exit';
            else;
              dsply ('color ' + %char(color) + ' toppings ' + %char(toppings) + ' ' + %char(ctl1) + %char(ctl2) + %char(ctl3) + ' button ' + %char(button));
            endif;
            *inlr = *on;
            """);
    }

    [Fact]
    public async Task SelectionFieldsAreDefinedAndTheChoicesComeBack()
    {
        using var machine = Machine.Open();
        CreatePicker(machine);
        await using var host = await TelnetServer.StartAsync(machine: machine);
        await using var client = await SignOnAsync(host, enhanced: true);

        await CommandAsync(client, "CALL PICKPGM");
        await client.WaitForTextAsync("Cheese");
        // The display numbers a single choice field's choices; the number goes where the field starts.
        Assert.Contains("1. Red", Line(client, 3));
        Assert.Contains("2. Green", Line(client, 4));
        Assert.Contains("Olives", Line(client, 9));
        Assert.Contains("<OK>", Line(client, 13));
        Assert.Equal(new Position(3, 6), client.Screen.Cursor);
        // 2 chooses Green and moves there; Tab goes on to the toppings.
        await client.TypeAsync("2");
        Assert.Equal(new Position(4, 6), client.Screen.Cursor);
        await client.PressAsync(new FunctionKey("Tab"));
        Assert.Equal(new Position(8, 6), client.Screen.Cursor);
        await client.TypeAsync("/");
        await client.PressAsync(new FunctionKey("Down"), new FunctionKey("Down"));
        await client.TypeAsync("/");
        await client.EnterAsync();
        await client.WaitForTextAsync("color 2 toppings 2 101 button 0");
    }

    [Fact]
    public async Task APushButtonSendsItsKey()
    {
        using var machine = Machine.Open();
        CreatePicker(machine);
        await using var host = await TelnetServer.StartAsync(machine: machine);
        await using var client = await SignOnAsync(host, enhanced: true);

        await CommandAsync(client, "CALL PICKPGM");
        await client.WaitForTextAsync("Cheese");
        await client.PressAsync(Click(13, 9));
        await client.TypeAsync("/");
        await client.WaitForTextAsync("exit");
    }

    [Fact]
    public async Task WithoutTheEnhancedInterfaceChoicesAreNumberedAndTyped()
    {
        using var machine = Machine.Open();
        CreatePicker(machine);
        await using var host = await TelnetServer.StartAsync(machine: machine);
        await using var client = await SignOnAsync(host, enhanced: false);

        await CommandAsync(client, "CALL PICKPGM");
        await client.WaitForTextAsync("Cheese");
        Assert.Contains("1. Red", Line(client, 3));
        Assert.Contains("3. Blue", Line(client, 5));
        Assert.Contains("F3=Exit", Line(client, 13));
        // A number that isn't a choice is refused.
        await client.PressAsync(Click(3, 4));
        await client.TypeAsync("7");
        await client.EnterAsync();
        await client.WaitForTextAsync("Value entered for field is not valid.");
        await client.PressAsync(Click(3, 4));
        await client.TypeAsync("3");
        await client.PressAsync(Click(8, 4));
        await client.TypeAsync("x");
        await client.PressAsync(Click(10, 4));
        await client.TypeAsync("x");
        await client.EnterAsync();
        await client.WaitForTextAsync("color 3 toppings 2 101 button 0");
    }

    // ---- ENTFLDATR, FLDCSRPRG and CNTFLD ----

    private static void CreateEntry(Machine machine)
    {
        Create(machine, "NOTED", "DSPF", string.Join('\n',
            Dds(spec: "R", name: "NOTE"),
            Dds("'Name'", row: "3", column: "2"),
            Dds(name: "NAME", length: "10", type: "A", usage: "B", row: "3", column: "10"),
            Dds("FLDCSRPRG(CITY) ENTFLDATR"),
            Dds("'Note'", row: "4", column: "2"),
            Dds(name: "TEXT", length: "15", type: "A", usage: "B", row: "4", column: "10"),
            Dds("CNTFLD(10)"),
            Dds("'City'", row: "6", column: "2"),
            Dds(name: "CITY", length: "10", type: "A", usage: "B", row: "6", column: "10")));
        Create(machine, "NOTEPGM", "RPGLE", """
            **FREE
            dcl-f noted workstn;
            exfmt note;
            dsply ('note ' + %trim(text) + ' city ' + %trim(city));
            *inlr = *on;
            """);
    }

    [Fact]
    public async Task EntryFieldsHighlightProgressAndContinue()
    {
        using var machine = Machine.Open();
        CreateEntry(machine);
        await using var host = await TelnetServer.StartAsync(machine: machine);
        await using var client = await SignOnAsync(host, enhanced: true);

        await CommandAsync(client, "CALL NOTEPGM");
        await client.WaitForTextAsync("City");
        // ENTFLDATR: with the cursor in it, the field shows in reverse image (underlined, as an input field is).
        Assert.Equal(new Position(3, 10), client.Screen.Cursor);
        Assert.Equal(0x25, Cell(client, 3, 9));
        // FLDCSRPRG: Field Exit goes to CITY, past the note.
        await client.PressAsync(new FunctionKey("FieldExit"));
        Assert.Equal(new Position(6, 10), client.Screen.Cursor);
        Assert.Equal(0x24, Cell(client, 3, 9));
        await client.TypeAsync("Paris");
        // CNTFLD: typing goes on from the end of the first line to the second.
        await client.PressAsync(Click(4, 10));
        await client.TypeAsync("abcdefghijklmno");
        Assert.Equal("ABCDEFGHIJ", Line(client, 4)[9..19]);
        Assert.Equal("KLMNO", Line(client, 5)[9..14]);
        await client.EnterAsync();
        await client.WaitForTextAsync("note ABCDEFGHIJKLMNO city PARIS");
    }

    [Fact]
    public async Task WithoutTheEnhancedInterfaceAContinuedFieldIsAFieldALine()
    {
        using var machine = Machine.Open();
        CreateEntry(machine);
        await using var host = await TelnetServer.StartAsync(machine: machine);
        await using var client = await SignOnAsync(host, enhanced: false);

        await CommandAsync(client, "CALL NOTEPGM");
        await client.WaitForTextAsync("City");
        Assert.Equal(0x24, Cell(client, 3, 9));
        await client.PressAsync(Click(5, 10));
        await client.TypeAsync("last");
        await client.EnterAsync();
        await client.WaitForTextAsync("note LAST city");
    }

    // ---- the example ----

    [Fact]
    public async Task TheExampleShowsEachPart()
    {
        using var machine = Machine.Open();
        var lines = new List<string>();
        Assert.Equal(0, machine.Import(Examples.Source(), lines.Add));
        await using var host = await TelnetServer.StartAsync(machine: machine);
        await using var client = await SignOnAsync(host, enhanced: true);

        await CommandAsync(client, "call demolib/enhdemo");
        await client.WaitForTextAsync("Enhanced Interface Demo");
        Assert.Contains("1. Red", Line(client, 7));
        Assert.Contains("4. Yellow", Line(client, 8));
        await client.TypeAsync("Ada");
        await client.PressAsync(new FunctionKey("FieldExit"));
        Assert.Equal(new Position(14, 20), client.Screen.Cursor);
        await client.TypeAsync("Leave at the door");
        await client.PressAsync(Click(7, 37));
        await client.TypeAsync("3");
        await client.PressAsync(Click(11, 22));
        await client.TypeAsync("/");
        await client.PressAsync(Click(19, 21));
        await client.TypeAsync("/");
        await client.WaitForTextAsync("Your choices");
        Assert.Equal("Your choices", Assert.Single(client.Screen.Windows).Title);
        Assert.Contains("Blue", client.Text());
        Assert.Contains("express delivery", client.Text());
        Assert.Contains("Leave at the door", client.Text());
        await client.EnterAsync();
        await client.WaitForAsync(c => c.Screen.Windows.Count == 0, "the window to go");
        await client.PressAsync(new FunctionKey("F3"));
        await client.WaitForTextAsync("IBM i Main Menu");
    }
}
