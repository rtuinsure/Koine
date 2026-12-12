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

    [Fact]
    public void Under_the_nullable_policy_the_endpoint_of_an_optional_result_answers_404_for_the_miss_only()
    {
        var files = Emit(R18CSharpApplicationTests.ApiOn with { NotFound = CSharpNotFound.Nullable }, OptionalResult);
        string endpoints = File(files, "LendingEndpoints.cs");

        // `bump` returns Int: the handler returns null on a miss, and null is the 404.
        string bump = endpoints[endpoints.IndexOf("\"/loan/bump\"", StringComparison.Ordinal)..endpoints.IndexOf("\"/loan/peek\"", StringComparison.Ordinal)];
        bump.ShouldContain("return result is null ? Results.NotFound() : Results.Ok(result);");
        bump.ShouldNotContain("catch");

        // `peek` returns Int?: null is a result (200) and the handler throws on a miss (404).
        string peek = endpoints[endpoints.IndexOf("\"/loan/peek\"", StringComparison.Ordinal)..];
        peek.ShouldContain("return Results.Ok(result);");
        peek.ShouldContain("catch (AggregateNotFoundException)");
        peek.ShouldNotContain("result is null");
        ShouldCompile(files);
    }

    private static readonly string Arguments = string.Join("\n",
        "context Lib {",
        "  enum CopyStatus { Open, Lost }",
        "  enum LoanStatus { Open, Returned }",
        "  enum Zed { Open }",
        "  aggregate Loans root Loan {",
        "    entity Loan identified by LoanId {",
        "      status: LoanStatus = Open",
        "      copy: CopyStatus = Open",
        "      note: String = \"\"",
        "      days: Int = 0",
        "      command close(status: LoanStatus, copy: CopyStatus) {",
        "        status -> status",
        "        copy -> copy",
        "      }",
        "      command annotate(note: String, days: Int) {",
        "        note -> note",
        "        days -> days",
        "      }",
        "      create open(status: LoanStatus) {",
        "        status -> status",
        "      }",
        "    }",
        "  }",
        "  service Desk {",
        "    usecase Close(loan: LoanId) = Loan[loan].close(status: Open, copy: Open)",
        "    usecase Start(): LoanId = Loan.open(status: Open)",
        "    usecase Annotate(loan: LoanId, n: String?, d: Int?) = Loan[loan].annotate(note: if n.isPresent then n else \"none\", days: if d.isPresent then d else 0)",
        "    usecase Pick(main: LoanId, alt: LoanId?) = Loan[if alt.isPresent then alt else main].annotate(note: \"x\", days: 1)",
        "  }",
        "}",
        "");

    [Fact]
    public void A_binding_argument_is_typed_by_the_parameter_it_is_passed_to()
    {
        var files = Emit(AppOn, Arguments);
        string desk = File(files, "DeskApplication.cs");

        // `Open` is a member of three enums; each argument takes it from its parameter's own enum.
        desk.ShouldContain("new LoanCloseRequest(Id: loan, Status: LoanStatus.Open, Copy: CopyStatus.Open)");
        desk.ShouldContain("new LoanOpenRequest(Status: LoanStatus.Open)");
        // A read the same expression guards with isPresent is checked, and its value is read out where
        // it is read (P29), so the whole argument is present and is not unwrapped a second time.
        desk.ShouldContain("Days: (d is not null ? (d ?? throw new InvalidOperationException(\"checked by isPresent\")) : 0)");
        desk.ShouldContain("Id: (alt is not null ? (alt ?? throw new InvalidOperationException(\"checked by isPresent\")) : main)");
        ShouldCompile(files);
    }

    [Theory]
    [InlineData("status: Returned, copy: Returned", "KOI1219")]
    [InlineData("status: Lost, copy: Open", "KOI1219")]
    public void A_bare_enum_member_the_parameter_s_enum_does_not_declare_is_still_refused(string args, string code)
    {
        string source = Arguments.Replace("close(status: Open, copy: Open)", $"close({args})");
        source.ShouldNotBe(Arguments);

        var result = new Koine.Compiler.Services.KoineCompiler().Compile(
            [new Koine.Compiler.Services.SourceFile("lib.koi", source)], new CSharpEmitter(AppOn));

        result.Success.ShouldBeFalse();
        result.Diagnostics.ShouldContain(d => d.Code == code);
    }

    [Fact]
    public void An_optional_argument_that_is_not_guarded_is_still_refused()
    {
        string source = Arguments.Replace("days: if d.isPresent then d else 0", "days: d");
        source.ShouldNotBe(Arguments);

        var result = new Koine.Compiler.Services.KoineCompiler().Compile(
            [new Koine.Compiler.Services.SourceFile("lib.koi", source)], new CSharpEmitter(AppOn));

        result.Success.ShouldBeFalse();
        result.Diagnostics.ShouldContain(d => d.Code == "KOI1219");
    }

    [Fact]
    public void An_enum_member_inside_a_conditional_argument_is_typed_by_its_parameter_too()
    {
        // `Open` is a member of three enums. Inside a branch it is checked against the parameter's
        // enum, as a command body checks the same expression against its field's.
        string source = Arguments.Replace(
            "usecase Close(loan: LoanId) = Loan[loan].close(status: Open, copy: Open)",
            "usecase Close(loan: LoanId, back: Bool) = Loan[loan].close(status: if back then Returned else Open, copy: if back then Lost else Open)");
        source.ShouldNotBe(Arguments);

        var files = Emit(AppOn, source);
        string desk = File(files, "DeskApplication.cs");

        desk.ShouldContain("Status: (back ? LoanStatus.Returned : LoanStatus.Open), Copy: (back ? CopyStatus.Lost : CopyStatus.Open)");
        ShouldCompile(files);
    }

    [Fact]
    public void A_conditional_argument_whose_branches_are_all_shared_members_is_accepted()
    {
        // Every member is declared by two enums; a command assignment accepts this, so a binding does.
        string source = string.Join("\n",
            "context Lib {",
            "  enum CopyStatus { Open, Closed }",
            "  enum LoanStatus { Open, Closed }",
            "  aggregate Loans root Loan {",
            "    entity Loan identified by LoanId {",
            "      status: LoanStatus = Open",
            "      command close(status: LoanStatus) {",
            "        status -> status",
            "      }",
            "      command mark(flag: Bool) {",
            "        status -> if flag then Open else Closed",
            "      }",
            "    }",
            "  }",
            "  service Desk {",
            "    usecase Close(loan: LoanId, flag: Bool) = Loan[loan].close(status: if flag then Open else Closed)",
            "  }",
            "}",
            "");

        var files = Emit(AppOn, source);

        File(files, "DeskApplication.cs").ShouldContain("Status: (flag ? LoanStatus.Open : LoanStatus.Closed)");
        ShouldCompile(files);
    }

    [Fact]
    public void A_member_of_another_enum_inside_a_conditional_argument_is_still_refused()
    {
        string source = Arguments.Replace(
            "usecase Close(loan: LoanId) = Loan[loan].close(status: Open, copy: Open)",
            "usecase Close(loan: LoanId, back: Bool) = Loan[loan].close(status: if back then Lost else Open, copy: Open)");
        source.ShouldNotBe(Arguments);

        var result = new Koine.Compiler.Services.KoineCompiler().Compile(
            [new Koine.Compiler.Services.SourceFile("lib.koi", source)], new CSharpEmitter(AppOn));

        result.Success.ShouldBeFalse();
    }

    private static readonly string ValueObjectIdentity = string.Join("\n",
        "context Lib {",
        "  value Isbn { code: String  check: String }",
        "  aggregate Books root Book {",
        "    entity Book identified by Isbn {",
        "      title: String = \"\"",
        "      command retitle(title: String) {",
        "        title -> title",
        "      }",
        "    }",
        "  }",
        "  readmodel BookCard from Book { title }",
        "  query GetBook(isbn: Isbn): BookCard",
        "  service Desk {",
        "    usecase Retitle(book: Isbn, title: String) = Book[book].retitle(title: title)",
        "  }",
        "}",
        "");

    [Theory]
    [InlineData("Throw")]
    [InlineData("Nullable")]
    [InlineData("Result")]
    public void An_identity_the_model_declares_as_a_value_object_is_reported_missing_as_it_is(string notFound)
    {
        // A declared value object has no `Value` to unwrap, unlike an identity type Koine generates.
        CSharpNotFound policy = Enum.Parse<CSharpNotFound>(notFound);
        var files = Emit(AppOn with { NotFound = policy }, ValueObjectIdentity);

        foreach (EmittedFile file in files)
        {
            file.Contents.ShouldNotContain("AggregateNotFoundException(\"Book\", request.Id.Value)");
            file.Contents.ShouldNotContain(".Value)");
        }

        if (policy == CSharpNotFound.Throw)
        {
            File(files, "BookRetitleHandler.cs").ShouldContain("throw new AggregateNotFoundException(\"Book\", request.Id);");
            File(files, "GetBookHandler.cs").ShouldContain("throw new AggregateNotFoundException(\"Book\", query.Isbn);");
        }

        ShouldCompile(files);
    }

    [Fact]
    public void A_generated_identity_type_is_still_reported_missing_by_its_value()
    {
        var files = Emit(AppOn, Arguments);

        File(files, "LoanCloseHandler.cs").ShouldContain("throw new AggregateNotFoundException(\"Loan\", request.Id.Value);");
    }
}
