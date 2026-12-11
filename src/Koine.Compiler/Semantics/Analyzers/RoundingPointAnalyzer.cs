using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;

namespace Koine.Compiler.Semantics;

/// <summary>
/// Built-in analyzer: a rounding point (<c>rounding Gross { places: 2  mode: halfEven }</c>) states
/// exactly its decimal places and its mode, and its name is declared once in the model. Nothing
/// about a point is defaulted: a missing mode is an error, not half to even.
/// </summary>
internal sealed class RoundingPointAnalyzer : IModelAnalyzer
{
    public string Id => "koine.rounding-points";

    public void Analyze(AnalyzerContext context)
    {
        var seen = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (ContextNode ctx in context.Model.Contexts)
        {
            foreach (RoundingDecl point in ctx.RoundingPoints)
            {
                if (!seen.TryAdd(point.Name, ctx.Name))
                {
                    Report(context, point.NameSpan,
                        $"rounding point '{point.Name}' is already declared in context '{seen[point.Name]}'; a rounding point's name is declared once in a model");
                }

                Check(context, point);
            }
        }
    }

    private static void Check(AnalyzerContext context, RoundingDecl point)
    {
        foreach (IGrouping<string, RoundingSetting> group in point.Settings.GroupBy(s => s.Name, StringComparer.Ordinal))
        {
            if (group.Key is not ("places" or "mode"))
            {
                Report(context, group.First().Span,
                    $"rounding point '{point.Name}' has an unknown setting '{group.Key}'; a rounding point states 'places' and 'mode'");
            }
            else if (group.Count() > 1)
            {
                Report(context, group.ElementAt(1).Span,
                    $"rounding point '{point.Name}' states '{group.Key}' more than once");
            }
        }

        RoundingSetting? places = point.Settings.FirstOrDefault(s => s.Name == "places");
        if (places is null)
        {
            Report(context, point.NameSpan,
                $"rounding point '{point.Name}' does not state its decimal places; add 'places: 2'");
        }
        else if (point.Places is null)
        {
            Report(context, places.Span,
                $"rounding point '{point.Name}' has places '{places.Value}'; the decimal places are a whole number from 0 to {RoundingDecl.MaxPlaces}");
        }

        RoundingSetting? mode = point.Settings.FirstOrDefault(s => s.Name == "mode");
        if (mode is null)
        {
            Report(context, point.NameSpan,
                $"rounding point '{point.Name}' does not state its mode; add 'mode: halfEven' or 'mode: halfAwayFromZero' (a rounding point's mode is never assumed)");
        }
        else if (point.Mode is null)
        {
            Report(context, mode.Span,
                $"rounding point '{point.Name}' has mode '{mode.Value}'; the mode is 'halfEven' or 'halfAwayFromZero'");
        }
    }

    private static void Report(AnalyzerContext context, SourceSpan span, string message) =>
        context.Diagnostics.Add(Diagnostic.FromSpan(DiagnosticCodes.InvalidRoundingPoint, message, span));
}
