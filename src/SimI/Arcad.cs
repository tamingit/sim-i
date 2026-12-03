// What ARCAD (a change management tool for IBM i) keeps beside the source in a repository, read so BLDLIB builds as it
// would: each member's .arcad/<source file>/<file>.xml (its source type, what it compiles to, and the "locations", *L01 and
// the like, of its source and its object), and the members ARCAD generated to make the objects that aren't compiled
// from a member of their own, CL with &O and &N for the object's library and name:
//
//   NAME_TYPE.ile        how the program member NAME.TYPE is bound: CRTPGM PGM(&O/&N) MODULE(&O/NAME HELPER) ...,
//                        so NAME is compiled as a module first
//   NAME.ILEPGM          a program bound from modules (CRTPGM)
//   NAME.ILESRVPGM       a service program (CRTSRVPGM)
//   NAME.BNDDIR          a binding directory and its entries (CRTBNDDIR, ADDBNDDIRE)
//   NAME.DTAARA, .DTAQ   a data area or data queue, with its value or attributes
//   NAME.JOBD, .JOBQ ... work management objects, which Sim i doesn't have: run, and listed as warnings
//
// A location is a library: which one is worked out from the source (the library whose members are mostly at it, and
// whose objects mostly stay there). A library whose members' objects all go to other libraries is ARCAD's own work
// library for generating them (ARCGENTMP): BLDLIB leaves it out unless it's named, as its copies are older.

using System.Text.RegularExpressions;

namespace SimI;

/// <summary>An object ARCAD makes with CL it generated: its kind (ILE, ILEPGM ...), library, name, and the CL.</summary>
internal sealed record ArcadRecipe(string Kind, string SourceLibrary, string SourceFile, string Library, string Name, string Text, string RelativePath)
{
    /// <summary>The object it makes: *PGM, *SRVPGM, *BNDDIR, *DTAARA, *DTAQ, or (for one Sim i doesn't have) its own type.</summary>
    public string ObjectType => Kind switch
    {
        "ILE" or "ILEPGM" => "*PGM",
        "ILESRVPGM" => "*SRVPGM",
        _ => "*" + Kind,
    };

    /// <summary>When it runs in a build: data areas and queues and binding directories first, then service programs, then programs.</summary>
    public int Phase => Kind switch
    {
        "ILESRVPGM" => 1,
        "ILE" or "ILEPGM" => 2,
        _ => 0,
    };

    /// <summary>The modules a CRTPGM or CRTSRVPGM binds, as named (library and name).</summary>
    public IEnumerable<(string? Library, string Name)> Modules
    {
        get
        {
            foreach (Match m in Regex.Matches(Commands(Text), @"\bMODULE\(([^)]*)\)", RegexOptions.IgnoreCase))
            {
                foreach (var named in m.Groups[1].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
                {
                    var (library, name) = Machine.Qualified(named.ToUpperInvariant());
                    yield return (library is "*LIBL" or "*CURLIB" ? null : library, name);
                }
            }
        }
    }

    /// <summary>The CL with &amp;O and &amp;N as the object's library and name.</summary>
    public string Commands(string text) =>
        Regex.Replace(text, @"&([ON])(?![\w#$@])", m => m.Groups[1].Value == "O" ? Library : Name, RegexOptions.IgnoreCase);
}

internal sealed class ArcadProject
{
    private sealed record Entry(string Type, string? ObjectType, string SourceLocation, string? ObjectLocation);

    /// <summary>The kinds of member ARCAD generates to make an object, by extension.</summary>
    private static readonly HashSet<string> RecipeKinds = ["ILEPGM", "ILESRVPGM", "BNDDIR", "DTAARA", "DTAQ", "JOBD", "JOBQ", "OUTQ", "MSGQ", "SBSD", "CLS"];

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The libraries each location is, as worked out from the source.</summary>
    public Dictionary<string, string> Locations { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The libraries that have ARCAD's metadata.</summary>
    public HashSet<string> Libraries { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>ARCAD's work libraries for generating objects (ARCGENTMP): their members' objects all go to other libraries.</summary>
    public HashSet<string> GenerationLibraries { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>The members built as modules because a .ile binds them into their program, by library, source file and name.</summary>
    private readonly HashSet<(string, string, string)> _bound = [];

    public List<ArcadRecipe> Recipes { get; } = [];

    /// <summary>Locations no library could be worked out for, which their objects' own libraries stand in for.</summary>
    public HashSet<string> UnknownLocations { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>ARCAD's metadata in a source folder (a folder for each library); null when no library has any.</summary>
    public static ArcadProject? Read(string root)
    {
        var project = new ArcadProject();
        var usage = new Dictionary<string, (Dictionary<string, int> Sources, Dictionary<string, int> Objects)>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
        {
            var arcad = Path.Combine(folder, ".arcad");
            if (!Directory.Exists(arcad)) continue;
            var library = Machine.NameFromPath(Path.GetFileName(folder));
            project.Libraries.Add(library);
            var (sources, objects) = usage[library] = (new(), new());
            foreach (var xml in Directory.EnumerateFiles(arcad, "*.xml", SearchOption.AllDirectories))
            {
                var text = File.ReadAllText(xml);
                string? Tag(string name) => Regex.Match(text, $"<{name}>([^<]*)</{name}>") is { Success: true } m ? m.Groups[1].Value.Trim() : null;
                if (Tag("type") is not { } type || Tag("source_loc") is not { } at) continue;
                var entry = new Entry(type.ToUpperInvariant(), Tag("object_type")?.ToUpperInvariant(), at, Tag("object_loc"));
                // .arcad/QRPGLESRC/X.RPGLE.xml describes QRPGLESRC/X.RPGLE.
                var described = Path.GetRelativePath(arcad, xml)[..^4].Replace('\\', '/');
                project._entries[$"{library}/{described}"] = entry;
                sources[at] = sources.GetValueOrDefault(at) + 1;
                if (entry.ObjectLocation is { } to) objects[to] = objects.GetValueOrDefault(to) + 1;
            }
        }
        if (project.Libraries.Count == 0) return null;
        // A location is the library whose members are at it and whose objects stay there the most.
        foreach (var location in usage.Values.SelectMany(u => u.Sources.Keys).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var best = usage.Where(u => Main(u.Value.Sources) == location)
                .OrderByDescending(u => u.Value.Objects.GetValueOrDefault(location)).ThenByDescending(u => u.Value.Sources.GetValueOrDefault(location)).FirstOrDefault();
            if (best.Key is not null) project.Locations[location] = best.Key;
        }
        foreach (var (library, (sources, objects)) in usage)
        {
            if (Main(sources) is { } own && objects.Count > 0 && objects.GetValueOrDefault(own) == 0) project.GenerationLibraries.Add(library);
        }
        project.ReadRecipes(root);
        return project;

        static string? Main(Dictionary<string, int> counts) => counts.Count == 0 ? null : counts.MaxBy(c => c.Value).Key;
    }

    /// <summary>The library a location is; null for one that couldn't be worked out.</summary>
    private string? LibraryAt(string? location)
    {
        if (location is null) return null;
        if (Locations.TryGetValue(location, out var library)) return library;
        UnknownLocations.Add(location);
        return null;
    }

    /// <summary>Where a source file's object goes and what it is, as ARCAD says; null when it says nothing of it.</summary>
    public BuildTarget? Target(Member member, string relativePath)
    {
        var key = relativePath.Replace('\\', '/');
        if (!_entries.TryGetValue(key, out var entry)) return null;
        var library = LibraryAt(entry.ObjectLocation) ?? member.Library;
        // A program a .ile binds from modules is compiled as a module first.
        var type = _bound.Contains((member.Library, member.File, member.Name)) ? "*MODULE"
            : entry.ObjectType is "*MODULE" or "*PGM" && member.Type is "RPGLE" or "SQLRPGLE" or "CLLE" ? entry.ObjectType
            : null;
        return new BuildTarget(library, type);
    }

    private void ReadRecipes(string root)
    {
        foreach (var library in Libraries)
        {
            var folder = Directory.EnumerateDirectories(root).FirstOrDefault(f => Machine.NameFromPath(Path.GetFileName(f)).Equals(library, StringComparison.OrdinalIgnoreCase));
            if (folder is null) continue;
            foreach (var path in Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
            {
                var relative = Path.GetRelativePath(folder, path).Replace('\\', '/');
                if (relative.Split('/').Any(p => p.StartsWith('.')) || relative.Split('/') is not [var sourceFile, var file]) continue;
                var extension = Path.GetExtension(file).TrimStart('.');
                var stem = Path.GetFileNameWithoutExtension(file);
                string kind, name;
                string? builds = null;
                if (extension.Equals("ile", StringComparison.OrdinalIgnoreCase) && stem.LastIndexOf('_') is > 0 and var underscore)
                {
                    // NAME_TYPE.ile binds the program of member NAME.TYPE.
                    (kind, name) = ("ILE", Machine.NameFromPath(stem[..underscore]));
                    builds = $"{sourceFile}/{stem[..underscore]}.{stem[(underscore + 1)..]}";
                }
                else if (RecipeKinds.Contains(extension.ToUpperInvariant())) (kind, name) = (extension.ToUpperInvariant(), Machine.NameFromPath(stem));
                else continue;
                var source = Machine.NameFromPath(sourceFile);
                // The object goes where ARCAD says: the recipe's own location, or the member it binds.
                var at = _entries.TryGetValue($"{library}/{relative}", out var own) ? own.ObjectLocation
                    : builds is not null && _entries.TryGetValue($"{library}/{builds}", out var member) ? member.ObjectLocation : null;
                var objectLibrary = LibraryAt(at) ?? library;
                if (builds is not null) _bound.Add((library, source, name));
                Recipes.Add(new ArcadRecipe(kind, library, source, objectLibrary, name, File.ReadAllText(path), $"{Path.GetFileName(folder)}/{relative}"));
            }
        }
    }
}
