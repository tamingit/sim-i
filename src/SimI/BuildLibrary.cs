// BLDLIB: builds libraries from the source folder (SIM_I_SOURCE_DIR), as Sim i used to at each start. There's no IBM i
// command like it: on an IBM i a change management tool (ARCAD, or IBM's Better Object Builder) builds from source.
//
//   BLDLIB LIB(*ALL | name ...)       the libraries: their folders under the source folder
//          SRCFILE(*ALL | name)       only this source file's members
//          SRCMBR(*ALL | name | gen*) only this member, or the members whose names start so
//          OPTION(*CHANGED | *ALL)    members new or changed since they were built, or every one
//          INIT(*NEW | *YES | *NO)    a library's initial.json: when it hasn't run (a library BLDLIB makes), again, or not
//          TABLES(*KEEP | *RECREATE)  a database file or script whose table is there: kept as it is, or dropped and made
//                                     again, empty (with the logical files, views and indexes over it); a data area too
//          ARCAD(*YES | *NO)          a library with ARCAD's metadata (.arcad) is built as ARCAD builds it (see Arcad.cs):
//                                     modules and programs as it says, into the libraries it says, then the objects its
//                                     generated CL makes (programs bound from modules, service programs, binding
//                                     directories, data areas); *NO builds each member as its type has it
//
// Members are saved and built in the order they depend on each other, as at a start: copy members, tables, files,
// service programs, programs, CL. A program keeps the copy members it was compiled with, so a copy member that changed
// has every program that copies it compiled again too, wherever it is. What happened goes to three spooled files:
// QPBLDOK (built without problems), QPBLDWRN (built, with warnings) and QPBLDERR (not built).

using System.Text.RegularExpressions;
using SimI.Rpg;

namespace SimI;

public sealed partial class Machine
{
    /// <summary>The source folder BLDLIB builds from (SIM_I_SOURCE_DIR, --source-dir), or null when Sim i has none.</summary>
    public string? SourceDir { get; set; }

    /// <summary>One BLDLIB at a time: a build keeps what it looked up for the build's length.</summary>
    private readonly Lock _buildingLibraries = new();

    /// <summary>The spooled files BLDLIB lists what it did in: built, built with warnings, not built.</summary>
    public const string BuiltListing = "QPBLDOK", WarningListing = "QPBLDWRN", ErrorListing = "QPBLDERR";

    [GeneratedRegex(@"^\s*CREATE\s+(?:OR\s+REPLACE\s+)?(?:TABLE|VIEW|INDEX|UNIQUE\s+INDEX)\s+(?:IF\s+NOT\s+EXISTS\s+)?(?:""?([\w#$@]+)""?\s*[./]\s*)?""?([\w#$@]+)""?",
        RegexOptions.IgnoreCase)]
    private static partial Regex ScriptCreation();

    /// <summary>The tables, views and indexes a script makes: their library (null when it doesn't say) and name.</summary>
    private static IEnumerable<(string? Library, string Name)> ScriptCreates(string source) =>
        SqlTranslator.SplitScript(source).Select(s => ScriptCreation().Match(s.Text)).Where(m => m.Success)
            .Select(m => (m.Groups[1].Success ? m.Groups[1].Value.ToUpperInvariant() : null, m.Groups[2].Value.ToUpperInvariant()));

    private CommandResult RunBuildLibrary(ClCommand command, IJobHost host)
    {
        CommandResult Fail(string message, string id = "CPF9898") => new(false, message, MessageId: id);
        if (SourceDir is not { } root || !Directory.Exists(root))
            return Fail("Sim i has no source folder to build from: SIM_I_SOURCE_DIR (or --source-dir) names it.");
        string Special(string keyword, string fallback) => (command.Value(keyword, -1) ?? fallback).Trim().ToUpperInvariant();
        var libraries = ClCommand.Values(command.Value("LIB", 0) ?? "*ALL").Select(v => NameFromPath(v.Text)).ToList();
        var sourceFile = Special("SRCFILE", "*ALL");
        var memberName = Special("SRCMBR", "*ALL");
        var option = Special("OPTION", "*CHANGED");
        var init = Special("INIT", "*NEW");
        var tables = Special("TABLES", "*KEEP");
        var arcad = Special("ARCAD", "*YES");
        if (libraries.Count == 0 || libraries.Contains("*ALL") && libraries.Count > 1 || libraries.Any(l => l != "*ALL" && !Store.IsLibraryName(l)))
            return Fail($"LIB({string.Join(' ', libraries)}) isn't *ALL or a list of library names.", "CPD0071");
        if (sourceFile != "*ALL" && !IsName(sourceFile)) return Fail($"SRCFILE({sourceFile}) isn't *ALL or a source file's name.", "CPD0071");
        if (memberName != "*ALL" && !IsName(memberName.TrimEnd('*'))) return Fail($"SRCMBR({memberName}) isn't *ALL, a member's name or a generic name.", "CPD0071");
        if (option is not ("*CHANGED" or "*ALL")) return Fail($"OPTION({option}) isn't *CHANGED or *ALL.", "CPD0084");
        if (init is not ("*NEW" or "*YES" or "*NO")) return Fail($"INIT({init}) isn't *NEW, *YES or *NO.", "CPD0084");
        if (tables is not ("*KEEP" or "*RECREATE")) return Fail($"TABLES({tables}) isn't *KEEP or *RECREATE.", "CPD0084");
        if (arcad is not ("*YES" or "*NO")) return Fail($"ARCAD({arcad}) isn't *YES or *NO.", "CPD0084");
        if (!_buildingLibraries.TryEnter()) return Fail("BLDLIB is already running: try again when it has ended.", "CPF9898");
        try
        {
            var asked = $"BLDLIB LIB({string.Join(' ', libraries)}) SRCFILE({sourceFile}) SRCMBR({memberName}) OPTION({option}) INIT({init}) TABLES({tables}) ARCAD({arcad})";
            return BuildLibraries(root, new BuildScope(libraries, sourceFile, memberName), option == "*ALL", init, tables == "*RECREATE", arcad == "*YES", asked, host);
        }
        finally
        {
            _buildingLibraries.Exit();
        }
    }

    /// <summary>What BLDLIB builds: its libraries (or *ALL), source file and member (or *ALL, or a generic name).</summary>
    private sealed record BuildScope(IReadOnlyList<string> Libraries, string SourceFile, string Member)
    {
        public bool Library(string library) => Libraries.Contains("*ALL") || Libraries.Contains(library);

        public bool Has(Member member) => Has(member.Library, member.File, member.Name);

        public bool Has(string library, string file, string name) =>
            Library(library)
            && (SourceFile == "*ALL" || file == SourceFile)
            && (Member == "*ALL" || (Member.EndsWith('*') ? name.StartsWith(Member[..^1], StringComparison.Ordinal) : name == Member));
    }

    private CommandResult BuildLibraries(string root, BuildScope scope, bool all, string init, bool recreate, bool useArcad, string asked, IJobHost host)
    {
        var listing = new BuildListing(asked, host.User);
        void Log(string line) => Progress($"bldlib: {line}");
        Log(asked);
        var recompiled = 0;
        try
        {
            // ARCAD's metadata, where there is some: where each member's object goes and what it is, and its generated CL.
            var arcad = useArcad ? ArcadProject.Read(root) : null;
            // ARCAD's work library for generating objects is left out, unless it's named: its copies are older.
            var leftOut = arcad is null || !scope.Libraries.Contains("*ALL") ? [] : arcad.GenerationLibraries;
            foreach (var library in leftOut.Order(StringComparer.Ordinal))
                listing.Warning(library, "", "", "*LIB", $"Left out: ARCAD generates objects for other libraries in {library}, which have newer copies of what it holds. LIB({library}) builds it.", counted: false);
            if (arcad is not null)
                listing.Built("", "", "", "ARCAD", $"ARCAD's locations: {string.Join(", ", arcad.Locations.OrderBy(l => l.Key, StringComparer.Ordinal).Select(l => $"{l.Key} {l.Value}"))}.", counted: false);
            var sources = SourceFolder(root).Where(s => !leftOut.Contains(s.Library) && (s.Member is { } m ? scope.Has(m) : scope.Library(s.Library))).ToList();
            foreach (var problem in sources.Where(s => s.Member is null))
                listing.Error(problem.Library, "", "", "", $"{problem.RelativePath} skipped: {problem.Problem}");
            // Where each member's object goes, and what it is, when ARCAD says.
            var targets = new Dictionary<(string, string, string), BuildTarget>();
            if (arcad is not null)
            {
                foreach (var source in sources)
                {
                    if (source.Member is { } m && arcad.Target(m, source.RelativePath) is { } target) targets[(m.Library, m.File, m.Name)] = target;
                }
            }
            BuildTarget? TargetOf(Member m) => targets.GetValueOrDefault((m.Library, m.File, m.Name));
            var recipes = arcad is null ? [] : arcad.Recipes.Where(r => !leftOut.Contains(r.SourceLibrary) && scope.Has(r.SourceLibrary, r.SourceFile, r.Name)).ToList();
            NotBuilt(root, scope, leftOut, listing);

            // The libraries: each a member's, and each folder's with an initial.json.
            var initial = Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal)
                .Select(folder => (Library: NameFromPath(Path.GetFileName(folder)), Folder: folder,
                    File: Directory.EnumerateFiles(folder).FirstOrDefault(f => Path.GetFileName(f).Equals(InitialFile, StringComparison.OrdinalIgnoreCase))))
                .Where(f => f.File is not null && Store.IsLibraryName(f.Library) && scope.Library(f.Library))
                .ToList();
            foreach (var library in sources.Where(s => s.Member is not null).Select(s => s.Library).Concat(initial.Select(i => i.Library))
                .Concat(targets.Values.Select(t => t.Library)).Concat(recipes.Select(r => r.Library)).Distinct().Order(StringComparer.Ordinal))
            {
                if (!Store.CreateLibrary(library)) continue;
                listing.Built(library, "", "", "*LIB", $"Library {library} created.", counted: false);
                Log($"library {library} created");
            }

            // The members to build. A database file or script that's there as it is in the folder is built again
            // only when its table is to be made again: building it would fail, or fill its table twice.
            var members = new List<Member>();
            foreach (var member in sources.Select(s => s.Member).OfType<Member>())
            {
                var database = member.Type is "PF" or "LF" or "SQL";
                var library = TargetOf(member)?.Library;
                if (all ? !database || recreate || !UpToDate(member, library) : !UpToDate(member, library)) members.Add(member);
            }
            if (recreate) DropForRebuild(members, listing, Log, TargetOf);

            // Every member is saved before anything is built, so what a program copies is the member as it is now.
            foreach (var member in members.Where(m => Store.FindMember(m.Library, m.File, m.Name) != m)) Store.SaveMember(member, []);
            var stale = CopiedFrom(members);

            // ARCAD's data areas, data queues and binding directories, before the programs that use them.
            var rebuilt = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            RunRecipes(recipes.Where(r => r.Phase == 0), all, recreate, rebuilt, listing, host, Log);
            void Progressed(BuiltMember one)
            {
                host.Cancelled.ThrowIfCancellationRequested();
                Log($"{one.Member} {one.Member.Type}: {one.Result.Message}");
            }
            var built = Build(members, progress: Progressed, target: TargetOf);
            // A script that couldn't find a table a file built after it makes (a view over a physical file) is run once more.
            var again = built.Where(b => b.Member.Type == "SQL" && !b.Result.Ok
                && (b.Result.Message.Contains("no such table", StringComparison.OrdinalIgnoreCase) || b.Result.Message.Contains("does not exist", StringComparison.OrdinalIgnoreCase))).ToList();
            if (again.Count > 0)
            {
                var retried = Build(again.Select(b => b.Member), target: TargetOf).ToDictionary(b => b.Member);
                built = [.. built.Select(b => retried.GetValueOrDefault(b.Member, b))];
            }
            // The modules made: the programs and service programs bound from them are made again.
            foreach (var one in built.Where(b => b.Result.Ok && TargetOf(b.Member)?.ObjectType == "*MODULE")) rebuilt.Add(one.Member.Name);
            // Then ARCAD's service programs, then its programs bound from modules.
            RunRecipes(recipes.Where(r => r.Phase == 1), all, recreate, rebuilt, listing, host, Log);
            RunRecipes(recipes.Where(r => r.Phase == 2), all, recreate, rebuilt, listing, host, Log);
            // A program that couldn't be made for want of a service program one of those made is made once more.
            var waiting = built.Where(b => !b.Result.Ok && (b.Result.MessageId == "CPF5D04" || b.Result.Message.Contains("no service program exports", StringComparison.Ordinal))).ToList();
            if (waiting.Count > 0)
            {
                var retried = Build(waiting.Select(b => b.Member), progress: Progressed, target: TargetOf).ToDictionary(b => b.Member);
                built = [.. built.Select(b => retried.GetValueOrDefault(b.Member, b))];
            }
            foreach (var one in built)
            {
                // A file that's there already, made from the same DDS (a copy of the member in another source file, as
                // QDDSSRCPF has of QDDSSRCF): there's nothing to do. One made from other DDS is kept, and said so.
                if (one.Member.Type is "PF" or "LF" && !one.Result.Ok && one.Result.Message.Contains("already exists", StringComparison.Ordinal)
                    && Store.FindObject(TargetOf(one.Member)?.Library ?? one.Member.Library, one.Member.Name, "*FILE") is { } file)
                {
                    if (file.Source == one.Member.Source)
                    {
                        listing.Built(file.Library, one.Member.File, one.Member.Name, one.Member.Type, $"File {file.Name} in {file.Library} is made from this DDS already: nothing to do.", counted: false);
                        continue;
                    }
                    if (!recreate)
                    {
                        listing.Warning(file.Library, one.Member.File, one.Member.Name, one.Member.Type,
                            $"File {file.Name} in {file.Library} is there, made from other DDS (another member of that name, or this one before it changed): kept as it is. TABLES(*RECREATE) makes it again from this one.");
                        continue;
                    }
                }
                listing.Add(one, recreate ? null : KeptHint(one), TargetOf(one.Member) is { ObjectType: "*MODULE" } ? "*MODULE" : null);
            }

            // The programs that copy a member that changed, compiled again from the source they were compiled from.
            foreach (var o in stale)
            {
                host.Cancelled.ThrowIfCancellationRequested();
                var member = Store.FindMember(o.Library, null, o.Name) is { } found && found.Source == o.Source ? found
                    : new Member(o.Library, "", o.Name, o.Kind, o.Source, o.StreamFile);
                var attributes = o.Attribute.Split(' ', 2) is [_, var rest] ? Regex.Replace(rest, @"\s*\bSRCSTMF\([^)]*\)", "").Trim() : "";
                var diagnostics = Check(member.Type, member.Name, member.Source, member.Library, member.Path);
                var result = Compile(member, o.Library, o.Name, host.User, o.Type, attributes);
                Log($"{o.Library}/{o.Name} {o.Type} (a copy member changed): {result.Message}");
                listing.Add(new BuiltMember(member, diagnostics, result with { Message = $"A copy member changed: {result.Message}" }), null, o.Type);
                recompiled++;
            }

            // initial.json: a library's that hasn't run (one BLDLIB just made), or (INIT(*YES)) every one's again.
            foreach (var (library, folder, file) in initial)
            {
                if (init == "*NO" || init == "*NEW" && Store.IsInitialized(library)) continue;
                host.Cancelled.ThrowIfCancellationRequested();
                var said = new List<string>();
                var problem = InitializeLibrary(library, folder, file!, host.User, line =>
                {
                    said.Add(line);
                    Log(line);
                });
                if (problem is null)
                {
                    Store.MarkInitialized(library);
                    listing.Built(library, "", InitialFile, "", $"{InitialFile} run.", said);
                }
                else listing.Error(library, "", InitialFile, "", $"{InitialFile} not finished: {problem}", said);
            }
        }
        catch (OperationCanceledException)
        {
            listing.Error("", "", "", "", "Ended early: the job was ended.");
        }
        var (ok, warnings, errors) = listing.Counts;
        var spooled = listing.Spool(Store);
        var summary = ok + warnings + errors == 0 ? "Nothing to build: every member is as it is in the source folder." : $"{ok} built, {warnings} with warnings, {errors} not built"
            + (recompiled > 0 ? $"; {recompiled} program{(recompiled == 1 ? "" : "s")} compiled again for a changed copy member" : "") + ".";
        var message = $"{summary} Spooled files {BuiltListing} ({spooled[0]}), {WarningListing} ({spooled[1]}) and {ErrorListing} ({spooled[2]}) list it.";
        Log(message);
        return errors == 0 ? new CommandResult(true, message) : new CommandResult(false, message, MessageId: "CPF9898");
    }

    /// <summary>
    /// What a database file or script that wasn't built because its table is there says, as a warning: it's kept,
    /// and TABLES(*RECREATE) makes it again. Null for anything else.
    /// </summary>
    private static string? KeptHint(BuiltMember built) =>
        built.Member.Type is "PF" or "LF" or "SQL" && !built.Result.Ok && built.Result.Message.Contains("already exists", StringComparison.OrdinalIgnoreCase)
            ? "Kept as it is: TABLES(*RECREATE) drops it and makes it again, empty."
            : null;

    /// <summary>
    /// Drops what the database files and scripts being built make (their tables, views and indexes), so they're made
    /// again. What was over one of them (a logical file, a view or an index another script makes) goes with it, so the
    /// member that makes it is built too; a view nothing in the source makes is listed as gone.
    /// </summary>
    private void DropForRebuild(List<Member> members, BuildListing listing, Action<string> log, Func<Member, BuildTarget?> target)
    {
        // The scripts that make each table, view or index, by library and name: looked at only when something's over a table.
        Dictionary<(string, string), Member>? makers = null;
        Member? MadeBy(string library, string name)
        {
            makers ??= Store.Members().Where(m => m.Type == "SQL")
                .SelectMany(m => ScriptCreates(m.Source).Select(c => (Key: (c.Library ?? m.Library, c.Name), Member: m)))
                .GroupBy(c => c.Key).ToDictionary(g => g.Key, g => g.First().Member);
            return Store.FindObject(library, name, "*FILE") is { Kind: "LF" } && Store.FindMember(library, null, name) is { Type: "LF" } lf ? lf
                : makers.GetValueOrDefault((library, name));
        }
        var dropped = new HashSet<(string, string)>();
        for (var i = 0; i < members.Count; i++)
        {
            var member = members[i];
            // In the library it's built in: the member's, unless ARCAD says another.
            var at = target(member)?.Library ?? member.Library;
            List<(string Library, string Name)> made = member.Type is "PF" or "LF" ? [(at, member.Name)]
                : member.Type == "SQL" ? [.. ScriptCreates(member.Source).Select(c => (c.Library ?? at, c.Name))]
                : [];
            foreach (var (library, name) in made)
            {
                if (!dropped.Add((library, name)) || !Store.HasLibrary(library)) continue;
                foreach (var (overLibrary, over) in Over(library, name))
                {
                    if (!dropped.Add((overLibrary, over))) continue;
                    if (MadeBy(overLibrary, over) is { } maker)
                    {
                        DropFile(overLibrary, over);
                        if (!members.Contains(maker)) members.Add(maker);
                    }
                    else listing.Warning(overLibrary, "", over, "", $"Dropped with {library}/{name}, which it was over: nothing in the source folder makes it again.");
                }
                if (Store.FindObject(library, name, "*FILE") is null && Store.TableLibrary(name, library) != library && Store.IndexLibrary(name, library) != library) continue;
                DropFile(library, name);
                log($"{library}/{name} dropped, to be made again");
            }
        }
    }

    /// <summary>
    /// Runs ARCAD's generated CL for objects: each recipe that's new or changed, or (for a program or service program)
    /// whose modules were just made again; with OPTION(*ALL), each one. A data area or data queue that's there is kept,
    /// as a table is, unless TABLES(*RECREATE); a binding directory is made again. A module a program is bound from that
    /// isn't there yet is made from its member, as ARCAD would have. A command Sim i doesn't have (CRTJOBQ) is a warning.
    /// </summary>
    private void RunRecipes(IEnumerable<ArcadRecipe> recipes, bool all, bool recreate, HashSet<string> rebuilt, BuildListing listing, IJobHost host, Action<string> log)
    {
        foreach (var recipe in recipes)
        {
            host.Cancelled.ThrowIfCancellationRequested();
            var text = recipe.Commands(recipe.Text);
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..16];
            var type = recipe.ObjectType;
            var kept = type is "*PGM" or "*SRVPGM" or "*BNDDIR" or "*DTAARA" ? Store.FindObject(recipe.Library, recipe.Name, type) : null;
            // Objects Sim i keeps (a data queue isn't one): a recipe that made one that's gone is run again.
            var stored = type is "*PGM" or "*SRVPGM" or "*BNDDIR" or "*DTAARA";
            var data = type is "*DTAARA" or "*DTAQ";
            if (data && !recreate && (kept is not null || !stored && Store.RecipeHash(recipe.Library, recipe.Name, type) is not null)) continue;
            if (!all && !(data && recreate) && Store.RecipeHash(recipe.Library, recipe.Name, type) == hash && (kept is not null || !stored)
                && !recipe.Modules.Any(m => rebuilt.Contains(m.Name))) continue;
            if (kept is not null && type is "*BNDDIR" or "*DTAARA") Store.DeleteObject(kept);
            var said = new List<string>();
            // The modules a program is bound from: one that isn't there is made from its member.
            foreach (var (library, name) in recipe.Modules)
            {
                if (Store.FindObject(library, name, "*MODULE", recipe.Library) is not null) continue;
                if (Store.FindMember(library, null, name, recipe.Library) is not { Type: "RPGLE" or "SQLRPGLE" or "CLLE" } member) continue;
                var made = Compile(member, library ?? recipe.Library, name, host.User, "*MODULE");
                said.Add($"module {name}: {made.Message}");
            }
            var ok = true;
            var missing = false;
            foreach (var (_, command) in Cl.ClSource.Commands(text))
            {
                var result = Run(command, host);
                var first = command.Split(' ', 2)[0];
                if (result.Ok)
                {
                    if (result.Message.Length > 0) said.Add(result.Message);
                    continue;
                }
                ok = false;
                missing |= !result.Known;
                said.Add($"{first}: {result.Message}");
            }
            log($"{recipe.RelativePath} ({type} {recipe.Library}/{recipe.Name}): {(ok ? "made" : "not made")}");
            var what = said.Count > 0 ? said[^1] : $"{type} {recipe.Name} made.";
            var more = said.Count > 1 ? said[..^1] : null;
            if (ok)
            {
                Store.SaveRecipeHash(recipe.Library, recipe.Name, type, hash);
                if (type is "*PGM" or "*SRVPGM") rebuilt.Add(recipe.Name);
                listing.Built(recipe.Library, recipe.SourceFile, recipe.Name, type, what, more);
            }
            else if (missing && !stored)
            {
                // A work management object (a job queue, a subsystem): Sim i doesn't have them. Not tried again until its CL changes.
                Store.SaveRecipeHash(recipe.Library, recipe.Name, type, hash);
                listing.Warning(recipe.Library, recipe.SourceFile, recipe.Name, type, $"Sim i doesn't have {type} objects: {recipe.RelativePath} wasn't run. {what}");
            }
            else listing.Error(recipe.Library, recipe.SourceFile, recipe.Name, type, $"{recipe.RelativePath}: {what}", more);
        }
    }

    /// <summary>Lists, as warnings, the kinds of source file in the libraries being built that Sim i doesn't build (SQL procedures, panel groups ...).</summary>
    private static void NotBuilt(string root, BuildScope scope, IReadOnlySet<string> leftOut, BuildListing listing)
    {
        if (scope.SourceFile != "*ALL" || scope.Member != "*ALL") return;
        var recipes = new HashSet<string>(["ILE", "ILEPGM", "ILESRVPGM", "BNDDIR", "DTAARA", "DTAQ", "JOBD", "JOBQ", "OUTQ", "MSGQ", "SBSD", "CLS", "JSON", "MD"], StringComparer.OrdinalIgnoreCase);
        foreach (var folder in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            var library = NameFromPath(Path.GetFileName(folder));
            if (!scope.Library(library) || leftOut.Contains(library)) continue;
            var counts = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Where(f => !Path.GetRelativePath(folder, f).Split(Path.DirectorySeparatorChar).Any(p => p.StartsWith('.')))
                .Select(f => Path.GetExtension(f).TrimStart('.').ToUpperInvariant())
                .Where(e => e.Length > 0 && TypeForExtension(e) is null && !recipes.Contains(e))
                .GroupBy(e => e).OrderByDescending(g => g.Count()).ThenBy(g => g.Key, StringComparer.Ordinal);
            foreach (var kind in counts)
                listing.Warning(library, "", "", "." + kind.Key, $"{kind.Count()} file{(kind.Count() == 1 ? "" : "s")} of a kind Sim i doesn't build ({kind.Key}): not built.", counted: false);
        }
    }

    /// <summary>The views (logical files among them) and indexes over a table or view, and what's over those, as library and name.</summary>
    private List<(string Library, string Name)> Over(string library, string name)
    {
        var found = new List<(string, string)>();
        var looking = new Queue<(string, string)>([(library, name)]);
        while (looking.TryDequeue(out var next))
        {
            var (l, n) = next;
            var rows = Store.Select("""
                SELECT dn.nspname::text, dc.relname::text FROM pg_depend d
                JOIN pg_rewrite r ON r.oid = d.objid JOIN pg_class dc ON dc.oid = r.ev_class JOIN pg_namespace dn ON dn.oid = dc.relnamespace
                JOIN pg_class c ON c.oid = d.refobjid JOIN pg_namespace cn ON cn.oid = c.relnamespace
                WHERE cn.nspname = @s AND lower(c.relname) = lower(@t) AND dc.oid <> c.oid
                UNION
                SELECT n.nspname::text, ic.relname::text FROM pg_index i
                JOIN pg_class ic ON ic.oid = i.indexrelid JOIN pg_namespace n ON n.oid = ic.relnamespace
                JOIN pg_class c ON c.oid = i.indrelid JOIN pg_namespace cn ON cn.oid = c.relnamespace
                WHERE cn.nspname = @s AND lower(c.relname) = lower(@t)
                  AND NOT EXISTS (SELECT 1 FROM pg_constraint k WHERE k.conindid = i.indexrelid) AND lower(ic.relname) <> (lower(@t) || '_qk')
                """, ("s", Store.Schema(l).Trim('"')), ("t", n));
            foreach (var row in rows)
            {
                var over = (((string)row[0]!).ToUpperInvariant(), ((string)row[1]!).ToUpperInvariant());
                if (found.Contains(over) || !Store.HasLibrary(over.Item1)) continue;
                found.Add(over);
                looking.Enqueue(over);
            }
        }
        return found;
    }

    /// <summary>
    /// The RPG programs, service programs and modules that copy a member that changed, other than those the members
    /// being built make: one that kept its copy members, when one of them isn't what it was; one compiled before Sim i
    /// kept them, when it copies one of <paramref name="members"/>. Modules first, then service programs, then programs.
    /// </summary>
    private List<StoredObject> CopiedFrom(IReadOnlyList<Member> members)
    {
        var building = members.Where(m => m.Type is "RPGLE" or "SQLRPGLE").Select(m => (m.Library, m.Name)).ToHashSet();
        var changed = members.Select(m => (m.Library, m.File, m.Name)).ToHashSet();
        var stale = new List<StoredObject>();
        foreach (var type in new[] { "*MODULE", "*SRVPGM", "*PGM" })
        {
            foreach (var o in Store.Objects(type))
            {
                if (o.Kind is not ("RPGLE" or "SQLRPGLE") || building.Contains((o.Library, o.Name))) continue;
                var kept = Store.Copies(o.Library, o.Name, o.Type);
                if (kept.Count > 0 ? kept.Any(c => !KeptAsItIs(o, c.Key, c.Value)) : CopiesAny(o, changed)) stale.Add(o);
            }
        }
        return stale;
    }

    /// <summary>Whether what a /COPY or /INCLUDE an object was compiled with brought in is what it brings in now.</summary>
    private bool KeptAsItIs(StoredObject o, string include, string kept)
    {
        if (include.IndexOf('|') is var bar and >= 0)
        {
            var from = include[..bar];
            var directory = o.StreamFile is { } stream ? FolderOf(stream) : "/";
            return ReadStream(include[(bar + 1)..], from.Length > 0 ? from : directory) is { } now && $"{now.Path}\n{now.Text}" == kept;
        }
        var parts = include.Split('/');
        return parts.Length == 3 && Store.FindMember(parts[0].Length > 0 ? parts[0] : null, parts[1].Length > 0 ? parts[1] : null, parts[2], o.Library)?.Source == kept;
    }

    /// <summary>Whether an object compiled before Sim i kept its copy members copies one of these members now.</summary>
    private bool CopiesAny(StoredObject o, HashSet<(string Library, string File, string Name)> members)
    {
        if (!o.Source.Contains("/COPY", StringComparison.OrdinalIgnoreCase) && !o.Source.Contains("/INCLUDE", StringComparison.OrdinalIgnoreCase)) return false;
        var (includes, _, copied) = RecordingIncludes(o.Library, o.StreamFile is { } stream ? FolderOf(stream) : null);
        RpgParser.Parse(o.Source, null, includes);
        return copied.Overlaps(members);
    }

    /// <summary>BLDLIB's three spooled files: what was built, what was built with warnings, and what wasn't built.</summary>
    private sealed class BuildListing(string asked, string user)
    {
        private const int Width = 132;
        private readonly List<string> _built = [], _warnings = [], _errors = [];
        private int _ok, _warned, _failed;

        public (int Ok, int Warnings, int Errors) Counts => (_ok, _warned, _failed);

        /// <summary>Something built. A library made for the members isn't <paramref name="counted"/> among what was built.</summary>
        public void Built(string library, string file, string member, string type, string what, IEnumerable<string>? more = null, bool counted = true)
        {
            var uncounted = 0;
            Entry(_built, ref counted ? ref _ok : ref uncounted, library, file, member, type, what, more);
        }

        /// <summary>A warning. A note about the build (what isn't built) isn't <paramref name="counted"/> among the members.</summary>
        public void Warning(string library, string file, string member, string type, string what, IEnumerable<string>? more = null, bool counted = true)
        {
            var uncounted = 0;
            Entry(_warnings, ref counted ? ref _warned : ref uncounted, library, file, member, type, what, more);
        }

        public void Error(string library, string file, string member, string type, string what, IEnumerable<string>? more = null) =>
            Entry(_errors, ref _failed, library, file, member, type, what, more);

        /// <summary>A built member, in the listing its status says, with what checking it found. A hint makes a failure a warning.</summary>
        public void Add(BuiltMember one, string? hint, string? type = null)
        {
            var m = one.Member;
            var lines = one.Diagnostics.Where(d => d.Severity != Severity.Info && d.Message != one.Result.Message)
                .Select(d => $"{(d.Line > 0 ? $"line {d.Line}: " : "")}{d.Severity switch { Severity.Error => "error", Severity.Unsupported => "not supported", _ => "warning" }}: {d.Message}");
            var file = m.Path is not null ? "" : m.File;
            if (hint is not null) Warning(m.Library, file, m.Name, type ?? m.Type, $"{one.Result.Message} {hint}", lines);
            else if (one.Status == "error") Error(m.Library, file, m.Name, type ?? m.Type, one.Result.Message, lines);
            else if (one.Status == "warning") Warning(m.Library, file, m.Name, type ?? m.Type, one.Result.Message, lines);
            else Built(m.Library, file, m.Name, type ?? m.Type, one.Result.Message, lines);
        }

        private static void Entry(List<string> to, ref int count, string library, string file, string member, string type, string what, IEnumerable<string>? more)
        {
            count++;
            var lead = $"{library,-10} {file,-10} {member,-10} {type,-9} ";
            foreach (var line in Wrap(what, Width - lead.Length)) { to.Add(lead + line); lead = new string(' ', lead.Length); }
            foreach (var extra in more ?? [])
                foreach (var line in Wrap(extra, Width - lead.Length - 2)) to.Add(lead + "  " + line);
        }

        private static IEnumerable<string> Wrap(string text, int width)
        {
            text = text.Replace('\n', ' ');
            while (text.Length > width)
            {
                var at = text.LastIndexOf(' ', width);
                if (at <= 0) at = width;
                yield return text[..at].TrimEnd();
                text = text[at..].TrimStart();
            }
            yield return text;
        }

        /// <summary>Spools the three listings, each with its heading; returns their numbers.</summary>
        public long[] Spool(Store store)
        {
            var when = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {user}";
            List<string> Page(string title, List<string> entries, int count) =>
            [
                $"{asked.PadRight(Width - when.Length - 1)} {when}",
                title,
                "",
                $"{"Library",-10} {"File",-10} {"Member",-10} {"Type",-9} What",
                $"{new string('-', 10)} {new string('-', 10)} {new string('-', 10)} {new string('-', 9)} {new string('-', Width - 43)}",
                .. entries.Count == 0 ? ["(none)"] : entries,
                "",
                $"{count} entr{(count == 1 ? "y" : "ies")}.",
            ];
            return
            [
                store.AddSpool(BuiltListing, user, Width, Page("Built without problems", _built, _ok)),
                store.AddSpool(WarningListing, user, Width, Page("Built with warnings, or kept as it is", _warnings, _warned)),
                store.AddSpool(ErrorListing, user, Width, Page("Not built", _errors, _failed)),
            ];
        }
    }
}
