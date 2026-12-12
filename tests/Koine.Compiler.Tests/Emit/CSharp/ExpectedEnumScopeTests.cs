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
/// P30, defect D16: the C# translator's expected enum (the enum a value flows into) applies only to the
/// positions the value flows into, not to a comparison operand, a conditional compared with something,
/// or a <c>contains</c> argument. Those are typed against the other operand, as the checker types them.
/// With <c>Active</c> in both <c>Status</c> and <c>Phase</c>, a <c>Status</c> value whose condition
/// compares a bare <c>Active</c> with a <c>Phase</c> now compiles and picks the right branch.
/// </summary>
public class ExpectedEnumScopeTests
{
    private static CompileResult Compile(string source, string layers = "domain")
    {
        var options = new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), Layers: layers);
        new EmitterRegistry(BuiltInEmitterProviders.All).TryCreate("csharp", options, out var emitter).ShouldBeTrue();
        return new KoineCompiler().Compile([new SourceFile("model.koi", source)], emitter, DiagnosticFilterOptions.None, options);
    }

    private static Assembly ShouldCompile(CompileResult result)
    {
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        var (assembly, errors) = TestSupport.Compile(result.Files);
        errors.ShouldBeEmpty();
        return assembly.ShouldNotBeNull();
    }

    /// <summary>Each condition, and whether it holds when <c>phase</c> is <c>Active</c> (it holds the other way when <c>Done</c>).</summary>
    public static TheoryData<string, bool> Conditions() => new()
    {
        { "(let y = Active in y) == phase", true },
        { "phase == (let y = Active in y)", true },
        { "(let y = Active in y) != phase", false },
        { "phase != (let y = Active in y)", false },
        { "!((let y = Active in y) == phase)", false },
        { "(if u then Active else Done) == phase", true },
        { "phase == (if u then Active else Done)", true },
        { "phases.contains(Active)", true },
        { "phases.contains(let y = Active in y)", true },
        { "(let y = Active in y) == phase && u", true },
        { "phases.any(p => p == (let y = Active in y))", true },
    };

    private static string Values(string condition) => $$"""
        context S {
          enum Status { Draft, Active }
          enum Phase { Active, Done }
          service Rules {
            operation pick(phase: Phase, phases: List<Phase>, u: Bool): Status = if {{condition}} then Draft else Active
            operation take(s: Status): Status = s
          }
          value Thing {
            phase: Phase
            phases: List<Phase>
            u: Bool
            viaMember: Status = if {{condition}} then Draft else Active
            viaOperation: Status = Rules.pick(phase, phases, u)
            viaArgument: Status = Rules.take(if {{condition}} then Draft else Active)
            viaLet: Status = let x = (if {{condition}} then Draft else Active) in x
          }
        }
        """;

    private static object Construct(Type thing, string phase)
    {
        // An enum is written as a smart enum: a class with a static instance per member.
        Type phaseType = thing.Assembly.GetTypes().Single(t => t.Name == "Phase");
        object phaseValue = phaseType.GetField(phase, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(phaseType))!;
        list.Add(phaseValue);
        ConstructorInfo ctor = thing.GetConstructors().Single(c => c.GetParameters().Length == 3);
        return ctor.Invoke([phaseValue, list, true]);
    }

    private static string? Name(object? member) => member?.GetType().GetProperty("Name")!.GetValue(member) as string;

    [Theory]
    [MemberData(nameof(Conditions))]
    public void A_status_value_whose_condition_compares_a_bare_member_with_a_phase_compiles_and_picks_the_right_branch(string condition, bool whenActive)
    {
        Assembly assembly = ShouldCompile(Compile(Values(condition)));
        Type thing = assembly.GetTypes().Single(t => t.Name == "Thing");

        foreach (var (phase, holds) in new[] { ("Active", whenActive), ("Done", !whenActive) })
        {
            object instance = Construct(thing, phase);
            foreach (var property in new[] { "ViaMember", "ViaOperation", "ViaArgument", "ViaLet" })
            {
                Name(thing.GetProperty(property)!.GetValue(instance)).ShouldBe(holds ? "Draft" : "Active", $"{property} with phase {phase}");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Conditions))]
    public void The_comparison_operand_is_written_as_the_other_operands_enum(string condition, bool whenActive)
    {
        _ = whenActive;
        CompileResult result = Compile(Values(condition));
        string thing = result.Files.Single(f => f.RelativePath.EndsWith("Thing.cs", StringComparison.Ordinal)).Contents;
        thing.ShouldContain("Phase.Active");
        thing.ShouldNotContain("Status.Active ==");
        thing.ShouldNotContain("== Status.Active");
        thing.ShouldNotContain("!= Status.Active");
        thing.ShouldNotContain("Contains(Status.");
        thing.ShouldNotContain("var y = Status.Active");
    }

    private static string Commands(string condition) => $$"""
        context S {
          enum Status { Draft, Active }
          enum Phase { Active, Done }
          aggregate Things root Thing {
            event Moved {
              to: Status
            }
            entity Thing identified by ThingId {
              phase: Phase
              phases: List<Phase>
              u: Bool
              st: Status
              command go() {
                st -> if {{condition}} then Draft else Active
                emit Moved(to: if {{condition}} then Draft else Active)
              }
              command peek(): Status {
                result if {{condition}} then Draft else Active
              }
            }
          }
          service Desk {
            usecase Peek(thing: ThingId): Status = Thing[thing].peek()
          }
        }
        """;

    private static Scenario Run(string operation, string phase) => new(
        Target: "Thing",
        Operation: operation,
        Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
        {
            ["phase"] = ScenarioValue.Enum(phase),
            ["phases"] = ScenarioValue.ListOf(ScenarioValue.Enum(phase)),
            ["u"] = ScenarioValue.FromBool(true),
            ["st"] = ScenarioValue.Enum("Active"),
        },
        Args: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal));

    private static SemanticModel Sema(string source)
    {
        var (model, diagnostics) = new KoineCompiler().Parse(source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        return new SemanticModel(model!);
    }

    [Theory]
    [MemberData(nameof(Conditions))]
    public void An_assignment_an_emit_and_a_result_compile_and_pick_the_right_branch(string condition, bool whenActive)
    {
        var source = Commands(condition);
        ShouldCompile(Compile(source, "domain,application"));

        foreach (var (phase, holds) in new[] { ("Active", whenActive), ("Done", !whenActive) })
        {
            var expected = holds ? "Draft" : "Active";
            ScenarioResult go = ScenarioExecutor.Run(Sema(source), Run("go", phase));
            go.Ok.ShouldBeTrue(string.Join(" | ", go.Notes));
            go.ResultingState["st"].ShouldEndWith(expected);
            go.Steps.OfType<ScenarioStep.Emit>().ShouldHaveSingleItem().Args["to"].ShouldEndWith(expected);

            ScenarioResult peek = ScenarioExecutor.Run(Sema(source), Run("peek", phase));
            peek.Ok.ShouldBeTrue(string.Join(" | ", peek.Notes));
            peek.Result.ShouldNotBeNull().ShouldEndWith(expected);
        }
    }

    [Theory]
    [InlineData("(let y = Active in y) == phase")]
    [InlineData("(if u then Active else Done) == phase")]
    [InlineData("phases.contains(Active)")]
    public void A_condition_in_a_requires_a_when_an_invariant_and_a_request_validator_compiles(string condition)
    {
        var source = $$"""
            context S {
              enum Status { Draft, Active }
              enum Phase { Active, Done }
              value Gate {
                phase: Phase
                phases: List<Phase>
                u: Bool
                invariant {{condition}} || u "gate"
              }
              aggregate Things root Thing {
                entity Thing identified by ThingId {
                  phase: Phase
                  phases: List<Phase>
                  u: Bool
                  st: Status
                  invariant {{condition}} || u "inv"
                  command go() {
                    requires {{condition}} || u "req"
                    st -> Draft when {{condition}}
                  }
                }
              }
              service Desk {
                usecase Open(thing: ThingId, g: Gate)
              }
            }
            """;
        ShouldCompile(Compile(source, "domain,application"));
    }

    [Fact]
    public void A_let_that_returns_the_expected_enum_uncompared_is_still_typed_by_it()
    {
        // P28's form: the value flows into the Status member, so `Active` is Status.Active.
        const string source = """
            context S {
              enum Status { Draft, Active }
              enum Phase { Active, Done }
              value Thing {
                q: Int
                s: Status = let x = Active in x
              }
            }
            """;
        CompileResult result = Compile(source);
        Assembly assembly = ShouldCompile(result);
        result.Files.Single(f => f.RelativePath.EndsWith("Thing.cs", StringComparison.Ordinal)).Contents
            .ShouldContain("System.Func<Status>");
        _ = assembly;
    }

    [Fact]
    public void The_expected_enum_is_restored_after_a_comparison_inside_a_branch()
    {
        // After the comparison, the branches flow into Status again.
        const string source = """
            context S {
              enum Status { Draft, Active }
              enum Phase { Active, Done }
              value Thing {
                phase: Phase
                s: Status = if phase == Active then Active else if Active == phase then Draft else Active
              }
            }
            """;
        CompileResult result = Compile(source);
        ShouldCompile(result);
        string thing = result.Files.Single(f => f.RelativePath.EndsWith("Thing.cs", StringComparison.Ordinal)).Contents;
        thing.ShouldContain("(Phase == Phase.Active) ? Status.Active");
        thing.ShouldContain("(Phase.Active == Phase) ? Status.Draft : Status.Active");
    }
    // ------------------------------------------------------------------
    // Review of P30, finding 1: the other operand is typed with the locals in scope
    // ------------------------------------------------------------------

    /// <summary>
    /// Each comparison of a <c>Status</c> value <c>V</c> with a bare <c>Active</c> (which <c>Phase</c>
    /// also declares, after <c>Status</c>, so a guess picks <c>Phase</c>), and whether it holds when
    /// <c>V</c> is <c>Active</c> (with <c>u</c> true; it holds the other way when <c>V</c> is <c>Draft</c>).
    /// </summary>
    public static readonly (string Condition, bool WhenActive)[] StatusComparisons =
    [
        ("V == Active", true),
        ("Active == V", true),
        ("V != Active", false),
        ("!(V == Active)", false),
        ("(if u then Active else Draft) == V", true),
        ("V == (if u then Active else Draft)", true),
        ("V == Active && u", true),
    ];

    /// <summary>What <c>V</c> is: a parameter, a <c>let</c> name, a lambda parameter, or a member (as before).</summary>
    public static readonly string[] Operands = ["parameter", "let", "lambda", "member"];

    public static TheoryData<string, string, bool> OperandComparisons()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var operand in Operands)
        {
            foreach (var (condition, whenActive) in StatusComparisons)
            {
                data.Add(operand, condition, whenActive);
            }
        }

        return data;
    }

    /// <summary>The comparison with <c>V</c> read through <paramref name="operand"/>, reading <paramref name="value"/>.</summary>
    private static string Wrapped(string operand, string condition, string value, string list) => operand switch
    {
        "let" => $"(let z = {value} in {condition.Replace("V", "z", StringComparison.Ordinal)})",
        "lambda" => $"{list}.any(x => {condition.Replace("V", "x", StringComparison.Ordinal)})",
        _ => $"({condition.Replace("V", value, StringComparison.Ordinal)})",
    };

    private static string StatusValues(string operand, string condition)
    {
        // A parameter is an operation's; every other operand is read from the members.
        var pick = operand == "parameter"
            ? "Rules.pick(st, u)"
            : $"if {Wrapped(operand, condition, "st", "sts")} then Draft else Active";
        var holds = operand == "parameter" ? "Rules.holds(st, u)" : Wrapped(operand, condition, "st", "sts");
        return $$"""
            context S {
              enum Status { Draft, Active }
              enum Phase { Active, Done }
              service Rules {
                operation pick(v: Status, u: Bool): Status = if ({{condition.Replace("V", "v", StringComparison.Ordinal)}}) then Draft else Active
                operation holds(v: Status, u: Bool): Bool = {{condition.Replace("V", "v", StringComparison.Ordinal)}}
              }
              value Thing {
                st: Status
                sts: List<Status>
                u: Bool
                viaMember: Status = {{pick}}
                viaBool: Bool = {{holds}}
                viaLet: Status = let r = ({{pick}}) in r
              }
            }
            """;
    }

    private static object EnumValue(Assembly assembly, string type, string member) =>
        assembly.GetTypes().Single(t => t.Name == type).GetField(member, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

    private static IList StatusList(Assembly assembly, object member)
    {
        Type status = assembly.GetTypes().Single(t => t.Name == "Status");
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(status))!;
        list.Add(member);
        return list;
    }

    [Theory]
    [MemberData(nameof(OperandComparisons))]
    public void A_status_compared_through_a_parameter_a_let_or_a_lambda_compiles_and_picks_the_right_branch(string operand, string condition, bool whenActive)
    {
        // Before the fix, the other operand of a parameter, `let` or lambda name had no type, the expected
        // enum was cleared, and `Active` was guessed as Phase.Active: CS0019.
        var source = StatusValues(operand, condition);
        Assembly assembly = ShouldCompile(Compile(source));
        Type thing = assembly.GetTypes().Single(t => t.Name == "Thing");
        ConstructorInfo ctor = thing.GetConstructors().Single(c => c.GetParameters().Length == 3);

        foreach (var (value, holds) in new[] { ("Active", whenActive), ("Draft", !whenActive) })
        {
            object st = EnumValue(assembly, "Status", value);
            object instance = ctor.Invoke([st, StatusList(assembly, st), true]);
            foreach (var property in new[] { "ViaMember", "ViaLet" })
            {
                Name(thing.GetProperty(property)!.GetValue(instance)).ShouldBe(holds ? "Draft" : "Active", $"{property} with st {value}\n{source}");
            }

            thing.GetProperty("ViaBool")!.GetValue(instance).ShouldBe(holds, $"ViaBool with st {value}\n{source}");
        }
    }

    [Theory]
    [MemberData(nameof(OperandComparisons))]
    public void The_bare_member_compared_with_a_status_operand_is_written_as_a_status(string operand, string condition, bool whenActive)
    {
        _ = whenActive;
        CompileResult result = Compile(StatusValues(operand, condition));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        string thing = result.Files.Single(f => f.RelativePath.EndsWith("Thing.cs", StringComparison.Ordinal)).Contents;
        string rules = result.Files.Single(f => f.RelativePath.EndsWith("Rules.cs", StringComparison.Ordinal)).Contents;
        (thing + rules).ShouldNotContain("Phase.Active");
    }

    private static string StatusCommands(string operand, string condition)
    {
        // `v` is the command's parameter; a `let` reads it, a lambda reads a list holding it.
        var w = operand == "member" ? Wrapped(operand, condition, "st", "sts") : Wrapped(operand, condition, "v", "vs");
        return $$"""
            context S {
              enum Status { Draft, Active }
              enum Phase { Active, Done }
              aggregate Things root Thing {
                entity Thing identified by ThingId {
                  st: Status
                  sts: List<Status>
                  u: Bool
                  out: Status?
                  flag: Bool?
                  command go(v: Status, vs: List<Status>): Status {
                    out -> if {{w}} then Draft else Active
                    flag -> {{w}}
                    result if {{w}} then Draft else Active
                  }
                  command check(v: Status, vs: List<Status>) {
                    requires {{w}} "holds"
                    flag -> true
                  }
                  create make(st: Status, sts: List<Status>, u: Bool) {
                  }
                }
              }
            }
            """;
    }

    private static Scenario RunStatus(string operation, string value) => new(
        Target: "Thing",
        Operation: operation,
        Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
        {
            ["st"] = ScenarioValue.Enum(value),
            ["sts"] = ScenarioValue.ListOf(ScenarioValue.Enum(value)),
            ["u"] = ScenarioValue.FromBool(true),
        },
        Args: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
        {
            ["v"] = ScenarioValue.Enum(value),
            ["vs"] = ScenarioValue.ListOf(ScenarioValue.Enum(value)),
        });

    [Theory]
    [MemberData(nameof(OperandComparisons))]
    public void A_command_comparing_a_status_operand_compiles_runs_and_agrees_with_the_interpreter(string operand, string condition, bool whenActive)
    {
        // The reviewer's d16z and d16w: an assignment, a result and a `requires` comparing a command
        // parameter (or a `let` or lambda name reading it) with a bare shared member.
        var source = StatusCommands(operand, condition);
        Assembly assembly = ShouldCompile(Compile(source));
        Type thing = assembly.GetTypes().Single(t => t.Name == "Thing");

        foreach (var (value, holds) in new[] { ("Active", whenActive), ("Draft", !whenActive) })
        {
            var expected = holds ? "Draft" : "Active";
            object st = EnumValue(assembly, "Status", value);
            object made = thing.GetMethod("Make")!.Invoke(null, [st, StatusList(assembly, st), true])!;

            Name(thing.GetMethod("Go")!.Invoke(made, [st, StatusList(assembly, st)])).ShouldBe(expected, $"Go with {value}\n{source}");
            Name(thing.GetProperty("Out")!.GetValue(made)).ShouldBe(expected, $"Out with {value}");
            thing.GetProperty("Flag")!.GetValue(made).ShouldBe(holds, $"Flag with {value}");

            object fresh = thing.GetMethod("Make")!.Invoke(null, [st, StatusList(assembly, st), true])!;
            Action check = () => thing.GetMethod("Check")!.Invoke(fresh, [st, StatusList(assembly, st)]);
            if (holds)
            {
                check();
                thing.GetProperty("Flag")!.GetValue(fresh).ShouldBe(true);
            }
            else
            {
                Should.Throw<TargetInvocationException>(check);
            }

            // The scenario interpreter agrees.
            ScenarioResult go = ScenarioExecutor.Run(Sema(source), RunStatus("go", value));
            go.Ok.ShouldBeTrue(string.Join(" | ", go.Notes));
            go.Result.ShouldNotBeNull().ShouldEndWith(expected);
            go.ResultingState["out"].ShouldEndWith(expected);
            go.ResultingState["flag"].ShouldBe(holds ? "true" : "false");

            ScenarioExecutor.Run(Sema(source), RunStatus("check", value)).Ok.ShouldBe(holds);
        }
    }
}
