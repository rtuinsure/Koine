using System.Reflection;
using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>
/// P32, defect D19: the fallback of a <c>??</c> must fit the left side's type without its <c>?</c>: the
/// same declaration (so <c>A.Money</c> is not B's own <c>Money</c>, and a shared-kernel type is one type),
/// or two numbers, either way round. Otherwise <c>KOI0230</c>, on every target, and only that: the
/// position the <c>??</c> is written in does not report it again. The fallback is typed with the left
/// side's type as its hint, so a bare member two enums share resolves against the left side's enum.
/// </summary>
public class CoalesceFallbackTests
{
    private static readonly EmitterRegistry Registry = new(BuiltInEmitterProviders.All);

    private static readonly string[] Targets = ["csharp", "typescript", "python", "php", "java", "kotlin", "rust"];

    private static CompileResult CompileFor(string target, string source, string layers = "domain")
    {
        var options = new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), Layers: layers);
        Registry.TryCreate(target, options, out var emitter).ShouldBeTrue();
        return new KoineCompiler().Compile([new SourceFile("model.koi", source)], emitter!, DiagnosticFilterOptions.None, options);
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

    /// <summary>Asserts that every target refuses <paramref name="source"/> with exactly <paramref name="expected"/> KOI0230s.</summary>
    private static void RefusedOnEveryTarget(string source, params (int Line, int Column, string Message)[] expected)
    {
        foreach (string target in Targets)
        {
            CompileResult result = CompileFor(target, source);
            var errors = Errors(result);
            errors.Select(d => (d.Code, d.Line, d.Column, d.Message))
                .ShouldBe(expected.Select(e => (DiagnosticCodes.CoalesceFallbackMismatch, e.Line, e.Column, e.Message)),
                    ignoreOrder: true, $"{target}\n{source}\n{string.Join("\n", result.Diagnostics)}");
        }
    }

    private static string Message(string fallback, string left) =>
        $"the fallback after '??' is '{fallback}', which does not fit '{left}' before it";

    // ------------------------------------------------------------------
    // A fallback that does not fit: KOI0230, on every target
    // ------------------------------------------------------------------

    /// <summary>
    /// A refused pair: the members it needs, the coalesce, the member type it is written into, and the
    /// two types the message names (the fallback's, then the left side's).
    /// </summary>
    public sealed record Mismatch(string Name, string Members, string Coalesce, string Type, string Fallback, string Left)
    {
        public override string ToString() => Name;
    }

    public static readonly Mismatch[] Mismatches =
    [
        new("value object with Int", "o: Money?\n    n: Int", "o ?? n", "Money", "Int", "Money"),
        new("String with an enum member", "os: String?", "os ?? Draft", "String", "Status", "String"),
        new("value object with String", "oe: Email?", "oe ?? \"x\"", "Email", "String", "Email"),
        new("natural-key identity with String", "ob: BookId?", "ob ?? \"x\"", "BookId", "String", "BookId"),
        new("String with a natural-key identity", "os: String?\n    ob: BookId?", "os ?? ob", "String?", "BookId?", "String"),
        new("Bool with Int", "ob: Bool?", "ob ?? 0", "Bool", "Int", "Bool"),
        new("an enum with another enum's member", "s: Status?", "s ?? Done", "Status", "Phase", "Status"),
        new("an optional fallback that does not fit", "oe: Email?\n    os: String?", "oe ?? os", "Email?", "String?", "Email"),
        new("Int with String", "oi: Int?", "oi ?? \"x\"", "Int", "String", "Int"),
        new("a list with another list", "oxs: List<Int>?\n    ss: List<String>", "oxs ?? ss", "List<Int>", "List<String>", "List<Int>"),
    ];

    public static TheoryData<Mismatch, bool> MismatchCases()
    {
        var data = new TheoryData<Mismatch, bool>();
        foreach (Mismatch m in Mismatches)
        {
            data.Add(m, true);
            data.Add(m, false);
        }

        return data;
    }

    private static string MismatchModel(Mismatch m, bool statusFirst) => $$"""
        context S {
          {{(statusFirst ? "enum Status { Draft, Active }\n  enum Phase { Active, Done }" : "enum Phase { Active, Done }\n  enum Status { Draft, Active }")}}
          value Email {
            value: String
          }
          value Money {
            amount: Decimal
          }
          aggregate Books root Book {
            entity Book identified by BookId as natural(String) {
              title: String
            }
          }
          value H {
            {{m.Members}}
            c: {{m.Type}} = {{m.Coalesce}}
          }
        }
        """;

    [Theory]
    [MemberData(nameof(MismatchCases))]
    public void A_fallback_that_does_not_fit_the_left_side_is_refused_on_every_target(Mismatch m, bool statusFirst)
    {
        var source = MismatchModel(m, statusFirst);
        var (line, column) = CoalescePositions.PositionOf(source, m.Coalesce);
        RefusedOnEveryTarget(source, (line, column, Message(m.Fallback, m.Left)));
    }

    // ------------------------------------------------------------------
    // Across contexts: another context's same-named type is another type
    // ------------------------------------------------------------------

    [Fact]
    public void Another_contexts_same_named_value_object_or_enum_is_refused_naming_both_contexts()
    {
        const string source = """
            context A {
              value Money {
                amount: Decimal
              }
              enum Status { Draft, Active }
            }
            context B {
              value Money {
                amount: Decimal
              }
              enum Status { Draft, Active }
              value Holder {
                o: A.Money?
                local: Money
                sa: A.Status?
                s: Status
                co: A.Money = o ?? local
                cs: A.Status = sa ?? s
              }
            }
            """;
        var money = CoalescePositions.PositionOf(source, "o ?? local");
        var status = CoalescePositions.PositionOf(source, "sa ?? s");
        RefusedOnEveryTarget(source,
            (money.Line, money.Column, Message("B.Money", "A.Money")),
            (status.Line, status.Column, Message("B.Status", "A.Status")));
    }

    public static TheoryData<string, bool> KernelCases() => new()
    {
        { "value Money {\n    amount: Decimal\n  }|Money", true },
        { "value Money {\n    amount: Decimal\n  }|Money", false },
        { "enum Status { Draft, Active }|Status", true },
        { "enum Status { Draft, Active }|Status", false },
    };

    [Theory]
    [MemberData(nameof(KernelCases))]
    public void A_shared_kernel_type_declared_by_both_partners_is_one_type(string kind, bool declaredByBoth)
    {
        var (declaration, type) = (kind.Split('|')[0], kind.Split('|')[1]);
        var source = $$"""
            contextmap {
              A <-> B: shared-kernel { {{type}} }
            }
            context A {
              {{declaration}}
            }
            context B {
              {{(declaredByBoth ? declaration : "")}}
              value Holder {
                o: A.{{type}}?
                k: {{type}}
                c: {{type}} = o ?? k
                d: A.{{type}} = k ?? o
              }
            }
            """;
        foreach (string target in Targets)
        {
            Errors(CompileFor(target, source)).ShouldBeEmpty($"{target}\n{source}");
        }

        ShouldCompile(CompileFor("csharp", source));
    }

    // ------------------------------------------------------------------
    // Fallbacks that fit: valid, compile, and run as the interpreter runs them
    // ------------------------------------------------------------------

    private static string FitsModel(bool statusFirst) => $$"""
        context S {
          {{(statusFirst ? "enum Status { Draft, Active }\n  enum Phase { Active, Done }" : "enum Phase { Active, Done }\n  enum Status { Draft, Active }")}}
          value Money {
            amount: Decimal
          }
          aggregate Orders root Order {
            entity Order identified by OrderId {
              maybe: Int?
              d: Decimal?
              od: Decimal?
              o: Money?
              p: Money?
              oat: Instant?
              oid: OrderId?
              other: OrderId
              oxs: List<Int>?
              zs: List<Int>
              s: Status?
              st: Status
              u: Bool
              f1: Decimal = maybe ?? 1.5
              f2: Decimal = d ?? 1
              f3: Decimal? = maybe ?? od
              f4: Money? = o ?? p
              f5: Instant = oat ?? now
              f6: OrderId = oid ?? other
              f7: List<Int> = oxs ?? zs
              f8: Status = s ?? Active
              f9: Bool = let k = s ?? (let y = Active in y) in k == st
              f10: Status = s ?? (if u then Active else Draft)
              f11: Status = s ?? (Active when u) ?? Draft
              command touch() {
                u -> u
              }
            }
          }
        }
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_fallback_that_fits_is_valid_on_every_target_and_compiles(bool statusFirst)
    {
        var source = FitsModel(statusFirst);
        foreach (string target in Targets)
        {
            Errors(CompileFor(target, source)).ShouldBeEmpty($"{target}\n{source}");
        }

        CompileResult result = CompileFor("csharp", source);
        ShouldCompile(result);
        string order = result.Files.Single(f => f.RelativePath.EndsWith("/Order.cs", StringComparison.Ordinal)).Contents;
        order.ShouldContain("(S ?? Status.Active)");
        order.ShouldNotContain("Phase.Active");
    }

    /// <summary>The fitting forms the scenario runners run, in an entity with nothing else to construct.</summary>
    private static string RunModel(bool statusFirst) => $$"""
        context S {
          {{(statusFirst ? "enum Status { Draft, Active }\n  enum Phase { Active, Done }" : "enum Phase { Active, Done }\n  enum Status { Draft, Active }")}}
          aggregate Orders root Order {
            entity Order identified by OrderId {
              maybe: Int?
              d: Decimal?
              od: Decimal?
              s: Status?
              st: Status
              u: Bool
              f1: Decimal = maybe ?? 1.5
              f2: Decimal = d ?? 1
              f3: Decimal? = maybe ?? od
              f8: Status = s ?? Active
              f9: Bool = let k = s ?? (let y = Active in y) in k == st
              f10: Status = s ?? (if u then Active else Draft)
              f11: Status = s ?? (Active when u) ?? Draft
              command touch() {
                u -> u
              }
            }
          }
        }
        """;

    private static SemanticModel Sema(string source)
    {
        var (model, diagnostics) = new KoineCompiler().Parse(source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        return new SemanticModel(model!);
    }

    private static Scenario Touch(bool present) => new(
        Target: "Order",
        Operation: "touch",
        Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
        {
            ["maybe"] = present ? ScenarioValue.FromInt(2) : ScenarioValue.Missing,
            ["d"] = present ? ScenarioValue.FromDecimal(2.5m) : ScenarioValue.Missing,
            ["od"] = ScenarioValue.FromDecimal(4.5m),
            ["s"] = present ? ScenarioValue.Enum("Draft") : ScenarioValue.Missing,
            ["st"] = ScenarioValue.Enum("Active"),
            ["u"] = ScenarioValue.FromBool(true),
        },
        Args: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal));

    /// <summary>Each derived member the runners both show, and what it is when the optionals are present and absent.</summary>
    public static TheoryData<bool, string, string, string> FitsOutcomes()
    {
        var data = new TheoryData<bool, string, string, string>();
        foreach (var statusFirst in new[] { true, false })
        {
            data.Add(statusFirst, "f1", "2", "1.5");
            data.Add(statusFirst, "f2", "2.5", "1");
            data.Add(statusFirst, "f3", "2", "4.5");
            data.Add(statusFirst, "f8", "Draft", "Active");
            data.Add(statusFirst, "f9", "false", "true");
            data.Add(statusFirst, "f10", "Draft", "Active");
            data.Add(statusFirst, "f11", "Draft", "Active");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(FitsOutcomes))]
    public void A_fallback_that_fits_runs_present_and_absent_and_both_runners_agree(bool statusFirst, string member, string present, string absent)
    {
        var source = RunModel(statusFirst);
        ShouldCompile(CompileFor("csharp", source));
        foreach (var (given, expected) in new[] { (true, present), (false, absent) })
        {
            ScenarioResult executed = ScenarioExecutor.Run(Sema(source), Touch(given));
            ScenarioResult interpreted = ScenarioInterpreter.Run(Sema(source), Touch(given));
            executed.Ok.ShouldBeTrue(string.Join(" | ", executed.Notes));
            interpreted.Ok.ShouldBeTrue(string.Join(" | ", interpreted.Notes));
            executed.ResultingState[member].ShouldEndWith(expected, Case.Sensitive, $"{member} executed, present {given}");
            interpreted.ResultingState[member].ShouldEndWith(expected, Case.Sensitive, $"{member} interpreted, present {given}");
        }
    }

    // ------------------------------------------------------------------
    // A refused `??` in each position: KOI0230 only, on every target
    // ------------------------------------------------------------------

    /// <summary>
    /// Each position, with the refused <c>??</c> written bare, under a unary minus and before another
    /// <c>??</c> (slice review of P32: <c>-(os ?? 5)</c> was also <c>KOI0222</c>, and the outer <c>??</c> of
    /// <c>(os ?? 5) ?? 3</c> a second <c>KOI0230</c>).
    /// </summary>
    public static TheoryData<string, string> PositionCases()
    {
        var data = new TheoryData<string, string>();
        foreach (var (name, _, _, _) in CoalescePositions.All)
        {
            foreach (var wrap in new[] { "{0}", "-({0})", "({0}) ?? 3" })
            {
                data.Add(name, wrap);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(PositionCases))]
    public void A_refused_coalesce_is_reported_once_in_every_position_on_every_target(string position, string wrap)
    {
        // `os ?? 5` with `os: String?`, written where an Int is expected: the position's own check
        // (KOI0229, KOI0401, KOI0502, KOI0508, KOI0602, KOI0802, KOI0226, KOI0210), a unary minus's
        // (KOI0222) and an outer `??`'s (KOI0230) would also have reported it, as a String.
        var source = CoalescePositions.Model(position, "os", "5", "\"s\"", "Int", wrap);
        var coalesce = position == "stored default" ? "\"s\" ?? 5" : "os ?? 5";
        var (line, column) = CoalescePositions.PositionOf(source, coalesce);
        RefusedOnEveryTarget(source, (line, column, Message("Int", "String")));
    }

    /// <summary>
    /// An expression built on a refused <c>??</c>: the check that reads the <c>??</c>'s type (an operator,
    /// a member access, a call on it, a condition, an outer <c>??</c>) does not report it again, nor does
    /// the member it is written in. Each with the refused coalesce, the fallback's type and the left side's.
    /// </summary>
    public static TheoryData<string, string, string, string, string> BuiltOnRefused() => new()
    {
        { "Int", "-(os ?? 5)", "os ?? 5", "Int", "String" },
        { "Int", "-(-(os ?? 5))", "os ?? 5", "Int", "String" },
        { "Bool", "!(oi ?? true)", "oi ?? true", "Bool", "Int" },
        { "Int", "(os ?? 5) ?? 3", "os ?? 5", "Int", "String" },
        { "Int", "oi ?? (os ?? 5)", "os ?? 5", "Int", "String" },
        { "Int", "((os ?? 5) ?? 3) ?? 2", "os ?? 5", "Int", "String" },
        { "Int", "(oi ?? \"x\").length", "oi ?? \"x\"", "String", "Int" },
        { "Decimal", "(om ?? 5).amount", "om ?? 5", "Int", "Money" },
        { "Bool", "(os ?? 5).any(x => x > 1)", "os ?? 5", "Int", "String" },
        { "Bool", "(os ?? 5).contains(\"a\")", "os ?? 5", "Int", "String" },
        { "Int", "(om ?? 5) + 1", "om ?? 5", "Int", "Money" },
        { "Int", "2 * (om ?? 5)", "om ?? 5", "Int", "Money" },
        { "Int", "(oi ?? \"x\") + \"a\"", "oi ?? \"x\"", "String", "Int" },
        { "Int", "(oi ?? \"x\") + n", "oi ?? \"x\"", "String", "Int" },
        { "Int", "if (ob ?? 0) then 1 else 2", "ob ?? 0", "Int", "Bool" },
        { "Bool", "(ob ?? 0) && u", "ob ?? 0", "Int", "Bool" },
        { "Int", "(os ?? 5) when u", "os ?? 5", "Int", "String" },
        { "Bool", "xs.any(x => (oi ?? \"y\") > x)", "oi ?? \"y\"", "String", "Int" },
    };

    [Theory]
    [MemberData(nameof(BuiltOnRefused))]
    public void An_expression_built_on_a_refused_coalesce_reports_it_once_on_every_target(string type, string value, string coalesce, string fallback, string left)
    {
        var source = $$"""
            context S {
              value Money {
                amount: Decimal
              }
              value V {
                os: String?
                oi: Int?
                ob: Bool?
                om: Money?
                xs: List<Int>
                u: Bool
                n: Int
                k: {{type}} = {{value}}
              }
            }
            """;
        var (line, column) = CoalescePositions.PositionOf(source, coalesce);
        RefusedOnEveryTarget(source, (line, column, Message(fallback, left)));
    }

    [Fact]
    public void A_refused_coalesce_is_not_reported_again_by_a_comparison_a_conditional_or_a_contains()
    {
        const string source = """
            context S {
              value H {
                os: String?
                u: Bool
                xs: List<Int>
                c1: Bool = (os ?? 5) == 3
                c2: Bool = (os ?? 5) < 3
                c3: Int = if u then os ?? 5 else 3
                c4: Bool = xs.contains(os ?? 5)
              }
            }
            """;
        var lines = new[] { "c1", "c2", "c3", "c4" }
            .Select(m => CoalescePositions.PositionOf(source, $"{m}: "))
            .Select(p => p.Line);
        var expected = lines.Select(line =>
        {
            var text = source.Split('\n')[line - 1];
            return (line, text.IndexOf("os ?? 5", StringComparison.Ordinal) + 1, Message("Int", "String"));
        }).ToArray();
        RefusedOnEveryTarget(source, expected);
    }

    [Fact]
    public void Every_refused_coalesce_is_reported_not_only_the_first()
    {
        // Review of P32, finding 6: the reviewer's d19dup, each in its position.
        const string source = """
            context S {
              value Email {
                value: String
              }
              value V {
                os: String?
                oe: Email?
                k1: Int = os ?? 5
                k2: String = oe ?? "x"
                k3: Int = os ?? 1.5
              }
              aggregate Es root E {
                event Ev {
                  n: Int
                }
                entity E identified by EId {
                  os: String?
                  n: Int
                  command c() {
                    n -> os ?? 5
                    emit Ev(n: os ?? 5)
                  }
                }
              }
            }
            """;
        string[] lines = source.Split('\n');
        (int, int, string) At(string member, string coalesce, string fallback, string left)
        {
            var line = Array.FindIndex(lines, l => l.Contains(member, StringComparison.Ordinal)) + 1;
            return (line, lines[line - 1].IndexOf(coalesce, StringComparison.Ordinal) + 1, Message(fallback, left));
        }

        RefusedOnEveryTarget(source,
            At("k1: Int", "os ?? 5", "Int", "String"),
            At("k2: String", "oe ?? \"x\"", "String", "Email"),
            At("k3: Int", "os ?? 1.5", "Decimal", "String"),
            At("n -> os", "os ?? 5", "Int", "String"),
            At("emit Ev", "os ?? 5", "Int", "String"));
    }

    [Fact]
    public void A_refused_coalesce_in_an_enum_stored_default_is_reported_once()
    {
        const string source = """
            context S {
              enum Status { Draft, Active }
              value V {
                n: Int
                s: Status = Draft ?? 5
              }
            }
            """;
        var (line, column) = CoalescePositions.PositionOf(source, "Draft ?? 5");
        RefusedOnEveryTarget(source, (line, column, Message("Int", "Status")));
    }

    [Fact]
    public void KOI0230_is_in_the_diagnostics_catalogue_as_an_error()
    {
        DiagnosticCodes.CoalesceFallbackMismatch.ShouldBe("KOI0230");
        DiagnosticCodes.Catalogue.ContainsKey("KOI0230").ShouldBeTrue();
        DiagnosticCodes.Catalogue["KOI0230"].DefaultSeverity.ShouldBe(DiagnosticSeverity.Error);
    }
}
