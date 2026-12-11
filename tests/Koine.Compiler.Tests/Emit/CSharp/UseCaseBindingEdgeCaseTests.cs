using Koine.Compiler.Emit;

namespace Koine.Compiler.Tests;

/// <summary>
/// The edges of use-case bindings and of the handler seam for an unbound use case that a code review
/// found: expressions in a binding that need an operator or a using, names the seam must not reuse, and
/// two application modes that emitted C# which did not compile.
/// </summary>
public class UseCaseBindingEdgeCaseTests
{
    private static CSharpEmitterOptions AppOn => R18CSharpApplicationTests.AppOn;

    private static IReadOnlyList<EmittedFile> Emit(CSharpEmitterOptions options, string source) =>
        R18CSharpApplicationTests.Emit(options, source);

    private static string File(IReadOnlyList<EmittedFile> files, string name) =>
        R18CSharpApplicationTests.File(files, name).Contents;

    private static void ShouldCompile(IReadOnlyList<EmittedFile> files)
    {
        var (assembly, errors) = TestSupport.Compile(files);
        assembly.ShouldNotBeNull(string.Join("\n", errors));
    }

    private static readonly string Checkout = string.Join("\n",
        "context Checkout {",
        "  value Money { amount: Decimal }",
        "  aggregate Orders root Order {",
        "    entity Order identified by OrderId {",
        "      total: Money",
        "      count: Int = 0",
        "      command charge(amount: Money) {",
        "        total -> amount",
        "      }",
        "      command stamp(n: Int) {",
        "        count -> n",
        "      }",
        "    }",
        "  }",
        "  service CheckoutService {",
        "    usecase Charge(order: OrderId, unit: Money, qty: Int) = Order[order].charge(amount: unit * qty)",
        "    usecase Charge2(order: OrderId, a: Money, b: Money) = Order[order].charge(amount: a + b)",
        "    usecase Stamp(order: OrderId, tags: List<String>) = Order[order].stamp(n: tags.count + tags.sum(t => t.length))",
        "  }",
        "}",
        "");

    [Fact]
    public void A_binding_argument_gets_the_value_object_operators_and_the_using_it_needs()
    {
        var files = Emit(AppOn, Checkout);

        // `unit * qty` and `a + b` are rendered into the service, so Money has to have the operators.
        File(files, "Money.cs").ShouldContain("operator *");
        File(files, "Money.cs").ShouldContain("operator +");
        // `tags.sum(...)` is a Linq call there.
        File(files, "CheckoutServiceApplication.cs").ShouldContain("using System.Linq;");
        ShouldCompile(files);
    }

    private static readonly string Names = string.Join("\n",
        "context Lending {",
        "  service Ordering {",
        "    usecase Cancel(x: Int): List<Int>",
        "    usecase AdminCancel(y: Int)",
        "  }",
        "  service Admin {",
        "    usecase Cancel(x: Int)",
        "  }",
        "  service PaymentHandler {",
        "    usecase Payment(amount: Int)",
        "  }",
        "}",
        "");

    [Fact]
    public void A_seam_name_is_never_reused_within_a_context()
    {
        var files = Emit(AppOn, Names);

        files.Select(f => f.RelativePath).ShouldBeUnique();
        // `Admin.Cancel` would be `AdminCancel`, which `Ordering.AdminCancel` already is.
        files.ShouldContain(f => f.RelativePath.EndsWith("/AdminCancel2Request.cs", StringComparison.Ordinal));
        // `Payment` would need `IPaymentHandler`, which is the interface of the service `PaymentHandler`.
        files.Count(f => f.RelativePath.EndsWith("/IPaymentHandler.cs", StringComparison.Ordinal)).ShouldBe(1);
        ShouldCompile(files);
    }

    private static readonly string OnlyUseCases = string.Join("\n",
        "context Tools {",
        "  service Pinger {",
        "    usecase Ping(n: Int): Int",
        "    usecase Pong()",
        "  }",
        "}",
        "");

    [Fact]
    public void In_mediatr_mode_a_context_with_no_handlers_registers_no_pipeline_behaviours()
    {
        var files = Emit(AppOn with { ApplicationMediatr = true }, OnlyUseCases);

        // The two behaviours are emitted only for a context with a command or factory handler.
        files.ShouldNotContain(f => f.RelativePath.EndsWith("Behavior.cs", StringComparison.Ordinal));
        File(files, "ToolsApplicationServiceCollectionExtensions.cs").ShouldNotContain("Behavior<,>");
        ShouldCompile(files);
    }

    private static readonly string OptionalResult = string.Join("\n",
        "context Lending {",
        "  aggregate Loans root Loan {",
        "    entity Loan identified by LoanId {",
        "      limit: Int?",
        "      count: Int = 0",
        "      command bump(by: Int): Int {",
        "        count -> count + by",
        "        result count",
        "      }",
        "      command peek(): Int? {",
        "        result limit",
        "      }",
        "    }",
        "  }",
        "  service LoanService {",
        "    usecase Bump(loan: LoanId, by: Int): Int = Loan[loan].bump(by: by)",
        "    usecase Peek(loan: LoanId): Int? = Loan[loan].peek()",
        "  }",
        "}",
        "");

    [Fact]
    public void Under_the_nullable_policy_an_optional_result_is_not_made_nullable_twice()
    {
        var files = Emit(AppOn with { NotFound = CSharpNotFound.Nullable }, OptionalResult);

        // `bump` returns Int: null means "not found", and the service turns it into the exception.
        File(files, "LoanBumpHandler.cs").ShouldContain("Task<int?> HandleAsync");
        File(files, "LoanBumpHandler.cs").ShouldContain("return null;");
        // `peek` returns Int?: null is one of its results, so a miss throws in the handler itself.
        string peek = File(files, "LoanPeekHandler.cs");
        peek.ShouldContain("Task<int?> HandleAsync");
        peek.ShouldNotContain("int??");
        peek.ShouldContain("?? throw new AggregateNotFoundException(\"Loan\"");
        File(files, "LoanServiceApplication.cs")
            .ShouldContain("return await _loanPeekHandler.HandleAsync(new LoanPeekRequest(Id: loan), ct);");
        ShouldCompile(files);
    }
}
