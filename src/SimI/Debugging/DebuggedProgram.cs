// What the debugger needs of a running program, whatever its language: RPG's interpreter and a CL program's call each
// give it their name, the line they're at, their variables, and the value of an expression in their own language.

using SimI.Rpg;

namespace SimI.Debugging;

internal interface IDebuggedProgram
{
    /// <summary>The program's name, as breakpoints name it (its source file's name).</summary>
    string DebugName { get; }

    /// <summary>The library it's in; empty when it isn't known.</summary>
    string DebugLibrary { get; }

    /// <summary>The line it's at now.</summary>
    int DebugLine { get; }

    IJobHost DebugHost { get; }

    /// <summary>The language its expressions are in: "RPG" or "CL".</summary>
    string Language { get; }

    /// <summary>The procedure (or CL subroutine) a frame is a call of; null for the mainline.</summary>
    string? DebugProcedure(object frame);

    /// <summary>A procedure call's parameters and local variables, by name.</summary>
    IEnumerable<KeyValuePair<string, Cell>> DebugLocals(object frame);

    /// <summary>The program's variables, by name.</summary>
    IEnumerable<KeyValuePair<string, Cell>> DebugGlobals();

    /// <summary>Its indicators (RPG's *IN01 to *IN99 and *INLR); none in a language without them.</summary>
    IEnumerable<KeyValuePair<string, Cell>> DebugIndicators();

    /// <summary>An expression's value in a frame.</summary>
    object DebugEvaluate(string expression, object frame);

    /// <summary>The variable an expression names in a frame, to change it.</summary>
    Cell DebugLocate(string expression, object frame);
}
