namespace Koine.Compiler.Ast;

/// <summary>
/// Switches off the checks of P29 (D6) for one run of the validators: a read covered by <c>&amp;&amp;</c>,
/// <c>||</c> or a <c>requires</c> is not checked, and no resolver types a recorded checked read as
/// present. The target capability check runs the validators once more in this mode to find the models
/// the old rules refused, which a target without the C# read-out must still refuse (<c>KOI1708</c>).
/// </summary>
internal static class NarrowingMode
{
    private static readonly AsyncLocal<bool> LegacyFlag = new();

    /// <summary>True while <see cref="RunLegacy{T}"/> runs.</summary>
    public static bool Legacy => LegacyFlag.Value;

    /// <summary>Runs <paramref name="run"/> with the checks of P29 switched off.</summary>
    public static T RunLegacy<T>(Func<T> run)
    {
        var previous = LegacyFlag.Value;
        LegacyFlag.Value = true;
        try
        {
            return run();
        }
        finally
        {
            LegacyFlag.Value = previous;
        }
    }
}
