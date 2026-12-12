using System.Reflection;
using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Proposal P28, defect D12: a member's initializer (a derived member or a stored default) was never
/// checked against the member's declared type, so a <c>String</c> in an <c>Int</c> member validated and
/// the C# did not compile. It is now <c>KOI0229</c>, on every target. With it: a value is typed against
/// its target with the target's type as the hint in every typed position, so a bare enum member that
/// several enums declare is read as the target's own wherever it sits; <c>a ?? b</c> joins two numeric
/// sides to the wider; and a derived enum member may read a sibling of its enum.
/// </summary>
public class MemberInitializerTypeTests
{
    private static CompileResult Compile(string source) =>
        new KoineCompiler().Compile([new SourceFile("model.koi", source)], new CSharpEmitter());

    private static CompileResult Compile(string source, string target, DiagnosticFilterOptions? filter = null)
    {
        var options = new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal));
        new EmitterRegistry(BuiltInEmitterProviders.All).TryCreate(target, options, out var emitter).ShouldBeTrue(target);
        return new KoineCompiler().Compile([new SourceFile("model.koi", source)], emitter, filter ?? DiagnosticFilterOptions.None, options);
    }

    private static List<Diagnostic> Errors(CompileResult result) =>
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();

    private static Assembly ShouldCompile(CompileResult result)
    {
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        var (assembly, errors) = TestSupport.Compile(result.Files);
        errors.ShouldBeEmpty();
        return assembly.ShouldNotBeNull();
    }

    /// <summary>A context with every kind of sibling a member can read, and an entity, a value object,
    /// a domain event and an integration event to put the member in.</summary>
    private static string Shop(string entityMembers = "", string valueMembers = "", string eventMembers = "", string integrationMembers = "") => string.Join("\n",
        "context Shop {",
        "  enum Status { Draft, Active }",
        "  enum Phase { Active, Done }",
        "  value Money {",
        "    amount: Decimal",
        "  }",
        "  value Tag {",
        "    s: String",
        "    q: Int",
        valueMembers,
        "  }",
        "  event Placed {",
        "    k: Int",
        eventMembers,
        "  }",
        "  publishes Shipped",
        "  integration event Shipped {",
        "    k: Int",
        integrationMembers,
        "  }",
        "  aggregate Orders root Order {",
        "    entity Order identified by OrderId {",
        "      name: String",
        "      qty: Int",
        "      price: Decimal",
        "      flag: Bool",
        "      at: Instant",
        "      status: Status",
        "      money: Money",
        "      lines: List<Int>",
        "      maybe: Int?",
        "      other: OrderId",
        entityMembers,
        "    }",
        "  }",
        "}");

    private static readonly (string Where, string Member, string Types)[] MismatchCases =
    [
        // entity derived members, each value type into a member that does not accept it
        ("entity", "c: Int = name", "Int|String"),
        ("entity", "c: String = flag", "String|Bool"),
        ("entity", "c: Int = at", "Int|Instant"),
        ("entity", "c: String = status", "String|Status"),
        ("entity", "c: Int = money", "Int|Money"),
        ("entity", "c: Int = lines", "Int|List<Int>"),
        ("entity", "c: Money = name", "Money|String"),
        ("entity", "c: Status = name", "Status|String"),
        ("entity", "c: Tag = money", "Tag|Money"),
        ("entity", "c: Int = if flag then name else \"x\"", "Int|String"),
        ("entity", "c: Int = let t = name in t", "Int|String"),
        // entity stored defaults
        ("entity", "c: Int = \"x\"", "Int|String"),
        ("entity", "c: Bool = 3", "Bool|Int"),
        ("entity", "c: String = true", "String|Bool"),
        // value object, domain event and integration event
        ("value", "n: Int = s", "Int|String"),
        ("value", "n: Bool = q", "Bool|Int"),
        ("event", "n: Int = \"x\"", "Int|String"),
        ("integration", "n: Int = \"x\"", "Int|String"),
        // a derived member of a value object read as a stored default, and derived event members
        ("value", "n: String = 3", "String|Int"),
        ("event", "n: String = k", "String|Int"),
        ("integration", "n: String = k", "String|Int"),
        // behind a value guard, inside a lambda, an identity, optional into optional
        ("entity", "c: Int? = name when flag", "Int?|String?"),
        ("entity", "c: Int = lines.any(l => l > 0)", "Int|Bool"),
        ("entity", "c: String = other", "String|OrderId"),
        ("entity", "c: String? = maybe", "String?|Int?"),
        // a generic argument's optionality (C# converts neither List<int> to List<int?> nor back)
        ("entity", "c: List<Int?> = lines", "List<Int?>|List<Int>"),
    ];

    public static TheoryData<string, string, string> Mismatches
    {
        get
        {
            var data = new TheoryData<string, string, string>();
            foreach (var (where, member, types) in MismatchCases)
            {
                data.Add(where, member, types);
            }

            return data;
        }
    }

    private static string Place(string where, string member) => where switch
    {
        "entity" => Shop(entityMembers: "      " + member),
        "value" => Shop(valueMembers: "    " + member),
        "event" => Shop(eventMembers: "    " + member),
        _ => Shop(integrationMembers: "    " + member),
    };

    [Theory]
    [MemberData(nameof(Mismatches))]
    public void A_mismatched_initializer_is_KOI0229_alone_at_the_initializer(string where, string member, string types)
    {
        var source = Place(where, member);
        var error = Errors(Compile(source)).ShouldHaveSingleItem();
        error.Code.ShouldBe(DiagnosticCodes.MemberInitializerTypeMismatch);
        var (declared, value) = (types.Split('|')[0], types.Split('|')[1]);
        error.Message.ShouldContain($"of type '{declared}' with a value of type '{value}'");

        // At the initializer: the line holding the member, from the column after "= ".
        var lines = source.Split('\n');
        var line = Array.FindIndex(lines, l => l.Trim() == member) + 1;
        error.Line.ShouldBe(line);
        error.Column.ShouldBe(lines[line - 1].IndexOf(" = ", StringComparison.Ordinal) + 4);
    }

    [Theory]
    [MemberData(nameof(Mismatches))]
    public void Before_the_fix_each_mismatch_was_C_sharp_that_did_not_compile(string where, string member, string types)
    {
        // The model, with the member made Decimal-free and the check out of the way, is what the
        // emitter would have written: prove by lowering KOI0229 to a warning that the C# fails.
        _ = types;
        var result = Compile(Place(where, member), "csharp",
            new DiagnosticFilterOptions(new Dictionary<string, string> { ["KOI0229"] = "warning" }));
        result.Diagnostics.ShouldContain(d => d.Code == DiagnosticCodes.MemberInitializerTypeMismatch && d.Severity == DiagnosticSeverity.Warning);
        var (_, errors) = TestSupport.Compile(result.Files);
        errors.ShouldNotBeEmpty();
    }

    [Theory]
    [InlineData("typescript")]
    [InlineData("python")]
    [InlineData("php")]
    [InlineData("java")]
    [InlineData("kotlin")]
    [InlineData("rust")]
    public void Every_target_refuses_a_mismatched_initializer(string target)
    {
        foreach (var (where, member, _) in MismatchCases)
        {
            Errors(Compile(Place(where, member), target)).ShouldContain(
                d => d.Code == DiagnosticCodes.MemberInitializerTypeMismatch, $"{target}: {member}");
        }
    }

    /// <summary>Forms the review checked are accepted; none may draw KOI0229, and the C# compiles.</summary>
    private const string AcceptedForms = """
        context Shop {
          enum Status { Draft, Active }
          enum Phase { Active, Done }
          enum MassUnit { Gram, Kilogram }

          rounding Gross { places: 2  mode: halfEven }

          quantity Weight {
            amount: Decimal
            unit: MassUnit
          }

          value Money {
            amount: Decimal
          }

          value Line {
            name: String
            qty: Int
            price: Money
            w: Weight
            total: Money = price * qty
            half: Money = price * 0.5
            sumW: Weight = w + w
            amt: Decimal = price.amount
            widened: Decimal = qty
            pct: Decimal = 17.5%
            label: String = "n" + qty
            label2: String = name + qty
            r: Decimal = price.amount.round(Gross)
            r2: Decimal = price.amount.round(2)
            m: Int = qty.min(3)
            m2: Decimal = qty.max(2.5)
            c: Int = qty.clamp(0, 10)
            a: Int = qty.abs
            same: String = name
            opt: Int? = qty
          }

          value Ticket {
            urgent: Bool
            maybe: Int?
            s: Status
            lifecycle: Status = if urgent then Active else Draft
            fallback: Status = s ?? Active
            letted: Status = let x = Active in x
            q: Status = Status.Active
            copy: Status = s
            phase: Phase = Done
            n: Int = maybe ?? 0
            d: Decimal = maybe ?? 1.5
            g: Int? = 5 when urgent
            lt: Int = let k = 2 in k * n
            big: Bool = urgent && maybe.isPresent
          }

          aggregate Books root Book {
            entity Book identified by Isbn as natural(String) {
              title: String
            }
          }

          entity Order identified by OrderId {
            lines: List<Line>
            copyLines: List<Line> = lines
            tags: Set<String>
            counts: Map<String, Int>
            book: Isbn
            bk: String = book.value
            status: Status = Draft
            total: Money = lines.sum(l => l.price)
            totalQ: Int = lines.sum(l => l.qty)
            totalD: Decimal = lines.sum(l => l.qty)
            minQ: Int = lines.min(l => l.qty)
            lc: Int = lines.count
            tc: Int = tags.count
            mc: Int = counts.count
            anyBig: Bool = lines.any(l => l.qty > 3)
            hasA: Bool = tags.contains("a")
            empty: Bool = lines.isEmpty
          }
        }
        """;

    [Fact]
    public void The_forms_that_compiled_before_are_still_accepted_and_compile()
    {
        var result = Compile(AcceptedForms);
        result.Diagnostics.ShouldNotContain(d => d.Code == DiagnosticCodes.MemberInitializerTypeMismatch);
        ShouldCompile(result);
    }

    [Fact]
    public void A_shared_enum_member_and_a_sibling_of_the_enum_are_read_as_the_members_own_enum_at_run_time()
    {
        var assembly = ShouldCompile(Compile(AcceptedForms));
        Type ticket = assembly.GetTypes().Single(t => t.Name == "Ticket");
        Type status = assembly.GetTypes().Single(t => t.Name == "Status");
        ConstructorInfo ctor = ticket.GetConstructors().Single();
        object Make(bool urgent, int? maybe, string s)
        {
            var given = new Dictionary<string, object?> { ["urgent"] = urgent, ["maybe"] = maybe, ["s"] = TestSupport.EnumValue(status, s) };
            return ctor.Invoke(ctor.GetParameters().Select(p => given.TryGetValue(p.Name!, out var v) ? v : p.DefaultValue).ToArray());
        }
        object? Get(object t, string p) => ticket.GetProperty(p)!.GetValue(t);

        var urgent = Make(true, null, "Draft");
        Get(urgent, "Lifecycle").ShouldBe(TestSupport.EnumValue(status, "Active"));
        Get(urgent, "Copy").ShouldBe(TestSupport.EnumValue(status, "Draft"));
        Get(urgent, "D").ShouldBe(1.5m);
        Get(urgent, "Lt").ShouldBe(0);

        var calm = Make(false, 4, "Active");
        Get(calm, "Lifecycle").ShouldBe(TestSupport.EnumValue(status, "Draft"));
        Get(calm, "Copy").ShouldBe(TestSupport.EnumValue(status, "Active"));
        Get(calm, "D").ShouldBe(4m);
        Get(calm, "Lt").ShouldBe(8);
    }

    /// <summary>A shared bare member nested in an <c>if</c>, a <c>??</c> or a <c>let</c>, in every typed
    /// position. Before P28 the command assignment drew <c>KOI0502</c> and the factory <c>KOI0804</c>.</summary>
    public static TheoryData<string> SharedEnumValues => new()
    {
        "if u then Active else Draft",
        "let x = Active in x",
        "let x = Active in if u then x else Draft",
    };

    [Theory]
    [MemberData(nameof(SharedEnumValues))]
    public void A_nested_shared_enum_member_is_accepted_in_every_typed_position(string value)
    {
        var source = $$"""
            context Alpha {
              enum Status { Draft, Active }
              enum Phase { Active, Done }
              event Moved {
                to: Status
              }
              service Rules {
                operation pick(u: Bool): Status = {{value}}
                operation take(s: Status): Status = s
              }
              service Desking {
                usecase Relabel(t: TicketId, u: Bool) = Ticket[t].relabel(s: {{value}})
              }
              aggregate Desk root Ticket {
                entity Ticket identified by TicketId {
                  u: Bool
                  lifecycle: Status = Draft
                  derived: Status = {{value}}
                  viaCall: Status = if u then Rules.take({{value}}) else Draft
                  command bump() {
                    lifecycle -> {{value}}
                    emit Moved(to: {{value}})
                  }
                  command relabel(s: Status) {
                    lifecycle -> s
                  }
                  command peek(): Status {
                    result {{value}}
                  }
                  create open(u: Bool) {
                    u -> u
                    lifecycle -> {{value}}
                  }
                }
              }
            }
            """;
        var result = Compile(source);
        Errors(result).ShouldBeEmpty();
        ShouldCompile(result);
    }

    /// <summary>A guarded read is present, as <c>EffectiveType</c> reads it, so it draws neither
    /// <c>KOI0401</c> nor <c>KOI0229</c>. Its C# is D6, which P29 fixes; only the checker is tested here.</summary>
    [Fact]
    public void A_read_the_initializer_guards_with_isPresent_is_accepted()
    {
        Errors(Compile(Shop(entityMembers: "      c: Int = if maybe.isPresent then maybe else 0"))).ShouldBeEmpty();
    }

    /// <summary>The review's regression: a shared bare member in one branch and a value of the OTHER enum
    /// in the other is that other enum, as the checker reads the branches, whatever the hint and whatever
    /// order the enums are declared in. Each position refuses it with its own code.</summary>
    public static TheoryData<string, string, bool> OtherEnumBranch => new()
    {
        { "member", DiagnosticCodes.MemberInitializerTypeMismatch, true },
        { "assignment", DiagnosticCodes.TransitionTypeMismatch, true },
        { "emit", "KOI0602", true },
        { "result", "KOI0508", true },
        { "factory", "KOI0804", true },
        { "operation", "KOI1020", true },
        { "call", DiagnosticCodes.InvalidOperationCall, true },
        { "usecase", "KOI1219", true },
        { "member", DiagnosticCodes.MemberInitializerTypeMismatch, false },
        { "assignment", DiagnosticCodes.TransitionTypeMismatch, false },
        { "factory", "KOI0804", false },
        { "usecase", "KOI1219", false },
    };

    [Theory]
    [MemberData(nameof(OtherEnumBranch))]
    public void A_shared_member_beside_a_value_of_the_other_enum_is_refused_in_every_position(string position, string code, bool statusFirst)
    {
        const string value = "if u then Active else phase";
        var enums = statusFirst
            ? "  enum Status { Draft, Active }\n  enum Phase { Active, Done }"
            : "  enum Phase { Active, Done }\n  enum Status { Draft, Active }";
        string? member = null, command = null, service = null;
        switch (position)
        {
            case "member": member = $"      d: Status = {value}"; break;
            case "assignment": command = $"      command go() {{\n        lifecycle -> {value}\n      }}"; break;
            case "emit": command = $"      command go() {{\n        emit Moved(to: {value})\n      }}"; break;
            case "result": command = $"      command go(): Status {{\n        result {value}\n      }}"; break;
            case "factory": command = $"      create open(u: Bool, phase: Phase) {{\n        u -> u\n        phase -> phase\n        lifecycle -> {value}\n      }}"; break;
            case "operation": service = $"  service Rules {{\n    operation pick(u: Bool, phase: Phase): Status = {value}\n  }}"; break;
            case "call": service = "  service Rules {\n    operation take(s: Status): Status = s\n  }"; member = $"      d: Status = Rules.take({value})"; break;
            case "usecase": service = $"  service Desking {{\n    usecase Set(t: TicketId, u: Bool, phase: Phase) = Ticket[t].relabel(s: {value})\n  }}"; break;
        }

        var source = string.Join("\n",
            "context Alpha {", enums,
            "  event Moved {", "    to: Status", "  }",
            service ?? "",
            "  aggregate Desk root Ticket {", "    entity Ticket identified by TicketId {",
            "      u: Bool", "      phase: Phase", "      lifecycle: Status = Draft",
            member ?? "", position == "factory" ? "" : command ?? "",
            "      command relabel(s: Status) {", "        lifecycle -> s", "      }",
            position == "factory" ? command! : "",
            "    }", "  }", "}");
        Errors(Compile(source)).ShouldHaveSingleItem().Code.ShouldBe(code, source);
    }

    [Fact]
    public void A_shared_member_bound_by_let_and_read_in_an_if_compiles_and_runs()
    {
        var source = """
            context Alpha {
              enum Status { Draft, Active }
              enum Phase { Active, Done }
              value Ticket {
                u: Bool
                d: Status = let x = Active in if u then x else Draft
              }
            }
            """;
        var assembly = ShouldCompile(Compile(source));
        Type ticket = assembly.GetTypes().Single(t => t.Name == "Ticket");
        Type status = assembly.GetTypes().Single(t => t.Name == "Status");
        ticket.GetProperty("D")!.GetValue(Activator.CreateInstance(ticket, new object[] { true })).ShouldBe(TestSupport.EnumValue(status, "Active"));
        ticket.GetProperty("D")!.GetValue(Activator.CreateInstance(ticket, new object[] { false })).ShouldBe(TestSupport.EnumValue(status, "Draft"));
    }

    /// <summary>The <c>??</c> widening also reaches the operator analyser: <c>Money * (Int? ?? 1.5)</c> needs a
    /// <c>Money * decimal</c> operator, which the C# now declares (it declared <c>Money * int</c>, CS0019).</summary>
    [Fact]
    public void A_widened_coalesce_as_a_value_object_operand_compiles_and_runs()
    {
        var source = """
            context Shop {
              value Money {
                amount: Decimal
              }
              value Line {
                price: Money
                mi: Int?
                total: Money = price * (mi ?? 1.5)
              }
            }
            """;
        var assembly = ShouldCompile(Compile(source));
        Type money = assembly.GetTypes().Single(t => t.Name == "Money");
        Type line = assembly.GetTypes().Single(t => t.Name == "Line");
        object Total(int? mi)
        {
            var l = Activator.CreateInstance(line, Activator.CreateInstance(money, 10m), mi)!;
            var total = line.GetProperty("Total")!.GetValue(l)!;
            return money.GetProperty("Amount")!.GetValue(total)!;
        }

        Total(null).ShouldBe(15m);
        Total(2).ShouldBe(20m);
    }

    [Fact]
    public void A_bare_name_on_an_enum_member_is_a_default_only_when_it_names_nothing_in_scope()
    {
        Errors(Compile(Shop(entityMembers: "      c: Status = Nope"))).ShouldHaveSingleItem()
            .Code.ShouldBe(DiagnosticCodes.UnknownEnumMemberForType);
        Errors(Compile(Shop(entityMembers: "      c: Status = name"))).ShouldHaveSingleItem()
            .Code.ShouldBe(DiagnosticCodes.MemberInitializerTypeMismatch);
        ShouldCompile(Compile(Shop(entityMembers: "      c: Status = status")));
        ShouldCompile(Compile(Shop(entityMembers: "      c: Status = Active")));
    }

    [Theory]
    [InlineData("      co: Int = maybe ?? 1.5", "KOI0217")]
    [InlineData("      command go() {\n        qty -> maybe ?? 1.5\n      }", "KOI0502")]
    [InlineData("      create open(m: Int?) {\n        qty -> m ?? 1.5\n      }", "KOI0804")]
    public void A_numeric_coalesce_is_as_wide_as_its_wider_side(string member, string code)
    {
        Errors(Compile(Shop(entityMembers: member))).ShouldHaveSingleItem().Code.ShouldBe(code);
    }

    [Fact]
    public void A_numeric_coalesce_into_a_Decimal_compiles_and_gives_either_side()
    {
        var result = Compile(Shop(valueMembers: "    m: Int?\n    d: Decimal = m ?? 1.5"));
        var assembly = ShouldCompile(result);
        Type tag = assembly.GetTypes().Single(t => t.Name == "Tag");
        object Make(int? m) => Activator.CreateInstance(tag, "s", 1, m)!;
        tag.GetProperty("D")!.GetValue(Make(null)).ShouldBe(1.5m);
        tag.GetProperty("D")!.GetValue(Make(3)).ShouldBe(3m);
    }

    /// <summary>An initializer another rule already refuses keeps only that rule's code.</summary>
    public static TheoryData<string, string> AlreadyRefused => new()
    {
        { "      c: Int = nosuch", DiagnosticCodes.UnknownField },
        { "      c: String = nosuch + 1", DiagnosticCodes.UnknownField },
        { "      c: String = nosuch.length", DiagnosticCodes.UnknownField },
        { "      c: Nosuch = 3", DiagnosticCodes.UnknownType },
        { "      c: List<Nosuch> = lines", DiagnosticCodes.UnknownType },
        { "      c: Map<String, Nosuch> = lines", DiagnosticCodes.UnknownType },
        { "      c: Int = maybe", DiagnosticCodes.OptionalAssignedToNonOptional },
        { "      c: Int = 5 when flag", DiagnosticCodes.OptionalAssignedToNonOptional },
        { "      c: Int = price", DiagnosticCodes.NumericNarrowingConversion },
        { "      c: Decimal = money / money", DiagnosticCodes.ValueObjectMulDivMismatch },
        { "      c: String = if flag then qty else name", DiagnosticCodes.IncompatibleConditionalBranches },
    };

    [Theory]
    [MemberData(nameof(AlreadyRefused))]
    public void An_initializer_another_rule_refuses_keeps_only_that_code(string member, string code)
    {
        var errors = Errors(Compile(Shop(entityMembers: member)));
        errors.ShouldNotContain(d => d.Code == DiagnosticCodes.MemberInitializerTypeMismatch);
        errors.ShouldContain(d => d.Code == code);
    }

    /// <summary>The generic-argument optionality rule is the shared one, so a command assignment and a
    /// factory refuse a <c>List&lt;Int?&gt;</c> for a <c>List&lt;Int&gt;</c> field too; the same type compiles.</summary>
    [Theory]
    [InlineData("      command go(ys: List<Int?>) {\n        lines -> ys\n      }", "KOI0502")]
    [InlineData("      create open(ys: List<Int?>) {\n        lines -> ys\n      }", "KOI0804")]
    [InlineData("      command go(ys: List<Int>) {\n        lines -> ys\n      }", null)]
    public void A_list_of_optionals_is_not_a_list_of_values_in_any_position(string member, string? code)
    {
        var result = Compile(Shop(entityMembers: member));
        if (code is null)
        {
            ShouldCompile(result);
        }
        else
        {
            Errors(result).ShouldHaveSingleItem().Code.ShouldBe(code);
        }
    }

    [Fact]
    public void A_mismatch_lowered_by_configuration_is_a_warning()
    {
        var filter = new DiagnosticFilterOptions(new Dictionary<string, string> { ["KOI0229"] = "warning" });
        var result = Compile(Shop(entityMembers: "      c: Int = name"), "csharp", filter);
        result.Diagnostics.ShouldContain(d => d.Code == DiagnosticCodes.MemberInitializerTypeMismatch && d.Severity == DiagnosticSeverity.Warning);
        Errors(result).ShouldBeEmpty();
    }

    [Fact]
    public void The_code_is_described()
    {
        DiagnosticCodes.Catalogue.ContainsKey(DiagnosticCodes.MemberInitializerTypeMismatch).ShouldBeTrue();
        DiagnosticCodes.Catalogue[DiagnosticCodes.MemberInitializerTypeMismatch].DefaultSeverity.ShouldBe(DiagnosticSeverity.Error);
    }
}
