using System.Collections;
using System.Reflection;
using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>
/// P32, defects D20 and D21. D20: a comparison operand and a <c>contains</c> argument are typed and
/// checked with the other side's concrete enum as their expected type, so a member two enums share
/// (<c>Active</c> in <c>Status</c> and <c>Phase</c>) inside a <c>let</c> or an <c>if</c> resolves the same
/// way whichever enum is declared last; when neither side is concrete, an ambiguous member is
/// <c>KOI0213</c> for a <c>let</c> and an <c>if</c> alike. D21: a value guard on a bare shared member
/// (<c>Active when u</c> for a <c>Status?</c>) is written with the expected enum in the C#.
/// </summary>
public class ComparisonEnumHintTests
{
    private static CompileResult Compile(string source, string target = "csharp")
    {
        var options = new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), Layers: "domain");
        new EmitterRegistry(BuiltInEmitterProviders.All).TryCreate(target, options, out var emitter).ShouldBeTrue();
        return new KoineCompiler().Compile([new SourceFile("model.koi", source)], emitter, DiagnosticFilterOptions.None, options);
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

    private static string Enums(bool statusFirst) => statusFirst
        ? "enum Status { Draft, Active }\n  enum Phase { Active, Done }"
        : "enum Phase { Active, Done }\n  enum Status { Draft, Active }";

    private static SemanticModel Sema(string source)
    {
        var (model, diagnostics) = new KoineCompiler().Parse(source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        return new SemanticModel(model!);
    }

    // ------------------------------------------------------------------
    // D20: each newly accepted comparison, both declaration orders, compiled, run and interpreted
    // ------------------------------------------------------------------

    /// <summary>Each condition, and whether it holds when <c>st</c> is <c>Active</c> (and the other way when <c>Draft</c>), with <c>u</c> true and <c>sp</c> absent.</summary>
    public static readonly (string Condition, bool WhenActive)[] Conditions =
    [
        ("(let y = Active in y) == st", true),
        ("st == (let y = Active in y)", true),
        ("(let y = Active in y) != st", false),
        ("st != (let y = Active in y)", false),
        ("(let y = Active in if y == Draft then y else Active) == st", true),
        ("(if u then Active else Active) == st", true),
        ("(Active when u) == st", true),
        ("ss.contains(Active)", true),
        ("ss.contains(let y = Active in y)", true),
        ("ss.contains(if u then Active else Active)", true),
        ("ss.any(x => x == Active)", true),
        ("ss.any(x => x == (let y = Active in y))", true),
        ("ss.any(x => (let y = Active in y) == x)", true),
        ("u && (let y = Active in y) == st", true),
        // Already valid before P32, and unchanged.
        ("(if u then Active else Draft) == st", true),
        ("(sp ?? Active) == st", true),
    ];

    public static TheoryData<string, bool, bool> Cases()
    {
        var data = new TheoryData<string, bool, bool>();
        foreach (var (condition, whenActive) in Conditions)
        {
            data.Add(condition, whenActive, true);
            data.Add(condition, whenActive, false);
        }

        return data;
    }

    private static string Model(string condition, bool statusFirst) => $$"""
        context S {
          {{Enums(statusFirst)}}
          aggregate Things root Thing {
            entity Thing identified by ThingId {
              st: Status
              sp: Status?
              u: Bool
              ss: List<Status>
              c: Bool = {{condition}}
              command go(): Bool {
                result {{condition}}
              }
              command check() {
                requires {{condition}} "holds"
                u -> u
              }
            }
          }
        }
        """;

    [Theory]
    [MemberData(nameof(Cases))]
    public void A_shared_member_compared_with_a_status_is_valid_on_every_target(string condition, bool whenActive, bool statusFirst)
    {
        _ = whenActive;
        var source = Model(condition, statusFirst);
        foreach (string target in new[] { "csharp", "typescript", "python", "php", "java", "kotlin", "rust" })
        {
            Errors(Compile(source, target)).ShouldBeEmpty($"{target}\n{source}");
        }
    }

    private static Scenario Go(string st) => new(
        Target: "Thing",
        Operation: "go",
        Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
        {
            ["st"] = ScenarioValue.Enum(st),
            ["sp"] = ScenarioValue.Missing,
            ["u"] = ScenarioValue.FromBool(true),
            ["ss"] = ScenarioValue.ListOf(ScenarioValue.Enum(st)),
        },
        Args: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal));

    private static Scenario Check(string st) => Go(st) with { Operation = "check" };

    [Theory]
    [MemberData(nameof(Cases))]
    public void A_shared_member_compared_with_a_status_compiles_runs_and_the_runners_agree(string condition, bool whenActive, bool statusFirst)
    {
        var source = Model(condition, statusFirst);
        CompileResult result = Compile(source);
        Assembly assembly = ShouldCompile(result);
        result.Files.Single(f => f.RelativePath.EndsWith("/Thing.cs", StringComparison.Ordinal)).Contents.ShouldNotContain("Phase.");

        Type thing = assembly.GetTypes().Single(t => t.Name == "Thing");
        Type status = assembly.GetTypes().Single(t => t.Name == "Status");
        foreach (var (value, holds) in new[] { ("Active", whenActive), ("Draft", !whenActive) })
        {
            object st = status.GetField(value, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
            var ss = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(status))!;
            ss.Add(st);
            object id = thing.Assembly.GetTypes().Single(t => t.Name == "ThingId").GetMethod("New")!.Invoke(null, null)!;
            object instance = CoalesceNeverAbsentTests.Construct(thing, ("id", id), ("st", st), ("sp", null), ("u", true), ("ss", ss));
            thing.GetProperty("C")!.GetValue(instance).ShouldBe(holds, $"C with st {value}\n{source}");
            thing.GetMethod("Go")!.Invoke(instance, null).ShouldBe(holds, $"Go with st {value}");
            Action check = () => thing.GetMethod("Check")!.Invoke(instance, null);
            if (holds)
            {
                check();
            }
            else
            {
                Should.Throw<TargetInvocationException>(check);
            }

            ScenarioExecutor.Run(Sema(source), Check(value)).Ok.ShouldBe(holds, $"executed check with st {value}");
            ScenarioInterpreter.Run(Sema(source), Check(value)).Ok.ShouldBe(holds, $"interpreted check with st {value}");

            ScenarioResult executed = ScenarioExecutor.Run(Sema(source), Go(value));
            ScenarioResult interpreted = ScenarioInterpreter.Run(Sema(source), Go(value));
            foreach (var (runner, run) in new[] { ("executed", executed), ("interpreted", interpreted) })
            {
                run.Ok.ShouldBeTrue($"{runner}: {string.Join(" | ", run.Notes)}");
                run.Result.ShouldBe(holds ? "true" : "false", $"{runner} with st {value}");
                run.ResultingState["c"].ShouldBe(holds ? "true" : "false", $"{runner} with st {value}");
            }
        }
    }

    [Theory]
    [InlineData("sset.contains(Active)", true)]
    [InlineData("sset.contains(Active)", false)]
    [InlineData("sset.contains(let y = Active in y)", true)]
    [InlineData("sset.contains(let y = Active in y)", false)]
    public void A_shared_member_in_a_sets_contains_is_valid_compiles_and_runs(string condition, bool statusFirst)
    {
        // Slice review of P32: a Set's `contains` takes the element's enum as a List's does.
        var source = $$"""
            context S {
              {{Enums(statusFirst)}}
              value Thing {
                sset: Set<Status>
                c: Bool = {{condition}}
              }
            }
            """;
        foreach (string target in new[] { "csharp", "typescript", "python", "php", "java", "kotlin", "rust" })
        {
            Errors(Compile(source, target)).ShouldBeEmpty($"{target}\n{source}");
        }

        CompileResult result = Compile(source);
        Assembly assembly = ShouldCompile(result);
        result.Files.Single(f => f.RelativePath.EndsWith("/Thing.cs", StringComparison.Ordinal)).Contents.ShouldNotContain("Phase.");
        Type thing = assembly.GetTypes().Single(t => t.Name == "Thing");
        Type status = assembly.GetTypes().Single(t => t.Name == "Status");
        foreach (var (value, holds) in new[] { ("Active", true), ("Draft", false) })
        {
            var set = Activator.CreateInstance(typeof(HashSet<>).MakeGenericType(status))!;
            set.GetType().GetMethod("Add")!.Invoke(set, [status.GetField(value, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)]);
            object instance = CoalesceNeverAbsentTests.Construct(thing, ("sset", set));
            thing.GetProperty("C")!.GetValue(instance).ShouldBe(holds, $"sset holds {value}");
        }
    }

    // ------------------------------------------------------------------
    // D20: what stays refused
    // ------------------------------------------------------------------

    public static TheoryData<string, bool> Ambiguous() => new()
    {
        { "(let y = Active in y) == Active", true },
        { "(let y = Active in y) == Active", false },
        { "(if u then Active else Active) == Active", true },
        { "(if u then Active else Active) == Active", false },
        { "Active == (let y = Active in y)", true },
        { "Active == (if u then Active else Active)", false },
    };

    [Theory]
    [MemberData(nameof(Ambiguous))]
    public void Both_sides_ambiguous_is_KOI0213_for_a_let_and_an_if_alike(string condition, bool statusFirst)
    {
        var source = $$"""
            context S {
              {{Enums(statusFirst)}}
              value Thing {
                u: Bool
                c: Bool = {{condition}}
              }
            }
            """;
        var errors = Errors(Compile(source));
        errors.ShouldNotBeEmpty(source);
        errors.Select(d => d.Code).Distinct().ShouldBe([DiagnosticCodes.AmbiguousEnumMember], source);
        errors.ShouldAllBe(d => d.Message.StartsWith("ambiguous enum member 'Active'", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("(let y = Done in y) == st", "cannot compare 'Phase' with 'Status'")]
    [InlineData("st == (let y = Done in y)", "cannot compare 'Status' with 'Phase'")]
    public void A_member_only_the_other_enum_declares_is_still_KOI0210(string condition, string message)
    {
        foreach (var statusFirst in new[] { true, false })
        {
            var source = $$"""
                context S {
                  {{Enums(statusFirst)}}
                  value Thing {
                    st: Status
                    c: Bool = {{condition}}
                  }
                }
                """;
            var errors = Errors(Compile(source));
            errors.Select(d => (d.Code, d.Message)).ShouldBe([(DiagnosticCodes.IncomparableTypes, message)], source);
        }
    }

    [Fact]
    public void A_relational_operator_on_a_let_of_a_shared_member_is_KOI0211_not_KOI0210()
    {
        // Koine has no ordered enums: `<` on an enum is KOI0211. Before P32 the `let` was a Phase and the
        // comparison was refused first as KOI0210, "cannot compare 'Phase' with 'Status'".
        var source = $$"""
            context S {
              {{Enums(statusFirst: true)}}
              value Thing {
                st: Status
                c: Bool = (let y = Active in y) < st
              }
            }
            """;
        Errors(Compile(source)).Select(d => (d.Code, d.Message))
            .ShouldBe([(DiagnosticCodes.RelationalOnNonOrderable, "relational operator cannot be applied to 'Status'")]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_contains_argument_of_the_other_enums_only_member_is_still_KOI0208(bool statusFirst)
    {
        var source = $$"""
            context S {
              {{Enums(statusFirst)}}
              value Thing {
                ss: List<Status>
                c: Bool = ss.contains(let y = Done in y)
              }
            }
            """;
        Errors(Compile(source)).Select(d => d.Code).ShouldBe([DiagnosticCodes.OperationArgument]);
    }

    // ------------------------------------------------------------------
    // D21: a value guard on a bare shared member
    // ------------------------------------------------------------------

    private static string GuardModel(bool statusFirst) => $$"""
        context S {
          {{Enums(statusFirst)}}
          aggregate Things root Thing {
            event Seen {
              s: Status?
            }
            entity Thing identified by ThingId {
              u: Bool
              g: Status? = Active when u
              command go(): Status? {
                emit Seen(s: Active when u)
                result Active when u
              }
            }
          }
          value V {
            u: Bool
            g: Status? = Active when u
          }
        }
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_value_guard_on_a_shared_member_is_written_with_the_expected_enum_and_runs(bool statusFirst)
    {
        var source = GuardModel(statusFirst);
        CompileResult result = Compile(source);
        Assembly assembly = ShouldCompile(result);
        string v = result.Files.Single(f => f.RelativePath.EndsWith("/V.cs", StringComparison.Ordinal)).Contents;
        v.ShouldContain("(U ? (Status?)(Status.Active) : null)");
        string.Concat(result.Files.Select(f => f.Contents)).ShouldNotContain("(Phase?)");

        Type vType = assembly.GetTypes().Single(t => t.Name == "V");
        string? Name(object? member) => member?.GetType().GetProperty("Name")!.GetValue(member) as string;
        Name(vType.GetProperty("G")!.GetValue(CoalesceNeverAbsentTests.Construct(vType, ("u", true)))).ShouldBe("Active");
        vType.GetProperty("G")!.GetValue(CoalesceNeverAbsentTests.Construct(vType, ("u", false))).ShouldBeNull();
    }

    private static Scenario GoGuard(bool u) => new(
        Target: "Thing",
        Operation: "go",
        Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
        {
            ["u"] = ScenarioValue.FromBool(u),
        },
        Args: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_value_guard_on_a_shared_member_is_present_when_its_condition_holds_on_both_runners(bool statusFirst)
    {
        var source = GuardModel(statusFirst);
        foreach (var u in new[] { true, false })
        {
            ScenarioResult executed = ScenarioExecutor.Run(Sema(source), GoGuard(u));
            ScenarioResult interpreted = ScenarioInterpreter.Run(Sema(source), GoGuard(u));
            foreach (var (runner, run) in new[] { ("executed", executed), ("interpreted", interpreted) })
            {
                run.Ok.ShouldBeTrue($"{runner}: {string.Join(" | ", run.Notes)}");
                if (u)
                {
                    run.ResultingState["g"].ShouldEndWith("Active", Case.Sensitive, runner);
                    run.Steps.OfType<ScenarioStep.Emit>().ShouldHaveSingleItem().Args["s"].ShouldEndWith("Active", Case.Sensitive, runner);
                    run.Result.ShouldNotBeNull(runner).ShouldEndWith("Active", Case.Sensitive, runner);
                }
                else
                {
                    run.ResultingState["g"].ShouldBe(interpreted.ResultingState["g"], runner);
                    run.Steps.OfType<ScenarioStep.Emit>().ShouldHaveSingleItem().Args["s"]
                        .ShouldBe(interpreted.Steps.OfType<ScenarioStep.Emit>().Single().Args["s"], runner);
                    run.Result.ShouldBe(interpreted.Result, runner);
                }
            }
        }
    }
}
