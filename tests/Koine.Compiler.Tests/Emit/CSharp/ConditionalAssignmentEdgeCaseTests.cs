using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>
/// The edges of a conditional assignment (ADR 0035) a code review found: a condition that needs a
/// parameter's type on a state-machine field, an optional condition, a refusal that could be switched
/// off, the rewrite the refusal suggests, and what the scenario runners report for a command with
/// several assignments to one field.
/// </summary>
public class ConditionalAssignmentEdgeCaseTests
{
    private static readonly string Model = string.Join("\n",
        "context Billing {",
        "  enum Stage { Open, Review, Closed }",
        "  value Money { amount: Decimal  currency: String }",
        "",
        "  aggregate Payments root Payment {",
        "    event Noted { note: String }",
        "",
        "    entity Payment identified by PaymentId {",
        "      amount: Decimal",
        "      flagged: Bool = false",
        "      flag: Bool = true",
        "      note: String = \"\"",
        "      stage: Stage = Open",
        "",
        "      states stage {",
        "        Open -> Review",
        "        Review -> Closed",
        "      }",
        "",
        "      command escalate(prices: List<Money>, cap: Money) {",
        "        stage -> Review when prices.sum(p => p) == cap",
        "      }",
        "",
        "      command mark(prices: List<Money>, cap: Money) {",
        "        flagged -> true when prices.sum(p => p) == cap",
        "      }",
        "",
        "      command nested(n: Int) {",
        "        flag -> (n > 1 when n > 3) && flag",
        "      }",
        "",
        "      command route(a: Bool, b: Bool) {",
        "        stage -> Review when a",
        "        stage -> Closed when b",
        "      }",
        "",
        "      command relabel(text: String, limit: Decimal) {",
        "        note -> text",
        "        note -> \"large\" when amount > limit",
        "      }",
        "",
        "      command reflag(limit: Decimal) {",
        "        flagged -> true when amount > limit",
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

    private static CompileResult Compile(string source, IEmitter emitter) =>
        new KoineCompiler().Compile([new SourceFile("billing.koi", source)], emitter);

    private static string Emitted(IEmitter emitter, string fileSuffix)
    {
        CompileResult result = Compile(Model, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files.Single(f => f.RelativePath.EndsWith(fileSuffix, StringComparison.OrdinalIgnoreCase)).Contents;
    }

    private static Scenario Payment(
        string operation, decimal amount = 1m, string stage = "Open", string note = "", bool flagged = false,
        params (string Name, ScenarioValue Value)[] args) =>
        new(
            Target: "Payment",
            Operation: operation,
            Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
            {
                ["amount"] = ScenarioValue.FromDecimal(amount),
                ["flagged"] = ScenarioValue.FromBool(flagged),
                ["note"] = ScenarioValue.FromString(note),
                ["stage"] = ScenarioValue.Enum(stage),
            },
            Args: args.ToDictionary(a => a.Name, a => a.Value, StringComparer.Ordinal));

    public static TheoryData<string> Runners() => new("executed", "interpreted");

    private static ScenarioResult Run(string runner, Scenario scenario) =>
        runner == "executed" ? ScenarioExecutor.Run(Sema.Value, scenario) : ScenarioInterpreter.Run(Sema.Value, scenario);

    private static List<ScenarioStep.Transition> Transitions(ScenarioResult result) =>
        result.Steps.OfType<ScenarioStep.Transition>().ToList();

    // ------------------------------------------------------------------
    // The emitted code
    // ------------------------------------------------------------------

    [Fact]
    public void A_condition_on_a_state_field_is_translated_with_the_parameter_types()
    {
        string payment = Emitted(new CSharpEmitter(), "/Payment.cs");

        // Summing value objects folds with their `+`; without the parameter's type it was written as a
        // numeric `Sum`, which does not compile. The state-machine field and the plain field agree.
        payment.ShouldNotContain("prices.Sum(p => p)");
        payment.Split('\n').Count(l => l.Contains("__sum") && l.Contains(".Aggregate((a, b) => a + b)")).ShouldBe(2);
    }

    [Fact]
    public void Python_keeps_the_condition_of_a_guard_below_the_top_of_a_value()
    {
        // `(n > 1 when n > 3) && flag`: the guard is a rule that holds when its condition fails, the
        // reading C# gives it (`!(n > 3) || n > 1`). Python used to write the body alone.
        Emitted(new CSharpEmitter(), "/Payment.cs").ShouldContain("Flag = (!(n > 3) || n > 1) && Flag;");
        Emitted(new PythonEmitter(), "/payment.py").ShouldContain("self.flag = (((not ((n > 3))) or ((n > 1))) and self.flag)");
    }

    // ------------------------------------------------------------------
    // Validation
    // ------------------------------------------------------------------

    [Fact]
    public void An_optional_Bool_is_not_a_condition()
    {
        string source = Model.Replace(
            "      command reflag(limit: Decimal) {\n        flagged -> true when amount > limit",
            "      command reflag(maybe: Bool?) {\n        flagged -> true when maybe");
        source.ShouldNotBe(Model);

        CompileResult result = Compile(source, new CSharpEmitter());

        result.Success.ShouldBeFalse();
        Diagnostic refused = result.Diagnostics.Single(d => d.Code == DiagnosticCodes.AssignmentConditionNotBoolean);
        refused.Message.ShouldContain("optional Bool");

        // With a fallback it is a plain Bool again.
        Compile(source.Replace("when maybe", "when maybe ?? false"), new CSharpEmitter()).Success.ShouldBeTrue();
    }

    [Fact]
    public void A_later_assignment_of_an_optional_value_ends_an_earlier_narrowing()
    {
        string source = string.Join("\n",
            "context Billing {",
            "  aggregate Payments root Payment {",
            "    event Noted { note: String }",
            "    entity Payment identified by PaymentId {",
            "      note: String?",
            "      command renote(x: String?, on: Bool) {",
            "        note -> \"a\"",
            "        note -> x when on",
            "        emit Noted(note: note)",
            "      }",
            "    }",
            "  }",
            "}",
            "");

        // `note` may be absent again after the second assignment, so the payload is refused instead
        // of being emitted with a `?? throw` that fires at run time.
        CompileResult result = Compile(source, new CSharpEmitter());
        result.Success.ShouldBeFalse();
        result.Diagnostics.ShouldContain(d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains("'note'"));

        // The narrowing itself still works when nothing un-narrows it.
        Compile(source.Replace("        note -> x when on\n", ""), new CSharpEmitter()).Success.ShouldBeTrue();
    }

    // ------------------------------------------------------------------
    // The refusal (KOI1703)
    // ------------------------------------------------------------------

    private static List<Diagnostic> Koi1703(CompileResult result) =>
        result.Diagnostics.Where(d => d.Code == DiagnosticCodes.ConditionalAssignmentUnsupportedByTarget).ToList();

    [Fact]
    public void The_refusal_does_not_suggest_the_if_form_for_a_state_machine_field()
    {
        List<Diagnostic> refused = Koi1703(Compile(Model, new TypeScriptEmitter()));

        Diagnostic onState = refused.First(d => d.Message.Contains("'stage' in 'Payment.escalate'"));
        onState.Message.ShouldContain("governed by a 'states' block");
        onState.Message.ShouldNotContain("stage -> if");

        Diagnostic onPlain = refused.First(d => d.Message.Contains("'flagged' in 'Payment.mark'"));
        onPlain.Message.ShouldContain("flagged -> if <condition> then <value> else flagged");
    }

    [Fact]
    public void The_refusal_cannot_be_switched_off_in_the_source()
    {
        string source = Model.Replace("stage -> Review when a", "stage -> Review when a // koine:disable KOI1703");
        source.ShouldNotBe(Model);
        int expected = Koi1703(Compile(Model, new TypeScriptEmitter())).Count;

        CompileResult result = Compile(source, new TypeScriptEmitter());

        result.Success.ShouldBeFalse();
        result.Files.ShouldBeEmpty();
        Koi1703(result).Count.ShouldBe(expected);
    }

    // ------------------------------------------------------------------
    // What the scenario runners report
    // ------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Runners))]
    public void A_skipped_conditional_assignment_is_not_reported_after_an_assignment_to_the_same_field(string runner)
    {
        // `note -> text` runs; `note -> "large" when amount > limit` does not (50 is under 1000).
        ScenarioResult result = Run(runner, Payment(
            "relabel", amount: 50m, note: "old",
            args: [("text", ScenarioValue.FromString("new")), ("limit", ScenarioValue.FromDecimal(1000m))]));

        result.Ok.ShouldBeTrue(string.Join(" | ", result.Notes));
        Transitions(result).Count(t => t.Field == "note").ShouldBe(1);
        result.ResultingState["note"].ShouldBe("new");
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public void A_conditional_assignment_that_ran_is_reported_even_when_the_value_did_not_change(string runner)
    {
        // `flagged` is already true and the condition holds: the assignment ran.
        ScenarioResult result = Run(runner, Payment(
            "reflag", amount: 5000m, flagged: true, args: ("limit", ScenarioValue.FromDecimal(1000m))));

        result.Ok.ShouldBeTrue(string.Join(" | ", result.Notes));
        ScenarioStep.Transition step = Transitions(result).ShouldHaveSingleItem();
        (step.Field, step.From, step.To).ShouldBe(("flagged", "true", "true"));
    }

    [Fact]
    public void A_refused_transition_is_shown_as_written_and_blamed_on_the_right_statement()
    {
        // From Open, `stage -> Closed` is illegal (only Review leads to Closed). `a` is false, so the
        // first statement never runs: the refusal is the second statement's.
        ScenarioResult result = ScenarioExecutor.Run(Sema.Value, Payment(
            "route", stage: "Open",
            args: [("a", ScenarioValue.FromBool(false)), ("b", ScenarioValue.FromBool(true))]));

        result.Ok.ShouldBeFalse();
        ScenarioStep.Precondition refused = result.Steps.OfType<ScenarioStep.Precondition>()
            .Single(p => p.Outcome == CheckOutcome.Failed);
        refused.Message.ShouldBe("illegal transition of stage to Closed");
        refused.Condition.ShouldStartWith("stage -> Closed");
        refused.Condition.ShouldContain("when");
    }
}
