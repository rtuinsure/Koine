using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Emit.Grammar;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Rounding and the other numeric operations where they meet the rest of the language (ADR 0037,
/// ADR 0038): a state machine in the same command, an optional receiver, a point that shares its name
/// with a member or a spec, a default, and a malformed rounding point. Each case was a defect found by
/// the code review of the rounding work; the emitted C# is compiled, not only read.
/// </summary>
public class RoundingEdgeCaseTests
{
    private static CompileResult Compile(params string[] lines) =>
        new KoineCompiler().Compile(string.Join("\n", lines) + "\n", new CSharpEmitter());

    private static string[] Codes(CompileResult result) =>
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code).ToArray();

    private static string File(CompileResult result, string name) =>
        result.Files.Single(f => f.RelativePath.EndsWith("/" + name, StringComparison.Ordinal)).Contents;

    private static void ShouldBuild(CompileResult result)
    {
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        TestSupport.Compile(result.Files).Errors.ShouldBeEmpty();
    }

    // ------------------------------------------------------------------
    // A state machine in the same command
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("amount.round(Gross)", "System.Math.Round(amount, 2, System.MidpointRounding.ToEven)")]
    [InlineData("amount.round(3, halfAwayFromZero)", "System.Math.Round(amount, 3, System.MidpointRounding.AwayFromZero)")]
    [InlineData("amount.clamp(0, 100)", "System.Math.Max(0, System.Math.Min(amount, 100))")]
    [InlineData("amount.min(100)", "System.Math.Min(amount, 100)")]
    [InlineData("amount.abs", "System.Math.Abs(amount)")]
    public void A_parameter_keeps_its_type_after_a_state_machine_transition(string value, string emitted)
    {
        // The guard of the transition is built first; the parameters must still be Decimals after it.
        var result = Compile(
            "context Pricing {",
            "  rounding Gross { places: 2, mode: halfEven }",
            "  aggregate Rows root Row {",
            "    enum Status { Draft, Priced }",
            "    entity Row identified by RowId {",
            "      gross: Decimal = 0",
            "      status: Status = Draft",
            "      states status {",
            "        Draft -> Priced",
            "      }",
            "      command price(amount: Decimal) {",
            "        status -> Priced",
            $"        gross -> {value}",
            "      }",
            "    }",
            "  }",
            "}");

        ShouldBuild(result);
        File(result, "Row.cs").ShouldContain(emitted);
    }

    // ------------------------------------------------------------------
    // An optional receiver or argument, narrowed by isPresent
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("net.round(Gross)", "System.Math.Round((Net ?? throw new InvalidOperationException(\"checked by isPresent\")), 2, System.MidpointRounding.ToEven)")]
    [InlineData("net.abs", "System.Math.Abs((Net ?? throw new InvalidOperationException(\"checked by isPresent\")))")]
    [InlineData("net.min(cap)", "System.Math.Min((Net ?? throw new InvalidOperationException(\"checked by isPresent\")), Cap)")]
    [InlineData("cap.max(net)", "System.Math.Max(Cap, (Net ?? throw new InvalidOperationException(\"checked by isPresent\")))")]
    [InlineData("net.clamp(0, cap)", "System.Math.Max(0, System.Math.Min((Net ?? throw new InvalidOperationException(\"checked by isPresent\")), Cap))")]
    public void A_narrowed_optional_is_read_through_its_value(string use, string emitted)
    {
        // System.Math has no overload for decimal?, so the checked value is read out (P29).
        var result = Compile(
            "context Pricing {",
            "  rounding Gross { places: 2, mode: halfEven }",
            "  value Row {",
            "    net: Decimal?",
            "    cap: Decimal",
            $"    shown: Decimal = if net.isPresent then {use} else 0",
            "  }",
            "}");

        ShouldBuild(result);
        File(result, "Row.cs").ShouldContain(emitted);
    }

    [Fact]
    public void A_value_that_is_never_absent_is_not_unwrapped()
    {
        var result = Compile(
            "context Pricing {",
            "  value Row {",
            "    net: Decimal?",
            "    shown: Decimal = (net ?? 0).round(2)",
            "  }",
            "}");

        ShouldBuild(result);
        File(result, "Row.cs").ShouldContain("System.Math.Round((Net ?? 0), 2, System.MidpointRounding.ToEven)");
    }

    // ------------------------------------------------------------------
    // A rounding's arguments are names, not references
    // ------------------------------------------------------------------

    [Fact]
    public void A_point_named_like_a_sibling_member_is_not_a_reference_to_it()
    {
        // `net` rounds at the point `total`; it does not read the member `total`, so there is no cycle.
        var result = Compile(
            "context Pricing {",
            "  rounding total { places: 2, mode: halfEven }",
            "  value Row {",
            "    base: Decimal",
            "    net: Decimal = base.round(total)",
            "    total: Decimal = net * 2",
            "  }",
            "}");

        ShouldBuild(result);
        File(result, "Row.cs").ShouldContain("System.Math.Round(Base, 2, System.MidpointRounding.ToEven)");
    }

    [Fact]
    public void A_point_named_like_a_spec_is_not_a_reference_to_it()
    {
        var result = Compile(
            "context Pricing {",
            "  rounding Retail { places: 2, mode: halfEven }",
            "  value Row {",
            "    net: Decimal",
            "  }",
            "  spec Retail on Row = net.round(Retail) > 0",
            "}");

        ShouldBuild(result);
    }

    [Fact]
    public void A_real_cycle_through_a_rounded_member_is_still_reported()
    {
        // The receiver of a round is a reference like any other.
        var result = Compile(
            "context Pricing {",
            "  rounding Gross { places: 2, mode: halfEven }",
            "  value Row {",
            "    net: Decimal = total.round(Gross)",
            "    total: Decimal = net * 2",
            "  }",
            "}");

        Codes(result).ShouldContain(DiagnosticCodes.DerivedMemberCycle);
    }

    // ------------------------------------------------------------------
    // A default that holds a numeric operation
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("Decimal", "2.125.round(2)", "decimal amount = 2.12m")]
    [InlineData("Decimal", "2.125.round(2, halfAwayFromZero)", "decimal amount = 2.13m")]
    [InlineData("Decimal", "2.125.round(Gross)", "decimal amount = 2.12m")]
    [InlineData("Decimal", "(1.5 - 4).abs", "decimal amount = 2.5m")]
    [InlineData("Decimal", "1.5.max(2)", "decimal amount = 2m")]
    [InlineData("Decimal", "17.5%.round(2)", "decimal amount = 0.18m")]
    [InlineData("Int", "7.min(4)", "int amount = 4")]
    [InlineData("Int", "12.clamp(0, 10)", "int amount = 10")]
    [InlineData("Int", "(3 - 8).abs", "int amount = 5")]
    public void A_default_with_a_numeric_operation_is_emitted_as_the_literal_it_works_out_to(string type, string initializer, string emitted)
    {
        // A call to System.Math is not a C# constant, so it cannot be a parameter default (CS1736).
        foreach (var shape in new[] { "value", "entity" })
        {
            var result = shape == "value"
                ? Compile(
                    "context Pricing {",
                    "  rounding Gross { places: 2, mode: halfEven }",
                    "  value Row {",
                    "    net: Decimal",
                    $"    amount: {type} = {initializer}",
                    "  }",
                    "}")
                : Compile(
                    "context Pricing {",
                    "  rounding Gross { places: 2, mode: halfEven }",
                    "  aggregate Rows root Row {",
                    "    entity Row identified by RowId {",
                    "      net: Decimal",
                    $"      amount: {type} = {initializer}",
                    "    }",
                    "  }",
                    "}");

            ShouldBuild(result);
            File(result, "Row.cs").ShouldContain(emitted, Case.Sensitive, shape);
        }
    }

    [Fact]
    public void A_default_without_a_numeric_operation_is_emitted_as_written()
    {
        var result = Compile(
            "context Pricing {",
            "  value Row {",
            "    net: Decimal",
            "    amount: Decimal = 1.5 + 2",
            "  }",
            "}");

        ShouldBuild(result);
        File(result, "Row.cs").ShouldContain("decimal amount = (1.5m + 2)");
    }

    // ------------------------------------------------------------------
    // A malformed rounding point
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("places: -1, mode: halfEven", "has places '-1'")]
    [InlineData("places: 2.5, mode: halfEven", "has places '2.5'")]
    [InlineData("places: \"2\", mode: halfEven", "has places '\"2\"'")]
    [InlineData("places: 2, mode: \"halfEven\"", "has mode '\"halfEven\"'")]
    [InlineData("places: 2, mode: 1", "has mode '1'")]
    public void A_setting_with_the_wrong_kind_of_value_is_one_KOI0225_not_a_syntax_error(string settings, string says)
    {
        var result = Compile(
            "context Pricing {",
            $"  rounding Gross {{ {settings} }}",
            "  value Row {",
            "    net: Decimal",
            "  }",
            "}");

        var error = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldHaveSingleItem();
        error.Code.ShouldBe(DiagnosticCodes.InvalidRoundingPoint);
        error.Message.ShouldContain(says);
    }

    [Theory]
    [InlineData("places: 2, mode: halfEven,")]
    [InlineData("places: 2 mode: halfEven,")]
    [InlineData("places: 2,\n    mode: halfEven,\n  ")]
    public void A_comma_may_follow_the_last_setting_and_the_exported_grammar_agrees(string settings)
    {
        string[] model =
        [
            "context Pricing {",
            $"  rounding Gross {{ {settings} }}",
            "  value Row {",
            "    net: Decimal",
            "    gross: Decimal = net.round(Gross)",
            "  }",
            "}",
        ];

        ShouldBuild(Compile(model));
        GbnfMatcher.Accepts(GbnfExporter.Export(), string.Join("\n", model) + "\n").ShouldBeTrue();
    }

    [Theory]
    [InlineData("places: -1, mode: halfEven")]
    [InlineData("places: 2.5, mode: \"halfEven\"")]
    public void The_exported_grammar_accepts_the_values_the_parser_leaves_to_the_validator(string settings)
    {
        var model = "context Pricing {\n  rounding Gross { " + settings + " }\n  value Row {\n    net: Decimal\n  }\n}\n";

        new KoineCompiler().Parse(model).Diagnostics.Where(d => d.Code == DiagnosticCodes.SyntaxError).ShouldBeEmpty();
        GbnfMatcher.Accepts(GbnfExporter.Export(), model).ShouldBeTrue();
    }

    // ------------------------------------------------------------------
    // The emitted C#, in full
    // ------------------------------------------------------------------

    [Fact]
    public Task The_emitted_pricing_row_matches_its_snapshot()
    {
        var result = Compile(
            "context Pricing {",
            "  rounding Gross      { places: 2, mode: halfEven }",
            "  rounding Commission { places: 2, mode: halfAwayFromZero }",
            "",
            "  aggregate Rows root Row {",
            "    enum Status { Draft, Priced }",
            "    entity Row identified by RowId {",
            "      target: Decimal",
            "      discount: Decimal?",
            "      rate: Decimal = 17.5%.round(2)",
            "      gross: Decimal = 0",
            "      commission: Decimal = 0",
            "      status: Status = Draft",
            "      shown: Decimal = target.round(Gross)",
            "      off: Decimal = if discount.isPresent then discount.round(Gross) else 0",
            "      states status {",
            "        Draft -> Priced",
            "      }",
            "      command price(amount: Decimal) {",
            "        status -> Priced",
            "        gross -> amount.round(Gross)",
            "        commission -> (gross * rate).round(Commission)",
            "      }",
            "    }",
            "  }",
            "}");

        ShouldBuild(result);
        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }
}
