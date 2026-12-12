using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>
/// A call of a domain-service operation from an expression, <c>Rates.commission(gross, rate)</c>
/// (ADR 0039): what the checker accepts and refuses, the C# it becomes, and that the compiled C# and
/// the scenario interpreter give the same figures. The emitted C# is compiled, not only read.
/// </summary>
public class OperationCallTests
{
    // Built with explicit line feeds, so the file's own line endings cannot change the model.
    private static readonly string[] Pricing =
    [
        "context Pricing {",
        "  rounding Gross { places: 2, mode: halfEven }",
        "  rounding Ipt { places: 2, mode: halfAwayFromZero }",
        "",
        "  enum Basis { OnGross, OnNet }",
        "",
        "  service Rates {",
        "    operation gross(target: Decimal): Decimal = target.round(Gross)",
        "    operation taxable(gross: Decimal, net: Decimal): Decimal = if gross.abs >= net.abs then gross else net",
        "    operation ipt(gross: Decimal, net: Decimal, rate: Decimal): Decimal = (Rates.taxable(gross, net) * rate).round(Ipt)",
        "    operation basisAmount(basis: Basis, gross: Decimal, net: Decimal): Decimal = if basis == OnGross then gross else net",
        "  }",
        "",
        "  value PremiumRow {",
        "    net: Decimal",
        "    targetGross: Decimal",
        "    iptRate: Decimal",
        "    gross: Decimal = Rates.gross(targetGross)",
        "    ipt: Decimal = Rates.ipt(gross, net, iptRate)",
        "    premium: Decimal = gross + ipt",
        "    onNet: Decimal = Rates.basisAmount(OnNet, gross, net)",
        "    invariant Rates.ipt(gross, net, iptRate) >= 0 \"IPT is not negative\"",
        "  }",
        "",
        "  aggregate Quotes root Quote {",
        "    entity Quote identified by QuoteId {",
        "      net: Decimal",
        "      gross: Decimal = 0",
        "      ipt: Decimal = 0",
        "      command price(target: Decimal, rate: Decimal) {",
        "        requires Rates.gross(target) >= 0 \"gross is not negative\"",
        "        gross -> Rates.gross(target)",
        "        ipt -> Rates.ipt(Rates.gross(target), net, rate)",
        "      }",
        "    }",
        "  }",
        "}",
    ];

    private static string Source(params string[] lines) => string.Join("\n", lines) + "\n";

    private static CompileResult Compile(params string[] lines) =>
        new KoineCompiler().Compile(Source(lines), new CSharpEmitter());

    private static string[] Codes(CompileResult result) =>
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code).ToArray();

    private static string File(CompileResult result, string name) =>
        result.Files.Single(f => f.RelativePath.EndsWith("/" + name, StringComparison.Ordinal)).Contents;

    private static void ShouldBuild(CompileResult result)
    {
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        TestSupport.Compile(result.Files).Errors.ShouldBeEmpty();
    }

    /// <summary>A value object with one derived member, beside a service the member may call.</summary>
    private static CompileResult Row(string member, params string[] services) =>
        Compile(
        [
            "context Pricing {",
            "  enum Basis { OnGross, OnNet }",
            "  value Money {",
            "    amount: Decimal",
            "  }",
            .. services,
            "  value Row {",
            "    net: Decimal",
            "    count: Int",
            "    label: String",
            "    basis: Basis",
            "    price: Money",
            "    maybe: Decimal?",
            "    note: String?",
            $"    {member}",
            "  }",
            "}",
        ]);

    private static readonly string[] Formulas =
    [
        "  service Rates {",
        "    operation gross(target: Decimal): Decimal = target",
        "    operation scaled(amount: Decimal, by: Int): Decimal = amount * by",
        "    operation pick(basis: Basis, a: Decimal, b: Decimal): Decimal = if basis == OnGross then a else b",
        "    operation tag(label: String): String = label",
        "    operation of(price: Money): Decimal = price.amount",
        "    operation orZero(amount: Decimal?): Decimal = amount ?? 0",
        "    operation large(amount: Decimal): Bool = amount > 1000",
        "  }",
    ];

    // ------------------------------------------------------------------
    // The emitted C#
    // ------------------------------------------------------------------

    [Fact]
    public void A_call_becomes_a_call_on_the_generated_service_class()
    {
        var result = Compile(Pricing);

        ShouldBuild(result);
        var row = File(result, "PremiumRow.cs");
        row.ShouldContain("=> new Rates().Gross(TargetGross);");
        row.ShouldContain("=> new Rates().Ipt(Gross, Net, IptRate);");
        row.ShouldContain("=> new Rates().BasisAmount(Basis.OnNet, Gross, Net);");

        // One operation calling another, and a call nested in a call's argument.
        File(result, "Rates.cs").ShouldContain("System.Math.Round((new Rates().Taxable(gross, net) * rate), 2, System.MidpointRounding.AwayFromZero)");
        var quote = File(result, "Quote.cs");
        quote.ShouldContain("Gross = new Rates().Gross(target);");
        quote.ShouldContain("Ipt = new Rates().Ipt(new Rates().Gross(target), Net, rate);");
    }

    [Theory]
    [InlineData("out: Decimal = Rates.gross(net)", "new Rates().Gross(Net)")]
    [InlineData("out: Decimal = Rates.gross(count)", "new Rates().Gross(Count)")]
    [InlineData("out: Decimal = Rates.scaled(net * 2, count + 1)", "new Rates().Scaled((Net * 2), (Count + 1))")]
    [InlineData("out: Decimal = Rates.pick(basis, net, 0)", "new Rates().Pick(Basis, Net, 0)")]
    [InlineData("out: Decimal = Rates.pick(OnNet, net, 0)", "new Rates().Pick(Basis.OnNet, Net, 0)")]
    [InlineData("out: String = Rates.tag(label)", "new Rates().Tag(Label)")]
    [InlineData("out: Decimal = Rates.of(price)", "new Rates().Of(Price)")]
    [InlineData("out: Decimal = Rates.orZero(maybe)", "new Rates().OrZero(Maybe)")]
    [InlineData("out: Decimal = Rates.orZero(net)", "new Rates().OrZero(Net)")]
    [InlineData("out: Bool = Rates.large(net) && count > 0", "new Rates().Large(Net)")]
    [InlineData("out: Decimal = if Rates.large(net) then Rates.gross(net) else 0", "new Rates().Large(Net) ? new Rates().Gross(Net) : 0")]
    [InlineData("out: Decimal = Rates.gross(net).round(2) + Rates.gross(net).abs", "System.Math.Round(new Rates().Gross(Net), 2, System.MidpointRounding.ToEven)")]
    public void An_argument_is_passed_as_the_parameter_takes_it(string member, string emitted)
    {
        var result = Row(member, Formulas);

        ShouldBuild(result);
        File(result, "Row.cs").ShouldContain(emitted);
    }

    [Theory]
    [InlineData("out: Decimal = if maybe.isPresent then Rates.gross(maybe) else 0", "new Rates().Gross((Maybe ?? throw new InvalidOperationException(\"checked by isPresent\")))")]
    [InlineData("out: String = if note.isPresent then Rates.tag(note) else label", "new Rates().Tag((Note ?? throw new InvalidOperationException(\"checked by isPresent\")))")]
    [InlineData("out: Decimal = Rates.gross(maybe ?? 0)", "new Rates().Gross((Maybe ?? 0))")]
    public void An_optional_narrowed_to_present_is_unwrapped_for_a_required_parameter(string member, string emitted)
    {
        var result = Row(member, Formulas);

        ShouldBuild(result);
        File(result, "Row.cs").ShouldContain(emitted);
    }

    [Fact]
    public void A_call_works_inside_a_spec_a_lambda_and_a_let()
    {
        var result = Compile(
            "context Pricing {",
            "  service Rates {",
            "    operation large(amount: Decimal): Bool = amount > 1000",
            "    operation total(amounts: List<Decimal>): Decimal = amounts.sum(a => a)",
            "  }",
            "  value Row {",
            "    net: Decimal",
            "    parts: List<Decimal>",
            "    sum: Decimal = Rates.total(parts)",
            "    anyLarge: Bool = parts.any(p => Rates.large(p))",
            "    viaLet: Bool = let n = net * 2 in Rates.large(n)",
            "  }",
            "  spec IsLarge on Row = Rates.large(net)",
            "}");

        ShouldBuild(result);
        var row = File(result, "Row.cs");
        row.ShouldContain("=> new Rates().Total(Parts);");
        row.ShouldContain("Parts.Any(p => new Rates().Large(p))");
        row.ShouldContain("return new Rates().Large(n);");
        File(result, "PricingSpecifications.cs").ShouldContain("=> new Rates().Large(x.Net);");
    }

    [Fact]
    public void A_call_compiles_in_the_layer_first_layout()
    {
        var options = CSharpEmitterOptions.Empty with { Layout = CSharpLayout.LayerFirst };
        var result = new KoineCompiler().Compile(Source(Pricing), new CSharpEmitter(options));

        ShouldBuild(result);
    }

    [Fact]
    public Task The_emitted_pricing_model_matches_its_snapshot()
    {
        var result = Compile(Pricing);

        ShouldBuild(result);
        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    // ------------------------------------------------------------------
    // What a name means
    // ------------------------------------------------------------------

    [Fact]
    public void A_member_of_the_same_name_wins_over_the_service()
    {
        // `Fees` is a String member here, so `Fees.startsWith(...)` is the string operation, as it was.
        var result = Compile(
            "context Pricing {",
            "  service Fees {",
            "    operation startsWith(prefix: String): Bool = prefix == \"x\"",
            "  }",
            "  value Row {",
            "    Fees: String",
            "    flagged: Bool = Fees.startsWith(\"a\")",
            "  }",
            "}");

        ShouldBuild(result);
        File(result, "Row.cs").ShouldContain("Fees.StartsWith(\"a\")");
        File(result, "Row.cs").ShouldNotContain("new Fees()");
    }

    [Fact]
    public void A_parameter_of_the_same_name_wins_over_the_service()
    {
        var result = Compile(
            "context Pricing {",
            "  service Rates {",
            "    operation contains(x: Decimal): Bool = x > 0",
            "    operation any(Rates: List<Decimal>, x: Decimal): Bool = Rates.contains(x)",
            "  }",
            "}");

        ShouldBuild(result);
        File(result, "Rates.cs").ShouldContain("=> Rates.Contains(x);");
    }

    [Fact]
    public void A_service_of_another_context_is_not_in_reach()
    {
        var result = Compile(
            "context Rating {",
            "  service Rates {",
            "    operation gross(target: Decimal): Decimal = target",
            "  }",
            "}",
            "context Pricing {",
            "  value Row {",
            "    net: Decimal",
            "    gross: Decimal = Rates.gross(net)",
            "  }",
            "}");

        Codes(result).ShouldBe([DiagnosticCodes.UnknownField, DiagnosticCodes.UnknownOperation]);
    }

    // ------------------------------------------------------------------
    // Misuse
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("out: Decimal = Rates.missing(net)", "service 'Rates' has no operation 'missing'")]
    [InlineData("out: Decimal = Rates.gross(net, net)", "operation 'Rates.gross' expects 1 argument, not 2")]
    [InlineData("out: Decimal = Rates.scaled(net)", "operation 'Rates.scaled' expects 2 arguments, not 1")]
    [InlineData("out: Decimal = Rates.gross(label)", "argument 'target' of 'Rates.gross' is 'String', which is not assignable to 'Decimal'")]
    [InlineData("out: Decimal = Rates.scaled(net, net)", "argument 'by' of 'Rates.scaled' is 'Decimal', which is not assignable to 'Int'")]
    [InlineData("out: Decimal = Rates.pick(label, net, net)", "argument 'basis' of 'Rates.pick' is 'String', which is not assignable to 'Basis'")]
    [InlineData("out: Decimal = Rates.gross(x => x)", "operation 'Rates.gross' takes a value for 'target', not a lambda")]
    [InlineData("out: Decimal = Lookup.rate(label)", "operation 'Lookup.rate' has no body, so the model cannot call it")]
    [InlineData("out: Decimal = Lookup.twice(net)", "because service 'Lookup' also has 'rate', which has no body")]
    [InlineData("out: Decimal = Rates.gross(2)", "the default of 'out' calls operation 'Rates.gross', and a default must be a constant")]
    public void A_call_that_cannot_be_made_is_reported(string member, string message)
    {
        var result = Row(
            member,
            [
                .. Formulas,
                "  service Lookup {",
                "    operation rate(code: String): Decimal",
                "    operation twice(x: Decimal): Decimal = x * 2",
                "  }",
            ]);

        Diagnostic error = result.Diagnostics.Single(d => d.Severity == DiagnosticSeverity.Error);
        error.Code.ShouldBe(DiagnosticCodes.InvalidOperationCall);
        error.Message.ShouldContain(message);
        result.Files.ShouldBeEmpty();
    }

    [Fact]
    public void An_optional_argument_for_a_required_parameter_must_be_narrowed_first()
    {
        var result = Row("out: Decimal = Rates.gross(maybe)", Formulas);

        Diagnostic error = result.Diagnostics.Single(d => d.Severity == DiagnosticSeverity.Error);
        error.Code.ShouldBe(DiagnosticCodes.OptionalDereference);
        error.Message.ShouldContain("before passing it as 'target' of 'Rates.gross'");
    }

    [Fact]
    public void A_name_that_is_no_service_is_still_an_unknown_identifier()
    {
        Codes(Row("out: Decimal = Other.gross(net)", Formulas))
            .ShouldBe([DiagnosticCodes.UnknownField, DiagnosticCodes.UnknownOperation]);
    }

    [Fact]
    public void An_operation_may_not_call_itself()
    {
        var result = Compile(
            "context Pricing {",
            "  service Rates {",
            "    operation loop(x: Decimal): Decimal = Rates.loop(x) + 1",
            "  }",
            "}");

        Diagnostic error = result.Diagnostics.Single(d => d.Severity == DiagnosticSeverity.Error);
        error.Code.ShouldBe(DiagnosticCodes.OperationCallCycle);
        error.Message.ShouldContain("operation 'Rates.loop' calls itself;");
        (error.Line, error.Column).ShouldBe((3, 43));
    }

    [Fact]
    public void Operations_may_not_call_each_other_in_a_cycle_even_across_services()
    {
        var result = Compile(
            "context Pricing {",
            "  service Rates {",
            "    operation a(x: Decimal): Decimal = Fees.b(x)",
            "    operation fine(x: Decimal): Decimal = Rates.a(x)",
            "  }",
            "  service Fees {",
            "    operation b(x: Decimal): Decimal = Rates.a(x) + 1",
            "  }",
            "}");

        // Each operation on the cycle, once. `fine` only leads into the cycle, so it is not reported.
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => (d.Code, d.Line, d.Message.Split(';')[0]))
            .OrderBy(d => d.Line)
            .ShouldBe(
            [
                (DiagnosticCodes.OperationCallCycle, 3, "operation 'Rates.a' calls itself through 'Fees.b'"),
                (DiagnosticCodes.OperationCallCycle, 7, "operation 'Fees.b' calls itself through 'Rates.a'"),
            ]);
    }

    // ------------------------------------------------------------------
    // The compiled C# and the interpreter agree
    // ------------------------------------------------------------------

    private static readonly Lazy<SemanticModel> Sema = new(() =>
    {
        var (model, diagnostics) = new KoineCompiler().Parse(Source(Pricing));
        diagnostics.ShouldBeEmpty();
        return new SemanticModel(model!);
    });

    public static TheoryData<string> Runners() => new("executed", "interpreted");

    private static ScenarioResult Price(string runner, decimal net, decimal target, decimal rate)
    {
        var scenario = new Scenario(
            Target: "Quote",
            Operation: "price",
            Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
            {
                ["net"] = ScenarioValue.FromDecimal(net),
                ["gross"] = ScenarioValue.FromDecimal(0m),
                ["ipt"] = ScenarioValue.FromDecimal(0m),
            },
            Args: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
            {
                ["target"] = ScenarioValue.FromDecimal(target),
                ["rate"] = ScenarioValue.FromDecimal(rate),
            });
        return runner == "executed"
            ? ScenarioExecutor.Run(Sema.Value, scenario)
            : ScenarioInterpreter.Run(Sema.Value, scenario);
    }

    private static decimal Number(ScenarioResult result, string field) =>
        decimal.Parse(result.ResultingState[field], System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [MemberData(nameof(Runners))]
    public void A_command_computes_through_operations(string runner)
    {
        // gross = 100.125 to even = 100.12; taxable = the larger by magnitude = 100.12;
        // ipt = 100.12 * 0.125 = 12.515, half away from zero = 12.52.
        ScenarioResult result = Price(runner, net: 80m, target: 100.125m, rate: 0.125m);

        result.Ok.ShouldBeTrue(string.Join(" | ", result.Notes));
        Number(result, "gross").ShouldBe(100.12m);
        Number(result, "ipt").ShouldBe(12.52m);
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public void The_larger_by_magnitude_is_taxed_when_net_exceeds_gross(string runner)
    {
        // A negative net larger in magnitude than gross: taxable is net, so ipt = -300 * 0.12 = -36.
        ScenarioResult result = Price(runner, net: -300m, target: 250m, rate: 0.12m);

        result.Ok.ShouldBeTrue(string.Join(" | ", result.Notes));
        Number(result, "gross").ShouldBe(250m);
        Number(result, "ipt").ShouldBe(-36m);
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public void A_requires_that_calls_an_operation_refuses_the_command(string runner)
    {
        ScenarioResult result = Price(runner, net: 500m, target: -100m, rate: 0.12m);

        result.Ok.ShouldBeFalse();
        Number(result, "gross").ShouldBe(0m);
    }
}
