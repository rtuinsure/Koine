using System.Reflection;
using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>
/// Proposal P27, defect D8: an identity's <c>value</c> had no type, so every misuse of it validated and
/// the C# did not compile. A natural key's <c>value</c> is now the key itself, a <c>String</c> or an
/// <c>Int</c>, and is checked as one. A Guid or sequence key has no Koine type yet, so C# refuses its
/// <c>value</c> (<c>KOI1707</c>) except where it is compared with another key's value of the same kind.
/// </summary>
public class IdentityValueTests
{
    private static CompileResult Compile(string source) =>
        new KoineCompiler().Compile([new SourceFile("model.koi", source)], new CSharpEmitter());

    private static CompileResult Compile(string source, string target, string? layers = null, bool referenceOnly = false)
    {
        var options = new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), Layers: layers, ReferenceOnly: referenceOnly);
        new EmitterRegistry(BuiltInEmitterProviders.All).TryCreate(target, options, out var emitter).ShouldBeTrue(target);
        return new KoineCompiler().Compile([new SourceFile("model.koi", source)], emitter, DiagnosticFilterOptions.None, options);
    }

    private static List<Diagnostic> Errors(CompileResult result) =>
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();

    private static List<Diagnostic> Refusals(CompileResult result) =>
        Errors(result).Where(d => d.Code == DiagnosticCodes.IdentityValueUnsupportedByTarget).ToList();

    private static void ShouldCompile(CompileResult result)
    {
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        var (assembly, errors) = TestSupport.Compile(result.Files);
        errors.ShouldBeEmpty();
        assembly.ShouldNotBeNull();
    }

    /// <summary>
    /// An order holding every kind of key: <c>customer</c> and <c>other</c> are Guid keys no entity
    /// declares, <c>seq</c> and <c>seq2</c> sequence keys, <c>book</c> a <c>natural(String)</c> key and
    /// <c>card</c> a <c>natural(Int)</c> key. The order's own <c>id</c> is a Guid key.
    /// </summary>
    private static string Sales(string members, string extra = "") => string.Join("\n",
        "context Sales {",
        "  publishes Placed",
        "  integration event Placed {",
        "    orderId: String",
        "  }",
        "  aggregate Tickets root Ticket {",
        "    entity Ticket identified by TicketId as sequence {",
        "      n: Int",
        "    }",
        "  }",
        "  aggregate Books root Book {",
        "    entity Book identified by Isbn as natural(String) {",
        "      n: Int",
        "      command announce() {",
        "        publish Placed(orderId: id.value)",
        "      }",
        "    }",
        "  }",
        "  aggregate Cards root Card {",
        "    entity Card identified by CardNo as natural(Int) {",
        "      n: Int",
        "    }",
        "  }",
        "  aggregate Orders root Order {",
        "    entity Order identified by OrderId {",
        "      customer: CustomerId",
        "      other: CustomerId",
        "      seq: TicketId",
        "      seq2: TicketId",
        "      book: Isbn",
        "      card: CardNo",
        "      maybe: CustomerId?",
        "      ids: List<CustomerId>",
        "      count: Int",
        "      label: String",
        "      flag: Bool",
        members,
        "    }",
        "  }",
        extra,
        "}",
        "");

    // ---- Natural keys: the value is the key, and is checked as one ----

    [Theory]
    [InlineData("      s: String = book.value.foo", DiagnosticCodes.UnknownStringOperation)]
    [InlineData("      n: Int = card.value.foo", DiagnosticCodes.UnknownMember)]
    [InlineData("      n: Int = card.value.length", DiagnosticCodes.StringOperationOnNonString)]
    [InlineData("      command set() {\n        count -> book.value\n      }", DiagnosticCodes.TransitionTypeMismatch)]
    [InlineData("      command set() {\n        label -> card.value\n      }", DiagnosticCodes.TransitionTypeMismatch)]
    public void A_natural_key_s_value_is_checked_as_its_own_type(string member, string code)
    {
        CompileResult result = Compile(Sales(member));

        Errors(result).ShouldHaveSingleItem(string.Join("\n", result.Diagnostics)).Code.ShouldBe(code);
    }

    [Theory]
    [InlineData("      n: Int = book.value.length")]
    [InlineData("      s: String = book.value.upper")]
    [InlineData("      b: Bool = book.value.startsWith(\"A\")")]
    [InlineData("      b: Bool = book.value == \"A1\"")]
    [InlineData("      n: Int = card.value + 1")]
    [InlineData("      b: Bool = card.value < 5")]
    [InlineData("      d: Decimal = card.value * 1.5")]
    [InlineData("      n: Int = card.value.abs")]
    [InlineData("      n: Int = let v = card.value in v")]
    [InlineData("      s: String = book.value + flag")]
    [InlineData("      command set() {\n        count -> card.value\n        label -> book.value\n      }")]
    public void A_natural_key_s_value_is_usable_as_its_own_type(string member)
    {
        ShouldCompile(Compile(Sales(member)));
    }

    [Fact]
    public void A_natural_String_key_is_published_as_a_String()
    {
        // The Book entity in the model publishes `Placed(orderId: id.value)` from its natural String key.
        CompileResult result = Compile(Sales(""));

        ShouldCompile(result);
        result.Files.Single(f => f.RelativePath.EndsWith("/Book.cs", StringComparison.Ordinal))
            .Contents.ShouldContain("new Placed(Id.Value)");
    }

    [Fact]
    public void A_natural_key_s_value_gives_the_right_results_at_run_time()
    {
        string source = Sales("", string.Join("\n",
            "  value Probe {",
            "    book: Isbn",
            "    card: CardNo",
            "    flag: Bool",
            "    abs: Int = card.value.abs",
            "    next: Int = let v = card.value in v + 1",
            "    joined: String = book.value + flag",
            "    len: Int = book.value.length",
            "    half: Decimal = card.value * 1.5",
            "    small: Bool = card.value < 5",
            "  }"));
        CompileResult result = Compile(source);
        ShouldCompile(result);

        var (assembly, _) = TestSupport.Compile(result.Files);
        Type Named(string name) => assembly!.GetTypes().Single(t => t.Name == name);
        object Key(string name, object raw) => Activator.CreateInstance(Named(name), raw)!;

        foreach (var (card, flag) in new[] { (-5, true), (7, false) })
        {
            Type probe = Named("Probe");
            object instance = Activator.CreateInstance(probe, Key("Isbn", "AB"), Key("CardNo", card), flag)!;
            object? Get(string property) => probe.GetProperty(property)!.GetValue(instance);

            Get("Abs").ShouldBe(Math.Abs(card));
            Get("Next").ShouldBe(card + 1);
            Get("Joined").ShouldBe("AB" + (flag ? "true" : "false"));
            Get("Len").ShouldBe(2);
            Get("Half").ShouldBe(card * 1.5m);
            Get("Small").ShouldBe(card < 5);
        }
    }

    private const string Wallets = """
        context Shop {
          aggregate Cards root Card {
            entity Card identified by CardNo as natural(Int) {
              n: Int
            }
          }
          aggregate Books root Book {
            entity Book identified by Isbn as natural(String) {
              n: Int
            }
          }
          aggregate Wallets root Wallet {
            entity Wallet identified by WalletId {
              card: CardNo
              book: Isbn
              owner: CustomerId
              other: CustomerId
              n: Int
              label: String
              same: Bool
              command take() {
                n -> card.value.abs + 1
                label -> book.value.upper
                same -> owner.value == other.value
              }
            }
          }
        }
        """;

    private const string Owner = "11111111-1111-1111-1111-111111111111";

    [Theory]
    [InlineData("executed", -5, Owner)]
    [InlineData("interpreted", -5, Owner)]
    [InlineData("executed", 7, "22222222-2222-2222-2222-222222222222")]
    [InlineData("interpreted", 7, "22222222-2222-2222-2222-222222222222")]
    public void Both_scenario_runners_agree_on_a_key_s_value(string runner, int card, string other)
    {
        var (model, diagnostics) = new KoineCompiler().Parse(Wallets);
        diagnostics.ShouldBeEmpty();
        var sema = new SemanticModel(model!);
        var scenario = new Scenario(
            Target: "Wallet",
            Operation: "take",
            Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
            {
                ["card"] = ScenarioValue.FromInt(card),
                ["book"] = ScenarioValue.FromString("ab"),
                ["owner"] = ScenarioValue.FromString(Owner),
                ["other"] = ScenarioValue.FromString(other),
                ["n"] = ScenarioValue.FromInt(0),
                ["label"] = ScenarioValue.FromString(""),
                ["same"] = ScenarioValue.FromBool(false),
            },
            Args: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal));

        ScenarioResult result = runner == "executed" ? ScenarioExecutor.Run(sema, scenario) : ScenarioInterpreter.Run(sema, scenario);

        result.Ok.ShouldBeTrue(string.Join(" | ", result.Notes));
        result.ResultingState["n"].ShouldBe((Math.Abs(card) + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
        result.ResultingState["label"].ShouldBe("AB");
        result.ResultingState["same"].ShouldBe(other == Owner ? "true" : "false");
    }

    // ---- Guid and sequence keys: refused by C# except a same-kind comparison ----

    public static TheoryData<string, string, int> RefusedReads => new()
    {
        { "      s: String = customer.value.foo", "", 1 },
        { "      n: Int = customer.value.length", "", 1 },
        { "      n: Int = seq.value", "", 1 },
        { "      s: String = customer.value", "", 1 },
        { "      b: Bool = seq.value == 5", "", 1 },
        { "      n: Int = seq.value + 1", "", 1 },
        { "      b: Bool = customer.value.isPresent", "", 1 },
        { "      command place() {\n        publish Placed(orderId: id.value)\n      }", "", 1 },
        { "      command note() {\n        label -> customer.value\n      }", "", 1 },
        { "      command check() {\n        requires seq.value > 0 \"positive\"\n        count -> 1\n      }", "", 1 },
        { "      b: Bool = ids.any(i => i.value.length > 0)", "", 1 },
        { "      n: Int = let v = seq.value in v", "", 1 },
        { "      s: String = if flag then customer.value else \"\"", "", 1 },
        { "      s: String = if maybe.isPresent then maybe.value else \"\"", "", 1 },
        { "      invariant seq.value > 0 \"positive\"", "", 1 },
        { "      b: Bool = customer.value == seq.value", "", 2 },
        { "      b: Bool = customer.value == book.value", "", 1 },
        { "      b: Bool = card.value == seq.value", "", 1 },
        { "      b: Bool = let v = customer.value in v == other.value", "", 2 },
        { "", "  value Ref {\n    c: CustomerId\n    s: String = c.value\n  }", 1 },
        { "", "  service Keys {\n    operation text(c: CustomerId): String = c.value\n  }", 1 },
    };

    [Theory]
    [MemberData(nameof(RefusedReads))]
    public void The_csharp_target_refuses_a_Guid_or_sequence_key_s_value(string member, string extra, int count)
    {
        CompileResult result = Compile(Sales(member, extra));

        result.Success.ShouldBeFalse();
        result.Files.ShouldBeEmpty();
        Errors(result).ShouldAllBe(d => d.Code == DiagnosticCodes.IdentityValueUnsupportedByTarget, string.Join("\n", result.Diagnostics));
        Refusals(result).Count.ShouldBe(count);
    }

    [Theory]
    [InlineData("      b: Bool = customer.value == other.value")]
    [InlineData("      command check() {\n        requires customer.value != id.value \"not itself\"\n        count -> 1\n      }")]
    [InlineData("      b: Bool = seq.value == seq2.value")]
    [InlineData("      b: Bool = seq.value != seq2.value")]
    [InlineData("      b: Bool = ids.any(i => i.value == customer.value)")]
    [InlineData("      b: Bool = if maybe.isPresent then maybe.value == customer.value else false")]
    [InlineData("      command check() {\n        requires customer.value != other.value \"distinct\"\n        count -> 1\n      }")]
    public void A_comparison_with_a_key_of_the_same_kind_compiles(string member)
    {
        ShouldCompile(Compile(Sales(member)));
    }

    [Fact]
    public void A_same_kind_comparison_gives_the_right_result_at_run_time()
    {
        CompileResult result = Compile(Sales("", "  value Pair {\n    a: CustomerId\n    b: CustomerId\n    same: Bool = a.value == b.value\n  }"));
        ShouldCompile(result);

        var (assembly, _) = TestSupport.Compile(result.Files);
        Type pair = assembly!.GetTypes().Single(t => t.Name == "Pair");
        Type key = assembly.GetTypes().Single(t => t.Name == "CustomerId");
        Guid g = Guid.NewGuid();
        object Make(Guid a, Guid b) => Activator.CreateInstance(pair, Activator.CreateInstance(key, a), Activator.CreateInstance(key, b))!;

        pair.GetProperty("Same")!.GetValue(Make(g, g)).ShouldBe(true);
        pair.GetProperty("Same")!.GetValue(Make(g, Guid.NewGuid())).ShouldBe(false);
    }

    [Fact]
    public void The_refusal_names_the_C_sharp_type_of_each_kind_and_points_at_the_read()
    {
        CompileResult result = Compile(Sales("      s: String = customer.value\n      n: Int = seq.value"));

        var refusals = Refusals(result);
        refusals.Count.ShouldBe(2);
        refusals[0].Message.ShouldContain("'customer.value'");
        refusals[0].Message.ShouldContain("as a Guid");
        refusals[0].Message.ShouldContain("another Guid key's value");
        refusals[1].Message.ShouldContain("'seq.value'");
        refusals[1].Message.ShouldContain("as a 64-bit integer");
        refusals[1].Message.ShouldContain("another sequence key's value");
        refusals[1].Message.ShouldNotContain("Guid");
        refusals[0].Properties!["construct"].ShouldBe(nameof(EmitConstruct.UntypedIdentityValue));

        // `      s: String = customer.value`: the read starts at column 19.
        refusals[0].Column.ShouldBe(19);
    }

    [Fact]
    public void A_key_is_resolved_in_its_own_context()
    {
        // `ItemId` is a natural Int key in Shop and a Guid key in Admin.
        string source = string.Join("\n",
            "context Shop {",
            "  aggregate Things root Thing {",
            "    entity Thing identified by ItemId as natural(Int) {",
            "      n: Int",
            "    }",
            "  }",
            "  value Probe {",
            "    k: ItemId",
            "    next: Int = k.value + 1",
            "  }",
            "}",
            "context Admin {",
            "  aggregate Gadgets root Gadget {",
            "    entity Gadget identified by ItemId {",
            "      n: Int",
            "    }",
            "  }",
            "  value Probe {",
            "    k: ItemId",
            "    next: Int = k.value + 1",
            "  }",
            "}",
            "");
        CompileResult result = Compile(source);

        Diagnostic refusal = Refusals(result).ShouldHaveSingleItem(string.Join("\n", result.Diagnostics));
        refusal.Line.ShouldBe(20);
        Errors(result).ShouldHaveSingleItem();
    }

    /// <summary>
    /// <c>CustomerId</c> is a Guid key in <c>Admin</c> and a <c>natural(String)</c> key in
    /// <c>Billing</c>; <c>Sales</c> declares neither and reads <c>customer.value</c> twice.
    /// </summary>
    private static string TwoOwners(bool adminFirst, string import, string statements)
    {
        string admin = string.Join("\n",
            "context Admin {",
            "  aggregate Users root User {",
            "    entity User identified by CustomerId {",
            "      name: String",
            "    }",
            "  }",
            "}");
        string billing = string.Join("\n",
            "context Billing {",
            "  aggregate Customers root Customer {",
            "    entity Customer identified by CustomerId as natural(String) {",
            "      name: String",
            "    }",
            "  }",
            "}");
        string sales = string.Join("\n",
            "context Sales {",
            import,
            "  aggregate Orders root Order {",
            "    entity Order identified by OrderId {",
            "      customer: CustomerId",
            "      label: String",
            "      n: Int",
            "      flag: Bool",
            "      command note() {",
            statements,
            "      }",
            "    }",
            "  }",
            "}");
        return string.Join("\n", adminFirst ? admin : billing, adminFirst ? billing : admin, sales, "");
    }

    [Theory]
    // Imported: the key is the imported context's, whichever context declares the name first.
    [InlineData(true, "  import Billing.{ CustomerId }", 0)]
    [InlineData(false, "  import Billing.{ CustomerId }", 0)]
    [InlineData(true, "  import Billing.*", 0)]
    [InlineData(false, "  import Admin.{ CustomerId }", 2)]
    [InlineData(true, "  import Admin.{ CustomerId }", 2)]
    [InlineData(false, "  import Admin.*", 2)]
    // Not imported: the first context that declares the key, for the checker and the C# alike.
    [InlineData(true, "", 2)]
    [InlineData(false, "", 0)]
    public void An_imported_or_unimported_key_is_the_one_the_csharp_writes(bool adminFirst, string import, int refusals)
    {
        string source = TwoOwners(adminFirst, import, "        label -> customer.value\n        n -> customer.value.length");
        CompileResult result = Compile(source);

        if (refusals == 0)
        {
            ShouldCompile(result);
        }
        else
        {
            Refusals(result).Count.ShouldBe(refusals, string.Join("\n", result.Diagnostics));
            Errors(result).Count.ShouldBe(refusals);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void An_imported_natural_key_is_not_compared_as_a_Guid(bool adminFirst)
    {
        // `customer` is Billing's natural String key; the order's own `id` is a Guid key.
        string source = TwoOwners(adminFirst, "  import Billing.{ CustomerId }", "        flag -> customer.value == id.value");
        CompileResult result = Compile(source);

        Diagnostic refusal = Refusals(result).ShouldHaveSingleItem(string.Join("\n", result.Diagnostics));
        refusal.Message.ShouldContain("'id.value'");
        Errors(result).ShouldHaveSingleItem();
    }

    [Theory]
    // A guard no transition writes: the C# never contains it, so it is not refused.
    [InlineData("", 0)]
    [InlineData("      command park() {\n        status -> Parked\n      }", 0)]
    // A guard a transition to its target writes: refused.
    [InlineData("      command open() {\n        status -> Open\n      }", 1)]
    [InlineData("      command open(go: Bool) {\n        status -> Open when go\n      }", 1)]
    public void A_states_guard_is_refused_only_when_a_transition_writes_it(string command, int refusals)
    {
        string source = string.Join("\n",
            "context Sales {",
            "  enum Status { Draft, Open, Parked }",
            "  aggregate Orders root Order {",
            "    entity Order identified by OrderId {",
            "      customer: CustomerId",
            "      label: String",
            "      status: Status",
            "      states status {",
            "        Draft -> Open when customer.value == label",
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
            Errors(result).Count.ShouldBe(refusals);
        }
    }

    [Fact]
    public void A_key_written_as_guid_is_a_Guid_key()
    {
        string source = Sales("", "  aggregate Notes root Note {\n    entity Note identified by NoteId as guid {\n      label: String\n      command tag() {\n        label -> id.value\n      }\n    }\n  }");
        CompileResult result = Compile(source);

        Refusals(result).ShouldHaveSingleItem().Message.ShouldContain("as a Guid");
    }

    [Theory]
    [InlineData("      s: String = maybe.value")]
    [InlineData("      b: Bool = maybe.value == customer.value")]
    public void An_unguarded_optional_key_gets_only_its_optional_error(string member)
    {
        CompileResult result = Compile(Sales(member));

        Errors(result).ShouldHaveSingleItem(string.Join("\n", result.Diagnostics)).Code.ShouldBe(DiagnosticCodes.OptionalDereference);
    }

    // ---- Where C# writes no code, and the other targets ----

    [Fact]
    public void A_key_s_value_in_a_policy_reaction_is_not_refused_because_csharp_only_documents_it()
    {
        string source = string.Join("\n",
            "context Ledger {",
            "  aggregate Accounts root Account {",
            "    event Moved {",
            "      who: CustomerId",
            "    }",
            "    entity Account identified by AccountId {",
            "      note: String",
            "      command set(v: String) {",
            "        note -> v",
            "      }",
            "    }",
            "  }",
            "  policy React when Moved then Account.set(v: who.value)",
            "}",
            "");
        CompileResult result = Compile(source, "csharp", layers: "domain,application");

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        Refusals(result).ShouldBeEmpty();
    }

    private static string Bound() => string.Join("\n",
        "context Ledger {",
        "  aggregate Accounts root Account {",
        "    entity Account identified by AccountId {",
        "      note: String",
        "      command set(v: String) {",
        "        note -> v",
        "      }",
        "    }",
        "  }",
        "  service Accounts {",
        "    usecase Tag(account: AccountId) = Account[account].set(v: account.value)",
        "  }",
        "}",
        "");

    [Fact]
    public void A_key_s_value_in_a_binding_the_build_leaves_out_is_not_refused()
    {
        CompileResult result = Compile(Bound(), "csharp", layers: "domain");

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        Refusals(result).ShouldBeEmpty();
    }

    [Fact]
    public void A_key_s_value_in_a_binding_the_build_emits_is_refused()
    {
        CompileResult result = Compile(Bound(), "csharp", layers: "domain,application");

        Refusals(result).ShouldHaveSingleItem(string.Join("\n", result.Diagnostics));
    }

    [Fact]
    public void A_reference_only_build_does_not_refuse_a_key_s_value_in_a_stubbed_body()
    {
        CompileResult result = Compile(Sales("      s: String = customer.value\n      b: Bool = seq.value > 0"), "csharp", referenceOnly: true);

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        Refusals(result).ShouldBeEmpty();
        TestSupport.Compile(result.Files).Errors.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("typescript")]
    [InlineData("python")]
    [InlineData("php")]
    public void Other_targets_do_not_refuse_a_key_s_value(string target)
    {
        CompileResult result = Compile(Sales("      s: String = customer.value\n      command place() {\n        publish Placed(orderId: id.value)\n      }"), target);

        Refusals(result).ShouldBeEmpty();
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
    }

    // ---- The refusal cannot be weakened ----

    [Theory]
    [InlineData("none")]
    [InlineData("warning")]
    [InlineData("info")]
    public void The_refusal_cannot_be_lowered_by_configuration(string severity)
    {
        var filter = new DiagnosticFilterOptions(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DiagnosticCodes.IdentityValueUnsupportedByTarget] = severity,
        });
        CompileResult result = new KoineCompiler().Compile(
            [new SourceFile("model.koi", Sales("      s: String = customer.value"))], new CSharpEmitter(), filter);

        result.Success.ShouldBeFalse();
        result.Files.ShouldBeEmpty();
        Refusals(result).ShouldHaveSingleItem();
    }

    [Fact]
    public void The_refusal_cannot_be_disabled_by_a_comment()
    {
        CompileResult result = Compile(Sales("      s: String = customer.value // koine:disable KOI1707"));

        result.Success.ShouldBeFalse();
        Refusals(result).ShouldHaveSingleItem();
    }

    [Fact]
    public void An_error_suppressed_elsewhere_does_not_switch_the_refusal_off()
    {
        CompileResult result = Compile(Sales("      s: String = customer.value\n      odd: Int = nothing // koine:disable KOI0201"));

        result.Success.ShouldBeFalse();
        Refusals(result).ShouldHaveSingleItem();
    }
}
