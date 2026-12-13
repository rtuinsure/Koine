using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// A <c>when</c> below the top of a rule, whose body is a spec named alone, on the Python target: the
/// rule must hold only where its condition does. A spec's name is not a member, so its type was not
/// known and the condition was dropped without a word. The emitted package is run.
/// </summary>
public class PythonNestedWhenGuardTests
{
    private const string NoPython = "No Python interpreter available locally; run not performed. CI runs this for real.";

    private const string Model = """
        context Shop {
          value Refund {
            total:  Int
            paid:   Int
            closed: Bool
            invariant paid >= 0 && (InFull when closed) "a closed refund is paid in full"
          }

          spec InFull on Refund = paid == total
        }
        """;

    [Fact]
    public void A_guard_on_a_spec_named_alone_applies_only_where_its_condition_holds()
    {
        var result = new KoineCompiler().Compile(Model, new PythonEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string driver = """
            from koine_runtime import DomainInvariantViolationError
            from shop.value_objects.refund import Refund

            Refund(total=10, paid=0, closed=False)
            Refund(total=10, paid=10, closed=True)

            try:
                Refund(total=10, paid=0, closed=True)
            except DomainInvariantViolationError:
                pass
            else:
                raise AssertionError("a closed refund that is not paid in full was accepted")
            """;

        var run = TestSupport.RunPython(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoPython);
        run.Ok.ShouldBeTrue(string.Join("\n", run.Errors));
    }
}
