using System.Text;

namespace SimI.Tests;

/// <summary>Fixed-form RPG: H, F, D, C, I and O specs, and the RPG cycle.</summary>
public class FixedFormTests
{
    /// <summary>Puts text in columns: each (column, text) pair, 1-based, on a line of spaces.</summary>
    private static string Spec(char type, params (int Column, string Text)[] parts)
    {
        var line = new StringBuilder(new string(' ', 80));
        line[5] = type;
        foreach (var (column, text) in parts)
        {
            for (var i = 0; i < text.Length; i++) line[column - 1 + i] = text[i];
        }
        return line.ToString().TrimEnd();
    }

    private static string C(string op, string factor1 = "", string factor2 = "", string result = "", string length = "", string decimals = "",
        string hi = "", string lo = "", string eq = "", string condition = "", string level = "") =>
        Spec('C', (7, level), (9, condition), (12, factor1), (26, op), (36, factor2), (50, result), (64, length.PadLeft(5)), (69, decimals.PadLeft(2)),
            (71, hi), (73, lo), (75, eq));

    private static string Extended(string op, string expression, string condition = "") => Spec('C', (9, condition), (26, op), (36, expression));

    private static string D(string name, string kind, string length = "", char type = ' ', string decimals = "", string keywords = "", string from = "") =>
        Spec('D', (7, name), (24, kind), (26, from.PadLeft(7)), (33, length.PadLeft(7)), (40, type.ToString()), (41, decimals.PadLeft(2)), (44, keywords));

    private static (IReadOnlyList<string> Shown, string? Error) Run(Machine machine, string name, IEnumerable<string> lines, params string[] parameters)
    {
        var member = new Member("QGPL", "QRPGLESRC", name, "RPGLE", string.Join('\n', lines) + "\n");
        var found = machine.Save(member);
        var compiled = machine.Compile(member);
        Assert.True(compiled.Ok, $"{compiled.Message} {string.Join("; ", found.Where(d => d.Severity == Severity.Error).Select(d => $"line {d.Line}: {d.Message}"))}");
        Assert.DoesNotContain(found, d => d.Severity == Severity.Unsupported);
        var job = new BatchJob("PRTUSER", CancellationToken.None);
        var result = machine.Run($"CALL {name} ({string.Join(' ', parameters)})", job);
        return (job.Messages, result.Ok ? null : result.Message);
    }

    [Fact]
    public void CalculationsWithIndicatorsAndTheOldOperations()
    {
        using var machine = Machine.Open();
        var (shown, error) = Run(machine, "CALC",
        [
            Spec('H', (7, "DFTACTGRP(*NO)")),
            D("TOTAL", "S", "5", 'P', "0"),
            D("NAME", "S", "10", 'A', "", "INZ('ABCDEFGHIJ')"),
            D("SHORT", "S", "3", 'A'),
            D("I", "S", "3", 'P', "0"),
            D("ARR", "S", "2", 'A', "", "DIM(3) CTDATA PERRCD(3)"),
            C("Z-ADD", factor2: "99990", result: "TOTAL"),
            C("ADD", factor2: "15", result: "TOTAL", hi: "50"),
            C("DSPLY", factor1: "TOTAL"),
            C("MOVE", factor2: "NAME", result: "SHORT"),
            C("DSPLY", factor1: "SHORT"),
            C("MOVEL", factor2: "NAME", result: "SHORT"),
            C("DSPLY", factor1: "SHORT"),
            C("IFEQ", factor1: "SHORT", factor2: "'ABC'"),
            C("ANDGT", factor1: "TOTAL", factor2: "0"),
            C("DSPLY", factor1: "'both'"),
            C("ENDIF"),
            C("DO", factor1: "1", factor2: "3", result: "I"),
            C("CASEQ", factor1: "I", factor2: "2", result: "TWO"),
            C("CAS", result: "OTHER"),
            C("ENDCS"),
            C("ENDDO"),
            C("SETON", hi: "60"),
            C("DSPLY", factor1: "'sixty'", condition: "60"),
            C("DSPLY", factor1: "'not 60'", condition: "N60"),
            C("GOTO", factor2: "SKIP"),
            C("DSPLY", factor1: "'skipped'"),
            C("TAG", factor1: "SKIP"),
            C("LOOKUP", factor1: "'BB'", factor2: "ARR", eq: "70"),
            C("DSPLY", factor1: "'found BB'", condition: "70"),
            C("SETON", hi: "LR"),
            C("BEGSR", factor1: "TWO"),
            C("DSPLY", factor1: "'two'"),
            C("ENDSR"),
            C("BEGSR", factor1: "OTHER"),
            C("DSPLY", factor1: "'other'"),
            C("ENDSR"),
            "**CTDATA ARR",
            "AABBCC",
        ]);
        Assert.True(error is null, error);
        // 99990 + 15 is 100005: five digits keep 5, and HI is on for it.
        Assert.Equal(["5", "HIJ", "ABC", "both", "other", "two", "other", "sixty", "found BB"], shown);
    }

    [Fact]
    public void ANamedDataAreaDataStructureDefinedAsTheLdaIsTheJobsLocalDataArea()
    {
        using var machine = Machine.Open();
        // As menu programs keep the company in the LDA: a UDS named LDA, which *DTAARA DEFINE makes the *LDA.
        string[] Program(params string[] calculations) =>
        [
            Spec('D', (7, "LDA"), (23, "UDS")),
            D("LDACMP", "", "10", from: "1"),
            D("LDAOPT", "", "93", from: "89"),
            C("DEFINE", factor1: "*DTAARA", factor2: "*LDA", result: "LDA"),
            .. calculations,
            C("SETON", hi: "LR"),
        ];
        var job = new BatchJob("PRTUSER", CancellationToken.None);
        foreach (var (name, lines) in new[]
        {
            ("SETLDA", Program(C("MOVEL", factor2: "'ACME'", result: "LDACMP"), C("MOVEL", factor2: "'MENU'", result: "LDAOPT"), C("OUT", factor2: "LDA"))),
            ("GETLDA", Program(C("IN", factor2: "LDA"), C("DSPLY", factor1: "LDACMP"), C("DSPLY", factor1: "LDAOPT"))),
        })
        {
            var member = new Member("QGPL", "QRPGLESRC", name, "RPGLE", string.Join('\n', lines) + "\n");
            Assert.DoesNotContain(machine.Save(member), d => d.Severity is Severity.Error or Severity.Unsupported);
            Assert.True(machine.Compile(member).Ok);
            var result = machine.Run($"CALL {name}", job);
            Assert.True(result.Ok, result.Message);
        }
        Assert.Equal(["ACME", "MENU"], job.Messages);
    }

    [Fact]
    public void DivAndMvrGiveTheQuotientAndTheRemainder()
    {
        using var machine = Machine.Open();
        var (shown, error) = Run(machine, "DIVMVR",
        [
            Spec('H', (7, "DFTACTGRP(*NO)")),
            // A cursor position from an INFDS, as a menu program splits it into row and column.
            D("CURPOS", "S", "4", 'B', "0", "INZ(1554)"),
            D("BIG", "S", "15", 'P', "2", "INZ(1234567890123.45)"),
            C("DIV", factor1: "CURPOS", factor2: "256", result: "ROW", length: "3", decimals: "0"),
            C("MVR", result: "COL", length: "3", decimals: "0"),
            C("DSPLY", factor1: "ROW"),
            C("DSPLY", factor1: "COL"),
            C("DIV", factor1: "BIG", factor2: "7", result: "QUOT", length: "15", decimals: "2"),
            C("MVR", result: "REMAIN", length: "15", decimals: "2"),
            C("DSPLY", factor1: "QUOT"),
            C("DSPLY", factor1: "REMAIN"),
            C("SETON", hi: "LR"),
        ]);
        Assert.True(error is null, error);
        // 1554 is 6 * 256 + 18; the remainder is what's left after the quotient as its result field keeps it.
        Assert.Equal(["6", "18", "176366841446.20", ".05"], shown);
    }

    [Fact]
    public void SequenceNumbersCopyLinesBlankSpecsAndParameterFieldsAreAsTheCompilerTakesThem()
    {
        using var machine = Machine.Open();
        machine.Save(new Member("QGPL", "QRPGLESRC", "GREETING", "RPGLEINC", D("HELLO", "C", keywords: "'hello'") + "\n"));
        var (shown, error) = Run(machine, "SEQ",
        [
            // Anything in columns 1 to 5 is a sequence number the compiler ignores.
            "00100" + D("ONE", "DS")[5..],
            "AB\u0080  " + D("PART", "", "4", 'A')[5..],
            // A spec with nothing after its letter is empty; a directive can follow a spec letter.
            "     D",
            "     D/COPY QGPL/QRPGLESRC,GREETING",
            C("PLIST", factor1: "*ENTRY"),
            C("PARM", result: "WHEN", length: "8"),
            Extended("EVAL", "PART = 'abcd'"),
            "  10" + C("DSPLY", factor1: "PART")[4..],
            C("DSPLY", factor1: "HELLO"),
            C("DSPLY", factor1: "WHEN"),
            C("SETON", hi: "LR"),
        ], "'20261114'");
        Assert.True(error is null, error);
        Assert.Equal(["abcd", "hello", "20261114"], shown);
    }

    [Fact]
    public void AnOperationOnARecordFormatSetsItsIndicatorsFromThatOperation()
    {
        using var machine = Machine.Open();
        var job = new BatchJob("PRTUSER", CancellationToken.None);
        Assert.True(machine.Run("RUNSQL SQL('create table qgpl.line (ord char(4) not null, seq int not null, primary key (ord, seq))')", job).Ok);
        Assert.True(machine.Run("RUNSQL SQL('insert into qgpl.line values (''A'', 1), (''A'', 2), (''B'', 1)')", job).Ok);
        var (shown, error) = Run(machine, "LINES",
        [
            Spec('F', (7, "LINE"), (17, "IF"), (22, "E"), (34, "K"), (36, "DISK"), (44, "RENAME(LINE:LINEREC)")),
            D("COUNT", "S", "3", 'P', "0"),
            C("SETLL", factor1: "'A'", factor2: "LINEREC", eq: "40"),
            C("DSPLY", factor1: "'equal'", condition: "40"),
            C("READE", factor1: "'A'", factor2: "LINEREC", eq: "50"),
            C("DOWEQ", factor1: "*IN50", factor2: "*OFF"),
            C("ADD", factor2: "1", result: "COUNT"),
            C("READE", factor1: "'A'", factor2: "LINEREC", eq: "50"),
            C("ENDDO"),
            C("DSPLY", factor1: "COUNT"),
            C("SETON", hi: "LR"),
        ]);
        Assert.True(error is null, error);
        Assert.Equal(["equal", "2"], shown);
    }

    [Fact]
    public void ALabelOnEndsrIsWhereGotoEndsTheSubroutine()
    {
        using var machine = Machine.Open();
        var (shown, error) = Run(machine, "EARLY",
        [
            C("EXSR", factor2: "CHECK"),
            C("SETON", hi: "LR"),
            C("BEGSR", factor1: "CHECK"),
            C("DSPLY", factor1: "'in'"),
            C("CABEQ", factor1: "1", factor2: "1", result: "CHKEND"),
            C("DSPLY", factor1: "'skipped'"),
            C("ENDSR", factor1: "CHKEND"),
        ]);
        Assert.True(error is null, error);
        Assert.Equal(["in"], shown);
    }

    [Fact]
    public void ExternalSubfieldsAreRenamedAndAProcedureIsCalledWithoutParentheses()
    {
        using var machine = Machine.Open();
        var job = new BatchJob("PRTUSER", CancellationToken.None);
        Assert.True(machine.Run("RUNSQL SQL('create table qgpl.dc11 (compny char(3) not null, divnam char(10) not null)')", job).Ok);
        var (shown, error) = Run(machine, "EXTFLDS",
        [
            "     D DC11DS        E DS                  EXTNAME(DC11)",
            "     D  DC11CO       E                     EXTFLD(COMPNY)",
            "     D  DIVNAM       E                     INZ('North')",
            "     D QQFENV          PR            10I 0 Extproc('QqfEnvironment')",
            "     D RC              S             10I 0",
            "      * Check for web environment",
            "     C                   EVAL      DC11CO = '001'",
            "     C                   EVAL      RC = QQFENV",
            C("DSPLY", factor1: "DC11CO"),
            C("DSPLY", factor1: "DIVNAM"),
            C("DSPLY", factor1: "DC11DS"),
            C("DSPLY", factor1: "RC"),
            C("SETON", hi: "LR"),
        ]);
        Assert.Null(error);
        Assert.Equal(["001", "North", "001North", "0"], shown);
    }

    [Fact]
    public void InputSpecsRenameFieldsAndSqlRunsInFixedForm()
    {
        using var machine = Machine.Open();
        var job = new BatchJob("PRTUSER", CancellationToken.None);
        Assert.True(machine.Run("RUNSQL SQL('create table qgpl.comp (glcomp char(3) not null primary key, glname char(10) not null)')", job).Ok);
        Assert.True(machine.Run("RUNSQL SQL('insert into qgpl.comp values (''001'', ''Main'')')", job).Ok);
        var member = new Member("QGPL", "QRPGLESRC", "RENAMES", "SQLRPGLE", string.Join('\n',
        [
            Spec('F', (7, "COMP"), (17, "IF"), (22, "E"), (34, "K"), (36, "DISK"), (44, "RENAME(COMP:COMPREC)")),
            D("COUNT", "S", "5", 'P', "0"),
            Spec('I', (7, "COMPREC")),
            Spec('I', (21, "GLCOMP"), (49, "GSCOMP")),
            C("CHAIN", factor1: "'001'", factor2: "COMP"),
            C("DSPLY", factor1: "GSCOMP"),
            "     C/EXEC SQL",
            "     C+ SELECT COUNT(*) INTO :COUNT",
            "     C+   FROM COMP WHERE GLCOMP = :GSCOMP",
            "     C/END-EXEC",
            C("DSPLY", factor1: "COUNT"),
            C("SETON", hi: "LR"),
        ]) + "\n");
        var found = machine.Save(member);
        Assert.True(machine.Compile(member).Ok, string.Join("; ", found.Where(d => d.Severity == Severity.Error).Select(d => $"{d.Line}: {d.Message}")));
        var run = new BatchJob("PRTUSER", CancellationToken.None);
        Assert.True(machine.Run("CALL RENAMES", run).Ok);
        Assert.Equal(["001", "1"], run.Messages);
    }

    [Fact]
    public void FixedAndFreeFormBlocksCanCloseEachOther()
    {
        using var machine = Machine.Open();
        var (shown, error) = Run(machine, "MIXED",
        [
            D("TOTAL", "S", "5", 'P', "0"),
            D("NDX", "S", "3", 'P', "0"),
            D("BASE", "DS"),
            D("PART", "", "4", 'A'),
            D("COPY", "DS", keywords: "LIKEDS(BASE)"),
            C("DO", factor2: "3", result: "NDX"),
            "         if ndx > 1;",
            "           total += ndx;",
            "         endif;",
            "       enddo;",
            Extended("EVAL", "COPY.PART = 'abcd'"),
            C("DSPLY", factor1: "TOTAL"),
            C("DSPLY", factor1: "COPY.PART"),
            C("SETON", hi: "LR"),
        ]);
        Assert.True(error is null, error);
        Assert.Equal(["5", "abcd"], shown);
    }

    [Fact]
    public void CalculationsCanDefineFieldsAgainAndLikeSpecialWords()
    {
        using var machine = Machine.Open();
        var job = new BatchJob("PRTUSER", CancellationToken.None);
        Assert.True(machine.Run("CRTDTAARA DTAARA(QGPL/NEXTNO) TYPE(*CHAR) LEN(5) VALUE('00042')", job).Ok);
        var (shown, error) = Run(machine, "AGAIN",
        [
            D("DATA", "DS"),
            D("CODE", "", "3", 'A'),
            C("MOVE", factor2: "'ABC'", result: "CODE", length: "3"),
            C("DEFINE", factor1: "*LIKE", factor2: "*DATE", result: "TODAY"),
            C("DEFINE", factor1: "*LIKE", factor2: "*INLR", result: "FLAG"),
            C("DEFINE", factor1: "*DTAARA", factor2: "NEXTNO", result: "NEXT"),
            C("IN", factor1: "*LOCK", factor2: "*DTAARA"),
            C("Z-ADD", factor2: "20261114", result: "TODAY"),
            C("MOVE", factor2: "*ON", result: "FLAG"),
            C("DSPLY", factor1: "DATA"),
            C("DSPLY", factor1: "TODAY"),
            C("DSPLY", factor1: "NEXT"),
            C("UNLOCK", factor2: "*DTAARA"),
            C("SETON", hi: "LR"),
        ]);
        Assert.True(error is null, error);
        Assert.Equal(["ABC", "20261114", "00042"], shown.Select(x => x.TrimEnd()));
    }

    [Fact]
    public void MoveFillsWithAFigurativeConstantAndMovesIntoEveryElementOfAnArray()
    {
        using var machine = Machine.Open();
        var (shown, error) = Run(machine, "MOVEALL",
        [
            D("LM", "S", "5", ' ', "0", "DIM(3)"),
            D("CODE", "S", "4", 'A', "", "INZ('ABCD')"),
            D("NAMES", "S", "3", 'A', "", "DIM(2)"),
            D("DASHES", "S", "4", 'A'),
            D("ZEROS", "S", "2", 'A', "", "DIM(2) INZ('AB')"),
            C("Z-ADD", factor2: "7", result: "LM(2)"),
            // As BRR100 has it: *ZEROS into a whole numeric array.
            C("MOVE", factor2: "*ZEROS", result: "LM"),
            C("MOVE", factor2: "*ZEROS", result: "CODE"),
            C("MOVE", factor2: "'XY'", result: "NAMES"),
            C("MOVEL", factor2: "*ALL'-'", result: "DASHES"),
            C("MOVEA", factor2: "*ZEROS", result: "ZEROS"),
            C("MOVE", factor2: "*ON", result: "*IN50"),
            C("DSPLY", factor1: "LM(2)"),
            C("DSPLY", factor1: "CODE"),
            C("DSPLY", factor1: "NAMES(2)"),
            C("DSPLY", factor1: "DASHES"),
            C("DSPLY", factor1: "ZEROS(2)"),
            C("DSPLY", factor1: "*IN50"),
            C("SETON", hi: "LR"),
        ]);
        Assert.True(error is null, error);
        Assert.Equal(["0", "0000", " XY", "----", "00", "1"], shown.Select(x => x.TrimEnd()));
    }

    [Fact]
    public void AMoveThatFillsItsTargetDoesntReadWhatWasThere()
    {
        using var machine = Machine.Open();
        var (shown, error) = Run(machine, "FILLDS",
        [
            // As SWC1000 has it: a zoned subfield of a data structure with no INZ, so blanks, not digits.
            D("PRMIN", "DS"),
            D("DTI8N", "", "8", ' ', "0", from: "1"),
            D("DTI8A", "", "8", ' ', "", from: "1"),
            D("SHORT", "DS"),
            D("SHORTN", "", "8", ' ', "0", from: "1"),
            C("Z-ADD", factor2: "11202026", result: "DTEIN", length: "8", decimals: "0"),
            C("MOVE", factor2: "DTEIN", result: "DTI8N"),
            C("DSPLY", factor1: "DTI8A"),
            // A shorter value over blanks: what it doesn't cover is taken as zeros.
            C("MOVE", factor2: "2026", result: "SHORTN"),
            C("DSPLY", factor1: "SHORT"),
            C("SETON", hi: "LR"),
        ]);
        Assert.True(error is null, error);
        Assert.Equal(["11202026", "00002026"], shown.Select(x => x.Trim()));
    }

    [Fact]
    public void QwccvtdtConvertsADateFromOneFormatToAnotherAsSwc1000CallsIt()
    {
        using var machine = Machine.Open();
        var (shown, error) = Run(machine, "CVTDATE",
        [
            D("APIIN", "DS"),
            D("APICNT", "", "1", ' ', "", from: "1"),
            D("API6N", "", "7", ' ', "0", from: "2"),
            D("API8N", "", "8", ' ', "0", from: "1"),
            D("APIOUT", "DS", "17"),
            D("APO8N", "", "8", ' ', "0", from: "1"),
            D("APO6N", "", "7", ' ', "0", from: "2"),
            D("APO5N", "", "6", ' ', "0", from: "2"),
            D("ERRCDE", "DS"),
            D("BYTPRO", "", "4", 'B', "0", from: "1"),
            D("BYTAVA", "", "8", 'B', "0", from: "5"),
            D("EXCID", "", "15", ' ', "", from: "9"),
            // MMDDYYYY to YYYYMMDD, with the error code cleared (so a failure is an error on the call).
            C("MOVEL", factor2: "'*MDYY'", result: "FMTIN", length: "10"),
            C("MOVEL", factor2: "'*YYMD'", result: "FMTOUT", length: "10"),
            C("Z-ADD", factor2: "11202026", result: "API8N"),
            C("CLEAR", result: "ERRCDE"),
            C("CALL", factor2: "'QWCCVTDT'", lo: "40"),
            C("PARM", result: "FMTIN"),
            C("PARM", result: "APIIN"),
            C("PARM", result: "FMTOUT"),
            C("PARM", result: "APIOUT"),
            C("PARM", result: "ERRCDE"),
            C("DSPLY", factor1: "APO8N"),
            // To CYYMMDD, and to CYYDDD.
            C("MOVEL(P)", factor2: "'*YMD'", result: "FMTOUT"),
            C("CALL", factor2: "'QWCCVTDT'", lo: "40"),
            C("PARM", result: "FMTIN"),
            C("PARM", result: "APIIN"),
            C("PARM", result: "FMTOUT"),
            C("PARM", result: "APIOUT"),
            C("PARM", result: "ERRCDE"),
            C("MOVE", factor2: "APO6N", result: "SIX", length: "6", decimals: "0"),
            C("DSPLY", factor1: "SIX"),
            C("MOVEL(P)", factor2: "'*JUL'", result: "FMTOUT"),
            C("CALL", factor2: "'QWCCVTDT'", lo: "40"),
            C("PARM", result: "FMTIN"),
            C("PARM", result: "APIIN"),
            C("PARM", result: "FMTOUT"),
            C("PARM", result: "APIOUT"),
            C("PARM", result: "ERRCDE"),
            C("MOVE", factor2: "APO5N", result: "FIVE", length: "5", decimals: "0"),
            C("DSPLY", factor1: "FIVE"),
            // A date that isn't one: the call ends in error, so *IN40 is on.
            C("Z-ADD", factor2: "13452026", result: "API8N"),
            C("CALL", factor2: "'QWCCVTDT'", lo: "40"),
            C("PARM", result: "FMTIN"),
            C("PARM", result: "APIIN"),
            C("PARM", result: "FMTOUT"),
            C("PARM", result: "APIOUT"),
            C("PARM", result: "ERRCDE"),
            C("DSPLY", factor1: "*IN40"),
            C("SETON", hi: "LR"),
        ]);
        Assert.True(error is null, error);
        Assert.Equal(["20261120", "261120", "26324", "1"], shown.Select(x => x.Trim()));
    }

    [Fact]
    public void AnUnnamedProgramStatusStructureHasTheJobsUserAsBrr100ReadsIt()
    {
        using var machine = Machine.Open();
        var job = new BatchJob("PAULL", CancellationToken.None);
        Assert.True(machine.Run("RUNSQL SQL('create table qgpl.devctl (dc11id char(10) not null, dc11sl char(3) not null, primary key (dc11id))')", job).Ok);
        Assert.True(machine.Run("RUNSQL SQL('insert into qgpl.devctl values (''PAULL'', ''001'')')", job).Ok);
        var member = new Member("QGPL", "QRPGLESRC", "USERSDS", "SQLRPGLE", string.Join('\n',
        [
            Spec('H', (7, "DFTACTGRP(*NO) ACTGRP(*CALLER)")),
            Spec('F', (7, "DEVCTL"), (17, "IF"), (22, "E"), (34, "K"), (36, "DISK")),
            // As BRR100 has it: an unnamed program status structure (S in column 23), the user at 254 to 263.
            Spec('D', (23, "SDS")),
            D("SDSMSG", "", "168", ' ', "", from: "91"),
            D("SDSUSR", "", "263", ' ', "", from: "254"),
            C("MOVEL", factor2: "SDSUSR", result: "SHOWN", length: "12"),
            C("DSPLY", factor1: "SHOWN"),
            C("CHAIN", factor1: "SDSUSR", factor2: "DEVCTL", hi: "40"),
            C("MOVE", factor2: "*IN40", result: "FOUND", length: "1"),
            C("DSPLY", factor1: "FOUND"),
            C("SETON", hi: "LR"),
        ]) + "\n");
        var found = machine.Save(member);
        var compiled = machine.Compile(member);
        Assert.True(compiled.Ok, $"{compiled.Message} {string.Join("; ", found.Where(d => d.Severity == Severity.Error).Select(d => $"line {d.Line}: {d.Message}"))}");
        var result = machine.Run("CALL USERSDS", job);
        Assert.True(result.Ok, result.Message);
        Assert.Equal(["PAULL", "0"], job.Messages.Select(m => m.Trim()));
    }

    [Fact]
    public void AFigurativeConstantAsAKeyIsTheKeyFieldsZerosOrBlanks()
    {
        using var machine = Machine.Open();
        var job = new BatchJob("PRTUSER", CancellationToken.None);
        Assert.True(machine.Run("RUNSQL SQL('create table qgpl.menuhd (mhsel decimal(3, 0) not null, mhtext char(10) not null, primary key (mhsel))')", job).Ok);
        Assert.True(machine.Run("RUNSQL SQL('insert into qgpl.menuhd values (0, ''DEFAULT''), (5, ''FIVE'')')", job).Ok);
        Assert.True(machine.Run("RUNSQL SQL('create table qgpl.codes (cdkey char(2) not null, cdtext char(10) not null, primary key (cdkey))')", job).Ok);
        Assert.True(machine.Run("RUNSQL SQL('insert into qgpl.codes values (''  '', ''BLANK''), (''AA'', ''AYE'')')", job).Ok);
        var (shown, error) = Run(machine, "ZEROKEY",
        [
            Spec('F', (7, "MENUHD"), (17, "IF"), (22, "E"), (34, "K"), (36, "DISK")),
            Spec('F', (7, "CODES"), (17, "IF"), (22, "E"), (34, "K"), (36, "DISK")),
            // As BRR100 has it: the default menu heading, the one keyed zero.
            C("CHAIN", factor1: "*ZEROS", factor2: "MENUHD", hi: "97"),
            C("DSPLY", factor1: "MHTEXT"),
            C("CHAIN", factor1: "*BLANKS", factor2: "CODES", hi: "97"),
            C("DSPLY", factor1: "CDTEXT"),
            C("SETON", hi: "LR"),
        ]);
        Assert.True(error is null, error);
        Assert.Equal(["DEFAULT", "BLANK"], shown.Select(x => x.Trim()));
    }

    [Fact]
    public void AnArraySubfieldsPositionsSpanTheWholeArrayAsBrr100ReadsAMenuOption()
    {
        using var machine = Machine.Open();
        var (shown, error) = Run(machine, "MENUOPT",
        [
            // As BRR100 has them: the command line a character at a time, and a 5-digit number over 5 one-character elements.
            D("", "DS"),
            D("C1", "", "74", ' ', "", "DIM(74)", from: "1"),
            D("CMD", "", "73", ' ', "", from: "1"),
            D("", "DS"),
            D("C2", "", "5", ' ', "", "DIM(5)", from: "1"),
            D("CN", "", "5", ' ', "0", from: "1"),
            // DIM on the line after the positions, as BRR100 writes it.
            D("", "DS"),
            D("C4", "", "5", ' ', "", from: "1"),
            Spec('D', (44, "DIM(5)")),
            D("CA4", "", "5", ' ', "", from: "1"),
            C("MOVEL", factor2: "'12345'", result: "CA4"),
            C("MOVE", factor2: "C4(3)", result: "THREE", length: "1"),
            C("DSPLY", factor1: "THREE"),
            C("MOVEL", factor2: "'1000'", result: "CMD"),
            C("MOVE", factor2: "*ZEROS", result: "C2"),
            // The number's digits, right to left, into C2's last elements.
            C("Z-ADD", factor2: "4", result: "X", length: "3", decimals: "0"),
            C("Z-ADD", factor2: "5", result: "Z", length: "3", decimals: "0"),
            C("DOWGT", factor1: "X", factor2: "0"),
            C("MOVEA", factor2: "C1(X)", result: "C2(Z)"),
            C("SUB", factor2: "1", result: "X"),
            C("SUB", factor2: "1", result: "Z"),
            C("ENDDO"),
            C("DSPLY", factor1: "CN"),
            C("MOVE", factor2: "C1(2)", result: "ONE", length: "1"),
            C("DSPLY", factor1: "ONE"),
            C("SETON", hi: "LR"),
        ]);
        Assert.True(error is null, error);
        Assert.Equal(["3", "1000", "0"], shown.Select(x => x.Trim()));
    }

    [Fact]
    public void SetllsEqualIndicatorIsItsOwnWhenItNamesARecordFormatAsBrr100Does()
    {
        using var machine = Machine.Open();
        var job = new BatchJob("PAULL", CancellationToken.None);
        // Files whose record formats aren't their names, as B@41P's is B@41 and B@31P's B@31.
        foreach (var (file, format) in new[] { ("USRSECP", "USRSEC"), ("PWDSECP", "PWDSEC") })
        {
            machine.Save(new Member("QGPL", "QDDSSRC", file, "PF", $"     A          R {format}\n     A            CMDNO          5P 0\n     A            WHAT           4A\n     A          K CMDNO\n"));
            Assert.True(machine.Run($"CRTPF FILE(QGPL/{file}) SRCFILE(QGPL/QDDSSRC)", job).Ok);
        }
        Assert.True(machine.Run("RUNSQL SQL('insert into qgpl.usrsecp values (1000, ''U'')')", job).Ok);
        Assert.True(machine.Run("RUNSQL SQL('insert into qgpl.pwdsecp values (3110, ''PW'')')", job).Ok);
        var (shown, error) = Run(machine, "EQUALS",
        [
            Spec('F', (7, "USRSECP"), (17, "IF"), (22, "E"), (34, "K"), (36, "DISK")),
            Spec('F', (7, "PWDSECP"), (17, "IF"), (22, "E"), (34, "K"), (36, "DISK")),
            C("Z-ADD", factor2: "1000", result: "SEL", length: "5", decimals: "0"),
            // A match on one file sets 90 on; no match on the other, after it, sets it off again.
            C("SETLL", factor1: "SEL", factor2: "USRSEC", eq: "90"),
            C("MOVE", factor2: "*IN90", result: "FIRST", length: "1"),
            C("SETLL", factor1: "SEL", factor2: "PWDSEC", eq: "90"),
            C("MOVE", factor2: "*IN90", result: "SECOND", length: "1"),
            C("DSPLY", factor1: "FIRST"),
            C("DSPLY", factor1: "SECOND"),
            C("SETON", hi: "LR"),
        ]);
        Assert.True(error is null, error);
        Assert.Equal(["1", "0"], shown.Select(x => x.Trim()));
    }

    [Fact]
    public void TheJobDateWordsAreTodaysDate()
    {
        using var machine = Machine.Open();
        var echo = new Member("QGPL", "QRPGLESRC", "ECHODATE", "RPGLE", "**FREE\ndcl-pi *n;\n  d zoned(8 : 0);\nend-pi;\ndsply %char(d);\nreturn;\n");
        machine.Save(echo);
        Assert.True(machine.Compile(echo).Ok);
        var (shown, error) = Run(machine, "TODAY",
        [
            D("NUM", "S", "8", 'S', "0"),
            D("CHR", "S", "8", 'A'),
            D("YR", "S", "4", 'S', "0"),
            C("Z-ADD", factor2: "*DATE", result: "NUM"),
            C("MOVE", factor2: "*DATE", result: "CHR"),
            C("MOVE", factor2: "*YEAR", result: "YR"),
            C("DSPLY", factor1: "CHR"),
            C("DSPLY", factor1: "YR"),
            // As BRR100 has it: *DATE passed by PARM's factor 2.
            C("CALL", factor2: "'ECHODATE'"),
            C("PARM", factor2: "*DATE", result: "NUM"),
            C("SETON", hi: "LR"),
        ]);
        Assert.True(error is null, error);
        var today = DateTime.Now;
        Assert.Equal([today.ToString("MMddyyyy"), today.ToString("yyyy"), decimal.Parse(today.ToString("MMddyyyy")).ToString()], shown.Select(x => x.Trim()));
    }

    [Fact]
    public void FreeFormUsesKeyListsAndTheSpecialFields()
    {
        using var machine = Machine.Open();
        var job = new BatchJob("PRTUSER", CancellationToken.None);
        Assert.True(machine.Run("RUNSQL SQL('create table qgpl.price (item char(4) not null, size char(1) not null, amount decimal(7,2) not null, primary key (item, size))')", job).Ok);
        Assert.True(machine.Run("RUNSQL SQL('insert into qgpl.price values (''TEE'', ''L'', 14)')", job).Ok);
        var (shown, error) = Run(machine, "SPECIAL",
        [
            Spec('F', (7, "PRICE"), (17, "IF"), (22, "E"), (34, "K"), (36, "DISK"), (44, "RENAME(PRICE:PRICEREC)")),
            D("WHEN", "S", type: 'T', keywords: "TIMFMT(*HMS:)"),
            C("KLIST", factor1: "KEY"),
            C("KFLD", result: "ITEM"),
            C("KFLD", result: "SIZE"),
            C("Z-ADD", factor2: "0", result: "PAGE"),
            "       item = 'TEE';",
            "       size = 'L';",
            "       chain key price;",
            "       if %found(price) and udate > 0 and page = 0;",
            "         dsply %char(amount);",
            "       endif;",
            C("SETON", hi: "LR"),
        ]);
        Assert.True(error is null, error);
        Assert.Equal(["14.00"], shown);
    }

    [Fact]
    public void KeyListsChainAndEntryParameters()
    {
        using var machine = Machine.Open();
        var job = new BatchJob("PRTUSER", CancellationToken.None);
        Assert.True(machine.Run("RUNSQL SQL('create table qgpl.price (item char(4) not null, size char(1) not null, amount decimal(7,2) not null, primary key (item, size))')", job).Ok);
        Assert.True(machine.Run("RUNSQL SQL('insert into qgpl.price values (''TEE'', ''M'', 12.50), (''TEE'', ''L'', 14)')", job).Ok);
        var (shown, error) = Run(machine, "PRICE",
        [
            Spec('F', (7, "PRICE"), (17, "IF"), (22, "E"), (34, "K"), (36, "DISK"), (44, "RENAME(PRICE:PRICEREC)")),
            D("WANT", "S", "1", 'A'),
            C("PLIST", factor1: "*ENTRY"),
            C("PARM", result: "WANT"),
            C("KLIST", factor1: "KEY"),
            C("KFLD", result: "ITEM"),
            C("KFLD", result: "SIZE"),
            C("MOVEL(P)", factor2: "'TEE'", result: "ITEM"),
            C("MOVE", factor2: "WANT", result: "SIZE"),
            C("CHAIN", factor1: "KEY", factor2: "PRICE", hi: "90"),
            C("DSPLY", factor1: "'none'", condition: "90"),
            Extended("EVAL", "*IN91 = NOT *IN90"),
            C("DSPLY", factor1: "AMOUNT", condition: "91"),
            C("SETON", hi: "LR"),
        ], "'L'");
        Assert.True(error is null, error);
        Assert.Equal(["14.00"], shown);
    }

    [Fact]
    public void TheCycleReadsThePrimaryFileWithControlBreaksAndPrintsTotals()
    {
        using var machine = Machine.Open();
        var job = new BatchJob("PRTUSER", CancellationToken.None);
        Assert.True(machine.Run("RUNSQL SQL('create table qgpl.sale (region char(2) not null, item char(6) not null, amount decimal(5,0) not null, primary key (region, item))')", job).Ok);
        Assert.True(machine.Run("RUNSQL SQL('insert into qgpl.sale values (''NE'', ''A1'', 10), (''NE'', ''B2'', 5), (''SW'', ''C3'', 7)')", job).Ok);
        var (_, error) = Run(machine, "SALES",
        [
            Spec('F', (7, "SALE"), (17, "IP"), (22, "E"), (34, "K"), (36, "DISK"), (44, "RENAME(SALE:SALEREC)")),
            Spec('F', (7, "QPRINT"), (17, "O"), (22, "F"), (23, "  132"), (36, "PRINTER")),
            D("REGTOT", "S", "7", 'P', "0"),
            D("GRAND", "S", "7", 'P', "0"),
            Spec('I', (7, "SALEREC"), (21, "01")),
            Spec('I', (21, "REGION"), (63, "L1")),
            C("ADD", factor2: "AMOUNT", result: "REGTOT", condition: "01"),
            C("ADD", factor2: "REGTOT", result: "GRAND", level: "L1"),
            Spec('O', (7, "QPRINT"), (17, "H"), (21, "1P")),
            Spec('O', (53, "'SALES BY REGION'")),
            Spec('O', (7, "QPRINT"), (17, "D"), (21, "01")),
            Spec('O', (30, "REGION"), (47, "    5")),
            Spec('O', (30, "ITEM"), (47, "   15")),
            Spec('O', (30, "AMOUNT"), (44, "Z"), (47, "   25")),
            Spec('O', (7, "QPRINT"), (17, "T"), (21, "L1")),
            Spec('O', (30, "REGTOT"), (44, "Z"), (45, "B"), (47, "   25")),
            Spec('O', (53, "'REGION TOTAL'")),
            Spec('O', (7, "QPRINT"), (17, "T"), (21, "LR")),
            Spec('O', (30, "GRAND"), (44, "Z"), (47, "   25")),
            Spec('O', (53, "'GRAND TOTAL'")),
        ]);
        Assert.True(error is null, error);
        var spool = Assert.Single(machine.Store.Spools());
        var lines = spool.Text.Split('\n').Where(l => l.Trim().Length > 0).Select(l => l.TrimEnd()).ToList();
        Assert.Equal(
        [
            // Each field ends at its end position: REGION at 5, ITEM at 15, AMOUNT (edited) at 25; a constant follows the field before it.
            "SALES BY REGION",
            "   NE    A1            10",
            "   NE    B2             5",
            "                       15REGION TOTAL",
            "   SW    C3             7",
            "                        7REGION TOTAL",
            "                       22GRAND TOTAL",
        ], lines);
    }
}
