using System.Collections;
using System.Globalization;
using System.Reflection;
using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>
/// P32, defect D18: a <c>??</c> whose left side is never absent stays valid (upstream's #1946, #1950), and
/// the C# writes only the left side, as Java, PHP and Rust do, so it compiles for Int, Decimal, Bool and
/// Instant too (C# refuses <c>??</c> on a non-nullable value type, <c>CS0019</c>). "Never absent" is the
/// type the checker's narrowing resolver gives: the left operand of <c>??</c> is never a checked read
/// (P29), so <c>amt ?? 0</c> inside <c>if amt.isPresent</c> keeps its <c>??</c>.
/// </summary>
public class CoalesceNeverAbsentTests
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

    private static string File(CompileResult result, string name) =>
        result.Files.Single(f => f.RelativePath.EndsWith("/" + name + ".cs", StringComparison.Ordinal)).Contents;

    /// <summary>The body of the generated property <paramref name="property"/> (the line after its declaration).</summary>
    private static string Body(string file, string property)
    {
        string[] lines = file.Split('\n');
        var at = Array.FindIndex(lines, l => l.TrimEnd().EndsWith(" " + property, StringComparison.Ordinal) && l.Contains("public ", StringComparison.Ordinal));
        at.ShouldBeGreaterThanOrEqualTo(0, $"no property {property} in\n{file}");
        return lines[at + 1].Trim();
    }

    // ------------------------------------------------------------------
    // Each never-absent type: valid, only the left side is written, compiles and runs
    // ------------------------------------------------------------------

    public static TheoryData<string> NeverAbsentTypes() =>
        new() { "Int", "Decimal", "Bool", "Instant", "String", "Status", "Money", "OrderId", "List<Int>" };

    private static string TypedModel(string type) => $$"""
        context S {
          enum Status { Draft, Active }
          value Money {
            amount: Decimal
          }
          aggregate Orders root Order {
            entity Order identified by OrderId {
              n: Int
            }
          }
          value V {
            a: {{type}}
            b: {{type}}
            ob: {{type}}?
            c: {{type}} = a ?? b
            d: {{type}} = a ?? ob
          }
        }
        """;

    /// <summary>
    /// A sample value of <paramref name="type"/>: <paramref name="variant"/> 0 and 1 give two different
    /// values, so a test can tell which side of a <c>??</c> was taken.
    /// </summary>
    private static object Sample(Type type, int variant)
    {
        if (type == typeof(int))
        {
            return variant == 0 ? 7 : 3;
        }

        if (type == typeof(decimal))
        {
            return variant == 0 ? 7.5m : 3.25m;
        }

        if (type == typeof(bool))
        {
            return variant == 0;
        }

        if (type == typeof(string))
        {
            return variant == 0 ? "a" : "b";
        }

        if (type == typeof(DateTimeOffset))
        {
            return new DateTimeOffset(2026, 1, 1 + variant, 0, 0, 0, TimeSpan.Zero);
        }

        if (type == typeof(Guid))
        {
            return variant == 0 ? new Guid("11111111-1111-1111-1111-111111111111") : new Guid("22222222-2222-2222-2222-222222222222");
        }

        if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
        {
            Type element = type.GetGenericArguments()[0];
            var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(element))!;
            list.Add(Sample(element, variant));
            return list;
        }

        // A smart enum: a class with a static instance per member.
        FieldInfo[] members = type.GetFields(BindingFlags.Public | BindingFlags.Static).Where(f => f.FieldType == type).ToArray();
        if (members.Length > 1)
        {
            return members[variant].GetValue(null)!;
        }

        ConstructorInfo ctor = type.GetConstructors().OrderBy(c => c.GetParameters().Length).First();
        return ctor.Invoke(ctor.GetParameters().Select(p => Sample(p.ParameterType, variant)).ToArray());
    }

    /// <summary>Equal values, or two sequences with equal items (a value object copies a list it is given).</summary>
    private static bool Same(object? x, object? y) =>
        x is IEnumerable xs and not string && y is IEnumerable ys and not string
            ? xs.Cast<object>().SequenceEqual(ys.Cast<object>())
            : Equals(x, y);

    /// <summary>Invokes the constructor of <paramref name="type"/> whose parameters are exactly the names given.</summary>
    internal static object Construct(Type type, params (string Name, object? Value)[] args)
    {
        ConstructorInfo ctor = type.GetConstructors().Single(c => c.GetParameters().Length == args.Length);
        var byName = args.ToDictionary(a => a.Name, a => a.Value, StringComparer.Ordinal);
        return ctor.Invoke(ctor.GetParameters().Select(p => byName[p.Name!]).ToArray());
    }

    [Theory]
    [MemberData(nameof(NeverAbsentTypes))]
    public void A_coalesce_after_a_never_absent_value_writes_only_the_left_side_compiles_and_runs(string type)
    {
        CompileResult result = Compile(TypedModel(type));
        Assembly assembly = ShouldCompile(result);

        string v = File(result, "V");
        Body(v, "C").ShouldBe("=> (A);");
        Body(v, "D").ShouldBe("=> (A);");

        Type vType = assembly.GetTypes().Single(t => t.Name == "V");
        ConstructorInfo ctor = vType.GetConstructors().Single(c => c.GetParameters().Length == 3);
        Type valueType = ctor.GetParameters()[0].ParameterType;
        object a = Sample(valueType, 0);
        object b = Sample(valueType, 1);
        object instance = ctor.Invoke([a, b, null]);
        Same(vType.GetProperty("C")!.GetValue(instance), a).ShouldBeTrue(type);
        Same(vType.GetProperty("D")!.GetValue(instance), a).ShouldBeTrue(type);
        Same(vType.GetProperty("C")!.GetValue(instance), b).ShouldBeFalse(type);
    }

    // ------------------------------------------------------------------
    // A non-optional derived member, operation result, .count, .abs and .min before `??`
    // ------------------------------------------------------------------

    private const string FormsModel = """
        context S {
          service Rates {
            operation sure(a: Decimal): Decimal = a
          }
          value Line {
            q: Int
          }
          value V {
            total: Decimal
            lines: List<Line>
            dm: Decimal = total * 2
            f1: Decimal = dm ?? 0
            f5: Decimal = Rates.sure(total) ?? 0
            f6: Int = lines.min(l => l.q) ?? 0
            f11: Int = lines.count ?? 0
            f12: Decimal = total.abs ?? 0
          }
        }
        """;

    [Fact]
    public void A_derived_member_an_operation_result_a_count_an_abs_and_a_min_before_coalesce_write_only_the_left_side()
    {
        CompileResult result = Compile(FormsModel);
        Assembly assembly = ShouldCompile(result);
        string v = File(result, "V");
        foreach (var property in new[] { "F1", "F5", "F6", "F11", "F12" })
        {
            Body(v, property).ShouldNotContain("??", Case.Sensitive, property);
        }

        Type vType = assembly.GetTypes().Single(t => t.Name == "V");
        Type line = assembly.GetTypes().Single(t => t.Name == "Line");
        var lines = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(line))!;
        lines.Add(Activator.CreateInstance(line, 4)!);
        lines.Add(Activator.CreateInstance(line, 2)!);
        object instance = Construct(vType, ("total", -2.5m), ("lines", lines));
        vType.GetProperty("F1")!.GetValue(instance).ShouldBe(-5m);
        vType.GetProperty("F5")!.GetValue(instance).ShouldBe(-2.5m);
        vType.GetProperty("F6")!.GetValue(instance).ShouldBe(2);
        vType.GetProperty("F11")!.GetValue(instance).ShouldBe(2);
        vType.GetProperty("F12")!.GetValue(instance).ShouldBe(2.5m);
    }

    // ------------------------------------------------------------------
    // Optional and checked reads: the narrowing resolver decides
    // ------------------------------------------------------------------

    private const string NarrowingModel = """
        context S {
          value V {
            amt: Decimal?
            other: Decimal?
            total: Decimal
            flag: Bool
            n: Int
            k1: Decimal = amt ?? 0
            k2: Decimal = if amt.isPresent then amt ?? 0 else 0
            k3: Decimal = (if amt.isPresent then amt else 0) ?? 5
            k4: Decimal = if amt.isPresent then (let y = amt in y ?? 0) else 0
            k5: Decimal = if amt.isPresent then (let z = amt * 2 in z ?? 0) else 0
            k6: Decimal = (total when flag) ?? 0
            k7: Decimal = amt ?? other ?? 0
            k8: Decimal = (amt ?? total) ?? 5
            k9: Decimal = (n ?? 1.5) / 2
          }
        }
        """;

    /// <summary>Each member, whether its own (outermost) <c>??</c> is kept, and the text its body holds.</summary>
    public static TheoryData<string, string> NarrowedBodies() => new()
    {
        // An optional left side keeps the `??`.
        { "K1", "(Amt ?? 0)" },
        // The left operand of `??` is never a checked read (P29), inside a check too.
        { "K2", "(Amt ?? 0)" },
        // A `let` copy of a checked read keeps the optional type.
        { "K4", "return (y ?? 0);" },
        // A guarded value is absent when its condition is false.
        { "K6", "?? 0)" },
        // Two optional left sides keep both (`??` groups to the left).
        { "K7", "((Amt ?? Other) ?? 0)" },
    };

    [Theory]
    [MemberData(nameof(NarrowedBodies))]
    public void A_coalesce_whose_left_side_may_be_absent_keeps_its_fallback(string property, string text)
    {
        CompileResult result = Compile(NarrowingModel);
        ShouldCompile(result);
        Body(File(result, "V"), property).ShouldContain(text);
    }

    [Fact]
    public void A_left_side_the_narrowing_resolver_proves_present_writes_only_the_left_side()
    {
        CompileResult result = Compile(NarrowingModel);
        ShouldCompile(result);
        string v = File(result, "V");

        // `(if amt.isPresent then amt else 0)` reads `amt` checked, so it is a Decimal.
        Body(v, "K3").ShouldNotContain("?? 5");
        // `amt * 2` reads `amt` checked, so `z` is a Decimal.
        Body(v, "K5").ShouldNotContain("z ??");
        // `amt ?? total` is never absent, so the outer `??` collapses and the inner one stays.
        Body(v, "K8").ShouldBe("=> ((Amt ?? Total));");
        // An Int joined with a Decimal fallback is a Decimal (TypeResolver.VisitCoalesce): widened.
        Body(v, "K9").ShouldBe("=> ((decimal)(N)) / 2;");
    }

    [Fact]
    public void Each_narrowing_form_runs_present_and_absent()
    {
        CompileResult result = Compile(NarrowingModel);
        Assembly assembly = ShouldCompile(result);
        Type vType = assembly.GetTypes().Single(t => t.Name == "V");
        decimal Get(object o, string p) => (decimal)vType.GetProperty(p)!.GetValue(o)!;

        object present = Construct(vType, ("amt", 2.5m), ("other", null), ("total", 10m), ("flag", false), ("n", 1));
        Get(present, "K1").ShouldBe(2.5m);
        Get(present, "K2").ShouldBe(2.5m);
        Get(present, "K3").ShouldBe(2.5m);
        Get(present, "K4").ShouldBe(2.5m);
        Get(present, "K5").ShouldBe(5m);
        Get(present, "K6").ShouldBe(0m);
        Get(present, "K7").ShouldBe(2.5m);
        Get(present, "K8").ShouldBe(2.5m);
        Get(present, "K9").ShouldBe(0.5m);

        object absent = Construct(vType, ("amt", null), ("other", 4m), ("total", 10m), ("flag", true), ("n", 3));
        Get(absent, "K1").ShouldBe(0m);
        Get(absent, "K2").ShouldBe(0m);
        Get(absent, "K3").ShouldBe(0m);
        Get(absent, "K4").ShouldBe(0m);
        Get(absent, "K5").ShouldBe(0m);
        Get(absent, "K6").ShouldBe(10m);
        Get(absent, "K7").ShouldBe(4m);
        Get(absent, "K8").ShouldBe(10m);
        Get(absent, "K9").ShouldBe(1.5m);
    }

    // ------------------------------------------------------------------
    // After a `requires`: compiled and interpreted agree
    // ------------------------------------------------------------------

    private const string RequiresModel = """
        context S {
          aggregate Orders root Order {
            entity Order identified by OrderId {
              amt: Decimal?
              total: Decimal
              command add() {
                requires amt.isPresent "need amt"
                total -> total + (amt ?? 0)
              }
              command add2() {
                requires amt.isPresent "need amt"
                total -> (if amt.isPresent then amt else 0) ?? 3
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

    private static Scenario Order(string operation, ScenarioValue amt) => new(
        Target: "Order",
        Operation: operation,
        Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
        {
            ["amt"] = amt,
            ["total"] = ScenarioValue.FromDecimal(1m),
        },
        Args: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal));

    [Fact]
    public void A_coalesce_after_a_requires_keeps_or_collapses_by_the_narrowing_resolver_and_both_runners_agree()
    {
        CompileResult result = Compile(RequiresModel);
        ShouldCompile(result);
        string order = File(result, "Order");
        order.ShouldContain("(Amt ?? 0)");
        order.ShouldNotContain("?? 3");

        foreach (var (operation, expected) in new[] { ("add", "3.5"), ("add2", "2.5") })
        {
            ScenarioResult executed = ScenarioExecutor.Run(Sema(RequiresModel), Order(operation, ScenarioValue.FromDecimal(2.5m)));
            ScenarioResult interpreted = ScenarioInterpreter.Run(Sema(RequiresModel), Order(operation, ScenarioValue.FromDecimal(2.5m)));
            executed.Ok.ShouldBeTrue(string.Join(" | ", executed.Notes));
            interpreted.Ok.ShouldBeTrue(string.Join(" | ", interpreted.Notes));
            executed.ResultingState["total"].ShouldBe(expected, operation);
            interpreted.ResultingState["total"].ShouldBe(expected, operation);

            ScenarioExecutor.Run(Sema(RequiresModel), Order(operation, ScenarioValue.Missing)).Ok.ShouldBeFalse(operation);
            ScenarioInterpreter.Run(Sema(RequiresModel), Order(operation, ScenarioValue.Missing)).Ok.ShouldBeFalse(operation);
        }
    }

    // ------------------------------------------------------------------
    // `??` in each position (row "?? in each position"; D19's side is in CoalesceFallbackTests)
    // ------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(CoalescePositions.Names), MemberType = typeof(CoalescePositions))]
    public void A_coalesce_after_a_never_absent_value_compiles_in_every_position(string position)
    {
        if (position == "stored default")
        {
            // A stored default reads no member, so its left side is a constant, and a stored default
            // must be a constant that is not a `??` (P30, D14): refused, as before P32, and only so.
            var stored = CoalescePositions.Model(position, "total", "0", "5", "Decimal");
            Compile(stored).Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code)
                .ShouldBe([DiagnosticCodes.StoredDefaultNotConstant]);
            return;
        }

        // `total ?? 0` with `total: Decimal`, written in each position as a Decimal.
        var source = CoalescePositions.Model(position, "total", "0", "5", "Decimal");
        CompileResult result = Compile(source, "domain,application");
        ShouldCompile(result);
        string all = string.Concat(result.Files.Select(f => f.Contents));
        all.ShouldNotContain("Total ?? 0");
        all.ShouldNotContain("total ?? 0");
        all.ShouldNotContain("5 ?? 0");
    }

    [Fact]
    public void A_coalesce_in_an_enum_stored_default_writes_only_the_left_side_compiles_and_runs()
    {
        // An enum default is filled in by the constructor body, so it may be any value (not only a
        // constant): `Draft ?? Active` is valid, and `Draft` is never absent.
        const string source = """
            context S {
              enum Status { Draft, Active }
              enum Phase { Active, Done }
              value V {
                n: Int
                s: Status = Draft ?? Active
              }
            }
            """;
        CompileResult result = Compile(source);
        Assembly assembly = ShouldCompile(result);
        string v = File(result, "V");
        v.ShouldContain("(Status.Draft)");
        v.ShouldNotContain("?? Status.Active");
        Type vType = assembly.GetTypes().Single(t => t.Name == "V");
        object instance = Construct(vType, ("n", 1), ("s", null));
        vType.GetProperty("S")!.GetValue(instance)!.GetType().GetProperty("Name")!.GetValue(vType.GetProperty("S")!.GetValue(instance)).ShouldBe("Draft");
    }
}

/// <summary>
/// The positions a <c>??</c> can be written in (P32, D18 and D19), as one model per position. The
/// coalesce is <c>{L} ?? {R}</c>; a stored default, which may not read a member, uses <c>{C} ?? {R}</c>.
/// The value written is of type <c>T</c>. Every position has <c>total: Decimal</c> and <c>os: String?</c>
/// in scope: the entity's fields, an operation's, use case's or factory's parameters, or the fields of
/// the event a policy reacts to.
/// </summary>
public static class CoalescePositions
{
    /// <summary>Each position: what goes in the entity, in the service <c>Rates</c>, and in the context.</summary>
    public static readonly (string Name, string Entity, string Service, string Context)[] All =
    [
        ("stored default", "s0: T = {C} ?? {R}", "", ""),
        ("derived member", "d0: T = {L} ?? {R}", "", ""),
        ("invariant", "invariant ({L} ?? {R}) != t \"inv\"", "", ""),
        ("requires", "command r() {\n        requires ({L} ?? {R}) != t \"req\"\n        t -> t\n      }", "", ""),
        ("assignment", "command a() {\n        t -> {L} ?? {R}\n      }", "", ""),
        ("conditional assignment", "command ca() {\n        t -> {L} ?? {R} when total > 0\n      }", "", ""),
        ("emit argument", "command e() {\n        emit Moved(to: {L} ?? {R})\n      }", "", ""),
        ("result", "command q(): T {\n        result {L} ?? {R}\n      }", "", ""),
        ("operation body", "", "operation f(total: Decimal, os: String?): T = {L} ?? {R}", ""),
        ("call argument", "d1: T = Rates.twice({L} ?? {R})", "", ""),
        ("lambda body", "d2: Bool = xs.any(x => ({L} ?? {R}) != t)", "", ""),
        ("let", "d3: T = let k = {L} ?? {R} in k", "", ""),
        ("factory", "create make(total: Decimal, os: String?) {\n        total -> total\n        t -> {L} ?? {R}\n      }", "", ""),
        ("read-model projection", "", "", "readmodel Row from Order {\n    id\n    k: T = {L} ?? {R}\n  }"),
        ("policy argument", "command p(w: T) {\n        t -> w\n      }", "", "policy P when Touched then Orders.p(w: {L} ?? {R})"),
        ("use-case argument", "command p(w: T) {\n        t -> w\n      }", "",
            "service OrderService {\n    usecase Run(order: OrderId, total: Decimal, os: String?) = Order[order].p(w: {L} ?? {R})\n  }"),
    ];

    public static TheoryData<string> Names()
    {
        var data = new TheoryData<string>();
        foreach (var (name, _, _, _) in All)
        {
            data.Add(name);
        }

        return data;
    }

    /// <summary>
    /// The model for <paramref name="position"/>, with the coalesce's sides and the value's type filled in.
    /// <paramref name="wrap"/>, a format with <c>{0}</c> for the coalesce, writes it inside another
    /// expression (<c>-({0})</c>, <c>({0}) ?? 3</c>).
    /// </summary>
    public static string Model(string position, string left, string right, string constant, string type, string wrap = "{0}")
    {
        var (_, entity, service, context) = All.Single(p => p.Name == position);
        string Wrap(string s) => s.Replace("{L} ?? {R}", string.Format(CultureInfo.InvariantCulture, wrap, "{L} ?? {R}"), StringComparison.Ordinal)
            .Replace("{C} ?? {R}", string.Format(CultureInfo.InvariantCulture, wrap, "{C} ?? {R}"), StringComparison.Ordinal);
        string Fill(string s) => Wrap(s).Replace("{L}", left, StringComparison.Ordinal).Replace("{R}", right, StringComparison.Ordinal)
            .Replace("{C}", constant, StringComparison.Ordinal).Replace(": T", ": " + type, StringComparison.Ordinal);
        return $$"""
            context S {
              service Rates {
                operation twice(a: {{type}}): {{type}} = a
                {{Fill(service)}}
              }
              aggregate Orders root Order {
                event Moved {
                  to: {{type}}
                }
                event Touched {
                  total: Decimal
                  os: String?
                }
                entity Order identified by OrderId {
                  total: Decimal
                  os: String?
                  xs: List<Decimal>
                  t: {{type}}
                  {{Fill(entity)}}
                }
              }
              {{Fill(context)}}
            }
            """;
    }

    /// <summary>The 1-based line and column at which <paramref name="text"/> first appears in <paramref name="source"/>.</summary>
    public static (int Line, int Column) PositionOf(string source, string text)
    {
        var at = source.IndexOf(text, StringComparison.Ordinal);
        at.ShouldBeGreaterThanOrEqualTo(0, text);
        var before = source[..at];
        var line = before.Count(c => c == '\n') + 1;
        var column = at - (before.LastIndexOf('\n') + 1) + 1;
        return (line, column);
    }
}
