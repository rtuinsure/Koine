using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Conditional assignment on the Python target (ADR 0035, matrix row T23): <c>field -&gt; value when
/// condition</c> is emitted under an <c>if</c>, with its state-machine guard. The behaviour is asserted
/// by running the emitted package; the <c>mypy --strict</c> check runs where mypy is installed.
/// </summary>
public class PythonConditionalAssignmentTests
{
    private const string NoPython = "No Python interpreter available locally; run not performed. CI runs this for real.";
    private const string NoMypy = "No Python toolchain (mypy) available locally; type-check not run. CI runs this for real.";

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
            }
          }
        }
        """;

    private static IReadOnlyList<EmittedFile> Emit()
    {
        var result = new KoineCompiler().Compile(Model, new PythonEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    [Fact]
    public void The_assignment_is_emitted_under_an_if_on_its_condition()
    {
        var payment = Emit().Single(f => f.RelativePath == "billing/payment.py").Contents.ReplaceLineEndings("\n");

        payment.ShouldContain(
            "        if self.amount > limit:\n" +
            "            self.flagged = True\n" +
            "        if self.amount > limit:\n" +
            "            self.note = \"large\"\n");

        // The state-machine guard is inside the condition: a transition that does not happen
        // cannot be an illegal one.
        payment.ShouldContain(
            "        if self.amount > limit:\n" +
            "            if self.stage != Stage.OPEN:\n" +
            "                raise DomainInvariantViolationError(\"Payment\", \"illegal transition of stage to Review\")\n" +
            "            self.stage = Stage.REVIEW\n");
    }

    [Fact]
    public void The_emitted_package_assigns_only_when_the_condition_holds()
    {
        const string driver = """
            import uuid
            from decimal import Decimal

            from billing.enums.stage import Stage
            from billing.payment import Payment
            from billing.value_objects.payment_id import PaymentId
            from koine_runtime import DomainInvariantViolationError


            def pay(amount: str, note: str = "", stage: Stage = Stage.OPEN) -> Payment:
                return Payment(id=PaymentId(uuid.uuid4()), amount=Decimal(amount), note=note, stage=stage)


            limit = Decimal("1000")

            large = pay("5000")
            large.review(limit)
            assert large.flagged is True and large.note == "large", (large.flagged, large.note)

            # The case that was wrong: a small payment came out flagged, with the note "large".
            small = pay("50", note="as it was")
            small.review(limit)
            assert small.flagged is False and small.note == "as it was", (small.flagged, small.note)

            # A conditional transition that does not run is not an illegal one.
            closed = pay("50", stage=Stage.CLOSED)
            closed.escalate(limit)
            assert closed.stage is Stage.CLOSED

            opened = pay("5000")
            opened.escalate(limit)
            assert opened.stage is Stage.REVIEW

            # One that does run is still guarded by the state machine.
            illegal = pay("5000", stage=Stage.CLOSED)
            try:
                illegal.escalate(limit)
            except DomainInvariantViolationError:
                assert illegal.stage is Stage.CLOSED
            else:
                raise AssertionError("an illegal transition was allowed")
            """;

        var run = TestSupport.RunPython(Emit(), driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoPython);
        run.Ok.ShouldBeTrue(string.Join("\n", run.Errors));
    }

    [Fact]
    public void The_emitted_package_typechecks()
    {
        var check = TestSupport.TypeCheckPython(Emit());
        TestSupport.RequireOrSkip(check.ToolchainAvailable, NoMypy);
        check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));
    }
}
