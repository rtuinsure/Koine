using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>
/// P30, defect D15: a command's or factory's statements are written in the order they run. Every target
/// runs each <c>requires</c> first, then the assignments, then every <c>emit</c>, <c>publish</c> and
/// <c>result</c>; the scenario interpreter runs the body in source order. A statement written after one
/// of a later kind is refused on every target (<c>KOI0511</c>), at that statement, naming the earliest
/// statement it must precede. In order, the interpreter and the compiled C# agree.
/// </summary>
public class StatementOrderTests
{
    private static string Model(string commands, string extraMembers = "") => $$"""
        context Shop {
          event Seen {
            v: Int
            w: Int?
          }
          integration event Out {
            v: Int
          }
          publishes Out
          aggregate Things root Thing {
            entity Thing identified by ThingId {
              total: Int
              amt: Int?
              other: Int?
              flag: Bool
              doubled: Int = total * 2
        {{extraMembers}}
        {{commands}}
            }
          }
        }
        """;

    private static readonly EmitterRegistry Registry = new(BuiltInEmitterProviders.All);

    private static CompileResult CompileFor(string target, string source)
    {
        Registry.TryCreate(target, EmitterOptions.Empty, out var emitter).ShouldBeTrue();
        return new KoineCompiler().Compile([new SourceFile("shop.koi", source)], emitter!);
    }

    private static List<Diagnostic> Errors(CompileResult result) =>
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();

    // Each body, the statement refused (its line within the body, 1-based) and what the message names.
    public static TheoryData<string, string, int, string> OutOfOrder() => new()
    {
        { "assignment then a requires reading it", "command go() {\n  amt -> other\n  requires amt.isPresent \"needs amt\"\n}", 3, "the assignment to 'amt' on line" },
        { "assignment then a requires reading a derived member", "command go() {\n  total -> 5\n  requires doubled > 0 \"positive\"\n}", 3, "the assignment to 'total' on line" },
        { "assignment then an unrelated requires", "command go() {\n  total -> 5\n  requires flag \"flag\"\n}", 3, "the assignment to 'total' on line" },
        { "conditional assignment then a requires", "command go() {\n  amt -> 3 when flag\n  requires total > 0 \"positive\"\n}", 3, "the assignment to 'amt' on line" },
        { "emit then an assignment it reads", "command go() {\n  emit Seen(v: total, w: 1)\n  total -> 7\n}", 3, "'emit Seen' on line" },
        { "result then an assignment it reads", "command go(): Int {\n  result total\n  total -> 7\n}", 3, "the 'result' on line" },
        { "emit then an unrelated assignment", "command go() {\n  emit Seen(v: 1, w: 1)\n  flag -> true\n}", 3, "'emit Seen' on line" },
        { "publish then an assignment", "command go() {\n  publish Out(v: total)\n  total -> 7\n}", 3, "'publish Out' on line" },
        { "emit then a requires", "command go() {\n  emit Seen(v: 1, w: 1)\n  requires flag \"flag\"\n}", 3, "'emit Seen' on line" },
        { "factory: emit then an initialization", "create make(t: Int) {\n  emit Seen(v: t, w: 1)\n  total -> t\n}", 3, "'emit Seen' on line" },
        { "factory: initialization then a requires", "create make(t: Int) {\n  total -> t\n  requires t > 0 \"positive\"\n}", 3, "the initialization of 'total' on line" },
    };

    [Theory]
    [MemberData(nameof(OutOfOrder))]
    public void A_statement_written_after_one_that_runs_after_it_is_refused_on_every_target(
        string name, string body, int refusedLine, string names)
    {
        _ = name;
        var source = Model(body);
        // The body starts on the line after `doubled` and the empty extra-members line.
        var bodyStart = source.Split('\n').ToList().FindIndex(l => l.StartsWith("command") || l.StartsWith("create")) + 1;
        foreach (string target in new[] { "csharp", "typescript", "python", "php", "java", "kotlin", "rust" })
        {
            CompileResult result = CompileFor(target, source);
            result.Success.ShouldBeFalse(target);
            Diagnostic error = Errors(result).ShouldHaveSingleItem(target + "\n" + string.Join("\n", result.Diagnostics));
            error.Code.ShouldBe(DiagnosticCodes.StatementOutOfOrder);
            error.Line.ShouldBe(bodyStart + refusedLine - 1, target);
            error.Column.ShouldBe(3);
            error.Message.ShouldContain(names + " " + (bodyStart + 1));
            error.Message.ShouldContain("move it above");
        }
    }

    [Fact]
    public void Every_statement_out_of_order_is_reported_naming_the_first_it_must_precede()
    {
        var source = Model("""
            command go(): Int {
              emit Seen(v: total, w: 1)
              result total
              total -> 7
              requires flag "flag"
              amt -> 1
            }
            """);
        var errors = Errors(CompileFor("csharp", source));
        errors.Select(e => e.Code).ShouldAllBe(c => c == DiagnosticCodes.StatementOutOfOrder);
        var bodyStart = source.Split('\n').ToList().FindIndex(l => l.StartsWith("command")) + 1;
        errors.Select(e => e.Line - bodyStart).ShouldBe([3, 4, 5]);
        errors[0].Message.ShouldStartWith("the assignment to 'total' must come before 'emit Seen'");
        errors[1].Message.ShouldStartWith("this 'requires' must come before 'emit Seen'");
        errors[2].Message.ShouldStartWith("the assignment to 'amt' must come before 'emit Seen'");
        errors[0].Message.ShouldContain("a command runs every 'requires' first, then its assignments, then its 'emit', 'publish' and 'result'");
    }

    [Fact]
    public void A_factory_message_says_factory()
    {
        var errors = Errors(CompileFor("csharp", Model("create make(t: Int) {\n  emit Seen(v: t, w: 1)\n  total -> t\n}")));
        errors.ShouldHaveSingleItem().Message.ShouldContain("a factory runs every 'requires' first");
    }

    // ------------------------------------------------------------------
    // In order: accepted, and the interpreter agrees with the compiled C#
    // ------------------------------------------------------------------

    private const string InOrder = """
        command go(x: Int): Int {
          requires x > 0 "x positive"
          requires amt.isPresent when flag "amt when flag"
          total -> x
          amt -> x when flag
          emit Seen(v: doubled, w: total when flag)
          publish Out(v: total)
          result doubled
        }
        create make(t: Int) {
          requires t > 0 "t positive"
          total -> t
          flag -> false
          emit Seen(v: t, w: t when t > 5)
        }
        """;

    [Theory]
    [InlineData("csharp")]
    [InlineData("typescript")]
    [InlineData("python")]
    [InlineData("php")]
    [InlineData("java")]
    [InlineData("kotlin")]
    [InlineData("rust")]
    public void Statements_in_run_order_with_when_on_any_are_accepted(string target)
    {
        // The language accepts the order on every target; a target that has not implemented a construct
        // used here (a conditional assignment, KOI1703) refuses that construct only.
        CompileResult result = CompileFor(target, Model(InOrder));
        result.Diagnostics.ShouldNotContain(d => d.Code == DiagnosticCodes.StatementOutOfOrder);
        Errors(result).ShouldAllBe(d => d.Code.StartsWith("KOI17", StringComparison.Ordinal), string.Join("\n", result.Diagnostics));
    }

    [Fact]
    public void Statements_in_run_order_compile_to_csharp()
    {
        CompileResult result = CompileFor("csharp", Model(InOrder));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        TestSupport.Compile(result.Files).Errors.ShouldBeEmpty();
    }

    private static SemanticModel Sema(string source)
    {
        var (model, diagnostics) = new KoineCompiler().Parse(source);
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
        return new SemanticModel(model!);
    }

    public static TheoryData<string, int, bool, int?, bool> Runs() => new()
    {
        // name, x, flag, amt (null = absent), expected ok
        { "all pass, flag off", 3, false, null, true },
        { "first requires fails", 0, false, null, false },
        { "conditional requires fails", 4, true, null, false },
        { "all pass, flag on", 4, true, 2, true },
    };

    [Theory]
    [MemberData(nameof(Runs))]
    public void The_interpreter_and_the_compiled_csharp_agree_on_a_command_in_run_order(
        string name, int x, bool flag, int? amt, bool ok)
    {
        _ = name;
        var source = Model(InOrder);
        var scenario = new Scenario(
            Target: "Thing",
            Operation: "go",
            Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
            {
                ["total"] = ScenarioValue.FromInt(1),
                ["amt"] = amt is { } a ? ScenarioValue.FromInt(a) : ScenarioValue.Missing,
                ["other"] = ScenarioValue.Missing,
                ["flag"] = ScenarioValue.FromBool(flag),
            },
            Args: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal) { ["x"] = ScenarioValue.FromInt(x) });

        ScenarioResult executed = ScenarioExecutor.Run(Sema(source), scenario);
        ScenarioResult interpreted = ScenarioInterpreter.Run(Sema(source), scenario);

        executed.Ok.ShouldBe(ok, string.Join(" | ", executed.Notes));
        interpreted.Ok.ShouldBe(ok, string.Join(" | ", interpreted.Notes));
        foreach (var field in new[] { "total", "amt", "flag", "doubled" })
        {
            interpreted.ResultingState[field].ShouldBe(executed.ResultingState[field], field);
        }

        interpreted.Result.ShouldBe(executed.Result);
        Describe(interpreted.Steps.OfType<ScenarioStep.Precondition>().Select(p => $"{p.Message}:{p.Outcome}"))
            .ShouldBe(Describe(executed.Steps.OfType<ScenarioStep.Precondition>().Select(p => $"{p.Message}:{p.Outcome}")));
        Describe(interpreted.Steps.OfType<ScenarioStep.Emit>().Select(e => e.EventName + string.Join(",", e.Args.OrderBy(kv => kv.Key))))
            .ShouldBe(Describe(executed.Steps.OfType<ScenarioStep.Emit>().Select(e => e.EventName + string.Join(",", e.Args.OrderBy(kv => kv.Key)))));
        if (ok)
        {
            executed.ResultingState["total"].ShouldBe(x.ToString(System.Globalization.CultureInfo.InvariantCulture));
            executed.Result.ShouldBe((2 * x).ToString(System.Globalization.CultureInfo.InvariantCulture));
            executed.Steps.OfType<ScenarioStep.Emit>().Count().ShouldBe(2);
        }
        else
        {
            executed.ResultingState["total"].ShouldBe("1");
            executed.Steps.OfType<ScenarioStep.Transition>().ShouldBeEmpty();
            interpreted.Steps.OfType<ScenarioStep.Transition>().ShouldBeEmpty();
        }
    }

    private static string Describe(IEnumerable<string> items) => string.Join(" ; ", items);

    [Fact]
    public void The_late_requires_the_defect_reported_is_refused_and_its_in_order_form_agrees()
    {
        // D15's own model: the C# checked the old `amt`, the interpreter the new one.
        const string late = """
            command go() {
              amt -> other
              requires amt.isPresent "needs amt"
              total -> 1
            }
            """;
        Errors(CompileFor("csharp", Model(late))).ShouldHaveSingleItem().Code.ShouldBe(DiagnosticCodes.StatementOutOfOrder);

        const string inOrder = """
            command go() {
              requires amt.isPresent "needs amt"
              amt -> other
              total -> 1
            }
            """;
        var source = Model(inOrder);
        var scenario = new Scenario(
            Target: "Thing",
            Operation: "go",
            Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
            {
                ["total"] = ScenarioValue.FromInt(0),
                ["amt"] = ScenarioValue.FromInt(2),
                ["other"] = ScenarioValue.Missing,
                ["flag"] = ScenarioValue.FromBool(false),
            },
            Args: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal));
        ScenarioResult executed = ScenarioExecutor.Run(Sema(source), scenario);
        ScenarioResult interpreted = ScenarioInterpreter.Run(Sema(source), scenario);
        executed.Ok.ShouldBeTrue(string.Join(" | ", executed.Notes));
        interpreted.Ok.ShouldBeTrue(string.Join(" | ", interpreted.Notes));
        interpreted.ResultingState["amt"].ShouldBe(executed.ResultingState["amt"]);
        interpreted.ResultingState["total"].ShouldBe(executed.ResultingState["total"]);
    }
}
