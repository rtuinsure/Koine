using Koine.Compiler.Ast;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>
/// A conditional assignment, <c>field -&gt; value when condition</c> (ADR 0035): the field is assigned
/// only when the condition holds. Before, a guard on an assigned value changed nothing about WHETHER
/// the assignment ran: a Bool value became <c>!condition || value</c> and any other value was assigned
/// regardless. The behaviour is proven twice, on the emitted C# (compiled and run by
/// <see cref="ScenarioExecutor"/>) and on the model-level <see cref="ScenarioInterpreter"/>, which
/// have to agree.
/// </summary>
public class ConditionalAssignmentTests
{
    private const string Model = """
        context Billing {
          enum Stage { Open, Review, Closed }

          aggregate Payments root Payment {
            entity Payment identified by PaymentId {
              amount: Decimal
              flagged: Bool = false
              note: String = ""
              stage: Stage = Open

              states stage {
                Open -> Review
              }

              command review(limit: Decimal) {
                requires amount > 0 "amount must be positive"
                flagged -> true when amount > limit
                note -> "large" when amount > limit
              }

              command escalate(limit: Decimal) {
                stage -> Review when amount > limit
              }

              command relabel(text: String) {
                note -> text
                flagged -> true when note == "urgent"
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
        return result.Files.Single(f => f.RelativePath.EndsWith("/Payment.cs", StringComparison.Ordinal)).Contents;
    }

    private static Scenario Payment(
        string operation, decimal amount, string stage = "Open", string note = "", bool flagged = false,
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

    private static (string Name, ScenarioValue Value) Limit(decimal limit) => ("limit", ScenarioValue.FromDecimal(limit));

    /// <summary>Both runners: the emitted C#, and the interpreter over the model.</summary>
    public static TheoryData<string> Runners() => new("executed", "interpreted");

    private static ScenarioResult Run(string runner, Scenario scenario) =>
        runner == "executed" ? ScenarioExecutor.Run(Sema.Value, scenario) : ScenarioInterpreter.Run(Sema.Value, scenario);

    // ------------------------------------------------------------------
    // The emitted C#
    // ------------------------------------------------------------------

    [Fact]
    public void The_assignment_is_emitted_inside_an_if_on_its_condition()
    {
        var code = Emitted().ReplaceLineEndings("\n");

        code.ShouldContain(
            "        if (Amount > limit)\n" +
            "        {\n" +
            "            Flagged = true;\n" +
            "        }\n");
        code.ShouldContain(
            "        if (Amount > limit)\n" +
            "        {\n" +
            "            Note = \"large\";\n" +
            "        }\n");

        // Neither of the two old renderings.
        code.ShouldNotContain("|| true");
        code.ShouldNotContain("\n        Note = \"large\";\n");
    }

    [Fact]
    public void A_state_machine_guard_moves_inside_the_condition()
    {
        // A transition that does not happen cannot be an illegal one.
        Emitted().ReplaceLineEndings("\n").ShouldContain(
            "        if (Amount > limit)\n" +
            "        {\n" +
            "            if (Stage != Stage.Open)\n" +
            "            {\n" +
            "                throw new DomainInvariantViolationException(\n" +
            "                    type: nameof(Payment),\n" +
            "                    rule: \"illegal transition of stage to Review\");\n" +
            "            }\n" +
            "            Stage = Stage.Review;\n" +
            "        }\n");
    }

    [Fact]
    public void An_unconditional_assignment_is_emitted_as_before()
    {
        Emitted().ReplaceLineEndings("\n").ShouldContain("        Note = text;\n");
    }

    // ------------------------------------------------------------------
    // Behaviour, on both runners
    // ------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Runners))]
    public void When_the_condition_holds_the_field_is_assigned(string runner)
    {
        ScenarioResult result = Run(runner, Payment("review", amount: 5000m, args: Limit(1000m)));

        result.Ok.ShouldBeTrue(string.Join(" | ", result.Notes));
        result.ResultingState["flagged"].ShouldBe("true");
        result.ResultingState["note"].ShouldBe("large");
        result.Steps.OfType<ScenarioStep.Transition>().Select(t => t.Field).ShouldBe(["flagged", "note"]);
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public void When_the_condition_fails_the_field_keeps_its_value(string runner)
    {
        // The case that was wrong: a small payment came out flagged, with the note "large".
        ScenarioResult result = Run(runner, Payment("review", amount: 50m, note: "as it was", args: Limit(1000m)));

        result.Ok.ShouldBeTrue(string.Join(" | ", result.Notes));
        result.ResultingState["flagged"].ShouldBe("false");
        result.ResultingState["note"].ShouldBe("as it was");
        result.Steps.OfType<ScenarioStep.Transition>().ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public void A_conditional_state_transition_that_does_not_run_is_not_an_illegal_one(string runner)
    {
        // From Closed, `stage -> Review` is illegal. Below the limit it is never attempted.
        ScenarioResult skipped = Run(runner, Payment("escalate", amount: 50m, stage: "Closed", args: Limit(1000m)));
        skipped.Ok.ShouldBeTrue(string.Join(" | ", skipped.Notes));
        skipped.ResultingState["stage"].ShouldBe("Closed");

        // Above the limit it is attempted, and legal only from Open.
        ScenarioResult legal = Run(runner, Payment("escalate", amount: 5000m, stage: "Open", args: Limit(1000m)));
        legal.Ok.ShouldBeTrue(string.Join(" | ", legal.Notes));
        legal.ResultingState["stage"].ShouldBe("Review");
    }

    [Fact]
    public void A_conditional_state_transition_that_runs_is_still_guarded()
    {
        ScenarioResult illegal = ScenarioExecutor.Run(
            Sema.Value, Payment("escalate", amount: 5000m, stage: "Closed", args: Limit(1000m)));

        illegal.Ok.ShouldBeFalse();
        illegal.ResultingState["stage"].ShouldBe("Closed");
    }

    [Theory]
    [MemberData(nameof(Runners))]
    public void A_condition_sees_the_assignments_before_it(string runner)
    {
        // Assignments run in order, so the condition reads the note the line above just wrote.
        ScenarioResult urgent = Run(runner, Payment("relabel", amount: 1m, args: ("text", ScenarioValue.FromString("urgent"))));
        urgent.ResultingState["flagged"].ShouldBe("true");

        ScenarioResult routine = Run(runner, Payment("relabel", amount: 1m, note: "urgent", args: ("text", ScenarioValue.FromString("routine"))));
        routine.ResultingState["flagged"].ShouldBe("false");
    }
}
