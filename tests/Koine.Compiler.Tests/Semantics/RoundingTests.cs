using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>
/// Rounding (ADR 0038): a named rounding point states its decimal places and its mode, and
/// <c>x.round(Point)</c> uses both; <c>x.round(2)</c> rounds half to even, and a mode can be stated
/// at the use. Behaviour is proven twice, on the emitted C# and on the model-level interpreter.
/// </summary>
public class RoundingTests
{
    // Built with explicit line feeds, so the file's own line endings cannot change the model.
    private static readonly string Model = string.Join("\n",
        "context Pricing {",
        "  rounding Gross      { places: 2, mode: halfEven }",
        "  rounding Commission { places: 2  mode: halfAwayFromZero }",
        "  rounding Share {",
        "    places: 8",
        "    mode: halfEven",
        "  }",
        "",
        "  aggregate Rows root Row {",
        "    entity Row identified by RowId {",
        "      target: Decimal",
        "      even: Decimal = 0",
        "      away: Decimal = 0",
        "      share: Decimal = 0",
        "      whole: Decimal = 0",
        "      plain: Decimal = 0",
        "      stated: Decimal = 0",
        "      gross: Decimal = target.round(Gross)",
        "",
        "      command price() {",
        "        even -> target.round(Gross)",
        "        away -> target.round(Commission)",
        "        share -> (target / 3).round(Share)",
        "        whole -> target.round(0)",
        "        plain -> target.round(2)",
        "        stated -> target.round(2, halfAwayFromZero)",
        "      }",
        "    }",
        "  }",
        "}",
        "");

    private static readonly Lazy<SemanticModel> Sema = new(() =>
    {
        var (model, diagnostics) = new KoineCompiler().Parse(Model);
        diagnostics.ShouldBeEmpty();
        return new SemanticModel(model!);
    });

    private static CompileResult Compile(string source, IEmitter? emitter = null) =>
        new KoineCompiler().Compile(source, emitter ?? new CSharpEmitter());

    private static string[] Errors(string source) =>
        Compile(source).Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code).ToArray();

    private static string Row(string member, string declarations = "  rounding Gross { places: 2, mode: halfEven }") =>
        string.Join("\n",
            "context Pricing {",
            declarations,
            "  value Row {",
            "    net: Decimal",
            "    count: Int",
            "    name: String",
            "    digits: Int",
            $"    {member}",
            "  }",
            "}",
            "");

    public static TheoryData<string> Runners() => new("executed", "interpreted");

    private static IReadOnlyDictionary<string, string> Price(string runner, decimal target)
    {
        var scenario = new Scenario(
            Target: "Row",
            Operation: "price",
            Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
            {
                ["target"] = ScenarioValue.FromDecimal(target),
                ["even"] = ScenarioValue.FromDecimal(0m),
                ["away"] = ScenarioValue.FromDecimal(0m),
                ["share"] = ScenarioValue.FromDecimal(0m),
                ["whole"] = ScenarioValue.FromDecimal(0m),
                ["plain"] = ScenarioValue.FromDecimal(0m),
                ["stated"] = ScenarioValue.FromDecimal(0m),
            },
            Args: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal));
        ScenarioResult result = runner == "executed"
            ? ScenarioExecutor.Run(Sema.Value, scenario)
            : ScenarioInterpreter.Run(Sema.Value, scenario);
        result.Ok.ShouldBeTrue(string.Join(" | ", result.Notes));
        return result.ResultingState;
    }

    private static decimal Number(IReadOnlyDictionary<string, string> state, string field) =>
        decimal.Parse(state[field], System.Globalization.CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------
    // The emitted C#
    // ------------------------------------------------------------------

    [Fact]
    public void A_round_states_its_places_and_its_mode_in_the_emitted_code()
    {
        var result = Compile(Model);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        var row = result.Files.Single(f => f.RelativePath.EndsWith("/Row.cs", StringComparison.Ordinal)).Contents;

        // At a point: the point's places and mode.
        row.ShouldContain("=> System.Math.Round(Target, 2, System.MidpointRounding.ToEven);");
        row.ShouldContain("Away = System.Math.Round(Target, 2, System.MidpointRounding.AwayFromZero);");
        row.ShouldContain("Share = System.Math.Round((Target / 3), 8, System.MidpointRounding.ToEven);");

        // To a number of places: half to even unless the use states a mode. Never the runtime's default.
        row.ShouldContain("Plain = System.Math.Round(Target, 2, System.MidpointRounding.ToEven);");
        row.ShouldContain("Stated = System.Math.Round(Target, 2, System.MidpointRounding.AwayFromZero);");
        row.ShouldNotContain("System.Math.Round(Target, 2);");
    }

    [Fact]
    public void A_rounding_point_alone_emits_nothing()
    {
        var files = Compile(Row("net2: Decimal = net")).Files;
        files.ShouldNotBeEmpty();
        files.ShouldAllBe(f => !f.Contents.Contains("Gross", StringComparison.Ordinal));
    }

    // ------------------------------------------------------------------
    // Behaviour, on the compiled C# and on the interpreter
    // ------------------------------------------------------------------

    public static TheoryData<string, decimal, decimal, decimal> Halves()
    {
        var data = new TheoryData<string, decimal, decimal, decimal>();
        foreach (var runner in new[] { "executed", "interpreted" })
        {
            // target, half to even, half away from zero
            data.Add(runner, 2.125m, 2.12m, 2.13m);
            data.Add(runner, 2.135m, 2.14m, 2.14m);
            data.Add(runner, -2.125m, -2.12m, -2.13m);
            data.Add(runner, 0.005m, 0.00m, 0.01m);
            data.Add(runner, 2.1249m, 2.12m, 2.12m);
            data.Add(runner, 2.1251m, 2.13m, 2.13m);
            data.Add(runner, 7m, 7m, 7m);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Halves))]
    public void The_two_modes_differ_only_on_an_exact_half(string runner, decimal target, decimal even, decimal away)
    {
        var state = Price(runner, target);

        Number(state, "even").ShouldBe(even);    // the point Gross: halfEven
        Number(state, "plain").ShouldBe(even);   // round(2): half to even by default
        Number(state, "away").ShouldBe(away);    // the point Commission: halfAwayFromZero
        Number(state, "stated").ShouldBe(away);  // round(2, halfAwayFromZero)
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public void A_point_rounds_to_its_own_places(string runner)
    {
        var state = Price(runner, 10m);

        Number(state, "share").ShouldBe(3.33333333m);
        Number(state, "gross").ShouldBe(10m);
        Number(Price(runner, 2.5m), "whole").ShouldBe(2m);
        Number(Price(runner, 3.5m), "whole").ShouldBe(4m);
    }

    [Fact]
    public void The_compiled_code_and_the_interpreter_agree_on_every_field()
    {
        foreach (var target in new[] { 2.125m, -2.125m, 1234.5678m, 0.005m, 99.995m, -0.015m })
        {
            Price("executed", target).ShouldBe(Price("interpreted", target), $"target {target}");
        }
    }

    // ------------------------------------------------------------------
    // What the compiler refuses
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("x: Decimal = net.round(Missing)", DiagnosticCodes.UnknownRoundingPoint)]
    [InlineData("x: Decimal = net.round(digits)", DiagnosticCodes.UnknownRoundingPoint)]       // a member is not a point: never computed
    [InlineData("x: Decimal = net.round(Gross, halfEven)", DiagnosticCodes.OperationArgument)]  // the point states its mode
    [InlineData("x: Decimal = net.round(29)", DiagnosticCodes.OperationArgument)]
    [InlineData("x: Decimal = net.round(2, bankers)", DiagnosticCodes.OperationArgument)]
    [InlineData("x: Decimal = net.round()", DiagnosticCodes.OperationArgument)]
    [InlineData("x: Decimal = net.round(2.5)", DiagnosticCodes.OperationArgument)]
    [InlineData("x: Decimal = net.round(-1)", DiagnosticCodes.OperationArgument)]
    [InlineData("x: Decimal = net.round(1 + 1)", DiagnosticCodes.OperationArgument)]
    [InlineData("x: Decimal = net.round(2, halfEven, 3)", DiagnosticCodes.OperationArgument)]
    [InlineData("x: Decimal = count.round(2)", DiagnosticCodes.NumericOperationOnNonNumeric)]
    [InlineData("x: Decimal = name.round(2)", DiagnosticCodes.NumericOperationOnNonNumeric)]
    public void A_misused_round_is_one_error_at_the_use(string member, string code)
    {
        Errors(Row(member)).ShouldBe([code]);
    }

    [Theory]
    [InlineData("rounding NoMode { places: 2 }", "does not state its mode")]
    [InlineData("rounding NoPlaces { mode: halfEven }", "does not state its decimal places")]
    [InlineData("rounding BadMode { places: 2, mode: bankers }", "the mode is 'halfEven' or 'halfAwayFromZero'")]
    [InlineData("rounding BadPlaces { places: 40, mode: halfEven }", "a whole number from 0 to 28")]
    [InlineData("rounding Worded { places: two, mode: halfEven }", "a whole number from 0 to 28")]
    [InlineData("rounding Extra { places: 2, mode: halfEven, scale: 1 }", "unknown setting 'scale'")]
    [InlineData("rounding Twice { places: 2, places: 3, mode: halfEven }", "states 'places' more than once")]
    public void A_rounding_point_states_exactly_its_places_and_its_mode(string declaration, string says)
    {
        var errors = Compile(Row("x: Decimal = net", "  " + declaration)).Diagnostics
            .Where(d => d.Severity == DiagnosticSeverity.Error).ToList();

        errors.ShouldHaveSingleItem().Code.ShouldBe(DiagnosticCodes.InvalidRoundingPoint);
        errors[0].Message.ShouldContain(says);
    }

    [Fact]
    public void A_rounding_point_is_declared_once_in_a_model()
    {
        var source = string.Join("\n",
            "context Pricing {",
            "  rounding Gross { places: 2, mode: halfEven }",
            "  value A { x: Decimal }",
            "}",
            "context Billing {",
            "  rounding Gross { places: 3, mode: halfEven }",
            "  value B { x: Decimal }",
            "}",
            "");

        var error = Compile(source).Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldHaveSingleItem();
        error.Code.ShouldBe(DiagnosticCodes.InvalidRoundingPoint);
        error.Line.ShouldBe(6);
        error.Message.ShouldContain("already declared in context 'Pricing'");
    }

    [Fact]
    public void A_round_at_a_malformed_point_is_reported_at_the_declaration_only()
    {
        Errors(Row("x: Decimal = net.round(NoMode)", "  rounding NoMode { places: 2 }"))
            .ShouldBe([DiagnosticCodes.InvalidRoundingPoint]);
    }

    [Fact]
    public void A_point_declared_in_another_context_can_be_named()
    {
        var source = string.Join("\n",
            "context Shared {",
            "  rounding Retail { places: 2, mode: halfEven }",
            "  value S { x: Decimal }",
            "}",
            "context Pricing {",
            "  value Row {",
            "    net: Decimal",
            "    premium: Decimal = net.round(Retail)",
            "  }",
            "}",
            "");

        Compile(source).Success.ShouldBeTrue();
    }

    [Fact]
    public void The_words_rounding_places_and_mode_can_still_name_members()
    {
        // `rounding` is a soft keyword like the others: usable as a member name, not as a type's name.
        var source = string.Join("\n",
            "context Pricing {",
            "  value Row {",
            "    rounding: Decimal",
            "    places: Int",
            "    mode: String",
            "    twice: Decimal = rounding * 2",
            "  }",
            "}",
            "");

        Compile(source).Success.ShouldBeTrue(string.Join("\n", Compile(source).Diagnostics));
    }

    [Fact]
    public void A_spec_named_round_is_still_a_spec_call()
    {
        var source = string.Join("\n",
            "context Sales {",
            "  spec round on Order = total > 1000",
            "  aggregate Orders root Order {",
            "    entity Order identified by OrderId {",
            "      total: Decimal",
            "      net: Decimal = total.round(2)",
            "    }",
            "  }",
            "  service Checks {",
            "    operation isRound(o: Order): Bool = o.round()",
            "  }",
            "}",
            "");

        var result = Compile(source);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        var all = string.Concat(result.Files.Select(f => f.Contents));
        all.ShouldContain("o.Round()");
        all.ShouldContain("System.Math.Round(Total, 2, System.MidpointRounding.ToEven)");
    }
}
