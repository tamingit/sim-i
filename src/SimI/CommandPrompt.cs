// F4 on the command line (or a command typed with ? before it): the command's prompt, a field for each parameter, as an
// IBM i shows it. The parameters come from a command definition: CMD source in Prompts/ for the commands Sim i runs itself
// (BLDLIB, CALL, CRTBNDRPG ...), or a command's own made with CRTCMD. Enter puts the command together from the fields
// (leaving out a value that's still its default) and runs it; F12 goes back to the command line with it as it was typed.

using System.Collections.Concurrent;
using SimI.Cl;
using static SimI.Stream5250;

namespace SimI;

internal sealed class CommandPromptPanel : Panel
{
    private const int FirstRow = 5;
    private const int LastRow = 19;
    private const int LabelColumn = 2;
    private const int FieldColumn = 37;
    /// <summary>A field's characters on its first row: to column 79, with its end attribute in 80.</summary>
    private const int FirstRowWidth = 80 - FieldColumn;
    /// <summary>A long value's field goes on over at most two more rows, each from column 1 to 79.</summary>
    private const int MaxFieldLength = FirstRowWidth + 2 * 80;

    private static readonly ConcurrentDictionary<string, CommandDefinition?> BuiltIn = new();

    private readonly string _name;
    private readonly CommandDefinition _definition;
    private readonly Dictionary<string, string> _values = [];
    private readonly HashSet<string> _given = [];
    private readonly List<string> _unknown = [];
    private readonly List<List<(CommandParameter Parameter, int Row, int Length)>> _pages;
    private int _page;

    /// <summary>The command as it was typed: what F12 puts back on the command line.</summary>
    public string Typed { get; }

    private CommandPromptPanel(string typed, ClCommand command, CommandDefinition definition)
    {
        Typed = typed;
        _name = command.Library is { } library ? $"{library}/{command.Name}" : command.Name;
        _definition = definition;
        for (var i = 0; i < definition.Parameters.Count; i++)
        {
            var parameter = definition.Parameters[i];
            if (command.Value(parameter.Keyword, i) is { } given)
            {
                _values[parameter.Keyword] = given;
                _given.Add(parameter.Keyword);
            }
            else _values[parameter.Keyword] = parameter.Default ?? "";
        }
        // What was typed that the definition doesn't have is kept, so nothing typed is lost.
        var known = definition.Parameters.Select(p => p.Keyword).ToHashSet();
        _unknown.AddRange(command.Keyed.Where(k => !known.Contains(k.Key)).Select(k => $"{k.Key}({k.Value})"));
        _pages = Layout(definition.Parameters);
    }

    /// <summary>The prompt for a command as typed, or why there's none.</summary>
    public static (CommandPromptPanel? Panel, string? Problem) For(Machine machine, string typed, string user)
    {
        ClCommand command;
        try
        {
            command = ClCommand.Parse(typed);
        }
        catch (FormatException e)
        {
            return (null, e.Message);
        }
        var definition = command.Library is null ? BuiltIn.GetOrAdd(command.Name, Load) : null;
        if (definition is null && machine.Store.FindObject(command.Library, command.Name, "*CMD", machine.DefaultLibrary(user)) is { } made)
            definition = CommandDefinition.Parse(made.Source);
        return definition is null
            ? (null, $"Command {command.Name} can't be prompted: type its parameters.")
            : (new CommandPromptPanel(typed, command, definition), null);
    }

    /// <summary>A command Sim i runs itself: its definition in Prompts/, or null.</summary>
    private static CommandDefinition? Load(string name)
    {
        using var stream = typeof(CommandPromptPanel).Assembly.GetManifestResourceStream($"Prompts/{name}.cmd");
        if (stream is null) return null;
        using var reader = new StreamReader(stream);
        return CommandDefinition.Parse(reader.ReadToEnd());
    }

    /// <summary>The parameters on each page: a long value's field takes the rows it goes on over.</summary>
    private static List<List<(CommandParameter, int, int)>> Layout(IReadOnlyList<CommandParameter> parameters)
    {
        var pages = new List<List<(CommandParameter, int, int)>> { new() };
        var row = FirstRow;
        foreach (var parameter in parameters)
        {
            // A value that isn't shown (a password) has one row: there's nothing to see over more.
            var length = Math.Clamp(parameter.Type == "*DEC" ? parameter.Length + 2 : parameter.Length, 1, parameter.Hidden ? FirstRowWidth : MaxFieldLength);
            var rows = 1 + (Math.Max(0, length - FirstRowWidth) + 79) / 80;
            if (row + rows - 1 > LastRow && pages[^1].Count > 0)
            {
                pages.Add([]);
                row = FirstRow;
            }
            pages[^1].Add((parameter, row, length));
            row += rows;
        }
        return pages;
    }

    /// <summary>"Library . . . . . ." as an IBM i lines a prompt's text up.</summary>
    private static string Leader(string text)
    {
        var s = (text.Length > 30 ? text[..30] : text) + " ";
        if (s.Length % 2 == 1) s += " ";
        while (s.Length < 32) s += ". ";
        return s[..32].TrimEnd();
    }

    /// <summary>What a field's value can be, beside it: its CHOICE text, or its values.</summary>
    private static string Choice(CommandParameter parameter) =>
        parameter.Choice ?? string.Join(", ", parameter.Special.Concat(parameter.Values).Distinct());

    public override byte[] Render(string? message)
    {
        var rows = new List<byte[]>();
        foreach (var (parameter, row, length) in _pages[_page])
        {
            var value = parameter.Hidden ? "" : _values[parameter.Keyword];
            rows.Add(Join(Sba(row, LabelColumn), Text(Leader(parameter.Prompt ?? parameter.Keyword))));
            rows.Add(Join(Sba(row, FieldColumn - 1), Sf(0x4000, parameter.Hidden ? 0x27 : Underline, length),
                Text(value.Length > length ? value[..length] : value), [Normal]));
            var hint = Choice(parameter);
            var at = FieldColumn + length + 2;
            if (hint.Length > 0 && length <= FirstRowWidth && at <= 72)
                rows.Add(Join(Sba(row, at), Text(hint.Length > 81 - at ? hint[..(81 - at)] : hint)));
        }
        var title = $"{_definition.Prompt ?? "Command"} ({_name})";
        return Screen5250(
            Header(24),
            Title(title.Length > 78 ? title[..78] : title),
            Sba(3, 2), Text("Type choices, press Enter."),
            Join([.. rows]),
            _definition.Parameters.Count == 0 ? Join(Sba(FirstRow, LabelColumn), Text("This command has no parameters.")) : [],
            Sba(20, 73), Text(_page < _pages.Count - 1 ? "More..." : "Bottom"),
            Sba(22, 2), [Normal], Text("F3=Exit   F5=Refresh   F12=Cancel"),
            Message(message));
    }

    public override PanelResult Handle(ReceivedInput input)
    {
        // What was typed on this page is kept, whatever the key.
        foreach (var (parameter, row, _) in _pages[_page])
        {
            if (input.FieldAt(row, FieldColumn) is { } typed) _values[parameter.Keyword] = typed;
        }
        switch (input.Aid)
        {
            case F3Aid or F12Aid:
                return new PanelResult(null);
            case F5Aid:
                foreach (var parameter in _definition.Parameters.Where(p => !_given.Contains(p.Keyword))) _values[parameter.Keyword] = parameter.Default ?? "";
                return new PanelResult(this);
            case RollUpAid:
                if (_page == _pages.Count - 1) return new PanelResult(this, "Already at the last page.");
                _page++;
                return new PanelResult(this);
            case RollDownAid:
                if (_page == 0) return new PanelResult(this, "Already at the first page.");
                _page--;
                return new PanelResult(this);
            case EnterAid:
            {
                if (_definition.Parameters.FirstOrDefault(p => p.Required && _values[p.Keyword].Trim().Length == 0) is { } missing)
                {
                    _page = _pages.FindIndex(page => page.Any(p => p.Parameter == missing));
                    return new PanelResult(this, $"Parameter {missing.Keyword} required.");
                }
                return new PanelResult(null, Command: Command());
            }
            default:
                return new PanelResult(this, "Function key not allowed.");
        }
    }

    /// <summary>The command, from the fields: each parameter with a value, unless it's a default the command wasn't typed with.</summary>
    public string Command()
    {
        var parts = new List<string> { _name };
        foreach (var parameter in _definition.Parameters)
        {
            var value = _values[parameter.Keyword].Trim();
            if (value.Length == 0) continue;
            if (!_given.Contains(parameter.Keyword) && parameter.Default is { } dft && value.Equals(dft, StringComparison.OrdinalIgnoreCase)) continue;
            parts.Add($"{parameter.Keyword}({Quote(parameter, value)})");
        }
        parts.AddRange(_unknown);
        return string.Join(' ', parts);
    }

    /// <summary>
    /// A value as the command takes it: quoted when its case is kept (CASE(*MIXED)) or it has a blank in it and isn't a
    /// list, as an IBM i's prompt quotes it. One already quoted, or a special value (*ALL), is as it is.
    /// </summary>
    private static string Quote(CommandParameter parameter, string value)
    {
        if (value.StartsWith('\'') || value.StartsWith('*') && !value.Contains(' ')) return value;
        if (parameter.Mixed || parameter.Max <= 1 && value.Contains(' ')) return $"'{value.Replace("'", "''")}'";
        return value;
    }
}
