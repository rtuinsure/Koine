using System.Globalization;
using System.Reflection;
using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Semantics;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>
/// A value guarded by <c>when</c> whose body is not a plain Bool (<c>v: Decimal? = x when flag</c>) is
/// absent when its condition is false, whatever the body is: a field, a literal, arithmetic, a call, a
/// numeric operation or a rounding. A plain Bool body stays the rule <c>!condition || body</c>. The C#
/// target, the scenario interpreter and the executed scenario runner must all agree.
/// </summary>
public class ValueGuardTests
{
    private static string Source(params string[] lines) => string.Join("\n", lines) + "\n";

    private static CompileResult Compile(IEmitter emitter, params string[] lines) =>
        new KoineCompiler().Compile(Source(lines), emitter);

    private static string File(CompileResult result, string name) =>
        result.Files.Single(f => f.RelativePath.EndsWith("/" + name, StringComparison.Ordinal)).Contents;

    private static Assembly ShouldBuild(CompileResult result)
    {
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        (Assembly? assembly, IReadOnlyList<string> errors) = TestSupport.Compile(result.Files);
        errors.ShouldBeEmpty();
        return assembly!;
    }

    // ------------------------------------------------------------------
    // A member of a value: emitted conditionally and absent at run time
    // ------------------------------------------------------------------

    private static CompileResult Row(string member) => Compile(
        new CSharpEmitter(),
        "context Pricing {",
        "  enum Stage { Open, Review }",
        "  service Rates {",
        "    operation gross(x: Decimal): Decimal = x * 2",
        "  }",
        "  value Row {",
        "    x: Decimal",
        "    n: Int",
        "    s: String",
        "    st: Stage",
        "    flag: Bool",
        $"    {member}",
        "  }",
        "}");

    /// <summary>The body's type, the body, and what the member holds when the flag is true.</summary>
    public static TheoryData<string, string, object> Bodies() => new()
    {
        { "Decimal", "x", 2.5m },
        { "Int", "n", 3 },
        { "String", "s", "hi" },
        { "Stage", "st", "Review" },
        { "Decimal", "x * 2", 5m },
        { "String", "\"fixed\"", "fixed" },
        { "Decimal", "let y = x in y", 2.5m },
        { "Decimal", "if n > 1 then x else 0", 2.5m },
        { "Decimal", "Rates.gross(x)", 5m },
        { "Decimal", "x.abs", 2.5m },
        { "Decimal", "x.round(0)", 2m },
    };

    [Theory]
    [MemberData(nameof(Bodies))]
    public void A_guarded_value_is_absent_when_its_condition_is_false(string type, string body, object whenTrue)
    {
        CompileResult result = Row($"v: {type}? = {body} when flag");

        Assembly assembly = ShouldBuild(result);
        File(result, "Row.cs").ShouldContain("(Flag ? ");

        Type row = assembly.GetTypes().Single(t => t.Name == "Row");
        Type stage = assembly.GetTypes().Single(t => t.Name == "Stage" && t.GetField("Review") is not null);
        object Make(bool flag) => Activator.CreateInstance(
            row, [2.5m, 3, "hi", stage.GetField("Review")!.GetValue(null), flag])!;
        PropertyInfo v = row.GetProperty("V")!;

        v.GetValue(Make(false)).ShouldBeNull();
        object? present = v.GetValue(Make(true));
        (present?.GetType() == stage ? stage.GetProperty("Name")!.GetValue(present) : present).ShouldBe(whenTrue);
    }

    [Fact]
    public void A_guarded_value_in_a_branch_is_absent_only_in_that_branch()
    {
        CompileResult result = Row("v: Decimal? = if n > 1 then (x when flag) else 0");

        Assembly assembly = ShouldBuild(result);
        Type row = assembly.GetTypes().Single(t => t.Name == "Row");
        Type stage = assembly.GetTypes().Single(t => t.Name == "Stage" && t.GetField("Review") is not null);
        object Make(int n, bool flag) => Activator.CreateInstance(
            row, [2.5m, n, "hi", stage.GetField("Open")!.GetValue(null), flag])!;
        PropertyInfo v = row.GetProperty("V")!;

        v.GetValue(Make(3, false)).ShouldBeNull();
        v.GetValue(Make(3, true)).ShouldBe(2.5m);
        v.GetValue(Make(0, false)).ShouldBe(0m);
    }

    [Theory]
    [InlineData("v: Decimal = x when flag")]
    [InlineData("v: String = s when flag")]
    [InlineData("v: Stage = st when flag")]
    public void A_guarded_value_may_be_absent_so_a_member_that_must_be_present_cannot_take_it(string member)
    {
        Row(member).Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code)
            .ShouldBe([DiagnosticCodes.OptionalAssignedToNonOptional]);
    }

    [Theory]
    [InlineData("ok: Bool = x > 0 when flag", "(!Flag || X > 0)")]
    [InlineData("ok: Bool = n > 1 when flag", "(!Flag || N > 1)")]
    public void A_guarded_Bool_is_still_the_rule_form(string member, string emitted)
    {
        CompileResult result = Row(member);

        ShouldBuild(result);
        File(result, "Row.cs").ShouldContain(emitted);
    }

    // ------------------------------------------------------------------
    // A use-case binding's argument
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("x when flag", "V: (flag ? (decimal?)(x) : null)")]
    [InlineData("x * 2 when flag", "V: (flag ? (decimal?)((x * 2)) : null)")]
    [InlineData("Rates.fee(x) when flag", "V: (flag ? (decimal?)(new Rates().Fee(x)) : null)")]
    public void A_guarded_binding_argument_keeps_its_condition(string argument, string emitted)
    {
        CompileResult result = Compile(
            new CSharpEmitter(R18CSharpApplicationTests.AppOn),
            "context Lending {",
            "  service Rates {",
            "    operation fee(x: Decimal): Decimal = x * 2",
            "  }",
            "  aggregate Loans root Loan {",
            "    entity Loan identified by LoanId {",
            "      opt: Decimal?",
            "      command setOpt(v: Decimal?) {",
            "        opt -> v",
            "      }",
            "    }",
            "  }",
            "  service LoanService {",
            $"    usecase SetOpt(loan: LoanId, x: Decimal, flag: Bool) = Loan[loan].setOpt(v: {argument})",
            "  }",
            "}");

        ShouldBuild(result);
        File(result, "LoanServiceApplication.cs").ShouldContain(emitted);
    }

    // ------------------------------------------------------------------
    // Commands: the emitted C#, the interpreter, and the executed runner agree
    // ------------------------------------------------------------------

    private static readonly string Model = Source(
        "context Lending {",
        "  service Rates {",
        "    operation fee(x: Decimal): Decimal = x * 2",
        "  }",
        "  aggregate Loans root Loan {",
        "    entity Loan identified by LoanId {",
        "      amount: Decimal = 0",
        "      bonus: Decimal = 0",
        "      opt: Decimal = 0",
        "      viaCall: Decimal? = Rates.fee(amount) when amount > 0",
        "      viaPlain: Decimal? = amount when amount > 0",
        "      command touch(): Decimal {",
        "        bonus -> (viaCall ?? 7) + (viaPlain ?? 100)",
        "        result viaCall ?? 7",
        "      }",
        "      command adjust(x: Decimal, flag: Bool) {",
        "        opt -> (Rates.fee(x) when flag) ?? 0",
        "        bonus -> (x.abs when flag) ?? 1",
        "        amount -> (x.round(1) when flag) ?? 2",
        "      }",
        "    }",
        "  }",
        "}");

    /// <summary>
    /// The executed runner (the generated C#), the interpreter over a validated model (the checker
    /// recorded each value guard), and the interpreter over a model that was only parsed, as the editor
    /// and the playground run it (the interpreter types each guard itself).
    /// </summary>
    public static TheoryData<string> Runners() => new("executed", "interpreted", "interpreted-unvalidated");

    private static ScenarioResult Run(string runner, Scenario scenario)
    {
        var (model, diagnostics) = new KoineCompiler().Parse(Model);
        diagnostics.ShouldBeEmpty();
        var sema = new SemanticModel(model!);
        if (runner != "interpreted-unvalidated")
        {
            new SemanticValidator().Validate(sema).Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        }

        ScenarioResult result = runner == "executed"
            ? ScenarioExecutor.Run(sema, scenario)
            : ScenarioInterpreter.Run(sema, scenario);
        result.Ok.ShouldBeTrue(string.Join(" | ", result.Notes));
        return result;
    }

    private static Scenario Loan(string operation, decimal amount, params (string Name, ScenarioValue Value)[] args) =>
        new(
            Target: "Loan",
            Operation: operation,
            Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
            {
                ["amount"] = ScenarioValue.FromDecimal(amount),
                ["bonus"] = ScenarioValue.FromDecimal(0m),
                ["opt"] = ScenarioValue.FromDecimal(0m),
            },
            Args: args.ToDictionary(a => a.Name, a => a.Value, StringComparer.Ordinal));

    private static decimal Number(string text) => decimal.Parse(text, CultureInfo.InvariantCulture);

    [Theory]
    [MemberData(nameof(Runners))]
    public void A_derived_value_guard_is_absent_when_its_condition_is_false(string runner)
    {
        ScenarioResult absent = Run(runner, Loan("touch", 0m));
        Number(absent.ResultingState["bonus"]).ShouldBe(107m);
        Number(absent.Result!).ShouldBe(7m);

        ScenarioResult present = Run(runner, Loan("touch", 3m));
        Number(present.ResultingState["bonus"]).ShouldBe(9m);
        Number(present.Result!).ShouldBe(6m);
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public void A_guarded_operation_with_a_fallback_takes_the_fallback_when_the_condition_is_false(string runner)
    {
        ScenarioResult off = Run(runner, Loan("adjust", 5m,
            ("x", ScenarioValue.FromDecimal(-2.25m)), ("flag", ScenarioValue.FromBool(false))));
        Number(off.ResultingState["opt"]).ShouldBe(0m);
        Number(off.ResultingState["bonus"]).ShouldBe(1m);
        Number(off.ResultingState["amount"]).ShouldBe(2m);

        ScenarioResult on = Run(runner, Loan("adjust", 5m,
            ("x", ScenarioValue.FromDecimal(-2.25m)), ("flag", ScenarioValue.FromBool(true))));
        Number(on.ResultingState["opt"]).ShouldBe(-4.5m);
        Number(on.ResultingState["bonus"]).ShouldBe(2.25m);
        Number(on.ResultingState["amount"]).ShouldBe(-2.2m);
    }

    [Fact]
    public void A_guarded_operation_with_a_fallback_is_accepted_and_emitted_conditionally()
    {
        CompileResult result = new KoineCompiler().Compile(Model, new CSharpEmitter());

        ShouldBuild(result);
        string loan = File(result, "Loan.cs");
        loan.ShouldContain("Opt = ((flag ? (decimal?)(new Rates().Fee(x)) : null) ?? 0);");
        loan.ShouldContain("Bonus = ((flag ? (decimal?)(System.Math.Abs(x)) : null) ?? 1);");
    }
}
