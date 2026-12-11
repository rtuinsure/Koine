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
        "      qty: Int = 3",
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
        "",
        "      command even() {",
        "        flagged -> true when qty / 2 * 2 == qty",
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

    /// <summary>
    /// The one KOI0509 a refused guard reports. A guard whose body is not a plain Bool is a value guard,
    /// typed optional, so the value may also be refused for its type (KOI0401 for a field that must be
    /// present, KOI0404 for a selector that must be). Nothing else may be reported.
    /// </summary>
    private static Diagnostic TheGuardRefusal(CompileResult result)
    {
        result.Success.ShouldBeFalse();
        List<Diagnostic> errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        errors.Select(d => d.Code).Distinct()
            .Except([DiagnosticCodes.GuardedAssignment, DiagnosticCodes.OptionalAssignedToNonOptional, DiagnosticCodes.AggregateSelectorOptional])
            .ShouldBeEmpty(string.Join("\n", errors));
        return errors.Single(d => d.Code == DiagnosticCodes.GuardedAssignment);
    }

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

    [Fact]
    public void The_refusal_survives_an_error_the_build_suppresses_elsewhere()
    {
        // `stage -> Closed` from a state no rule leads out of is KOI0703. Suppressed, it no longer
        // stops the emit, so it must not stop the target check either.
        string source = Model.Replace(
            "        stage -> Closed when b",
            "        stage -> Closed when b\n      }\n\n      command reopen() {\n        stage -> Open // koine:disable KOI0703");
        source.ShouldNotBe(Model);
        Compile(source, new CSharpEmitter()).Diagnostics.ShouldNotContain(d => d.Code == DiagnosticCodes.UnreachableTransition);

        CompileResult result = Compile(source, new TypeScriptEmitter());

        result.Success.ShouldBeFalse();
        result.Files.ShouldBeEmpty();
        Koi1703(result).ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData("flagged -> let big = amount > limit in true when big")]
    [InlineData("note -> let big = amount > limit, huge = big in \"large\" when huge")]
    [InlineData("stage -> let big = amount > limit in Review when big")]
    public void A_when_under_a_let_is_not_a_condition_and_is_refused(string assignment)
    {
        string source = Model.Replace("        flagged -> true when amount > limit", "        " + assignment);
        source.ShouldNotBe(Model);

        CompileResult result = Compile(source, new CSharpEmitter());

        result.Success.ShouldBeFalse();
        Diagnostic refused = TheGuardRefusal(result);
        refused.Message.ShouldContain("inside a 'let'");
    }

    [Fact]
    public void A_when_after_a_value_that_is_not_a_Bool_inside_a_value_is_refused()
    {
        // In a branch of an `if` the guard is not the assignment's condition, and "large" is no rule.
        string source = Model.Replace(
            "        flagged -> true when amount > limit",
            "        note -> if amount > 1 then (\"large\" when amount > limit) else note");
        source.ShouldNotBe(Model);

        CompileResult result = Compile(source, new CSharpEmitter());

        result.Success.ShouldBeFalse();
        Diagnostic refused = TheGuardRefusal(result);
        refused.Message.ShouldContain("not a Bool");
    }

    [Theory]
    // A let name: the guard's body has a type only where the let is in scope.
    [InlineData("note -> if amount > 1 then (let s = \"x\" in s when amount > limit) else note", "'String'")]
    [InlineData("note -> let s = \"x\" in if amount > 1 then (s when amount > limit) else note", "'String'")]
    // A lambda parameter.
    [InlineData("qty -> counts.sum(n => n when amount > limit)", "'Int'")]
    // A rule is a plain Bool: the emitters write the body alone after an optional one.
    [InlineData("flagged -> (maybe when amount > limit) ?? false", "optional Bool")]
    [InlineData("maybe -> if amount > 1 then (maybe when amount > limit) else maybe", "optional Bool")]
    public void A_when_the_emitters_would_drop_inside_a_value_is_refused(string assignment, string why)
    {
        string source = Model
            .Replace("      flagged: Bool = false", "      flagged: Bool = false\n      maybe: Bool?\n      counts: List<Int>")
            .Replace("        flagged -> true when amount > limit", "        " + assignment);
        source.ShouldContain(assignment);

        CompileResult result = Compile(source, new CSharpEmitter());

        result.Success.ShouldBeFalse();
        Diagnostic refused = TheGuardRefusal(result);
        refused.Message.ShouldContain(why);
        refused.Message.ShouldContain("not a rule");
    }

    [Fact]
    public void A_when_under_a_let_in_the_value_of_a_conditional_assignment_is_refused()
    {
        // The outer `when` is the condition; the inner one is buried under the let and would vanish.
        string source = Model.Replace(
            "        flagged -> true when amount > limit",
            "        note -> (let s = \"x\" in s when flag) when amount > limit");
        source.ShouldNotBe(Model);

        CompileResult result = Compile(source, new CSharpEmitter());

        result.Success.ShouldBeFalse();
        Diagnostic refused = TheGuardRefusal(result);
        refused.Message.ShouldContain("inside a 'let'");
    }

    [Fact]
    public void A_condition_that_is_itself_a_when_is_judged_as_a_condition_only()
    {
        // `"x" when flag` is the condition: KOI0510 reports it once, and the value check stays out of it.
        string source = Model.Replace(
            "        flagged -> true when amount > limit",
            "        flagged -> true when (\"x\" when flag)");
        source.ShouldNotBe(Model);

        CompileResult result = Compile(source, new CSharpEmitter());

        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.Code).ShouldBe([DiagnosticCodes.AssignmentConditionNotBoolean]);
    }

    [Fact]
    public void A_Bool_rule_that_reads_a_let_or_lambda_name_inside_a_value_is_still_the_rule_form()
    {
        string source = Model
            .Replace("      flagged: Bool = false", "      flagged: Bool = false\n      counts: List<Int>")
            .Replace(
                "        flagged -> true when amount > limit",
                "        flagged -> let big = amount > limit in (flag when big) && counts.all(n => n > 0 when big)");
        source.ShouldContain("counts.all");

        CompileResult result = Compile(source, new CSharpEmitter());

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        string payment = result.Files.Single(f => f.RelativePath.EndsWith("Payment.cs", StringComparison.Ordinal)).Contents;
        payment.ShouldContain("((!big || Flag) && Counts.All(n => (!big || n > 0)))");
    }

    [Fact]
    public void A_let_inside_the_condition_or_the_value_is_still_a_conditional_assignment()
    {
        string source = Model.Replace(
            "        flagged -> true when amount > limit",
            "        flagged -> (let on = true in on) when (let big = amount > limit in big)");
        source.ShouldNotBe(Model);

        CompileResult result = Compile(source, new CSharpEmitter());

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
    }

    [Fact]
    public void A_factory_initialization_with_a_when_under_a_let_is_refused_too()
    {
        string source = string.Join("\n",
            "context Billing {",
            "  aggregate Payments root Payment {",
            "    entity Payment identified by PaymentId {",
            "      amount: Decimal",
            "      flagged: Bool = false",
            "      create open(amount: Decimal) {",
            "        amount -> amount",
            "        flagged -> let big = amount > 10 in true when big",
            "      }",
            "    }",
            "  }",
            "}",
            "");

        CompileResult result = Compile(source, new CSharpEmitter());

        result.Success.ShouldBeFalse();
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
            .ShouldAllBe(d => d.Code == DiagnosticCodes.GuardedAssignment);
    }

    // `requires stage == Open` restates the guard of the FIRST transition out of Open only. Once
    // `stage -> Review` may have run, `stage -> Closed` (legal from Open alone) has to be checked.
    private static readonly string TwoTransitions = string.Join("\n",
        "context Billing {",
        "  enum Stage { Open, Review, Closed }",
        "",
        "  aggregate Payments root Payment {",
        "    entity Payment identified by PaymentId {",
        "      amount: Decimal",
        "      stage: Stage = Open",
        "",
        "      states stage {",
        "        Open -> Review, Closed",
        "      }",
        "",
        "      command settle(big: Bool, done: Bool) {",
        "        requires stage == Open",
        "        stage -> Review when big",
        "        stage -> Closed when done",
        "      }",
        "    }",
        "  }",
        "}",
        "");

    [Fact]
    public void A_second_transition_keeps_its_guard_although_a_precondition_names_its_source()
    {
        CompileResult csharp = Compile(TwoTransitions, new CSharpEmitter());
        csharp.Success.ShouldBeTrue(string.Join("\n", csharp.Diagnostics.Select(d => d.ToString())));
        string payment = csharp.Files.Single(f => f.RelativePath.EndsWith("Payment.cs", StringComparison.Ordinal)).Contents;
        payment.ShouldNotContain("illegal transition of stage to Review");
        payment.ShouldContain("illegal transition of stage to Closed");

        CompileResult python = Compile(TwoTransitions, new PythonEmitter());
        python.Success.ShouldBeTrue(string.Join("\n", python.Diagnostics.Select(d => d.ToString())));
        string paymentPy = python.Files.Single(f => f.RelativePath.EndsWith("payment.py", StringComparison.Ordinal)).Contents;
        paymentPy.ShouldNotContain("illegal transition of stage to Review");
        paymentPy.ShouldContain("illegal transition of stage to Closed");
    }

    [Theory]
    [InlineData(true, false, "Review")]
    [InlineData(false, true, "Closed")]
    [InlineData(false, false, "Open")]
    public void One_of_two_transitions_out_of_the_same_state_runs(bool big, bool done, string expected)
    {
        ScenarioResult result = RunTwoTransitions(big, done);

        result.Ok.ShouldBeTrue(string.Join(" | ", result.Notes));
        result.ResultingState["stage"].ShouldBe(expected);
    }

    [Fact]
    public void Two_transitions_in_one_command_cannot_make_a_move_the_state_machine_forbids()
    {
        // Open -> Review runs, and Review -> Closed is not a rule.
        ScenarioResult result = RunTwoTransitions(big: true, done: true);

        result.Ok.ShouldBeFalse();
        result.Steps.OfType<ScenarioStep.Precondition>()
            .Single(p => p.Outcome == CheckOutcome.Failed)
            .Message.ShouldBe("illegal transition of stage to Closed");
    }

    private static ScenarioResult RunTwoTransitions(bool big, bool done)
    {
        var (model, diagnostics) = new KoineCompiler().Parse(TwoTransitions);
        diagnostics.ShouldBeEmpty();
        return ScenarioExecutor.Run(new SemanticModel(model!), new Scenario(
            Target: "Payment",
            Operation: "settle",
            Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
            {
                ["amount"] = ScenarioValue.FromDecimal(1m),
                ["stage"] = ScenarioValue.Enum("Open"),
            },
            Args: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
            {
                ["big"] = ScenarioValue.FromBool(big),
                ["done"] = ScenarioValue.FromBool(done),
            }));
    }

    // ------------------------------------------------------------------
    // What the scenario runners report
    // ------------------------------------------------------------------

    [Fact]
    public void The_executed_runner_reports_what_the_emitted_code_did_not_what_was_predicted()
    {
        // `qty / 2 * 2 == qty` with qty 3: the emitted C# divides integers (2 != 3, no assignment).
        // Whatever the interpreter makes of the division, the field did not change, so the executed
        // run must not report an assignment.
        // The interpreter divides exactly (1.5 * 2 == 3) and so predicts the assignment: the two
        // disagree, which is the case under test.
        Transitions(ScenarioInterpreter.Run(Sema.Value, Payment("even"))).ShouldHaveSingleItem();

        ScenarioResult result = ScenarioExecutor.Run(Sema.Value, Payment("even"));

        result.Ok.ShouldBeTrue(string.Join(" | ", result.Notes));
        result.ResultingState["flagged"].ShouldBe("false");
        Transitions(result).ShouldBeEmpty();
    }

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
