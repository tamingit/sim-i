// What the debugger sees of a CL program's call: its name and library, the line it's at, its &variables, and the value of
// a CL expression (&TOTAL *GT 100, %SST(&NAME 1 3)) in it. A subroutine called with CALLSUBR is a frame of its own, as a
// procedure is in RPG, so stepping over or out of one works as it does there.

using SimI.Debugging;
using SimI.Rpg;

namespace SimI.Cl;

internal sealed partial class ClProgram
{
    /// <summary>A frame of a CL call: its mainline (no subroutine), or a subroutine CALLSUBR runs.</summary>
    private sealed class DebugFrame(string? subroutine)
    {
        public string? Subroutine => subroutine;
    }

    private sealed class DebugView(Run run, string library) : IDebuggedProgram
    {
        public string DebugName => run.Name;
        public string DebugLibrary => library;
        public int DebugLine => run.Line;
        public IJobHost DebugHost => run.Host;
        public string Language => "CL";

        public string? DebugProcedure(object frame) => (frame as DebugFrame)?.Subroutine;

        /// <summary>A CL program's variables are all the program's: a subroutine has none of its own.</summary>
        public IEnumerable<KeyValuePair<string, Cell>> DebugLocals(object frame) => [];

        public IEnumerable<KeyValuePair<string, Cell>> DebugGlobals() => run.Variables.OrderBy(v => v.Key, StringComparer.Ordinal);

        public IEnumerable<KeyValuePair<string, Cell>> DebugIndicators() => [];

        public object DebugEvaluate(string expression, object frame) => Evaluate(Named(expression), run);

        public Cell DebugLocate(string expression, object frame) => Variable(Named(expression), run);

        /// <summary>A variable's name without its &amp; (as a hover gives it) is the variable.</summary>
        private string Named(string expression)
        {
            var text = expression.Trim();
            return !text.StartsWith('&') && run.Variables.ContainsKey("&" + text.ToUpperInvariant()) ? "&" + text : text;
        }
    }

    /// <summary>Tells the debugger a statement is about to run, once for each line (an IF and its THEN on one line stop once).</summary>
    private static void Statement(Run run, int line)
    {
        if (!run.Machine.Debugger.Active || line <= 0 || line == run.ReportedLine) return;
        run.ReportedLine = line;
        run.Machine.Debugger.Statement(run.Debug, run.Frame, line);
    }
}
