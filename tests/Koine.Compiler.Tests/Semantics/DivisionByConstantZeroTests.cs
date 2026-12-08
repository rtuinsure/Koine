using Koine.Compiler.Diagnostics;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// KOI1606 (#1031) rejects a literal-zero divisor in a member's initializer. The same constant division
/// anywhere else (an assignment, an invariant, a <c>requires</c>, a spec, a lambda) passed validation, and the
/// C# target emitted it as written: Roslyn refuses <c>10 / 0</c> with CS0020, so the generated code did not
/// compile. It is now KOI1607. A non-constant numerator (<c>total / 0</c>) compiles and fails only when it
/// runs, so it is not reported.
/// </summary>
public class DivisionByConstantZeroTests
{
    private static IReadOnlyList<Diagnostic> Diagnose(string source) => new KoineCompiler().Diagnose(source);

    private static string Model(string invariant = "rate >= 0", string requires = "total >= 0", string assignment = "rate -> total") => $$"""
        context Billing {
          aggregate Invoices root Invoice {
            entity Invoice identified by InvoiceId {
              total: Int
              rate:  Int
              lines: List<Int>

              invariant {{invariant}}

              command spread {
                requires {{requires}}
                {{assignment}}
              }
            }
          }
        }
        """;

    [Theory]
    [InlineData("rate >= 0", "total >= 0", "rate -> 10 / 0")]
    [InlineData("rate >= 0", "total >= 0", "rate -> 6 / (2 - 2)")]
    [InlineData("rate >= 10 / 0", "total >= 0", "rate -> total")]
    [InlineData("rate >= 0", "total >= 10.5 / 0", "rate -> total")]
    [InlineData("lines.all(n => n < 10 / 0)", "total >= 0", "rate -> total")]
    public void A_constant_divided_by_a_constant_zero_is_rejected(string invariant, string requires, string assignment)
    {
        var divByZero = Diagnose(Model(invariant, requires, assignment)).ShouldHaveSingleItem();
        divByZero.Code.ShouldBe(DiagnosticCodes.DivisionByConstantZero);
        divByZero.Severity.ShouldBe(DiagnosticSeverity.Error);
    }

    [Fact]
    public void A_constant_division_by_zero_in_a_spec_is_rejected()
    {
        const string source = """
            context Billing {
              value Rate {
                amount: Int
                invariant Bounded
              }
              spec Bounded on Rate = amount < 1 / 0
            }
            """;

        Diagnose(source).ShouldContain(d => d.Code == DiagnosticCodes.DivisionByConstantZero);
    }

    [Fact]
    public void A_non_constant_divided_by_zero_is_not_reported()
    {
        // C# compiles `Total / 0` and throws when it runs; that is not this diagnostic's concern.
        Diagnose(Model(assignment: "rate -> total / 0")).ShouldBeEmpty();
    }

    [Fact]
    public void A_member_initializer_still_gets_KOI1606_alone()
    {
        const string source = """
            context Pricing {
              value Rate {
                amount: Int = 4 / 0
              }
            }
            """;

        Diagnose(source).ShouldHaveSingleItem().Code.ShouldBe(DiagnosticCodes.DivisionByZeroInConstantDefault);
    }

    [Fact]
    public void Compile_fails_before_the_emitter_writes_uncompilable_code()
    {
        var result = new KoineCompiler().Compile(Model(assignment: "rate -> 10 / 0"), new CSharpEmitter());
        result.Success.ShouldBeFalse();
        result.Diagnostics.ShouldContain(d => d.Code == DiagnosticCodes.DivisionByConstantZero);
    }
}
