using System.Reflection;
using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>
/// P32, defect D23: an <c>if</c>'s branches are typed and checked with the other branch's concrete enum,
/// or else the expected type, as their hint, so a branch that is a <c>let</c>, a guard, a nested
/// <c>if</c> or a <c>??</c> holding a member two enums share (<c>Active</c> in <c>Status</c> and
/// <c>Phase</c>) resolves like the bare member does, whichever enum is declared last, and the C# writes
/// each branch with that enum. A branch whose enum is only a guess gives the other branch no hint, so
/// two such branches with no expected type leave a bare member <c>KOI0213</c>, as a comparison does.
/// </summary>
public class ConditionalBranchEnumTests
{
    private static readonly string[] Targets = ["csharp", "typescript", "python", "php", "java", "kotlin", "rust"];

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

    /// <summary>The generated C# of the model's types, without the enums' own files.</summary>
    private static string Model(CompileResult result) => string.Concat(result.Files
        .Where(f => !new[] { "/Phase.cs", "/Status.cs", "/Third.cs" }.Any(e => f.RelativePath.EndsWith(e, StringComparison.Ordinal)))
        .Select(f => f.Contents));

    private static string? Name(object? member) => member?.GetType().GetProperty("Name")!.GetValue(member) as string;

    // ------------------------------------------------------------------
    // Each branch form, swapped, both declaration orders, in each position: compiled, run, interpreted
    // ------------------------------------------------------------------

    /// <summary>
    /// A branch form: the branch holding the shared member, the other branch, the type the <c>if</c>
    /// is written as, and the member each branch gives (with <c>v</c> true, <c>sp</c> absent and
    /// <c>st</c> <c>Draft</c>).
    /// </summary>
    public sealed record Form(string Name, string Branch, string Other, string Type, string BranchGives, string OtherGives)
    {
        public override string ToString() => Name;
    }

    public static readonly Form[] Forms =
    [
        new("guard, else Draft", "(Active when v)", "Draft", "Status?", "Active", "Draft"),
        new("let, else Draft", "(let y = Active in y)", "Draft", "Status", "Active", "Draft"),
        new("nested if, else Draft", "(if v then Active else Active)", "Draft", "Status", "Active", "Draft"),
        new("coalesce, else Draft", "(sp ?? Active)", "Draft", "Status", "Active", "Draft"),
        new("let, else a field", "(let y = Active in y)", "st", "Status", "Active", "st"),
        // The other branch is the bare shared member: the expected type decides both (slice review finding 1).
        new("let, else Active", "(let y = Active in y)", "Active", "Status", "Active", "Active"),
        new("guard, else Active", "(Active when v)", "Active", "Status?", "Active", "Active"),
    ];

    public static TheoryData<Form, bool, bool> FormCases()
    {
        var data = new TheoryData<Form, bool, bool>();
        foreach (Form form in Forms)
        {
            foreach (var swapped in new[] { false, true })
            {
                data.Add(form, swapped, true);
                data.Add(form, swapped, false);
            }
        }

        return data;
    }

    private static string Conditional(Form f, bool swapped) =>
        swapped ? $"if u then {f.Other} else {f.Branch}" : $"if u then {f.Branch} else {f.Other}";

    /// <summary>The member the conditional gives when <c>u</c> is <paramref name="u"/> (<c>st</c> gives <paramref name="st"/>).</summary>
    private static string Gives(Form f, bool swapped, bool u, string st = "Draft")
    {
        var gives = u != swapped ? f.BranchGives : f.OtherGives;
        return gives == "st" ? st : gives;
    }

    /// <summary>
    /// A guard inside an assigned value is refused (<c>KOI0509</c>, P26), so the assignment position is
    /// written only for the forms without one.
    /// </summary>
    private static bool Assignable(Form f) => !f.Branch.Contains(" when ", StringComparison.Ordinal);

    private static string FormModel(Form f, bool swapped, bool statusFirst)
    {
        var e = Conditional(f, swapped);
        var assignment = Assignable(f) ? $"command set() {{\n        out -> {e}\n      }}" : "";
        return $$"""
            context S {
              {{Enums(statusFirst)}}
              service Rates {
                operation pick(s: {{f.Type}}): {{f.Type}} = s
              }
              aggregate Things root Thing {
                event Seen {
                  s: {{f.Type}}
                }
                entity Thing identified by ThingId {
                  u: Bool
                  v: Bool
                  st: Status
                  sp: Status?
                  out: {{f.Type}}
                  c: {{f.Type}} = {{e}}
                  d: {{f.Type}} = Rates.pick({{e}})
                  command go(): {{f.Type}} {
                    emit Seen(s: {{e}})
                    result {{e}}
                  }
                  command check() {
                    requires ({{e}}) == st "holds"
                    u -> u
                  }
                  {{assignment}}
                }
              }
            }
            """;
    }

    [Theory]
    [MemberData(nameof(FormCases))]
    public void A_shared_member_in_an_if_branch_is_valid_on_every_target(Form f, bool swapped, bool statusFirst)
    {
        // D23 is a checker rule: the false KOI0209 goes away on every target. A target that does not
        // write a call of an operation from an expression refuses that (KOI1705), as before.
        var source = FormModel(f, swapped, statusFirst);
        foreach (string target in Targets)
        {
            Errors(Compile(source, target)).Where(d => !d.Code.StartsWith("KOI17", StringComparison.Ordinal))
                .ShouldBeEmpty($"{target}\n{source}");
        }
    }

    private static Scenario Run(string operation, bool u, string st) => new(
        Target: "Thing",
        Operation: operation,
        Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
        {
            ["u"] = ScenarioValue.FromBool(u),
            ["v"] = ScenarioValue.FromBool(true),
            ["st"] = ScenarioValue.Enum(st),
            ["sp"] = ScenarioValue.Missing,
            ["out"] = ScenarioValue.Enum("Draft"),
        },
        Args: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal));

    [Theory]
    [MemberData(nameof(FormCases))]
    public void A_shared_member_in_an_if_branch_compiles_runs_each_branch_and_the_runners_agree(Form f, bool swapped, bool statusFirst)
    {
        var source = FormModel(f, swapped, statusFirst);
        CompileResult result = Compile(source);
        Assembly assembly = ShouldCompile(result);
        Model(result).ShouldNotContain("Phase.", Case.Sensitive, source);

        Type thing = assembly.GetTypes().Single(t => t.Name == "Thing");
        Type status = assembly.GetTypes().Single(t => t.Name == "Status");
        object Member(string name) => status.GetField(name, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        foreach (var u in new[] { true, false })
        {
            foreach (var st in new[] { "Active", "Draft" })
            {
                var gives = Gives(f, swapped, u, st);
                object id = assembly.GetTypes().Single(t => t.Name == "ThingId").GetMethod("New")!.Invoke(null, null)!;
                object instance = CoalesceNeverAbsentTests.Construct(thing,
                    ("id", id), ("u", u), ("v", true), ("st", Member(st)), ("sp", null), ("out", Member("Draft")));
                var because = $"u {u}, st {st}\n{source}";
                Name(thing.GetProperty("C")!.GetValue(instance)).ShouldBe(gives, because);
                Name(thing.GetProperty("D")!.GetValue(instance)).ShouldBe(gives, because);
                Name(thing.GetMethod("Go")!.Invoke(instance, null)).ShouldBe(gives, because);
                Action check = () => thing.GetMethod("Check")!.Invoke(instance, null);
                if (gives == st)
                {
                    check();
                }
                else
                {
                    Should.Throw<TargetInvocationException>(check);
                }

                if (Assignable(f))
                {
                    thing.GetMethod("Set")!.Invoke(instance, null);
                    Name(thing.GetProperty("Out")!.GetValue(instance)).ShouldBe(gives, because);
                }

                ScenarioExecutor.Run(Sema(source), Run("check", u, st)).Ok.ShouldBe(gives == st, $"executed check, {because}");
                ScenarioInterpreter.Run(Sema(source), Run("check", u, st)).Ok.ShouldBe(gives == st, $"interpreted check, {because}");
            }

            var givesForDraft = Gives(f, swapped, u);
            ScenarioResult executed = ScenarioExecutor.Run(Sema(source), Run("go", u, "Draft"));
            ScenarioResult interpreted = ScenarioInterpreter.Run(Sema(source), Run("go", u, "Draft"));
            foreach (var (runner, run) in new[] { ("executed", executed), ("interpreted", interpreted) })
            {
                run.Ok.ShouldBeTrue($"{runner}: {string.Join(" | ", run.Notes)}");
                run.Result.ShouldNotBeNull(runner).ShouldEndWith(givesForDraft, Case.Sensitive, $"{runner}, u {u}");
                run.ResultingState["c"].ShouldEndWith(givesForDraft, Case.Sensitive, $"{runner}, u {u}");
                run.Steps.OfType<ScenarioStep.Emit>().ShouldHaveSingleItem().Args["s"].ShouldEndWith(givesForDraft, Case.Sensitive, $"{runner}, u {u}");
            }

            if (Assignable(f))
            {
                foreach (var (runner, run) in new[]
                {
                    ("executed", ScenarioExecutor.Run(Sema(source), Run("set", u, "Draft"))),
                    ("interpreted", ScenarioInterpreter.Run(Sema(source), Run("set", u, "Draft"))),
                })
                {
                    run.Ok.ShouldBeTrue($"{runner}: {string.Join(" | ", run.Notes)}");
                    run.ResultingState["out"].ShouldEndWith(givesForDraft, Case.Sensitive, $"{runner} set, u {u}");
                }
            }
        }
    }

    // ------------------------------------------------------------------
    // A branch whose enum is a guess: its effect on the other branch's context (TypeResolver.ConcreteEnum)
    // ------------------------------------------------------------------

    /// <summary>
    /// The `let` branch is a guess, so it gives the other branch no hint; the other branch is the bare
    /// shared member (the expected type decides), a member only Status declares (it decides the `let`),
    /// or a guard (another guess: the expected type decides). Each written as a member, an assignment,
    /// a `??` fallback and a comparison operand.
    /// </summary>
    public static TheoryData<string, string, bool> GuessCases()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var other in new[] { "Active", "Draft", "(Active when v)" })
        {
            foreach (var position in new[] { "member", "assignment", "coalesce fallback", "comparison" })
            {
                data.Add(other, position, true);
                data.Add(other, position, false);
            }
        }

        return data;
    }

    private static string GuessModel(string other, string position, bool statusFirst)
    {
        var e = $"if u then (let y = Active in y) else {other}";
        // A guard makes the value optional.
        var type = other.Contains(" when ", StringComparison.Ordinal) ? "Status?" : "Status";
        var written = position switch
        {
            "member" => $"c: {type} = {e}",
            "assignment" => $"command set() {{\n        out -> {e}\n      }}",
            "coalesce fallback" => $"c: Status? = sp ?? ({e})",
            "comparison" => $"c: Bool = ({e}) == st",
            _ => throw new ArgumentOutOfRangeException(nameof(position)),
        };
        return $$"""
            context S {
              {{Enums(statusFirst)}}
              aggregate Things root Thing {
                entity Thing identified by ThingId {
                  u: Bool
                  v: Bool
                  st: Status
                  sp: Status?
                  out: {{type}}
                  {{written}}
                }
              }
            }
            """;
    }

    [Theory]
    [MemberData(nameof(GuessCases))]
    public void A_guessed_branch_leaves_the_other_branch_to_the_expected_type_or_its_own_enum(string other, string position, bool statusFirst)
    {
        var source = GuessModel(other, position, statusFirst);
        CompileResult result = Compile(source);
        if (position == "assignment" && other.Contains(" when ", StringComparison.Ordinal))
        {
            // A guard inside an assigned value stays refused, and its message names the enum the
            // member is read as (KOI0509's wording, D23).
            Errors(result).Select(d => d.Code).ShouldBe([DiagnosticCodes.GuardedAssignment], source);
            Errors(result).Single().Message.ShouldContain("follows a 'Status', not a Bool");
            return;
        }

        ShouldCompile(result);
        Model(result).ShouldNotContain("Phase.", Case.Sensitive, source);
    }

    [Fact]
    public void A_long_else_if_chain_of_shared_members_is_typed_without_reading_each_branch_once_per_hint_per_level()
    {
        // Each branch is typed with the other's enum as its hint, and a branch that is only a guess is
        // read once more for each enum that could change it. Read naively at each level of an
        // `else if` chain, that is 3^40 reads here; the resolver reads each branch once per hint.
        string Chain(string leaf) => Enumerable.Range(0, 40).Aggregate("Draft", (e, i) => $"if c{i % 5} then {leaf} else {e}");
        var source = $$"""
            context S {
              enum Status { Draft, Active }
              enum Phase { Active, Done }
              enum Third { Active, Other }
              value V {
                c0: Bool
                c1: Bool
                c2: Bool
                c3: Bool
                c4: Bool
                st: Status
                a: Status = {{Chain("(let y = Active in y)")}}
                b: Bool = ({{Chain("(Active when c0)")}}) == st
              }
            }
            """;
        CompileResult? result = null;
        Task.Run(() => result = Compile(source)).Wait(TimeSpan.FromSeconds(60)).ShouldBeTrue("the chain is typed in time");
        ShouldCompile(result!);
        Model(result!).ShouldNotContain("Phase.", Case.Sensitive);
        Model(result!).ShouldNotContain("Third.", Case.Sensitive);
    }

    // ------------------------------------------------------------------
    // Where no type is expected
    // ------------------------------------------------------------------

    /// <summary>
    /// An `if` read where nothing is expected (a `let` binding, a lambda, a `contains` argument, the
    /// operand compared with a field): a concrete branch decides the other, so the `if` is a Status, and
    /// the C# writes both branches as one, with no expected enum to lean on. Each with what it gives
    /// when <c>u</c> is true and false (<c>st</c> <c>Draft</c>, <c>ss</c> holding <c>Draft</c>, <c>v</c> true).
    /// </summary>
    public static TheoryData<string, bool, bool, bool> NoExpectedCases()
    {
        var data = new TheoryData<string, bool, bool, bool>();
        foreach (var (condition, whenU, whenNotU) in new[]
        {
            ("let x = (if u then (let y = Active in y) else Draft) in x == st", false, true),
            ("let x = (if u then Draft else (Active when v)) in x == st", true, false),
            ("ss.contains(if u then (let y = Active in y) else Draft)", false, true),
            ("ss.any(x => x == (if u then (let y = Active in y) else Draft))", false, true),
            ("(if u then (let y = Active in y) else Draft) == st", false, true),
            ("(let y = Draft in y) == (if u then (let z = Active in z) else Active)", false, false),
            ("(if u then Draft else Active) == (if u then Active else Active)", false, true),
            ("(if u then (let y = Active in y) else Draft) == (Active when v)", true, false),
        })
        {
            data.Add(condition, whenU, whenNotU, true);
            data.Add(condition, whenU, whenNotU, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(NoExpectedCases))]
    public void An_if_with_one_concrete_branch_is_that_enum_where_nothing_is_expected(string condition, bool whenU, bool whenNotU, bool statusFirst)
    {
        var source = $$"""
            context S {
              {{Enums(statusFirst)}}
              aggregate Things root Thing {
                entity Thing identified by ThingId {
                  u: Bool
                  v: Bool
                  st: Status
                  ss: List<Status>
                  c: Bool = {{condition}}
                  command go(): Bool {
                    result {{condition}}
                  }
                }
              }
            }
            """;
        CompileResult result = Compile(source);
        ShouldCompile(result);
        Model(result).ShouldNotContain("Phase.", Case.Sensitive, source);

        // Run with u false and true; compiled and interpreted agree.
        foreach (var u in new[] { true, false })
        {
            Scenario go = new(
                Target: "Thing",
                Operation: "go",
                Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
                {
                    ["u"] = ScenarioValue.FromBool(u),
                    ["v"] = ScenarioValue.FromBool(true),
                    ["st"] = ScenarioValue.Enum("Draft"),
                    ["ss"] = ScenarioValue.ListOf(ScenarioValue.Enum("Draft")),
                },
                Args: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal));
            ScenarioResult executed = ScenarioExecutor.Run(Sema(source), go);
            ScenarioResult interpreted = ScenarioInterpreter.Run(Sema(source), go);
            executed.Ok.ShouldBeTrue(string.Join(" | ", executed.Notes));
            interpreted.Ok.ShouldBeTrue(string.Join(" | ", interpreted.Notes));
            var expected = (u ? whenU : whenNotU) ? "true" : "false";
            executed.Result.ShouldBe(expected, $"executed, u {u}: {condition}");
            interpreted.Result.ShouldBe(expected, $"interpreted, u {u}: {condition}");
            executed.ResultingState["c"].ShouldBe(expected, $"executed c, u {u}: {condition}");
            interpreted.ResultingState["c"].ShouldBe(expected, $"interpreted c, u {u}: {condition}");
        }
    }

    // ------------------------------------------------------------------
    // What stays refused
    // ------------------------------------------------------------------

    public static TheoryData<string, bool> BothAmbiguous()
    {
        var data = new TheoryData<string, bool>();
        foreach (var condition in new[]
        {
            "(if u then (let y = Active in y) else Active) == (let z = Active in z)",
            "(if u then Active else (let y = Active in y)) == (let z = Active in z)",
            "(if u then (Active when v) else Active) == (Active when v)",
            "let x = (if u then (let y = Active in y) else Active) in u",
            "ss.any(x => (if u then (let y = Active in y) else Active) == (let z = Active in z))",
        })
        {
            data.Add(condition, true);
            data.Add(condition, false);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(BothAmbiguous))]
    public void Both_branches_ambiguous_with_no_expected_type_is_KOI0213_as_for_a_comparison(string condition, bool statusFirst)
    {
        var source = $$"""
            context S {
              {{Enums(statusFirst)}}
              value Thing {
                u: Bool
                v: Bool
                ss: List<Status>
                c: Bool = {{condition}}
              }
            }
            """;
        var errors = Errors(Compile(source));
        errors.Select(d => (d.Code, d.Message)).ShouldBe(
            [(DiagnosticCodes.AmbiguousEnumMember, "ambiguous enum member 'Active' (declared by " + (statusFirst ? "Status, Phase" : "Phase, Status") + "); qualify as Enum.Active")],
            source);
    }

    public static TheoryData<string, string, string, bool> StillRefused()
    {
        var data = new TheoryData<string, string, string, bool>();
        foreach (var statusFirst in new[] { true, false })
        {
            // A member only Phase declares: the `let` is a Phase, whatever the other branch.
            data.Add("c: Status = if u then (let y = Done in y) else Draft", DiagnosticCodes.IncompatibleConditionalBranches,
                "conditional branches have incompatible types 'Phase' and 'Status'", statusFirst);
            // The concrete branch decides the `if`, not the comparison's other side.
            data.Add("c: Bool = (if u then (let y = Active in y) else Draft) == ph", DiagnosticCodes.IncomparableTypes,
                "cannot compare 'Status' with 'Phase'", statusFirst);
            data.Add("c: Bool = (if u then Draft else (Active when v)) == ph", DiagnosticCodes.IncomparableTypes,
                "cannot compare 'Status' with 'Phase'", statusFirst);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(StillRefused))]
    public void A_branch_the_other_enum_decides_is_still_refused(string member, string code, string message, bool statusFirst)
    {
        var source = $$"""
            context S {
              {{Enums(statusFirst)}}
              value Thing {
                u: Bool
                v: Bool
                ph: Phase
                {{member}}
              }
            }
            """;
        Errors(Compile(source)).Select(d => (d.Code, d.Message)).ShouldBe([(code, message)], source);
    }

    // ------------------------------------------------------------------
    // KOI0509's wording (.out/p32/build/probe3/k509.koi)
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("if u then (Active when u) else Draft", true)]
    [InlineData("if u then (Active when u) else Draft", false)]
    [InlineData("if u then Draft else (Active when u)", true)]
    [InlineData("if u then Draft else (Active when u)", false)]
    public void KOI0509_names_the_enum_the_guarded_member_is_read_as(string value, bool statusFirst)
    {
        var source = $$"""
            context S {
              {{Enums(statusFirst)}}
              aggregate Things root Thing {
                entity Thing identified by ThingId {
                  u: Bool
                  out: Status?
                  command go() {
                    out -> {{value}}
                  }
                }
              }
            }
            """;
        Errors(Compile(source)).Select(d => (d.Code, d.Message)).ShouldBe(
        [
            (DiagnosticCodes.GuardedAssignment,
                "the 'when' inside the value assigned to 'out' follows a 'Status', not a Bool, so it is not a rule: it would make the value absent when its condition is false, and not every target writes that. Write 'if <condition> then <value> else <other value>'"),
        ], source);
    }

    // ------------------------------------------------------------------
    // The other callers of ConcreteEnumType: a `??`'s left side
    // ------------------------------------------------------------------

    public static TheoryData<string, string, bool> CoalesceCases()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var statusFirst in new[] { true, false })
        {
            // The fallback's enum decides the left side (its Check gets the hint too).
            data.Add("(Active when v) ?? Draft", "Active", statusFirst);
            data.Add("(if u then (Active when v) else Draft) ?? Active", "Active", statusFirst);
            data.Add("sp ?? (if u then (let y = Active in y) else Active)", "Active", statusFirst);
            data.Add("((let y = Active in y) when v) ?? Draft", "Active", statusFirst);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(CoalesceCases))]
    public void A_coalesce_side_that_is_a_guess_takes_the_other_sides_enum(string coalesce, string gives, bool statusFirst)
    {
        var source = $$"""
            context S {
              {{Enums(statusFirst)}}
              value Thing {
                u: Bool
                v: Bool
                st: Status
                sp: Status?
                c: Status = {{coalesce}}
                b: Bool = ({{coalesce}}) == st
              }
            }
            """;
        CompileResult result = Compile(source);
        Assembly assembly = ShouldCompile(result);
        Model(result).ShouldNotContain("Phase.", Case.Sensitive, source);
        Type thing = assembly.GetTypes().Single(t => t.Name == "Thing");
        Type status = assembly.GetTypes().Single(t => t.Name == "Status");
        object active = status.GetField("Active", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        object instance = CoalesceNeverAbsentTests.Construct(thing, ("u", true), ("v", true), ("st", active), ("sp", null));
        Name(thing.GetProperty("C")!.GetValue(instance)).ShouldBe(gives, source);
        thing.GetProperty("B")!.GetValue(instance).ShouldBe(true, source);
    }
}
