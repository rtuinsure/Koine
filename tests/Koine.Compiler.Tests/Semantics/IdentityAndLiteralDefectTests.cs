using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Proposal P26, defects D4 and D5: a member read through an identity, and an integer literal outside
/// the 32-bit range. Both used to validate and then emit C# that did not compile. D4 is refused by the
/// language; D5 only by the C# target (<c>KOI1706</c>), whose <c>Int</c> is 32 bits: Java, Kotlin and
/// Rust write <c>Int</c> as 64 bits and keep the literal. The forms that were always valid still compile.
/// </summary>
public class IdentityAndLiteralDefectTests
{
    private static CompileResult Compile(string source) =>
        new KoineCompiler().Compile([new SourceFile("model.koi", source)], new CSharpEmitter());

    private static List<Diagnostic> Errors(CompileResult result, string code) =>
        result.Diagnostics.Where(d => d.Code == code && d.Severity == DiagnosticSeverity.Error).ToList();

    private static void ShouldCompile(CompileResult result)
    {
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        var (assembly, errors) = TestSupport.Compile(result.Files);
        errors.ShouldBeEmpty();
        assembly.ShouldNotBeNull();
    }

    // ---- D4: a member read through an identity ----

    private static string Sales(string members, string extra = "") => string.Join("\n",
        "context Sales {",
        extra,
        "  aggregate Orders root Order {",
        "    entity Order identified by OrderId {",
        "      customer: CustomerId",
        "      maybe: CustomerId?",
        "      seq: TicketId",
        "      ids: List<CustomerId>",
        "      count: Int",
        members,
        "    }",
        "  }",
        "}",
        "");

    [Theory]
    [InlineData("      name: String = customer.name", "CustomerId", "name")]
    [InlineData("      name: String = customer.nonsense", "CustomerId", "nonsense")]
    [InlineData("      name: String = seq.label", "TicketId", "label")]
    [InlineData("      command poke() {\n        count -> id.nonsense\n      }", "OrderId", "nonsense")]
    [InlineData("      name: String = if maybe.isPresent then maybe.name else \"\"", "CustomerId", "name")]
    [InlineData("      found: Bool = ids.any(i => i.name == \"x\")", "CustomerId", "name")]
    [InlineData("      command rename(other: CustomerId) {\n        count -> other.size\n      }", "CustomerId", "size")]
    public void A_member_read_through_a_generated_identity_is_refused(string member, string identity, string name)
    {
        CompileResult result = Compile(Sales(member));

        Diagnostic error = Errors(result, DiagnosticCodes.UnknownMember).ShouldHaveSingleItem();
        error.Message.ShouldContain($"'{name}'");
        error.Message.ShouldContain($"'{identity}'");
        error.Message.ShouldContain("identity");
    }

    [Theory]
    [InlineData("  value Ref {\n    c: CustomerId\n    n: String = c.name\n  }")]
    [InlineData("  readmodel OrderRow from Order {\n    id\n    name: String = customer.name\n  }")]
    public void A_member_read_through_an_identity_is_refused_outside_the_entity(string extra)
    {
        CompileResult result = Compile(Sales("", extra));

        Diagnostic error = Errors(result, DiagnosticCodes.UnknownMember).ShouldHaveSingleItem(string.Join("\n", result.Diagnostics));
        error.Message.ShouldContain("'CustomerId' is an identity");
    }

    [Fact]
    public void The_refusal_points_at_the_member_access()
    {
        CompileResult result = Compile(Sales("      name: String = customer.name"));

        Diagnostic error = Errors(result, DiagnosticCodes.UnknownMember).ShouldHaveSingleItem();
        error.Line.ShouldBe(10);
        error.Column.ShouldBe(22);
    }

    [Fact]
    public void Every_read_through_an_identity_is_reported()
    {
        CompileResult result = Compile(Sales(string.Join("\n",
            "      a: String = customer.name",
            "      b: String = customer.email")));

        Errors(result, DiagnosticCodes.UnknownMember).Count.ShouldBe(2);
    }

    [Fact]
    public void An_unguarded_optional_identity_keeps_its_optional_dereference_error_only()
    {
        CompileResult result = Compile(Sales("      name: String = maybe.name"));

        Errors(result, DiagnosticCodes.OptionalDereference).ShouldHaveSingleItem();
        Errors(result, DiagnosticCodes.UnknownMember).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("      same: Bool = customer.value == seq.value")]
    [InlineData("      command poke() {\n        requires id.value != customer.value \"distinct\"\n        count -> 1\n      }")]
    public void An_identity_s_value_is_still_readable(string member)
    {
        // `value` is not a member read D4 refuses. Both reads here are of Guid keys (`seq: TicketId` is
        // declared by no entity, so it is a Guid key), which C# compares; since P27 (D8) the C# is
        // compiled, not only validated.
        CompileResult result = Compile(Sales(member));

        Errors(result, DiagnosticCodes.UnknownMember).ShouldBeEmpty();
        ShouldCompile(result);
    }

    [Fact]
    public void Presence_on_an_optional_identity_is_still_valid()
    {
        ShouldCompile(Compile(Sales("      known: Bool = maybe.isPresent")));
    }

    [Fact]
    public void An_identity_declared_as_a_value_object_keeps_its_members()
    {
        var source = string.Join("\n",
            "context Library {",
            "  value Isbn {",
            "    code: String",
            "  }",
            "  aggregate Books root Book {",
            "    entity Book identified by Isbn {",
            "      title: String",
            "    }",
            "  }",
            "  aggregate Loans root Loan {",
            "    entity Loan identified by LoanId {",
            "      book: Isbn",
            "      code: String = book.code",
            "    }",
            "  }",
            "}",
            "");

        ShouldCompile(Compile(source));
    }

    // ---- D5: an integer literal outside 32 bits, refused by C# only ----

    private static string Ledger(string members, string extra = "") => string.Join("\n",
        "context Ledger {",
        extra,
        "  aggregate Accounts root Account {",
        "    entity Account identified by AccountId {",
        "      n: Int",
        "      d: Decimal",
        members,
        "    }",
        "  }",
        "}",
        "");

    private static List<Diagnostic> Refusals(CompileResult result) =>
        Errors(result, DiagnosticCodes.IntegerLiteralUnsupportedByTarget);

    public static TheoryData<string, string> WideLiterals => new()
    {
        { "      big: Int = 3000000000", "" },
        { "      big: Int = 2147483648", "" },
        { "      big: Decimal = 3000000000", "" },
        { "      big: Decimal = d * 3000000000", "" },
        { "      big: Bool = n < 3000000000", "" },
        { "      big: Int = 99999999999999999999999999", "" },
        { "      big: Int = -2147483649", "" },
        { "      big: Int = -(3000000000)", "" },
        { "      invariant n < 3000000000 \"cap\"", "" },
        { "      command set() {\n        n -> 3000000000\n      }", "" },
        { "      command grow() {\n        n -> n + 3000000000\n      }", "" },
        { "      command check() {\n        requires n < 3000000000 \"too big\"\n        n -> 1\n      }", "" },
        { "      command pay(x: Int) {\n        n -> if x > 0 then x else 3000000000\n      }", "" },
        { "", "  value Limit {\n    v: Int\n    over: Bool = v > 3000000000\n  }" },
        { "", "  service Caps {\n    operation cap(x: Int): Bool = x < 3000000000\n  }" },
        { "", "  enum Tier(limit: Int) {\n    Gold(3000000000)\n    Basic(10)\n  }" },
        { "", "  enum Tier(limit: Decimal) {\n    Gold(3000000000)\n    Basic(10)\n  }" },
        { "", "  enum Tier(limit: Int) {\n    Gold(-2147483649)\n    Basic(10)\n  }" },
    };

    [Theory]
    [MemberData(nameof(WideLiterals))]
    public void The_csharp_target_refuses_an_integer_literal_outside_32_bits(string member, string extra)
    {
        CompileResult result = Compile(Ledger(member, extra));

        result.Success.ShouldBeFalse();
        result.Files.ShouldBeEmpty();
        Diagnostic error = Refusals(result).ShouldHaveSingleItem(string.Join("\n", result.Diagnostics));
        error.Message.ShouldContain("'csharp'");
        error.Message.ShouldContain(".0'");
        error.Message.ShouldContain("an Int value this large cannot be generated");
        error.Properties!["construct"].ShouldBe(nameof(EmitConstruct.WideIntegerLiteral));
        result.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error).ShouldBe(1);
    }

    public static TheoryData<string> OtherTargets => new() { "typescript", "python", "php", "rust", "java", "kotlin" };

    [Theory]
    [MemberData(nameof(OtherTargets))]
    public void Targets_with_a_64_bit_Int_keep_the_literal(string target)
    {
        new EmitterRegistry(BuiltInEmitterProviders.All).TryCreate(target, EmitterOptions.Empty, out var emitter).ShouldBeTrue();
        CompileResult result = new KoineCompiler().Compile(
            [new SourceFile("model.koi", Ledger("      big: Int = 3000000000\n      over: Bool = n < 3000000000"))], emitter);

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        Refusals(result).ShouldBeEmpty();
        result.Files.ShouldContain(f => f.Contents.Contains("3000000000"));
    }

    [Fact]
    public void The_refusal_points_at_the_literal()
    {
        CompileResult result = Compile(Ledger("      big: Int = 3000000000"));

        Diagnostic error = Refusals(result).ShouldHaveSingleItem();
        error.Line.ShouldBe(7);
        error.Column.ShouldBe(18);
    }

    [Fact]
    public void An_enum_refusal_points_at_its_value()
    {
        CompileResult result = Compile(Ledger("", "  enum Tier(limit: Int) {\n    Gold(3000000000)\n  }"));

        Diagnostic error = Refusals(result).ShouldHaveSingleItem();
        error.Line.ShouldBe(3);
        error.Column.ShouldBe(10);
    }

    [Fact]
    public void Every_wide_literal_is_reported_in_source_order()
    {
        CompileResult result = Compile(Ledger(
            "      a: Int = 3000000001\n      b: Bool = n < 3000000002",
            "  enum Tier(limit: Int) {\n    Gold(3000000000)\n  }"));

        Refusals(result).Select(d => d.Properties!["literal"]).ShouldBe(["3000000000", "3000000001", "3000000002"]);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("warning")]
    [InlineData("info")]
    public void The_refusal_cannot_be_lowered_by_configuration(string severity)
    {
        var filter = new DiagnosticFilterOptions(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DiagnosticCodes.IntegerLiteralUnsupportedByTarget] = severity,
        });
        CompileResult result = new KoineCompiler().Compile(
            [new SourceFile("model.koi", Ledger("      big: Int = 3000000000"))], new CSharpEmitter(), filter);

        result.Success.ShouldBeFalse();
        result.Files.ShouldBeEmpty();
        Refusals(result).ShouldHaveSingleItem();
    }

    [Fact]
    public void The_refusal_cannot_be_disabled_by_a_comment()
    {
        CompileResult result = Compile(Ledger("      big: Int = 3000000000 // koine:disable KOI1706"));

        result.Success.ShouldBeFalse();
        Refusals(result).ShouldHaveSingleItem();
    }

    [Fact]
    public void An_error_suppressed_elsewhere_does_not_switch_the_refusal_off()
    {
        CompileResult result = Compile(Ledger(
            "      big: Int = 3000000000\n      odd: Int = nothing // koine:disable KOI0201"));

        result.Success.ShouldBeFalse();
        Refusals(result).ShouldHaveSingleItem();
    }

    private static string Bound(string argument) => string.Join("\n",
        "context Ledger {",
        "  aggregate Accounts root Account {",
        "    entity Account identified by AccountId {",
        "      n: Int",
        "      command set(v: Int) {",
        "        n -> v",
        "      }",
        "    }",
        "  }",
        "  service Accounts {",
        $"    usecase Reset(account: AccountId) = Account[account].set(v: {argument})",
        "  }",
        "}",
        "");

    [Fact]
    public void A_literal_in_a_binding_the_build_leaves_out_is_not_refused()
    {
        CompileResult result = Compile(Bound("3000000000"));

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        Refusals(result).ShouldBeEmpty();
        result.Files.ShouldNotContain(f => f.Contents.Contains("3000000000"));
    }

    [Theory]
    [InlineData("application")]
    [InlineData("application,api")]
    public void A_literal_in_a_binding_the_build_emits_is_refused(string layers)
    {
        var options = new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), Layers: layers);
        new EmitterRegistry(BuiltInEmitterProviders.All).TryCreate("csharp", options, out var emitter).ShouldBeTrue();
        CompileResult result = new KoineCompiler().Compile(
            [new SourceFile("model.koi", Bound("3000000000"))], emitter, DiagnosticFilterOptions.None, options);

        result.Success.ShouldBeFalse();
        Refusals(result).ShouldHaveSingleItem();
    }

    [Fact]
    public void A_literal_in_a_policy_reaction_is_not_refused_because_csharp_only_documents_it()
    {
        string source = string.Join("\n",
            "context Ledger {",
            "  aggregate Accounts root Account {",
            "    event Moved {",
            "      n: Int",
            "    }",
            "",
            "    entity Account identified by AccountId {",
            "      n: Int",
            "      command set(v: Int) {",
            "        n -> v",
            "      }",
            "    }",
            "  }",
            "",
            "  policy React when Moved then Account.set(v: 3000000001)",
            "}",
            "");
        var options = new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), Layers: "domain,application");
        new EmitterRegistry(BuiltInEmitterProviders.All).TryCreate("csharp", options, out var emitter).ShouldBeTrue();
        CompileResult result = new KoineCompiler().Compile(
            [new SourceFile("model.koi", source)], emitter, DiagnosticFilterOptions.None, options);

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        Refusals(result).ShouldBeEmpty();
        result.Files.Where(f => f.Contents.Contains("3000000001"))
            .SelectMany(f => f.Contents.Split('\n').Where(l => l.Contains("3000000001")))
            .ShouldAllBe(l => l.TrimStart().StartsWith("///"));
    }

    private static CompileResult CompileReferenceOnly(string source)
    {
        var options = new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), ReferenceOnly: true);
        new EmitterRegistry(BuiltInEmitterProviders.All).TryCreate("csharp", options, out var emitter).ShouldBeTrue();
        return new KoineCompiler().Compile([new SourceFile("model.koi", source)], emitter, DiagnosticFilterOptions.None, options);
    }

    [Theory]
    [InlineData("      big: Bool = n > 3000000000", "")]
    [InlineData("      invariant n < 3000000000 \"cap\"", "")]
    [InlineData("      command grow() {\n        requires n < 3000000001 \"small\"\n        n -> n + 3000000000\n      }", "")]
    [InlineData("", "  service Caps {\n    operation cap(x: Int): Bool = x < 3000000000\n  }")]
    public void A_reference_only_build_does_not_refuse_a_literal_in_a_stubbed_body(string member, string extra)
    {
        CompileResult result = CompileReferenceOnly(Ledger(member, extra));

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        Refusals(result).ShouldBeEmpty();
        result.Files.ShouldNotContain(f => f.Contents.Contains("3000000000"));
        TestSupport.Compile(result.Files).Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("      big: Int = 3000000000", "")]
    [InlineData("", "  enum Tier(limit: Int) {\n    Gold(3000000000)\n  }")]
    public void A_reference_only_build_still_refuses_a_default_or_enum_value_it_writes(string member, string extra)
    {
        CompileResult result = CompileReferenceOnly(Ledger(member, extra));

        result.Success.ShouldBeFalse();
        Refusals(result).ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("      big: Int = 2147483647", "")]
    [InlineData("      big: Int = -2147483648", "")]
    [InlineData("      big: Int = -(2147483648)", "")]
    [InlineData("      big: Decimal = 3000000000.0", "")]
    [InlineData("      big: Decimal = d * 3000000000.0", "")]
    [InlineData("      command grow() {\n        d -> d + 3000000000.0\n      }", "")]
    [InlineData("", "  enum Tier(limit: Int) {\n    Gold(-2147483648)\n    Basic(2147483647)\n  }")]
    [InlineData("", "  enum Tier(limit: Decimal) {\n    Gold(3000000000.0)\n  }")]
    public void Literals_that_fit_still_compile(string member, string extra)
    {
        ShouldCompile(Compile(Ledger(member, extra)));
    }

    [Fact]
    public void A_decimal_literal_keeps_its_value_at_run_time()
    {
        CompileResult result = Compile(Ledger("      big: Decimal = 3000000000.0\n      wide: Decimal = d * 3000000000.0"));
        ShouldCompile(result);

        var (assembly, _) = TestSupport.Compile(result.Files);
        Type account = assembly!.GetTypes().Single(t => t.Name == "Account");
        var ctor = account.GetConstructors(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .Single(c => c.GetParameters().Length > 0);
        object?[] args = ctor.GetParameters().Select(p => p.Name switch
        {
            "n" => (object?)1,
            "d" => 2m,
            "big" => System.Type.Missing,
            _ => Activator.CreateInstance(p.ParameterType, Guid.NewGuid()),
        }).ToArray();
        object instance = ctor.Invoke(System.Reflection.BindingFlags.OptionalParamBinding, null, args, null);
        account.GetProperty("Big")!.GetValue(instance).ShouldBe(3000000000.0m);
        account.GetProperty("Wide")!.GetValue(instance).ShouldBe(6000000000.0m);
    }

    [Fact]
    public void The_lowest_Int_keeps_its_value_at_run_time()
    {
        CompileResult result = Compile(Ledger("      low: Int = -2147483648\n      lower: Int = -(2147483648)"));
        ShouldCompile(result);

        var (assembly, _) = TestSupport.Compile(result.Files);
        Type account = assembly!.GetTypes().Single(t => t.Name == "Account");
        var parameters = account.GetConstructors(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
            .Single(c => c.GetParameters().Length > 0).GetParameters();
        parameters.Single(p => p.Name == "low").DefaultValue.ShouldBe(int.MinValue);
        parameters.Single(p => p.Name == "lower").DefaultValue.ShouldBe(int.MinValue);
    }

    [Theory]
    // A `states` guard no transition writes is never in the C#, so its literal is not refused (P27).
    [InlineData("", 0)]
    [InlineData("      command park() {\n        status -> Parked\n      }", 0)]
    [InlineData("      command open() {\n        status -> Open\n      }", 1)]
    public void A_wide_literal_in_a_states_guard_is_refused_only_when_a_transition_writes_it(string command, int refusals)
    {
        string source = string.Join("\n",
            "context Sales {",
            "  enum Status { Draft, Open, Parked }",
            "  aggregate Orders root Order {",
            "    entity Order identified by OrderId {",
            "      d: Decimal",
            "      status: Status",
            "      states status {",
            "        Draft -> Open when d > 3000000000",
            "        Draft -> Parked",
            "        Open",
            "        Parked",
            "      }",
            command,
            "    }",
            "  }",
            "}",
            "");
        CompileResult result = Compile(source);

        if (refusals == 0)
        {
            ShouldCompile(result);
        }
        else
        {
            Refusals(result).Count.ShouldBe(refusals, string.Join("\n", result.Diagnostics));
        }
    }

    [Fact]
    public void A_context_version_is_not_an_expression_literal()
    {
        // The version is reported as unreadable (KOI1502, P27 D9), never as a C# literal refusal. That
        // error stops the build before the target check runs, so the check's input is asserted: the
        // checker notes no wide literal for the version.
        var source = "context Ledger version 99999999999999999999 {\n  value Amount {\n    v: Int\n  }\n}\n";
        CompileResult result = Compile(source);
        var compilation = KoineCompilation.Create([new SourceFile("m.koi", source)]);
        new KoineCompiler().DiagnoseWorkspace(compilation);

        compilation.SemanticModel.Index.WideIntegerLiterals.ShouldBeEmpty();
        Errors(result, DiagnosticCodes.UnreadableEvolutionAnnotation).ShouldHaveSingleItem();

        // The control: the same harness notes a wide literal in a member.
        var control = KoineCompilation.Create([new SourceFile(
            "m.koi", "context Ledger version 1 {\n  value Amount {\n    v: Int = 99999999999\n  }\n}\n")]);
        new KoineCompiler().DiagnoseWorkspace(control);
        control.SemanticModel.Index.WideIntegerLiterals.ShouldHaveSingleItem();
    }
}
