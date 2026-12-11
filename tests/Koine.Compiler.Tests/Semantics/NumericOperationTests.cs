using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Formatting;
using Koine.Compiler.Parsing;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>
/// Numeric operations on a single value (ADR 0037): <c>x.abs</c>, <c>a.min(b)</c>, <c>a.max(b)</c>,
/// <c>x.clamp(low, high)</c>, and the percent literal <c>20%</c>. Behaviour is proven twice, on the
/// emitted C# (compiled and run by <see cref="ScenarioExecutor"/>) and on the model-level
/// <see cref="ScenarioInterpreter"/>, which have to agree.
/// </summary>
public class NumericOperationTests
{
    private const string Model = """
        context Pricing {
          aggregate Quotes root Quote {
            entity Quote identified by QuoteId {
              net: Decimal
              gross: Decimal
              ipt: Decimal = 0
              steps: Int = 0
              spread: Decimal = (gross - net).abs
              taxable: Decimal = if gross.abs >= net.abs then gross else net
              floor: Decimal = net.max(0)
              fewest: Int = steps.min(3)

              command reprice(newGross: Decimal, limit: Decimal) {
                gross -> newGross.clamp(0 - limit, limit)
                steps -> (steps + 1).min(3)
              }

              command absorb(delta: Decimal) {
                net -> delta.abs.max(net)
              }

              command tax() {
                ipt -> taxable * 12%
              }

              command bound(low: Decimal, high: Decimal) {
                gross -> gross.clamp(low, high)
              }

              command settle() {
                steps -> steps.abs
              }
            }
          }
        }
        """;

    private static readonly Lazy<SemanticModel> Sema = new(() =>
    {
        var (model, diagnostics) = new KoineCompiler().Parse(Model);
        diagnostics.ShouldBeEmpty();
        return new SemanticModel(model!);
    });

    private static string Emitted()
    {
        var result = new KoineCompiler().Compile(Model, new CSharpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files.Single(f => f.RelativePath.EndsWith("/Quote.cs", StringComparison.Ordinal)).Contents
            .ReplaceLineEndings("\n");
    }

    private static Scenario Quote(
        string operation, decimal net, decimal gross, long steps = 0,
        params (string Name, decimal Value)[] args) =>
        new(
            Target: "Quote",
            Operation: operation,
            Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
            {
                ["net"] = ScenarioValue.FromDecimal(net),
                ["gross"] = ScenarioValue.FromDecimal(gross),
                ["ipt"] = ScenarioValue.FromDecimal(0m),
                ["steps"] = ScenarioValue.FromInt(steps),
            },
            Args: args.ToDictionary(a => a.Name, a => ScenarioValue.FromDecimal(a.Value), StringComparer.Ordinal));

    /// <summary>Both runners: the emitted C#, and the interpreter over the model.</summary>
    public static TheoryData<string> Runners() => new("executed", "interpreted");

    private static ScenarioResult Run(string runner, Scenario scenario)
    {
        ScenarioResult result = runner == "executed"
            ? ScenarioExecutor.Run(Sema.Value, scenario)
            : ScenarioInterpreter.Run(Sema.Value, scenario);
        result.Ok.ShouldBeTrue(string.Join(" | ", result.Notes));
        return result;
    }

    private static decimal Number(ScenarioResult result, string field) =>
        decimal.Parse(result.ResultingState[field], System.Globalization.CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------
    // The emitted C#
    // ------------------------------------------------------------------

    [Fact]
    public void Abs_min_and_max_are_emitted_as_System_Math_calls()
    {
        var code = Emitted();

        code.ShouldContain("=> System.Math.Abs((Gross - Net));");
        code.ShouldContain("=> ((System.Math.Abs(Gross) >= System.Math.Abs(Net)) ? Gross : Net);");
        code.ShouldContain("=> System.Math.Max(Net, 0);");
        code.ShouldContain("=> System.Math.Min(Steps, 3);");
        code.ShouldContain("Net = System.Math.Max(System.Math.Abs(delta), Net);");
    }

    [Fact]
    public void Clamp_is_emitted_as_max_of_low_and_min_never_as_Math_Clamp()
    {
        var code = Emitted();

        // System.Math.Clamp throws when low > high; Koine's clamp is total.
        code.ShouldContain("Gross = System.Math.Max((0 - limit), System.Math.Min(newGross, limit));");
        code.ShouldNotContain("Math.Clamp");
    }

    [Fact]
    public void A_percent_literal_is_emitted_as_the_decimal_it_stands_for()
    {
        Emitted().ShouldContain("Ipt = Taxable * 0.12m;");
    }

    [Fact]
    public void The_emitted_code_compiles()
    {
        var result = new KoineCompiler().Compile(Model, new CSharpEmitter());

        TestSupport.Compile(result.Files).Errors.ShouldBeEmpty();
    }

    // ------------------------------------------------------------------
    // Behaviour, on both runners
    // ------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Runners))]
    public void Clamp_keeps_a_value_inside_its_bounds(string runner)
    {
        Number(Run(runner, Quote("reprice", net: 100m, gross: 0m, args: [("newGross", 250m), ("limit", 1000m)])), "gross")
            .ShouldBe(250m);
        Number(Run(runner, Quote("reprice", net: 100m, gross: 0m, args: [("newGross", 5000m), ("limit", 1000m)])), "gross")
            .ShouldBe(1000m);
        Number(Run(runner, Quote("reprice", net: 100m, gross: 0m, args: [("newGross", -5000m), ("limit", 1000m)])), "gross")
            .ShouldBe(-1000m);
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public void Clamp_with_crossed_bounds_gives_the_low_bound_and_does_not_throw(string runner)
    {
        // low 50 > high 10: low.max(x.min(high)) = max(50, min(30, 10)) = 50.
        Number(Run(runner, Quote("bound", net: 0m, gross: 30m, args: [("low", 50m), ("high", 10m)])), "gross")
            .ShouldBe(50m);
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public void Min_on_an_Int_stays_an_Int(string runner)
    {
        Run(runner, Quote("reprice", net: 1m, gross: 1m, steps: 1, args: [("newGross", 1m), ("limit", 1m)]))
            .ResultingState["steps"].ShouldBe("2");
        Run(runner, Quote("reprice", net: 1m, gross: 1m, steps: 3, args: [("newGross", 1m), ("limit", 1m)]))
            .ResultingState["steps"].ShouldBe("3");
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public void Abs_then_max_chain(string runner)
    {
        Number(Run(runner, Quote("absorb", net: 10m, gross: 0m, args: [("delta", -25m)])), "net").ShouldBe(25m);
        Number(Run(runner, Quote("absorb", net: 10m, gross: 0m, args: [("delta", -5m)])), "net").ShouldBe(10m);
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public void A_percent_literal_multiplies_as_its_hundredth(string runner)
    {
        // taxable is the larger by magnitude of gross and net; 12% of 200 is 24.
        Number(Run(runner, Quote("tax", net: 150m, gross: 200m)), "ipt").ShouldBe(24m);
        Number(Run(runner, Quote("tax", net: -300m, gross: 200m)), "ipt").ShouldBe(-36m);
    }

    // ------------------------------------------------------------------
    // The percent literal
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("20%", "0.20")]
    [InlineData("17.5%", "0.175")]
    [InlineData("5%", "0.05")]
    [InlineData("0.5%", "0.005")]
    [InlineData("100%", "1.00")]
    [InlineData("150%", "1.50")]
    [InlineData("1250%", "12.50")]
    [InlineData("0%", "0.00")]
    [InlineData("007%", "0.07")]
    public void A_percent_literal_moves_the_point_two_places_exactly(string written, string value)
    {
        KoineModelBuilderVisitor.PercentToDecimal(written).ShouldBe(value);
    }

    [Fact]
    public void A_percent_literal_is_a_Decimal_and_cannot_default_an_Int()
    {
        Codes(Field("x: Int = 20%")).ShouldBe([DiagnosticCodes.NumericNarrowingConversion]);
        Codes(Field("x: Decimal = 20%")).ShouldBeEmpty();
    }

    [Fact]
    public void A_percent_sign_must_touch_its_number()
    {
        Codes(Field("x: Decimal = net * 20 %")).ShouldContain("KOI0001");
    }

    [Fact]
    public void The_formatter_keeps_a_percent_literal_as_written()
    {
        var source = Field("x: Decimal = (net * 17.5%).max(0.5%)");
        new KoineCompiler().Parse(source).Diagnostics.ShouldBeEmpty();

        new KoineFormatter().Format(source).Text.ShouldContain("(net * 17.5%).max(0.5%)");
    }

    // ------------------------------------------------------------------
    // Validation
    // ------------------------------------------------------------------

    private static string Field(string member) =>
        "context C {\n" +
        "  value Reading {\n    abs: Decimal\n    raw: Decimal\n  }\n" +
        "  aggregate Qs root Q {\n" +
        "    entity Q identified by QId {\n" +
        "      net: Decimal\n" +
        "      steps: Int = 0\n" +
        "      name: String = \"\"\n" +
        "      maybe: Decimal?\n" +
        "      lines: List<Decimal>\n" +
        "      reading: Reading\n" +
        $"      {member}\n" +
        "    }\n" +
        "  }\n" +
        "}\n";

    private static string[] Codes(string source) =>
        new KoineCompiler().Compile(source, new CSharpEmitter()).Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code).ToArray();

    private static Diagnostic Single(string member) =>
        new KoineCompiler().Compile(Field(member), new CSharpEmitter()).Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error).ShouldHaveSingleItem();

    [Theory]
    [InlineData("x: Decimal = net.abs")]
    [InlineData("x: Int = steps.abs")]
    [InlineData("x: Decimal = net.min(steps)")]
    [InlineData("x: Decimal = steps.max(net)")]
    [InlineData("x: Int = steps.clamp(0, 10)")]
    [InlineData("x: Decimal = net.clamp(0, steps)")]
    [InlineData("x: Decimal = 150%.min(net)")]
    [InlineData("x: Decimal = (maybe ?? 0).abs")]
    public void Numeric_operations_accept_Int_and_Decimal(string member)
    {
        Codes(Field(member)).ShouldBeEmpty();
    }

    [Fact]
    public void Mixing_Int_and_Decimal_gives_a_Decimal()
    {
        Single("x: Int = steps.max(net)").Code.ShouldBe(DiagnosticCodes.NumericNarrowingConversion);
        Single("x: Int = steps.clamp(0, net)").Code.ShouldBe(DiagnosticCodes.NumericNarrowingConversion);
    }

    [Theory]
    [InlineData("x: Decimal = name.abs", "numeric operation 'abs' applies to an Int or a Decimal, not to 'String'")]
    [InlineData("x: Decimal = net.min(name)", "an argument of numeric operation 'min' must be an Int or a Decimal, not 'String'")]
    [InlineData("x: Decimal = lines.clamp(0, 1)", "numeric operation 'clamp' applies to an Int or a Decimal, not to 'List'")]
    public void A_non_numeric_receiver_or_argument_is_refused(string member, string message)
    {
        Diagnostic refused = Single(member);

        refused.Code.ShouldBe(DiagnosticCodes.NumericOperationOnNonNumeric);
        refused.Message.ShouldBe(message);
    }

    [Theory]
    [InlineData("x: Decimal = net.clamp(0)", "operation 'clamp' expects two arguments: the low bound, then the high bound")]
    [InlineData("x: Decimal = net.min(1, 2)", "operation 'min' expects a single argument")]
    [InlineData("x: Decimal = net.clamp(0, l => l)", "numeric operation 'clamp' takes a value, not a lambda")]
    public void The_argument_count_and_kind_are_checked(string member, string message)
    {
        Diagnostic refused = Single(member);

        refused.Code.ShouldBe(DiagnosticCodes.OperationArgument);
        refused.Message.ShouldBe(message);
    }

    [Fact]
    public void An_optional_argument_must_be_guarded()
    {
        Single("x: Decimal = net.max(maybe)").Code.ShouldBe(DiagnosticCodes.OptionalDereference);
        Codes(Field("x: Decimal = net.max(maybe ?? 0)")).ShouldBeEmpty();
    }

    [Fact]
    public void Abs_takes_no_parentheses()
    {
        Diagnostic refused = Single("x: Decimal = net.abs()");

        refused.Code.ShouldBe(DiagnosticCodes.UnknownOperation);
        refused.Message.ShouldBe("numeric operation 'abs' takes no parentheses or arguments: write '.abs'");
    }

    [Fact]
    public void The_collection_aggregates_of_the_same_name_are_unchanged()
    {
        Codes(Field("x: Decimal = lines.min(l => l)")).ShouldBeEmpty();
        Codes(Field("x: Decimal = lines.max(l => l)")).ShouldBeEmpty();

        // A lambda on a single value is still the collection-operation error it was.
        Single("x: Decimal = net.min(l => l)").Code.ShouldBe(DiagnosticCodes.CollectionOperationOnNonCollection);
    }

    [Fact]
    public void A_declared_member_named_abs_shadows_the_operation()
    {
        var result = new KoineCompiler().Compile(Field("x: Decimal = reading.abs"), new CSharpEmitter());

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        var code = result.Files.Single(f => f.RelativePath.EndsWith("/Q.cs", StringComparison.Ordinal)).Contents;
        code.ShouldContain("=> Reading.Abs;");
        code.ShouldNotContain("Math.Abs");
    }

    private const string SpecNamedClamp = """
        context Sales {
          spec clamp on Order = total > 1000
          aggregate Orders root Order {
            entity Order identified by OrderId {
              total: Decimal
              low: Decimal
              high: Decimal
              capped: Decimal = total.clamp(low, high)
              invariant (high - low).abs >= 0
              invariant (-low).max(high) >= 0
            }
          }
          service Checks {
            operation isClamped(o: Order): Bool = o.clamp()
          }
        }
        """;

    [Fact]
    public void A_spec_named_after_an_operation_is_still_a_spec_call()
    {
        var result = new KoineCompiler().Compile(SpecNamedClamp, new CSharpEmitter());

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        string File(string name) =>
            result.Files.Single(f => f.RelativePath.EndsWith(name, StringComparison.Ordinal)).Contents;

        // On an Order, `clamp()` is the declared spec; on a Decimal in the same model it is the built-in.
        File("/Checks.cs").ShouldContain("=> o.Clamp();");
        File("/Order.cs").ShouldContain("=> System.Math.Max(Low, System.Math.Min(Total, High));");
        TestSupport.Compile(result.Files).Errors.ShouldBeEmpty();
    }

    [Fact]
    public void A_clamp_on_a_type_with_no_such_spec_is_still_refused()
    {
        // The declaration's text alone, without its line end: this file may be checked out with either.
        var withoutSpec = SpecNamedClamp.Replace("spec clamp on Order = total > 1000", string.Empty, StringComparison.Ordinal);
        withoutSpec.ShouldNotBe(SpecNamedClamp);

        new KoineCompiler().Compile(withoutSpec, new CSharpEmitter()).Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.Code)
            .ShouldContain(DiagnosticCodes.NumericOperationOnNonNumeric);
    }

    [Fact]
    public void A_rule_text_keeps_the_parentheses_of_a_compound_receiver()
    {
        var result = new KoineCompiler().Compile(SpecNamedClamp, new CSharpEmitter());
        var order = result.Files.Single(f => f.RelativePath.EndsWith("/Order.cs", StringComparison.Ordinal)).Contents;

        // Without them the text would read `high - low.abs`, which is a different formula.
        order.ShouldContain("rule: \"(high - low).abs >= 0\"");
        order.ShouldContain("rule: \"(-low).max(high) >= 0\"");
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public void Abs_of_the_smallest_int_overflows_on_both_runners(string runner)
    {
        // The smallest Int has no positive counterpart: the emitted System.Math.Abs throws, and the
        // interpreter must not report a value the compiled model cannot produce.
        Scenario smallest = Quote("settle", net: 1m, gross: 1m, steps: int.MinValue);
        ScenarioResult result = runner == "executed"
            ? ScenarioExecutor.Run(Sema.Value, smallest)
            : ScenarioInterpreter.Run(Sema.Value, smallest);

        result.ResultingState.TryGetValue("steps", out var steps);
        steps.ShouldNotBe("2147483648", string.Join(" | ", result.Notes));

        // One above it is fine on both.
        Number(Run(runner, Quote("settle", net: 1m, gross: 1m, steps: int.MinValue + 1)), "steps").ShouldBe(2147483647m);
    }

    [Fact]
    public Task The_emitted_quote_matches_its_snapshot() => Snapshot.Match(Emitted(), "Snapshots");

    [Fact]
    public void Rounding_is_not_part_of_this_change()
    {
        Single("x: Decimal = net.round(2)").Code.ShouldBe(DiagnosticCodes.UnknownOperation);
    }
}
