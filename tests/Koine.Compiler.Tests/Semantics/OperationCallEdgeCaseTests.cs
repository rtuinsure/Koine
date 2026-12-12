using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>
/// The corners of calling a domain-service operation from an expression (ADR 0039) that a review
/// found: an operation named like the rounding, a call in an integration event, a narrowed
/// <c>let</c> or lambda name in a value object, the request validator, a member named like a
/// service, and a field with a state machine.
/// </summary>
public class OperationCallEdgeCaseTests
{
    private static string Source(params string[] lines) => string.Join("\n", lines) + "\n";

    private static CompileResult Compile(IEmitter emitter, params string[] lines) =>
        new KoineCompiler().Compile(Source(lines), emitter);

    private static CompileResult Compile(params string[] lines) => Compile(new CSharpEmitter(), lines);

    private static Diagnostic[] Errors(CompileResult result) =>
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();

    private static string File(CompileResult result, string name) =>
        result.Files.Single(f => f.RelativePath.EndsWith("/" + name, StringComparison.Ordinal)).Contents;

    private static void ShouldBuild(CompileResult result)
    {
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        TestSupport.Compile(result.Files).Errors.ShouldBeEmpty();
    }

    // ------------------------------------------------------------------
    // An operation named like the rounding
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("r: Decimal = Rates.round(net)")]
    [InlineData("r: Decimal = Rates.round(net, net)")]
    [InlineData("r: Decimal = net + Rates.round(other)")]
    public void An_operation_named_round_cannot_be_called(string member)
    {
        // `x.round(Gross)` is the rounding: its arguments name a point or a mode, so a call spelt the
        // same way would have its arguments read as those by every walker of the expression.
        CompileResult result = Compile(
            "context Pricing {",
            "  service Rates {",
            "    operation round(x: Decimal): Decimal = x",
            "    operation round2(x: Decimal, y: Decimal): Decimal = x + y",
            "  }",
            "  value Row {",
            "    net: Decimal",
            "    other: Decimal",
            $"    {member}",
            "  }",
            "}");

        result.Success.ShouldBeFalse();
        Errors(result).ShouldContain(d => d.Code == DiagnosticCodes.InvalidOperationCall && d.Message.Contains("is the rounding"));
    }

    [Fact]
    public void A_self_call_through_an_operation_named_round_is_refused_where_it_was_a_silent_cycle()
    {
        CompileResult result = Compile(
            "context Pricing {",
            "  service Rates {",
            "    operation round(x: Decimal): Decimal = x",
            "    operation a(x: Decimal): Decimal = Rates.round(Rates.a(x))",
            "  }",
            "}");

        result.Success.ShouldBeFalse();
        Errors(result).Select(d => d.Code).ShouldContain(DiagnosticCodes.InvalidOperationCall);
    }

    [Fact]
    public void An_operation_named_round_may_still_be_declared_beside_a_rounding()
    {
        ShouldBuild(Compile(
            "context Pricing {",
            "  service Rates {",
            "    operation round(x: Decimal): Decimal = x.round(2)",
            "    operation twice(x: Decimal): Decimal = x * 2",
            "  }",
            "  value Row {",
            "    net: Decimal",
            "    r: Decimal = Rates.twice(net).round(2)",
            "  }",
            "}"));
    }

    // ------------------------------------------------------------------
    // A call in an integration event
    // ------------------------------------------------------------------

    private static readonly string[] Announced =
    [
        "context Pricing {",
        "  service Rates {",
        "    operation pi(): Decimal = 3.14",
        "    operation twice(x: Decimal): Decimal = x * 2",
        "  }",
        "  integration event Announced {",
        "    amount: Decimal",
        "    MEMBER",
        "  }",
        "  publishes Announced",
        "}",
    ];

    private static string[] AnnouncedWith(string member) =>
        Announced.Select(l => l.Replace("MEMBER", member, StringComparison.Ordinal)).ToArray();

    [Fact]
    public void A_default_of_an_integration_event_cannot_call_an_operation()
    {
        CompileResult result = Compile(AnnouncedWith("k: Decimal = Rates.pi()"));

        result.Success.ShouldBeFalse();
        Diagnostic refused = Errors(result).Single();
        refused.Code.ShouldBe(DiagnosticCodes.InvalidOperationCall);
        refused.Message.ShouldContain("a default must be a constant");
    }

    [Fact]
    public void A_derived_member_of_an_integration_event_may_call_an_operation()
    {
        CompileResult result = Compile(AnnouncedWith("d: Decimal = Rates.twice(amount)"));

        ShouldBuild(result);
        File(result, "Announced.cs").ShouldContain("new Rates().Twice(Amount)");
    }

    [Fact]
    public void A_call_in_an_integration_event_is_refused_on_a_target_that_cannot_make_it()
    {
        CompileResult result = Compile(new TypeScriptEmitter(), AnnouncedWith("d: Decimal = Rates.twice(amount)"));

        result.Success.ShouldBeFalse();
        result.Diagnostics.ShouldContain(d => d.Code == DiagnosticCodes.OperationCallUnsupportedByTarget);
    }

    [Fact]
    public void An_unknown_name_in_an_integration_event_s_initializer_is_reported()
    {
        // Before the members were checked at all, this passed validation and failed in the emitter.
        CompileResult result = Compile(AnnouncedWith("k: Decimal = bogus + 1"));

        result.Success.ShouldBeFalse();
        Errors(result).ShouldNotBeEmpty();
    }

    // ------------------------------------------------------------------
    // A narrowed let or lambda name in a value object
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("capped: Decimal = let c = cap in if c.isPresent then Rates.twice(c) else amount", "new Rates().Twice((c ?? throw new InvalidOperationException(\"checked by isPresent\")))")]
    [InlineData("capped: Decimal = let c = cap in if c.isPresent then c.max(1) else amount", "System.Math.Max((c ?? throw new InvalidOperationException(\"checked by isPresent\")), 1)")]
    [InlineData("capped: Decimal = let c = cap in if c.isPresent then c.abs else amount", "System.Math.Abs((c ?? throw new InvalidOperationException(\"checked by isPresent\")))")]
    [InlineData("allBig: Bool = parts.all(p => if p.isPresent then Rates.big(p) else true)", "new Rates().Big((p ?? throw new InvalidOperationException(\"checked by isPresent\")))")]
    public void A_narrowed_let_or_lambda_name_is_unwrapped_in_a_value_object(string member, string emitted)
    {
        CompileResult result = Compile(
            "context Pricing {",
            "  service Rates {",
            "    operation twice(x: Decimal): Decimal = x * 2",
            "    operation big(x: Decimal): Bool = x > 100",
            "  }",
            "  value Money {",
            "    amount: Decimal",
            "    cap: Decimal?",
            "    parts: List<Decimal?>",
            $"    {member}",
            "  }",
            "}");

        ShouldBuild(result);
        File(result, "Money.cs").ShouldContain(emitted);
    }

    // ------------------------------------------------------------------
    // The request validator
    // ------------------------------------------------------------------

    [Fact]
    public void A_requires_that_calls_an_operation_keeps_its_request_validator_rule()
    {
        CompileResult result = Compile(
            new CSharpEmitter(R18CSharpApplicationTests.AppOn),
            "context Pricing {",
            "  service Rates {",
            "    operation ok(x: Decimal): Bool = x >= 0",
            "  }",
            "  aggregate Quotes root Quote {",
            "    entity Quote identified by QuoteId {",
            "      n: Decimal = 0",
            "      limit: Decimal = 10",
            "      command b(p: Decimal) {",
            "        requires Rates.ok(p) \"p must not be negative\"",
            "        requires Rates.ok(limit - p) \"p must not exceed the limit\"",
            "        n -> p",
            "      }",
            "    }",
            "  }",
            "}");

        ShouldBuild(result);
        string validator = File(result, "QuoteBRequestValidator.cs");
        validator.ShouldContain("RuleFor(x => x).Must(x => new Rates().Ok(x.P)).WithMessage(\"p must not be negative\");");

        // A rule that reads the aggregate's own state still cannot be checked from the request alone.
        validator.ShouldNotContain("p must not exceed the limit");
    }

    // ------------------------------------------------------------------
    // A member named like a service
    // ------------------------------------------------------------------

    public static TheoryData<string> Runners() => new("executed", "interpreted");

    [Theory]
    [MemberData(nameof(Runners))]
    public void A_member_named_like_a_service_does_not_hide_it_inside_an_operation_body(string runner)
    {
        var (model, diagnostics) = new KoineCompiler().Parse(Source(
            "context Pricing {",
            "  service Fees {",
            "    operation b(x: Decimal): Decimal = x + 1",
            "  }",
            "  service Rates {",
            "    operation total(x: Decimal): Decimal = Fees.b(x) * 2",
            "  }",
            "  aggregate Quotes root Quote {",
            "    entity Quote identified by QuoteId {",
            "      Fees: Decimal = 0",
            "      n: Decimal = 0",
            "      command go(p: Decimal) {",
            "        n -> Rates.total(p)",
            "      }",
            "    }",
            "  }",
            "}"));
        diagnostics.ShouldBeEmpty();
        var sema = new SemanticModel(model!);
        var scenario = new Scenario(
            Target: "Quote",
            Operation: "go",
            Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
            {
                ["Fees"] = ScenarioValue.FromDecimal(0m),
                ["n"] = ScenarioValue.FromDecimal(0m),
            },
            Args: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
            {
                ["p"] = ScenarioValue.FromDecimal(10m),
            });

        ScenarioResult result = runner == "executed"
            ? ScenarioExecutor.Run(sema, scenario)
            : ScenarioInterpreter.Run(sema, scenario);

        result.Ok.ShouldBeTrue(string.Join(" | ", result.Notes));
        decimal.Parse(result.ResultingState["n"], System.Globalization.CultureInfo.InvariantCulture).ShouldBe(22m);
    }

    // ------------------------------------------------------------------
    // A field with a state machine
    // ------------------------------------------------------------------

    private static CompileResult Staged(string assignment) =>
        Compile(
            "context Pricing {",
            "  enum Status { Draft, Priced, Closed }",
            "  service Rates {",
            "    operation pick(s: Status): Status = s",
            "    operation big(x: Decimal): Bool = x > 100",
            "  }",
            "  aggregate Quotes root Quote {",
            "    entity Quote identified by QuoteId {",
            "      n: Decimal = 0",
            "      status: Status = Draft",
            "      states status {",
            "        Draft -> Priced",
            "      }",
            "      command go() {",
            $"        {assignment}",
            "      }",
            "    }",
            "  }",
            "}");

    [Fact]
    public void A_field_with_a_state_machine_cannot_take_an_operation_s_result()
    {
        // The state machine checks a transition by the state's name, and nothing checks at run time.
        CompileResult result = Staged("status -> Rates.pick(Closed)");

        result.Success.ShouldBeFalse();
        Diagnostic refused = Errors(result).Single();
        refused.Code.ShouldBe(DiagnosticCodes.InvalidOperationCall);
        refused.Message.ShouldContain("state machine");
    }

    [Theory]
    // The state comes from a call wherever the call sits in the value.
    [InlineData("status -> if n > 1 then Rates.pick(Closed) else Draft")]
    [InlineData("status -> if n > 1 then Priced else Rates.pick(Closed)")]
    [InlineData("status -> let s = Rates.pick(Closed) in s")]
    [InlineData("status -> Rates.pick(Closed) when n > 1")]
    [InlineData("status -> if n > 1 then Rates.pick(Closed) else Rates.pick(Priced)")]
    [InlineData("status -> if Rates.big(n) then Rates.pick(Closed) else Draft")]
    [InlineData("status -> (Rates.pick(Closed) when n > 1) ?? Draft")]
    [InlineData("status -> if n > 1 then (let s = Draft in Rates.pick(s)) else Draft")]
    public void A_call_that_gives_a_state_field_its_value_is_refused_wherever_it_sits(string assignment)
    {
        CompileResult result = Staged(assignment);

        // The command's assignment is on line 15, indented by eight spaces. Each call of `pick` is
        // reported at its own position; `big` only decides between named states and is not.
        int[] expected = Enumerable.Range(0, assignment.Length)
            .Where(i => string.CompareOrdinal(assignment, i, "Rates.pick", 0, 10) == 0)
            .Select(i => 9 + i).ToArray();
        result.Success.ShouldBeFalse();
        Errors(result).ShouldAllBe(d => d.Code == DiagnosticCodes.InvalidOperationCall && d.Message.Contains("Rates.pick"));
        Errors(result).Select(d => (d.Line, d.Column)).ShouldBe(expected.Select(c => (15, c)).ToArray());
    }

    [Theory]
    [InlineData("status -> if Rates.big(n) then Priced else Draft")]
    [InlineData("status -> Priced when Rates.big(n)")]
    // A call of the state's own type that is only compared decides nothing about the new state.
    [InlineData("status -> if Rates.pick(status) == Draft then Priced else status")]
    public void A_call_that_only_chooses_between_named_states_is_accepted(string assignment)
    {
        ShouldBuild(Staged(assignment));
    }

    [Fact]
    public void A_named_state_is_still_checked_and_a_field_without_a_state_machine_takes_a_call()
    {
        ShouldBuild(Staged("status -> Priced"));
        ShouldBuild(Staged("n -> if Rates.big(n) then 1 else 2"));
    }

    // ------------------------------------------------------------------
    // Recursion that follows the data
    // ------------------------------------------------------------------

    [Fact]
    public void An_operation_that_reaches_itself_through_a_derived_member_is_accepted()
    {
        // ADR 0039: the cycle check follows calls between operations. This recursion walks a tree
        // and ends with it, so it is not reported.
        ShouldBuild(Compile(
            "context Pricing {",
            "  service Rates {",
            "    operation sum(ns: List<Node>): Decimal = ns.sum(n => n.total)",
            "  }",
            "  value Node {",
            "    amount: Decimal",
            "    children: List<Node>",
            "    total: Decimal = amount + Rates.sum(children)",
            "  }",
            "}"));
    }

    // ------------------------------------------------------------------
    // A call emitted outside the service's own namespace
    // ------------------------------------------------------------------

    [Fact]
    public void A_call_in_a_shared_kernel_value_names_the_service_by_its_full_name()
    {
        // The kernel type is emitted into the kernel's namespace, where `Rates` alone does not resolve.
        CompileResult result = Compile(
            "context Pricing {",
            "  service Rates {",
            "    operation commission(gross: Decimal, rate: Decimal): Decimal = gross * rate",
            "  }",
            "  value Money {",
            "    amount: Decimal",
            "    fee: Decimal = Rates.commission(amount, 0.1)",
            "  }",
            "  value Local {",
            "    amount: Decimal",
            "    fee: Decimal = Rates.commission(amount, 0.1)",
            "  }",
            "}",
            "context Billing {",
            "  value Line { price: Money }",
            "}",
            "contextmap {",
            "  Pricing <-> Billing: shared-kernel { Money }",
            "}");

        ShouldBuild(result);
        File(result, "Money.cs").ShouldContain("new global::Pricing.Rates().Commission(Amount, 0.1m)");

        // In the service's own context the simple name is kept.
        File(result, "Local.cs").ShouldContain("=> new Rates().Commission(Amount, 0.1m);");
    }

    [Fact]
    public void A_guarded_call_in_a_shared_kernel_value_keeps_its_condition()
    {
        CompileResult result = Compile(
            "context Pricing {",
            "  service Rates {",
            "    operation commission(gross: Decimal, rate: Decimal): Decimal = gross * rate",
            "  }",
            "  value Money {",
            "    amount: Decimal",
            "    fee: Decimal? = Rates.commission(amount, 0.1) when amount > 1",
            "  }",
            "}",
            "context Billing {",
            "  service Rates {",
            "    operation commission(gross: Decimal, rate: Decimal): Int = 0",
            "  }",
            "  value Line { price: Money }",
            "}",
            "contextmap {",
            "  Pricing <-> Billing: shared-kernel { Money }",
            "}");

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        (System.Reflection.Assembly? assembly, IReadOnlyList<string> errors) = TestSupport.Compile(result.Files);
        errors.ShouldBeEmpty();
        File(result, "Money.cs").ShouldContain("=> ((Amount > 1) ? (decimal?)(new global::Pricing.Rates().Commission(Amount, 0.1m)) : null);");

        Type money = assembly!.GetTypes().Single(t => t.Name == "Money");
        System.Reflection.PropertyInfo fee = money.GetProperty("Fee")!;
        fee.GetValue(Activator.CreateInstance(money, [0.5m])).ShouldBeNull();
        fee.GetValue(Activator.CreateInstance(money, [10m])).ShouldBe(1.0m);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_guarded_call_in_another_context_s_request_validator_keeps_its_type_and_condition(bool billingHasItsOwn)
    {
        // Billing's own `Rates.fee`, when it has one, returns an Int: it must decide neither the call
        // nor the type the guarded value is cast to.
        string own = billingHasItsOwn ? "  service Rates { operation fee(gross: Decimal): Int = 0 }" : "";
        CompileResult result = Compile(
            new CSharpEmitter(R18CSharpApplicationTests.AppOn),
            "context Pricing {",
            "  service Rates {",
            "    operation fee(gross: Decimal): Decimal = gross / 10",
            "  }",
            "  value Money {",
            "    amount: Decimal",
            "    invariant ((Rates.fee(amount) when amount > 100) ?? 0) >= 0 \"not negative\"",
            "  }",
            "}",
            "context Billing {",
            "  import Pricing.{ Money }",
            own,
            "  aggregate Invoices root Invoice {",
            "    entity Invoice identified by InvoiceId {",
            "      total: Decimal = 0",
            "      command pay(price: Money) {",
            "        total -> price.amount",
            "      }",
            "    }",
            "  }",
            "}");

        ShouldBuild(result);
        File(result, "InvoicePayRequestValidator.cs")
            .ShouldContain("(((p.Amount > 100) ? (decimal?)(new global::Pricing.Rates().Fee(p.Amount)) : null) ?? 0) >= 0");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Another_context_s_request_validator_calls_the_declaring_context_s_service(bool billingHasItsOwn)
    {
        // Billing's validator restates the invariant of a value Pricing declares. Billing's own
        // `Rates`, when it has one, is a different service and must not be the one called.
        string own = billingHasItsOwn ? "  service Rates { operation ok(gross: Decimal): Bool = false }" : "";
        CompileResult result = Compile(
            new CSharpEmitter(R18CSharpApplicationTests.AppOn),
            "context Pricing {",
            "  service Rates {",
            "    operation ok(gross: Decimal): Bool = gross >= 0",
            "  }",
            "  value Money {",
            "    amount: Decimal",
            "    invariant Rates.ok(amount) \"not negative\"",
            "  }",
            "}",
            "context Billing {",
            "  import Pricing.{ Money }",
            own,
            "  aggregate Invoices root Invoice {",
            "    entity Invoice identified by InvoiceId {",
            "      total: Decimal = 0",
            "      command pay(price: Money) {",
            "        total -> price.amount",
            "      }",
            "    }",
            "  }",
            "}");

        ShouldBuild(result);
        File(result, "InvoicePayRequestValidator.cs")
            .ShouldContain("Must(p => new global::Pricing.Rates().Ok(p.Amount))");
    }

    // ------------------------------------------------------------------
    // A call guarded by `when`
    // ------------------------------------------------------------------

    private static CompileResult Guarded(string member) => Compile(
        "context Pricing {",
        "  service Rates {",
        "    operation gross(target: Decimal): Decimal = target * 2",
        "    operation named(s: String): String = s",
        "    operation ok(target: Decimal): Bool = target > 0",
        "  }",
        "  value Row {",
        "    qty: Decimal?",
        "    name: String?",
        $"    {member}",
        "  }",
        "}");

    [Theory]
    [InlineData("half: Decimal? = Rates.gross(qty) when qty.isPresent", "(Qty is not null ? (decimal?)(new Rates().Gross((Qty ?? throw new InvalidOperationException(\"checked by isPresent\")))) : null)")]
    [InlineData("label: String? = Rates.named(name) when name.isPresent", "(Name is not null ? (string?)(new Rates().Named(")]
    [InlineData("size: Decimal? = qty.abs when qty.isPresent", "(Qty is not null ? (decimal?)(System.Math.Abs((Qty ?? throw new InvalidOperationException(\"checked by isPresent\")))) : null)")]
    [InlineData("top: Decimal? = qty.max(1) when qty.isPresent", "(Qty is not null ? (decimal?)(System.Math.Max((Qty ?? throw new InvalidOperationException(\"checked by isPresent\")), 1)) : null)")]
    [InlineData("pence: Decimal? = qty.round(2) when qty.isPresent", "(Qty is not null ? (decimal?)(")]
    public void A_guarded_operation_runs_only_when_its_condition_holds(string member, string emitted)
    {
        // Each of these takes its operand unwrapped, so emitted bare it throws when the operand is absent.
        CompileResult result = Guarded(member);

        ShouldBuild(result);
        File(result, "Row.cs").ShouldContain(emitted);
    }

    [Fact]
    public void Guarded_arithmetic_is_guarded_like_any_other_value()
    {
        // Every value behind `when` is written the same way now (ValueGuardTests covers the rest).
        CompileResult result = Guarded("plain: Decimal? = qty * 2 when qty.isPresent");

        ShouldBuild(result);
        File(result, "Row.cs").ShouldContain("=> (Qty is not null ? (decimal?)(((Qty ?? throw new InvalidOperationException(\"checked by isPresent\")) * 2)) : null);");
    }

    [Fact]
    public void A_guarded_Bool_operation_is_still_the_rule_form()
    {
        CompileResult result = Guarded("fine: Bool = Rates.ok(qty) when qty.isPresent");

        ShouldBuild(result);
        File(result, "Row.cs").ShouldContain("(!(Qty is not null) || new Rates().Ok((Qty ?? throw new InvalidOperationException(\"checked by isPresent\"))))");
    }

    [Theory]
    [InlineData("half: Decimal = Rates.gross(qty) when qty.isPresent")]
    [InlineData("size: Decimal = qty.abs when qty.isPresent")]
    public void A_guarded_operation_may_be_absent_so_a_member_that_must_be_present_cannot_take_it(string member)
    {
        Errors(Guarded(member)).Select(d => d.Code).ShouldBe([DiagnosticCodes.OptionalAssignedToNonOptional]);
    }

    [Fact]
    public void A_guarded_operation_is_absent_at_run_time_when_its_condition_is_false()
    {
        CompileResult result = Guarded("half: Decimal? = Rates.gross(qty) when qty.isPresent");
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));

        (System.Reflection.Assembly? assembly, IReadOnlyList<string> errors) = TestSupport.Compile(result.Files);
        errors.ShouldBeEmpty();
        Type row = assembly!.GetTypes().Single(t => t.Name == "Row");
        System.Reflection.PropertyInfo half = row.GetProperty("Half")!;

        object absent = Activator.CreateInstance(row, [null, null])!;
        half.GetValue(absent).ShouldBeNull();

        object present = Activator.CreateInstance(row, [(decimal?)3m, null])!;
        half.GetValue(present).ShouldBe(6m);
    }

    // ------------------------------------------------------------------
    // A local that has a member's name
    // ------------------------------------------------------------------

    [Theory]
    // The member is optional and the local is not: no unwrap.
    [InlineData("a: Decimal = xs.sum(discount => Rates.gross(discount))", "Xs.Sum(__discount => new Rates().Gross(__discount))")]
    [InlineData("a: Decimal = let discount = amount in Rates.gross(discount)", "return new Rates().Gross(__discount);")]
    [InlineData("a: Decimal = xs.sum(discount => discount.abs)", "Xs.Sum(__discount => System.Math.Abs(__discount))")]
    // The member is not optional and the local is: unwrapped once narrowed.
    [InlineData("a: Decimal = let amount = discount in if amount.isPresent then Rates.gross(amount) else 0", "new Rates().Gross((__amount ?? throw new InvalidOperationException(\"checked by isPresent\")))")]
    [InlineData("a: Decimal = ys.sum(amount => if amount.isPresent then Rates.gross(amount) else 0)", "new Rates().Gross((__amount ?? throw new InvalidOperationException(\"checked by isPresent\")))")]
    public void A_local_that_has_a_member_s_name_is_unwrapped_by_its_own_type(string member, string emitted)
    {
        CompileResult result = Compile(
            "context Pricing {",
            "  service Rates {",
            "    operation gross(target: Decimal): Decimal = target * 2",
            "  }",
            "  value Row {",
            "    amount: Decimal",
            "    discount: Decimal?",
            "    xs: List<Decimal>",
            "    ys: List<Decimal?>",
            $"    {member}",
            "  }",
            "}");

        ShouldBuild(result);
        File(result, "Row.cs").ShouldContain(emitted);
    }
}
