namespace Koine.Compiler.Ast;

/// <summary>
/// What a <c>x.round(…)</c> call rounds to. The places and the mode are fixed in the model, never
/// computed: the argument is a declared rounding point's name (<c>x.round(Gross)</c>), or a whole
/// number of decimal places with an optional mode (<c>x.round(2)</c>, <c>x.round(2, halfAwayFromZero)</c>).
/// A number of places with no mode rounds half to even. The checker, the emitters and the scenario
/// interpreter all resolve a call through here, so they cannot disagree.
/// </summary>
internal static class RoundingCall
{
    /// <summary>The operation's name.</summary>
    internal const string Op = "round";

    /// <summary>The mode of a rounding that states only a number of places.</summary>
    internal const RoundingMode DefaultMode = RoundingMode.HalfEven;

    /// <summary>The decimal places and mode of one rounding.</summary>
    internal readonly record struct Resolved(int Places, RoundingMode Mode);

    /// <summary>
    /// The places and mode <paramref name="call"/> asks for, or <c>null</c> when it is not a
    /// well-formed rounding (the checker says why).
    /// </summary>
    internal static Resolved? Resolve(CallExpr call, ModelIndex index)
    {
        if (call.Method != Op)
        {
            return null;
        }

        switch (call.Args)
        {
            case [IdentifierExpr point]:
                return index.TryGetRoundingPoint(point.Name, out RoundingDecl? declared)
                       && declared is { Places: { } places, Mode: { } mode }
                    ? new Resolved(places, mode)
                    : null;

            case [LiteralExpr { Kind: LiteralKind.Int } literal]:
                return PlacesOf(literal) is { } onlyPlaces ? new Resolved(onlyPlaces, DefaultMode) : null;

            case [LiteralExpr { Kind: LiteralKind.Int } literal, IdentifierExpr modeName]:
                return PlacesOf(literal) is { } statedPlaces && RoundingDecl.ParseMode(modeName.Name) is { } stated
                    ? new Resolved(statedPlaces, stated)
                    : null;

            default:
                return null;
        }
    }

    /// <summary>
    /// True when <paramref name="call"/> is written as a rounding: <c>round</c> with one or two
    /// arguments. Its arguments then name a rounding point or a mode, or state the places; none of them
    /// is a value, so an identifier among them refers to no member, parameter or spec. No other call is
    /// spelt this way: a spec takes no arguments, and <c>round</c> is not a collection operation.
    /// </summary>
    internal static bool IsWrittenAsRounding(CallExpr call) =>
        call.Method == Op && call.Args.Count is 1 or 2;

    /// <summary>The whole number of places <paramref name="literal"/> writes, when it is from 0 to <see cref="RoundingDecl.MaxPlaces"/>.</summary>
    internal static int? PlacesOf(LiteralExpr literal) =>
        int.TryParse(literal.Text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var places)
        && places <= RoundingDecl.MaxPlaces
            ? places
            : null;
}
