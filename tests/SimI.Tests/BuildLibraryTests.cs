namespace SimI.Tests;

/// <summary>BLDLIB: building libraries from the source folder when asked, with what it did in three spooled files.</summary>
public class BuildLibraryTests
{
    private const string Customer = """
             A          R CUSTREC
             A            CUSTNO         5P 0
             A            NAME          20A
             A          K CUSTNO
        """;

    private const string CustomerWithRegion = """
             A          R CUSTREC
             A            CUSTNO         5P 0
             A            NAME          20A
             A            REGION         2A
             A          K CUSTNO
        """;

    private const string ByName = """
             A          R CUSTREC                   PFILE(CUSTPF)
             A          K NAME
        """;

    private static (Machine Machine, string Folder) WithFolder(params (string Path, string Text)[] files)
    {
        var folder = Directory.CreateTempSubdirectory("sim-i-bldlib").FullName;
        Write(folder, files);
        var machine = Machine.Open();
        machine.SourceDir = folder;
        return (machine, folder);
    }

    private static void Write(string folder, params (string Path, string Text)[] files)
    {
        foreach (var (path, text) in files)
        {
            var full = Path.Combine(folder, path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, text);
        }
    }

    private static CommandResult Bldlib(Machine machine, string parameters = "") =>
        machine.Run($"BLDLIB {parameters}", new BatchJob("PRTUSER", CancellationToken.None));

    /// <summary>The text of the last spooled file of this name.</summary>
    private static string Listing(Machine machine, string name) => machine.Store.Spools().Last(s => s.Name == name).Text;

    private static List<string> Call(Machine machine, string program)
    {
        var job = new BatchJob("PRTUSER", CancellationToken.None);
        var result = machine.Run($"CALL {program}", job);
        Assert.True(result.Ok, result.Message);
        return [.. job.Messages];
    }

    [Fact]
    public void ItBuildsWhatsNewOrChangedAndListsWhatItDidInThreeSpooledFiles()
    {
        var (machine, folder) = WithFolder(
            ("SALES/QRPGLESRC/HELLO.rpgle", "**FREE\ndsply 'hi';\nreturn;\n"),
            ("SALES/QRPGLESRC/BROKEN.rpgle", "**FREE\ndsply 'hi'\nreturn;\n"),
            ("SALES/QRPGLESRC/C#035PURGE.rpgle", "**FREE\ndsply 'purged';\nreturn;\n"));
        using (machine)
        {
            Assert.False(machine.Store.HasLibrary("SALES"));

            var first = Bldlib(machine);
            Assert.False(first.Ok);
            Assert.Contains("2 built, 0 with warnings, 1 not built", first.Message, StringComparison.Ordinal);
            Assert.Equal(["hi"], Call(machine, "SALES/HELLO"));
            Assert.Equal(["purged"], Call(machine, "SALES/C#PURGE"));

            var built = Listing(machine, Machine.BuiltListing);
            Assert.Contains("Library SALES created.", built);
            Assert.Contains("HELLO", built);
            Assert.Contains("C#PURGE", built);
            Assert.DoesNotContain("BROKEN", built);
            var errors = Listing(machine, Machine.ErrorListing);
            Assert.Contains("BROKEN", errors);
            Assert.Contains("1 entry.", errors);
            Assert.Contains("(none)", Listing(machine, Machine.WarningListing));

            // Once more: only the member that still isn't built, and one that changed.
            Write(folder, ("SALES/QRPGLESRC/HELLO.rpgle", "**FREE\ndsply 'hello';\nreturn;\n"));
            var second = Bldlib(machine);
            Assert.Contains("1 built, 0 with warnings, 1 not built", second.Message, StringComparison.Ordinal);
            Assert.Equal(["hello"], Call(machine, "SALES/HELLO"));
            Assert.DoesNotContain("C#PURGE", Listing(machine, Machine.BuiltListing));

            // OPTION(*ALL) builds them all, SRCMBR a generic name only some.
            Assert.Contains("2 built", Bldlib(machine, "OPTION(*ALL)").Message, StringComparison.Ordinal);
            var some = Bldlib(machine, "LIB(SALES) SRCMBR(H*) OPTION(*ALL)");
            Assert.True(some.Ok, some.Message);
            Assert.Contains("1 built, 0 with warnings, 0 not built", some.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AProgramKeepsTheCopyMembersItWasCompiledWithUntilACopyMemberChangesInTheFolder()
    {
        var (machine, folder) = WithFolder(
            ("SALES/QCPYSRC/GREETING.rpgle", "**FREE\ndcl-c GREETING 'one';\n"),
            ("SALES/QRPGLESRC/HELLO.rpgle", "**FREE\n/copy QCPYSRC,GREETING\ndsply GREETING;\nreturn;\n"),
            ("SALES/QRPGLESRC/OTHER.rpgle", "**FREE\ndsply 'other';\nreturn;\n"));
        using (machine)
        {
            Assert.True(Bldlib(machine).Ok);
            Assert.Equal(["one"], Call(machine, "SALES/HELLO"));

            // The copy member changed in Sim i (as a save from the editor does): the program has what it was compiled with.
            machine.Save(new Member("SALES", "QCPYSRC", "GREETING", "RPGLEINC", "**FREE\ndcl-c GREETING 'two';\n"));
            // A machine of its own on the database has nothing parsed yet, as after a restart (not disposed: the store is shared).
            var restarted = new Machine(machine.Store);
            Assert.Equal(["one"], Call(restarted, "SALES/HELLO"));

            // BLDLIB finds the program copies a member that isn't what it was, and compiles it again.
            Write(folder, ("SALES/QCPYSRC/GREETING.rpgle", "**FREE\ndcl-c GREETING 'three';\n"));
            var built = Bldlib(machine);
            Assert.True(built.Ok, built.Message);
            Assert.Contains("1 program compiled again for a changed copy member", built.Message, StringComparison.Ordinal);
            Assert.Equal(["three"], Call(machine, "SALES/HELLO"));
            Assert.Contains("A copy member changed", Listing(machine, Machine.BuiltListing));
            Assert.DoesNotContain("OTHER", Listing(machine, Machine.BuiltListing));
        }
    }

    [Fact]
    public void TablesAreKeptUnlessTheyAreToBeMadeAgainAndThenWhatsOverThemIsMadeAgainToo()
    {
        var (machine, folder) = WithFolder(
            ("SALES/QDDSSRC/CUSTPF.pf", Customer),
            ("SALES/QDDSSRC/CUSTBYNAME.lf", ByName),
            ("SALES/QSQLSRC/BIGCUST.sql", "CREATE VIEW BIGCUST AS SELECT CUSTNO, NAME FROM CUSTPF WHERE CUSTNO > 100;\n"));
        using (machine)
        {
            var first = Bldlib(machine);
            Assert.True(first.Ok, first.Message + "\n" + Listing(machine, Machine.ErrorListing));
            var job = new BatchJob("PRTUSER", CancellationToken.None);
            Assert.True(machine.Run("RUNSQL SQL('insert into sales.custpf (custno, name) values (500, ''ACME'')')", job).Ok);

            // The physical file changed: kept as it is, with its record, and listed as a warning.
            Write(folder, ("SALES/QDDSSRC/CUSTPF.pf", CustomerWithRegion));
            var kept = Bldlib(machine);
            Assert.True(kept.Ok, kept.Message);
            Assert.Contains("1 with warnings", kept.Message, StringComparison.Ordinal);
            Assert.Contains("TABLES(*RECREATE)", Listing(machine, Machine.WarningListing));
            Assert.DoesNotContain(machine.Store.Columns("CUSTPF", "SALES"), c => c.Name.Equals("REGION", StringComparison.OrdinalIgnoreCase));
            Assert.Single(machine.Store.Select("SELECT 1 FROM sales.custpf"));

            // Made again: empty, with the new field, and the logical file and the view over it made again.
            var recreated = Bldlib(machine, "TABLES(*RECREATE)");
            Assert.True(recreated.Ok, recreated.Message);
            Assert.Contains(machine.Store.Columns("CUSTPF", "SALES"), c => c.Name.Equals("REGION", StringComparison.OrdinalIgnoreCase));
            Assert.Empty(machine.Store.Select("SELECT 1 FROM sales.custpf"));
            Assert.NotNull(machine.Store.FindObject("SALES", "CUSTBYNAME", "*FILE"));
            Assert.True(machine.Run("RUNSQL SQL('insert into sales.custpf (custno, name, region) values (501, ''BIG'', ''NW'')')", job).Ok);
            Assert.Single(machine.Store.Select("SELECT 1 FROM sales.custbyname"));
            Assert.Single(machine.Store.Select("SELECT 1 FROM sales.bigcust"));
            var built = Listing(machine, Machine.BuiltListing);
            Assert.Contains("CUSTBYNAME", built);
            Assert.Contains("BIGCUST", built);
        }
    }

    [Fact]
    public void ALibrarysInitialJsonRunsWhenBldlibMakesItAndAgainOnlyWhenAsked()
    {
        const string Initial = """{ "commands": ["CRTDTAARA DTAARA(SALES/RUNS) TYPE(*CHAR) LEN(10) VALUE('once')"] }""";
        var (machine, _) = WithFolder(
            ("SALES/initial.json", Initial),
            ("SALES/QRPGLESRC/HELLO.rpgle", "**FREE\ndsply 'hi';\nreturn;\n"),
            ("OTHER/initial.json", """{ "commands": ["CRTLIB LIB(NOTRUN)"] }"""));
        using (machine)
        {
            var built = Bldlib(machine, "LIB(SALES)");
            Assert.True(built.Ok, built.Message);
            Assert.True(machine.Store.IsInitialized("SALES"));
            Assert.Contains("initial.json run.", Listing(machine, Machine.BuiltListing));
            Assert.False(machine.Store.HasLibrary("OTHER"));

            // Not again, unless INIT(*YES): its data area is there, so then it fails, and says so.
            var quiet = Bldlib(machine, "LIB(SALES)");
            Assert.True(quiet.Ok, quiet.Message);
            Assert.DoesNotContain("initial.json", Listing(machine, Machine.BuiltListing));
            var again = Bldlib(machine, "LIB(SALES) INIT(*YES)");
            Assert.False(again.Ok);
            Assert.Contains("initial.json not finished", Listing(machine, Machine.ErrorListing));

            // INIT(*NO): a library BLDLIB makes isn't initialized.
            Assert.True(Bldlib(machine, "LIB(OTHER) INIT(*NO)").Ok);
            Assert.True(machine.Store.HasLibrary("OTHER"));
            Assert.False(machine.Store.IsInitialized("OTHER"));
            Assert.False(machine.Store.HasLibrary("NOTRUN"));
        }
    }

    private const string Helper = "**FREE\nctl-opt nomain;\ndcl-proc twice export;\n  dcl-pi *n int(10);\n    n int(10) const;\n  end-pi;\n  return n * 2;\nend-proc;\ndcl-proc show export;\n  dsply 'shown';\nend-proc;\n";
    private const string Helper2 = "**FREE\nctl-opt nomain;\ndcl-proc thrice export;\n  dcl-pi *n int(10);\n    n int(10) const;\n  end-pi;\n  return n * 3;\nend-proc;\n";
    private const string Prototypes = "dcl-pr twice int(10);\n  n int(10) const;\nend-pr;\ndcl-pr thrice int(10);\n  n int(10) const;\nend-pr;\n";

    private static void Ok(Machine machine, string command)
    {
        var result = machine.Run(command, new BatchJob("PRTUSER", CancellationToken.None));
        Assert.True(result.Ok, $"{command}: {result.Message}");
    }

    [Fact]
    public void AProgramBoundFromModulesCallsTheirProceduresAndSoDoesOneThroughABindingDirectorysModule()
    {
        using var machine = Machine.Open();
        machine.Save(new Member("QGPL", "QRPGLESRC", "HELPER", "RPGLE", Helper));
        machine.Save(new Member("QGPL", "QRPGLESRC", "HELPER2", "RPGLE", Helper2));
        machine.Save(new Member("QGPL", "QRPGLESRC", "MAIN", "RPGLE", "**FREE\n" + Prototypes + "dsply %char(twice(21));\nreturn;\n"));
        machine.Save(new Member("QGPL", "QCLSRC", "CLMAIN", "CLLE", "PGM\n  CALLPRC PRC('SHOW')\nENDPGM\n"));
        Ok(machine, "CRTRPGMOD MODULE(QGPL/HELPER) SRCFILE(QGPL/QRPGLESRC)");
        Ok(machine, "CRTRPGMOD MODULE(QGPL/HELPER2) SRCFILE(QGPL/QRPGLESRC)");
        Ok(machine, "CRTRPGMOD MODULE(QGPL/MAIN) SRCFILE(QGPL/QRPGLESRC)");
        Ok(machine, "CRTCLMOD MODULE(QGPL/CLMAIN) SRCFILE(QGPL/QCLSRC)");

        // An RPG program and a CL program, each bound with the helper module, which is no service program.
        Ok(machine, "CRTPGM PGM(QGPL/BOTH) MODULE(MAIN HELPER) ENTMOD(*FIRST)");
        Ok(machine, "CRTPGM PGM(QGPL/CLBOTH) MODULE(QGPL/CLMAIN QGPL/HELPER) ENTMOD(CLMAIN)");
        Assert.Equal(["42"], Call(machine, "BOTH"));
        Assert.Equal(["shown"], Call(machine, "CLBOTH"));
        Assert.Contains("MODULES(QGPL/HELPER)", machine.Store.FindObject("QGPL", "BOTH", "*PGM")!.Attribute);
        // Bound without the module it calls, a program isn't made.
        Assert.False(machine.Run("CRTPGM PGM(QGPL/ALONE) MODULE(MAIN)", new BatchJob("PRTUSER", CancellationToken.None)).Ok);

        // A binding directory's module entry, as an IBM i binds it by copy.
        Ok(machine, "CRTBNDDIR BNDDIR(QGPL/TOOLS)");
        Ok(machine, "ADDBNDDIRE BNDDIR(QGPL/TOOLS) OBJ((*LIBL/HELPER *MODULE))");
        machine.Save(new Member("QGPL", "QRPGLESRC", "VIADIR", "RPGLE", "**FREE\nctl-opt dftactgrp(*no) bnddir('TOOLS');\n" + Prototypes + "dsply %char(twice(5));\nreturn;\n"));
        Ok(machine, "CRTBNDRPG PGM(QGPL/VIADIR) SRCFILE(QGPL/QRPGLESRC)");
        Assert.Equal(["10"], Call(machine, "VIADIR"));

        // A service program of two modules exports the procedures of both.
        Ok(machine, "CRTSRVPGM SRVPGM(QGPL/MATHS) MODULE(HELPER HELPER2) EXPORT(*ALL)");
        machine.Save(new Member("QGPL", "QRPGLESRC", "USESRV", "RPGLE", "**FREE\nctl-opt dftactgrp(*no);\n" + Prototypes + "dsply %char(thrice(5));\nreturn;\n"));
        Ok(machine, "CRTBNDRPG PGM(QGPL/USESRV) SRCFILE(QGPL/QRPGLESRC)");
        Assert.Equal(["15"], Call(machine, "USESRV"));
    }

    /// <summary>ARCAD's metadata for a source file: .arcad/FILE/name.ext.xml in its library's folder.</summary>
    private static (string, string) Arcad(string path, string type, string? objectType, string source, string? objectAt) =>
        (path[..path.IndexOf('/')] + "/.arcad/" + path[(path.IndexOf('/') + 1)..] + ".xml",
            $"<?xml version=\"1.0\" encoding=\"UTF-8\" ?>\n<mbr_properties>\n\t<text>t</text>\n\t<type>{type}</type>\n"
            + (objectType is null ? "" : $"\t<object_type>{objectType}</object_type>\n")
            + $"\t<source_loc>{source}</source_loc>\n" + (objectAt is null ? "" : $"\t<object_loc>{objectAt}</object_loc>\n") + "</mbr_properties>\n");

    [Fact]
    public void AnArcadRepositoryIsBuiltAsArcadSaysModulesBoundIntoProgramsWithTheirObjectsInTheirLibraries()
    {
        var (machine, folder) = WithFolder(
            // A program ARCAD binds from its own module and a helper module (MAIN_RPGLE.ile).
            ("APP/QRPGLESRC/MAIN.RPGLE", "**FREE\n" + Prototypes + "dsply %char(twice(21));\nreturn;\n"),
            Arcad("APP/QRPGLESRC/MAIN.RPGLE", "RPGLE", "*PGM", "*L01", "*L01"),
            ("APP/QRPGLESRC/MAIN_RPGLE.ile", "CRTPGM PGM(&O/&N) MODULE(&O/MAIN HELPER) ENTMOD(*FIRST)\n"),
            ("APP/QMODSRC/HELPER.RPGLE", Helper),
            Arcad("APP/QMODSRC/HELPER.RPGLE", "RPGLE", "*MODULE", "*L01", "*L01"),
            // A program of modules alone, a binding directory, a data area and a job queue (which Sim i hasn't).
            ("APP/QILESRC/OTHER.ILEPGM", "     /* Source generated by ARCAD Software */\n\nCRTPGM PGM(&O/&N) MODULE(HELPER MAIN) ENTMOD(MAIN)\n"),
            Arcad("APP/QILESRC/OTHER.ILEPGM", "ILEPGM", "*PGM", "*L01", "*L01"),
            ("APP/QBNDSRC/TOOLS.BNDDIR", "CRTBNDDIR BNDDIR(&O/&N)\nADDBNDDIRE BNDDIR(&O/&N) +\n   OBJ((*LIBL/HELPER *MODULE))\n"),
            Arcad("APP/QBNDSRC/TOOLS.BNDDIR", "BNDDIR", "*BNDDIR", "*L01", "*L01"),
            ("APP/QDTASRC/NEXTNO.DTAARA", "CRTDTAARA DTAARA(&O/&N) TYPE(*CHAR) LEN(4) VALUE('0007')\n"),
            Arcad("APP/QDTASRC/NEXTNO.DTAARA", "DTAARA", "*DTAARA", "*L01", "*L02"),
            ("APP/QJOBQSRC/FAST.JOBQ", "CRTJOBQ JOBQ(&O/&N)\n"),
            Arcad("APP/QJOBQSRC/FAST.JOBQ", "JOBQ", "*JOBQ", "*L01", "*L01"),
            // A file whose source is in APP and whose table ARCAD puts in DATA.
            ("APP/QDDSSRC/CUSTPF.PF", Customer),
            Arcad("APP/QDDSSRC/CUSTPF.PF", "PF", "*FILE", "*L01", "*L02"),
            ("APP/QSQLPRC/MYPROC.SQLPRC", "CREATE PROCEDURE MYPROC () BEGIN END;\n"),
            ("DATA/QSQLSRC/STATES.TABLE", "CREATE TABLE STATES (CODE CHAR(2) NOT NULL);\n"),
            Arcad("DATA/QSQLSRC/STATES.TABLE", "TABLE", "*FILE", "*L02", "*L02"),
            // ARCAD's generation library: an older copy of a recipe, for objects in APP.
            ("GENTMP/QILESRC/OTHER.ILEPGM", "CRTPGM PGM(&O/&N) MODULE(NOSUCH)\n"),
            Arcad("GENTMP/QILESRC/OTHER.ILEPGM", "ILEPGM", "*PGM", "*L09", "*L01"));
        using (machine)
        {
            var first = Bldlib(machine);
            Assert.True(first.Ok, first.Message + "\n" + Listing(machine, Machine.ErrorListing));
            Assert.Equal(["42"], Call(machine, "APP/MAIN"));
            Assert.Equal(["42"], Call(machine, "APP/OTHER"));
            Assert.NotNull(machine.Store.FindObject("APP", "HELPER", "*MODULE"));
            Assert.NotNull(machine.Store.FindObject("APP", "MAIN", "*MODULE"));
            Assert.NotNull(machine.Store.FindObject("APP", "TOOLS", "*BNDDIR"));
            Assert.NotNull(machine.Store.FindObject("DATA", "NEXTNO", "*DTAARA"));
            Assert.NotNull(machine.Store.FindObject("DATA", "CUSTPF", "*FILE"));
            Assert.Null(machine.Store.FindObject("APP", "CUSTPF", "*FILE"));
            Assert.Single(machine.Store.Columns("STATES", "DATA"));
            Assert.False(machine.Store.HasLibrary("GENTMP"));
            var built = Listing(machine, Machine.BuiltListing);
            Assert.Contains("*L01 APP, *L02 DATA", built);
            var warnings = Listing(machine, Machine.WarningListing);
            Assert.Contains("Left out", warnings);
            Assert.Contains("*JOBQ", warnings);
            Assert.Contains("(SQLPRC): not built", warnings);

            // Nothing changed: nothing is made again.
            var second = Bldlib(machine);
            Assert.True(second.Ok, second.Message);
            Assert.StartsWith("Nothing to build", second.Message, StringComparison.Ordinal);

            // The helper module changed: it's made again, and the programs bound from it too.
            Write(folder, ("APP/QMODSRC/HELPER.RPGLE", Helper.Replace("n * 2", "n * 3")));
            var third = Bldlib(machine);
            Assert.True(third.Ok, third.Message + "\n" + Listing(machine, Machine.ErrorListing));
            Assert.Equal(["63"], Call(machine, "APP/MAIN"));
            Assert.Equal(["63"], Call(machine, "APP/OTHER"));
        }
    }

    [Fact]
    public void WithoutASourceFolderOrWithAParameterItDoesntTakeItSaysSo()
    {
        using var machine = Machine.Open();
        Assert.Contains("SIM_I_SOURCE_DIR", Bldlib(machine).Message, StringComparison.Ordinal);
        machine.SourceDir = Directory.CreateTempSubdirectory("sim-i-bldlib").FullName;
        Assert.Equal("CPD0084", Bldlib(machine, "TABLES(*PURGE)").MessageId);
        Assert.Equal("CPD0071", Bldlib(machine, "LIB(*ALL SALES)").MessageId);
        var nothing = Bldlib(machine);
        Assert.True(nothing.Ok, nothing.Message);
        Assert.StartsWith("Nothing to build", nothing.Message, StringComparison.Ordinal);
    }
}
