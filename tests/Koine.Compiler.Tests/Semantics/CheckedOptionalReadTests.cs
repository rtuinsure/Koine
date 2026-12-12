using System.Reflection;
using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>
/// P29 (defect D6): a read of an optional value that a condition has checked is present is accepted
/// where a present value is needed, and the C# reads the value out
/// (<c>(Amt ?? throw new InvalidOperationException("checked by isPresent"))</c>). The checks are the
/// <c>then</c> of <c>if x.isPresent</c>, a value guard, the right side of <c>&amp;&amp;</c> and
/// <c>||</c>, and the statements a <c>requires</c> covers. Every other target refuses the reads the old
/// rules refused (<c>KOI1708</c>).
/// </summary>
public class CheckedOptionalReadTests
{
    private const string ReadOut = "?? throw new InvalidOperationException(\"checked by isPresent\")";

    private static string Model(string fields, string members = "", string commands = "", string context = "") => $$"""
        context Pricing {
          enum Tier { Basic, Gold }
          value Price { amount: Decimal }
          event Priced { v: Decimal }
          integration event PricedOut { v: Decimal }
          publishes PricedOut
        {{context}}
          aggregate Quotes root Quote {
            entity Quote identified by QuoteId {
        {{fields}}
              n: Int = 0
              total: Decimal = 0
        {{members}}
              command touch() { n -> n + 1 }
        {{commands}}
            }
          }
        }
        """;

    private static CompileResult Compile(string source, CSharpEmitterOptions? options = null) =>
        new KoineCompiler().Compile([new SourceFile("pricing.koi", source)], new CSharpEmitter(options ?? CSharpEmitterOptions.Empty));

    private static List<Diagnostic> Errors(IEnumerable<Diagnostic> diagnostics) =>
        diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();

    private static void CompilesToCSharp(string source, CSharpEmitterOptions? options = null)
    {
        CompileResult result = Compile(source, options);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        var (_, errors) = TestSupport.Compile(result.Files);
        errors.ShouldBeEmpty();
    }

    private static string QuoteCs(string source)
    {
        CompileResult result = Compile(source);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        return result.Files.Single(f => f.RelativePath.EndsWith("/Quote.cs", StringComparison.Ordinal)).Contents;
    }

    private static SemanticModel Sema(string source)
    {
        var (model, diagnostics) = new KoineCompiler().Parse(source);
        Errors(diagnostics).ShouldBeEmpty();
        return new SemanticModel(model!);
    }

    private static Scenario Quote(
        string operation, IReadOnlyDictionary<string, ScenarioValue> given,
        params (string Name, ScenarioValue Value)[] args) =>
        new(Target: "Quote", Operation: operation,
            Given: new Dictionary<string, ScenarioValue>(given, StringComparer.Ordinal)
            {
                ["n"] = ScenarioValue.FromInt(0),
                ["total"] = ScenarioValue.FromDecimal(0m),
            },
            Args: args.ToDictionary(a => a.Name, a => a.Value, StringComparer.Ordinal));

    /// <summary>Runs <paramref name="scenario"/> on the compiled C# and on the interpreter.</summary>
    private static (ScenarioResult Executed, ScenarioResult Interpreted) Both(string source, Scenario scenario)
    {
        var sema = Sema(source);
        return (ScenarioExecutor.Run(sema, scenario), ScenarioInterpreter.Run(Sema(source), scenario));
    }

    // ------------------------------------------------------------------
    // Each form, for each kind of optional value, compiled, run present and absent, on both runners
    // ------------------------------------------------------------------

    /// <summary>
    /// A kind of optional value: its type, the value given when it is present and how it is displayed,
    /// a read of it that needs it present, the fallback and its display, and the type of the read.
    /// </summary>
    public sealed record Kind(
        string Name, string Type, string PresentShown,
        string Use, string Read, string ReadType, string Fallback, string FallbackShown, bool CompareShown = true)
    {
        public override string ToString() => Name;
    }

    public static readonly Kind[] Kinds =
    [
        new("Decimal", "Decimal", "7.5", "f > 1", "f", "Decimal", "0", "0"),
        new("Int", "Int", "7", "f > 1", "f", "Int", "0", "0"),
        new("String", "String", "abc", "f.length > 1", "f", "String", "\"\"", ""),
        new("Enum", "Tier", "Gold", "f == Gold", "f", "Tier", "Basic", "Basic"),
        new("ValueObject", "Price", "7.5",
            "f.amount > 1", "f.amount", "Decimal", "0", "0"),
        new("Instant", "Instant", "", "f <= now", "f", "Instant", "now", "", CompareShown: false),
        new("Bool", "Bool", "true", "f == true", "f", "Bool", "false", "false"),
    ];

    public static TheoryData<Kind> AllKinds() => new(Kinds);

    private static ScenarioValue Present(Kind k) => k.Name switch
    {
        "Decimal" => ScenarioValue.FromDecimal(7.5m),
        "Int" => ScenarioValue.FromInt(7),
        "String" => ScenarioValue.FromString("abc"),
        "Enum" => ScenarioValue.Enum("Gold"),
        "ValueObject" => ScenarioValue.RecordOf(("amount", ScenarioValue.FromDecimal(7.5m))),
        "Instant" => new ScenarioValue.Instant(),
        "Bool" => ScenarioValue.FromBool(true),
        _ => throw new ArgumentOutOfRangeException(nameof(k)),
    };

    private static string KindModel(Kind k) => Model(
        $"      f: {k.Type}?",
        $"""
              viaIf: {k.ReadType} = if f.isPresent then {k.Read} else {k.Fallback}
              viaNone: {k.ReadType} = if f.isNone then {k.Fallback} else {k.Read}
              viaAnd: Bool = f.isPresent && {k.Use}
              viaOr: Bool = f.isNone || {k.Use}
              viaGuard: {k.ReadType}? = {k.Read} when f.isPresent
        """,
        $$"""
              command give(): {{k.ReadType}} {
                requires f.isPresent "f is needed"
                n -> n + 1
                result {{k.Read}}
              }
        """);

    [Theory]
    [MemberData(nameof(AllKinds))]
    public void Each_form_compiles_for_each_kind_of_optional(Kind k) => CompilesToCSharp(KindModel(k));

    [Theory]
    [MemberData(nameof(AllKinds))]
    public void Each_form_gives_the_value_when_present_on_both_runners(Kind k)
    {
        var (executed, interpreted) = Both(KindModel(k), Quote("touch", new Dictionary<string, ScenarioValue> { ["f"] = Present(k) }));

        foreach (var result in new[] { executed, interpreted })
        {
            result.Ok.ShouldBeTrue(string.Join(" | ", result.Notes));
            if (k.CompareShown || result == executed)
            {
                // The interpreter does not compare instants: it shows '?' for `f <= now`.
                result.ResultingState["viaAnd"].ShouldBe("true");
                result.ResultingState["viaOr"].ShouldBe("true");
            }

            if (k.CompareShown)
            {
                result.ResultingState["viaIf"].ShouldBe(k.PresentShown);
                result.ResultingState["viaNone"].ShouldBe(k.PresentShown);
                result.ResultingState["viaGuard"].ShouldBe(k.PresentShown);
            }
        }

        if (!k.CompareShown)
        {
            executed.ResultingState["viaIf"].ShouldNotStartWith("⚠");
            executed.ResultingState["viaGuard"].ShouldNotStartWith("⚠");
        }
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public void Each_form_gives_the_fallback_when_absent_on_both_runners(Kind k)
    {
        var (executed, interpreted) = Both(KindModel(k), Quote("touch", new Dictionary<string, ScenarioValue> { ["f"] = ScenarioValue.Missing }));

        foreach (var result in new[] { executed, interpreted })
        {
            result.Ok.ShouldBeTrue(string.Join(" | ", result.Notes));
            result.ResultingState["viaAnd"].ShouldBe("false");
            result.ResultingState["viaOr"].ShouldBe("true");
            if (k.CompareShown)
            {
                result.ResultingState["viaIf"].ShouldBe(k.FallbackShown);
                result.ResultingState["viaNone"].ShouldBe(k.FallbackShown);
            }
        }

        executed.ResultingState["viaIf"].ShouldNotStartWith("⚠");
        executed.ResultingState["viaGuard"].ShouldBe(interpreted.ResultingState["viaGuard"]);
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public void A_result_covered_by_a_requires_is_returned_when_present_and_refused_when_absent(Kind k)
    {
        var (executed, interpreted) = Both(KindModel(k), Quote("give", new Dictionary<string, ScenarioValue> { ["f"] = Present(k) }));
        executed.Ok.ShouldBeTrue(string.Join(" | ", executed.Notes));
        interpreted.Ok.ShouldBeTrue(string.Join(" | ", interpreted.Notes));
        if (k.CompareShown)
        {
            executed.Result.ShouldBe(k.PresentShown);
            interpreted.Result.ShouldBe(k.PresentShown);
        }

        var (absentExecuted, absentInterpreted) = Both(KindModel(k), Quote("give", new Dictionary<string, ScenarioValue> { ["f"] = ScenarioValue.Missing }));
        absentExecuted.Ok.ShouldBeFalse();
        absentInterpreted.Ok.ShouldBeFalse();
        string.Join(" ", absentExecuted.Steps.Select(s => s.ToString())).ShouldContain("f is needed");
    }

    [Theory]
    [MemberData(nameof(AllKinds))]
    public void The_read_is_read_out_once_in_the_csharp(Kind k)
    {
        var code = QuoteCs(KindModel(k));
        code.ShouldContain(ReadOut);
        code.ShouldNotContain($"{ReadOut}){ReadOut}");
        code.ShouldNotContain(".Value.Value");
    }

    [Fact]
    public void A_collection_read_checked_by_isPresent_compiles_and_runs()
    {
        var source = Model("      tags: List<String>?", "      count: Int = if tags.isPresent then tags.count else 0");
        CompilesToCSharp(source);
        var (executed, interpreted) = Both(source, Quote("touch", new Dictionary<string, ScenarioValue>
        {
            ["tags"] = ScenarioValue.ListOf(ScenarioValue.FromString("a"), ScenarioValue.FromString("b")),
        }));
        executed.ResultingState["count"].ShouldBe("2");
        interpreted.ResultingState["count"].ShouldBe("2");
    }

    [Fact]
    public void A_generated_identity_read_checked_by_isPresent_compiles()
    {
        CompilesToCSharp(Model("      other: QuoteId?\n      other2: QuoteId?", "      same: Bool = other.isPresent && other == other2"));
    }

    // ------------------------------------------------------------------
    // An optional Bool as a value, and a value guard
    // ------------------------------------------------------------------

    [Theory]
    [InlineData(true, "true")]
    [InlineData(false, "false")]
    [InlineData(null, "false")]
    public void A_checked_optional_Bool_is_a_value(bool? ok, string expected)
    {
        var source = Model("      ok: Bool?", "      y: Bool = if ok.isPresent then ok else false\n      g: Bool? = ok when ok.isPresent");
        CompilesToCSharp(source);
        var given = new Dictionary<string, ScenarioValue> { ["ok"] = ok is { } b ? ScenarioValue.FromBool(b) : ScenarioValue.Missing };
        var (executed, interpreted) = Both(source, Quote("touch", given));
        executed.ResultingState["y"].ShouldBe(expected);
        interpreted.ResultingState["y"].ShouldBe(expected);

        // `ok when ok.isPresent` stays a value guard: absent when `ok` is.
        executed.ResultingState["g"].ShouldBe(interpreted.ResultingState["g"]);
        if (ok is null)
        {
            interpreted.ResultingState["g"].ShouldBe("∅");
        }
    }

    [Fact]
    public void An_optional_Bool_is_still_never_a_condition()
    {
        var source = Model("      ok: Bool?", "      a: Bool = ok.isPresent && ok\n      b: Bool = ok.isPresent && !ok\n      c: Bool = if ok.isPresent then !ok else false\n      d: Bool = if ok.isPresent then (ok && true) else false", """
              command go() {
                requires ok.isPresent "ok needed"
                requires ok "ok must hold"
                n -> 1
              }
        """);
        var codes = Errors(new KoineCompiler().Diagnose(source)).Select(d => d.Code).ToList();
        codes.Count(c => c == DiagnosticCodes.ConditionNotBool).ShouldBe(5, string.Join(", ", codes));
    }

    [Fact]
    public void A_requires_check_does_not_make_an_optional_Bool_an_assignment_condition()
    {
        var source = Model("      ok: Bool?", "", """
              command go() {
                requires ok.isPresent "ok needed"
                total -> 1 when ok
              }
        """);
        Errors(new KoineCompiler().Diagnose(source)).Select(d => d.Code).ShouldContain(DiagnosticCodes.AssignmentConditionNotBoolean);
    }

    // ------------------------------------------------------------------
    // Where a checked read can stand
    // ------------------------------------------------------------------

    public static TheoryData<string, string, string, string> Places() => new()
    {
        { "derived member", "", "      x: Decimal = if amt.isPresent then amt * 2 else 0", "" },
        { "invariant", "", "      invariant amt.isNone || amt > 0 \"positive\"", "" },
        { "requires", "", "", "      command a() {\n        requires amt.isNone || amt > 0 \"positive\"\n        n -> 1\n      }" },
        { "assignment", "", "", "      command a() {\n        requires amt.isPresent \"amt\"\n        total -> total + amt\n      }" },
        { "conditional assignment value", "", "", "      command a() {\n        requires amt.isPresent \"amt\"\n        total -> amt when n > 0\n      }" },
        { "emit", "", "", "      command a() {\n        requires amt.isPresent \"amt\"\n        emit Priced(v: amt)\n      }" },
        { "publish", "", "", "      command a() {\n        requires amt.isPresent \"amt\"\n        publish PricedOut(v: amt)\n      }" },
        { "result", "", "", "      command a(): Decimal {\n        requires amt.isPresent \"amt\"\n        result amt * 2\n      }" },
        { "receiver", "", "      x: Decimal = if amt.isPresent then amt.abs else 0\n      y: Decimal = if amt.isPresent then amt.round(2) else 0\n      z: Int = if name.isPresent then name.length else 0\n      w: Decimal = if tag.isPresent then tag.amount else 0", "" },
        { "built expression", "", "      x: Decimal = if amt.isPresent then (amt * 2).abs else 0\n      y: Decimal = if amt.isPresent then (amt + 1).round(2) else 0\n      z: Decimal = if amt.isPresent then (amt * 2).min(total) else 0", "" },
        { "inside a lambda", "", "      x: Bool = if amt.isPresent then lines.all(l => l > amt) else false", "" },
        { "nested checks", "", "      x: Decimal = if amt.isPresent then (if other.isPresent then amt + other else amt) else 0", "" },
        { "repeated isPresent", "", "      x: Bool = amt.isPresent && amt.isPresent && amt > 0\n      y: Decimal = if amt.isPresent then (if amt.isPresent then amt else 1) else 0", "" },
        { "left of ??", "", "      x: Decimal = if amt.isPresent then amt ?? 0 else 0", "" },
        { "shared enum fallback", "", "      t: Tier = if tier.isPresent then tier else Gold", "" },
        { "let", "", "      x: Decimal = if amt.isPresent then (let y = amt in y.abs) else 0\n      z: Decimal = if amt.isPresent then (let amt = amt * 2 in amt) else 0\n      w: Decimal = if amt.isPresent then (let amt = total in amt) else 0", "" },
        { "lambda reusing the name", "", "      x: Bool = if amt.isPresent then lines.all(amt => amt > 0) else false", "" },
    };

    private const string PlaceFields = "      amt: Decimal?\n      other: Decimal?\n      name: String?\n      tag: Price?\n      tier: Tier?\n      lines: List<Decimal>";

    [Theory]
    [MemberData(nameof(Places))]
    public void A_checked_read_compiles_wherever_it_stands(string place, string context, string members, string commands)
    {
        _ = place;
        CompilesToCSharp(Model(PlaceFields, members, commands, context));
    }

    [Fact]
    public void A_checked_read_compiles_in_a_spec_a_value_object_and_an_operation_and_a_factory()
    {
        var source = $$"""
            context Pricing {
              value Span {
                low: Decimal?
                width: Decimal = if low.isPresent then low * 2 else 0
              }
              service Rates {
                operation twice(a: Decimal?): Decimal = if a.isPresent then a * 2 else 0
                operation pos(a: Decimal?): Bool = a.isPresent && a > 0
              }
              spec Priced on Quote = amt.isPresent && amt > 0
              aggregate Quotes root Quote {
                entity Quote identified by QuoteId {
                  amt: Decimal?
                  total: Decimal = 0
                  t: Decimal = Rates.twice(amt)
                  create open(amt: Decimal?, cap: Decimal?) {
                    requires cap.isPresent "cap is needed"
                    total -> cap * 2
                  }
                }
              }
            }
            """;
        CompilesToCSharp(source);
    }

    [Fact]
    public void A_left_of_coalesce_and_an_isPresent_receiver_are_not_read_out()
    {
        var code = QuoteCs(Model(PlaceFields,
            "      x: Decimal = if amt.isPresent then amt ?? 0 else 0\n      y: Bool = amt.isPresent && amt.isPresent && amt > 0"));
        code.ShouldNotContain($"({ReadOut}) ??");
        code.ShouldNotContain($"{ReadOut}) is not null");
        code.ShouldContain($"(Amt {ReadOut}) > 0");
    }

    [Fact]
    public void An_expression_built_from_a_checked_read_is_read_out_once()
    {
        var code = QuoteCs(Model(PlaceFields, "      x: Decimal = if amt.isPresent then (amt * 2).abs else 0"));
        code.ShouldContain($"System.Math.Abs(((Amt {ReadOut}) * 2))");
        code.ShouldNotContain(".Value");
    }

    [Fact]
    public void A_guarded_member_path_of_a_nested_optional_compiles_and_runs()
    {
        var source = """
            context Pricing {
              value Detail { d: Decimal? }
              aggregate Quotes root Quote {
                entity Quote identified by QuoteId {
                  tg: Detail
                  n: Int = 0
                  x: Decimal = if tg.d.isPresent then tg.d else 0
                  command touch() { n -> n + 1 }
                }
              }
            }
            """;
        CompilesToCSharp(source);
        foreach (var (given, expected) in new[] { (ScenarioValue.FromDecimal(4m), "4"), (ScenarioValue.Missing, "0") })
        {
            var scenario = new Scenario("Quote", "touch",
                new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
                {
                    ["tg"] = ScenarioValue.RecordOf(("d", given)),
                    ["n"] = ScenarioValue.FromInt(0),
                },
                new Dictionary<string, ScenarioValue>(StringComparer.Ordinal));
            ScenarioExecutor.Run(Sema(source), scenario).ResultingState["x"].ShouldBe(expected);
            ScenarioInterpreter.Run(Sema(source), scenario).ResultingState["x"].ShouldBe(expected);
        }
    }

    // ------------------------------------------------------------------
    // A let copy of a checked read keeps the optional type and is checked itself
    // ------------------------------------------------------------------

    public static TheoryData<string, string, string, string, string?> LetCopies() => new()
    {
        // name, member, command body run, shown when amt is 7.5, shown when absent (null: the command is refused)
        { "coalesce in a member", "      x: Decimal? = if amt.isPresent then (let y = amt in y ?? 0) else 0", "", "7.5", "0" },
        { "isPresent on the copy", "      x: Decimal? = if amt.isPresent then (let y = amt in if y.isPresent then y * 2 else 0) else 0", "", "15", "0" },
        { "isPresent on a copy in a lambda", "      x: Bool = amt.isPresent && lines.all(l => (let y = amt in y.isPresent))", "", "true", "false" },
        { "a read of the copy", "      x: Decimal = if amt.isPresent then (let y = amt in y * 2) else 0", "", "15", "0" },
        { "coalesce after a requires", "", "requires amt.isPresent \"amt\"\n        total -> let y = amt in y ?? 0", "7.5", null },
    };

    [Theory]
    [MemberData(nameof(LetCopies))]
    public void A_let_copy_of_a_checked_read_compiles_and_runs_present_and_absent(
        string name, string member, string body, string present, string? absent)
    {
        string source = Model("      amt: Decimal?\n      lines: List<Decimal>", member,
            body.Length == 0 ? "" : $"      command a() {{\n        {body}\n      }}");
        CompilesToCSharp(source);
        string command = body.Length == 0 ? "touch" : "a";
        string key = body.Length == 0 ? "x" : "total";

        var (executed, interpreted) = Both(source, Quote(command, new Dictionary<string, ScenarioValue>
        {
            ["amt"] = ScenarioValue.FromDecimal(7.5m),
            ["lines"] = ScenarioValue.ListOf(ScenarioValue.FromDecimal(1m)),
        }));
        foreach (var result in new[] { executed, interpreted })
        {
            result.Ok.ShouldBeTrue(name + ": " + string.Join(" | ", result.Notes));
            result.ResultingState[key].ShouldStartWith(present, Case.Sensitive, name);
        }

        (executed, interpreted) = Both(source, Quote(command, new Dictionary<string, ScenarioValue>
        {
            ["amt"] = ScenarioValue.Missing,
            ["lines"] = ScenarioValue.ListOf(ScenarioValue.FromDecimal(1m)),
        }));
        foreach (var result in new[] { executed, interpreted })
        {
            if (absent is null)
            {
                result.Ok.ShouldBeFalse(name);
            }
            else
            {
                result.Ok.ShouldBeTrue(name + ": " + string.Join(" | ", result.Notes));
                result.ResultingState[key].ShouldStartWith(absent, Case.Sensitive, name);
            }
        }
    }

    [Theory]
    [MemberData(nameof(LetCopies))]
    public void A_let_copy_the_older_rules_accepted_still_compiles(
        string name, string member, string body, string present, string? absent)
    {
        // A regression pin: the four copies the older rules accepted (all but "a read of the copy") must
        // not be refused, or written as C# that does not compile, by the newer ones.
        _ = (present, absent);
        string source = Model("      amt: Decimal?\n      lines: List<Decimal>", member,
            body.Length == 0 ? "" : $"      command a() {{\n        {body}\n      }}");
        var legacy = NarrowingMode.RunLegacy(() => new KoineCompiler().Diagnose(source));
        if (name != "a read of the copy")
        {
            legacy.ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error, name);
        }

        string code = QuoteCs(source);
        code.ShouldNotContain("var y = (Amt ??", Case.Sensitive, name);
        CompilesToCSharp(source);
    }

    [Fact]
    public void The_public_emit_validates_a_model_no_validator_has_seen()
    {
        // A direct call with no semantic model, and one with a fresh semantic model: the emitter records
        // the checked reads itself, so the newly accepted forms are read out and the C# compiles.
        var (model, diagnostics) = new KoineCompiler().Parse(NewlyAccepted);
        Errors(diagnostics).ShouldBeEmpty();
        foreach (var files in new[] { new CSharpEmitter().Emit(model!), new CSharpEmitter().Emit(model!, new SemanticModel(model!)) })
        {
            files.Single(f => f.RelativePath.EndsWith("/Quote.cs", StringComparison.Ordinal)).Contents.ShouldContain(ReadOut);
            var (_, errors) = TestSupport.Compile(files);
            errors.ShouldBeEmpty();
        }
    }

    [Fact]
    public void A_member_path_is_not_checked_by_and()
    {
        var source = """
            context Pricing {
              value Detail { d: Decimal? }
              aggregate Quotes root Quote {
                entity Quote identified by QuoteId {
                  tg: Detail
                  x: Bool = tg.d.isPresent && tg.d > 0
                }
              }
            }
            """;
        Errors(new KoineCompiler().Diagnose(source)).Select(d => d.Code).ShouldContain(DiagnosticCodes.OptionalDereference);
    }

    // ------------------------------------------------------------------
    // What a check covers, and what ends it
    // ------------------------------------------------------------------

    public static TheoryData<string, string, string?> Coverage() => new()
    {
        // requires, judged in the order the generated code runs
        { "requires then read", "requires amt.isPresent \"a\"\n        total -> amt", null },
        { "requires then reassign then read", "requires amt.isPresent \"a\"\n        amt -> other\n        total -> amt", DiagnosticCodes.OptionalAssignedToNonOptional },
        // Since P30 (D15) a requires is written before every assignment, so this order is refused.
        { "reassign then requires then read", "amt -> other\n        requires amt.isPresent \"a\"\n        total -> amt", DiagnosticCodes.StatementOutOfOrder },
        { "requires then read then reassign", "requires amt.isPresent \"a\"\n        total -> amt\n        amt -> other", null },
        { "requires then reassign then emit", "requires amt.isPresent \"a\"\n        amt -> other\n        emit Priced(v: amt)", DiagnosticCodes.EmitPayloadMismatch },
        { "assign then reassign then emit (#1840)", "amt -> 5\n        amt -> other\n        emit Priced(v: amt)", DiagnosticCodes.EmitPayloadMismatch },
        { "assign then publish (#1840)", "amt -> 5\n        publish PricedOut(v: amt)", null },
        // Since P30 (D15) an emit or publish written before an assignment is refused.
        { "emit then reassign", "requires amt.isPresent \"a\"\n        emit Priced(v: amt)\n        amt -> other", DiagnosticCodes.StatementOutOfOrder },
        { "publish then assign", "publish PricedOut(v: amt)\n        amt -> 5", DiagnosticCodes.StatementOutOfOrder },
        { "requires then assign present then read", "requires amt.isPresent \"a\"\n        amt -> 5\n        total -> amt", null },
        { "requires then conditional absent assign then read", "requires amt.isPresent \"a\"\n        amt -> other when n > 0\n        total -> amt", DiagnosticCodes.OptionalAssignedToNonOptional },
        { "requires then conditional present assign then read", "requires amt.isPresent \"a\"\n        amt -> 5 when n > 0\n        total -> amt", null },
        { "conditional requires proves nothing", "requires amt.isPresent when n > 0 \"a\"\n        total -> amt", DiagnosticCodes.OptionalAssignedToNonOptional },
        { "requires covers a later requires", "requires amt.isPresent \"a\"\n        requires amt > 0 \"b\"\n        n -> 1", null },
        { "requires does not cover an earlier requires", "requires amt > 0 \"b\"\n        requires amt.isPresent \"a\"\n        n -> 1", DiagnosticCodes.OptionalDereference },
        { "requires with && proves both", "requires amt.isPresent && other.isPresent \"a\"\n        total -> amt + other", null },
        { "requires with || proves nothing", "requires amt.isPresent || other.isPresent \"a\"\n        total -> amt", DiagnosticCodes.OptionalAssignedToNonOptional },
        // && and ||
        { "&& checks its right side", "total -> if amt.isPresent && amt > 0 then 1 else 0", null },
        { "|| on isNone checks its right side", "total -> if amt.isNone || amt > 0 then 1 else 0", null },
        { "a check that proves nothing", "total -> if (amt.isPresent || n > 0) && amt > 0 then 1 else 0", DiagnosticCodes.OptionalDereference },
        { "a negated check on &&", "total -> if !amt.isPresent && amt > 0 then 1 else 0", DiagnosticCodes.OptionalDereference },
        // name reuse
        { "let reusing the name for a present value", "total -> if amt.isPresent then (let amt = total in amt) else 0", null },
        { "let reusing the name for an optional value", "total -> if amt.isPresent then (let amt = other in amt + 1) else 0", DiagnosticCodes.OptionalDereference },
        { "let reusing the name, read as present (the break)", "total -> if amt.isPresent then (let amt = other in amt.abs) else 0", DiagnosticCodes.OptionalDereference },
    };

    [Theory]
    [MemberData(nameof(Coverage))]
    public void A_check_covers_what_the_generated_code_runs_after_it(string name, string body, string? expected)
    {
        _ = name;
        var source = Model("      amt: Decimal?\n      other: Decimal?", "", $"      command a() {{\n        {body}\n      }}");
        var errors = Errors(new KoineCompiler().Diagnose(source));
        if (expected is null)
        {
            errors.ShouldBeEmpty();
            CompilesToCSharp(source);
        }
        else
        {
            errors.Select(d => d.Code).ShouldContain(expected, string.Join("\n", errors));
        }
    }

    [Fact]
    public void A_parameter_that_shadows_a_field_stays_checked_after_an_assignment_to_the_field()
    {
        var source = Model("      amt: Decimal?\n      other: Decimal?", "", """
              command a(amt: Decimal?) {
                requires amt.isPresent "a"
                amt -> other
                total -> amt
              }
        """);
        Errors(new KoineCompiler().Diagnose(source)).ShouldBeEmpty();
        CompilesToCSharp(source);
    }

    [Theory]
    [InlineData(3, true, "3")]
    [InlineData(null, false, "0")]
    public void A_command_covered_by_a_requires_runs_on_both_runners(int? amt, bool ok, string total)
    {
        var source = Model("      amt: Decimal?", "", """
              command add() {
                requires amt.isPresent "amt is needed"
                total -> total + amt
              }
        """);
        var given = new Dictionary<string, ScenarioValue> { ["amt"] = amt is { } a ? ScenarioValue.FromDecimal(a) : ScenarioValue.Missing };
        var (executed, interpreted) = Both(source, Quote("add", given));
        executed.Ok.ShouldBe(ok);
        interpreted.Ok.ShouldBe(ok);
        if (ok)
        {
            executed.ResultingState["total"].ShouldBe(total);
            interpreted.ResultingState["total"].ShouldBe(total);
        }
    }

    [Theory]
    [InlineData(4, true, "8")]
    [InlineData(null, false, "0")]
    public void A_command_parameter_covered_by_a_requires_runs_on_both_runners(int? p, bool ok, string total)
    {
        var source = Model("", "", """
              command add(p: Decimal?) {
                requires p.isPresent "p is needed"
                requires p > 0 "p must be positive"
                total -> p * 2
              }
        """);
        var arg = p is { } v ? ScenarioValue.FromDecimal(v) : ScenarioValue.Missing;
        var (executed, interpreted) = Both(source, Quote("add", new Dictionary<string, ScenarioValue>(), ("p", arg)));
        executed.Ok.ShouldBe(ok, string.Join(" | ", executed.Notes));
        interpreted.Ok.ShouldBe(ok, string.Join(" | ", interpreted.Notes));
        if (ok)
        {
            executed.ResultingState["total"].ShouldBe(total);
            interpreted.ResultingState["total"].ShouldBe(total);
        }
    }

    [Fact]
    public void The_command_reads_the_value_out_after_its_requires()
    {
        var code = QuoteCs(Model("      amt: Decimal?", "", """
              command add() {
                requires amt.isPresent "amt is needed"
                total -> total + amt
              }
        """)).ReplaceLineEndings("\n");
        code.ShouldContain($"Total = Total + (Amt {ReadOut});");
    }

    // ------------------------------------------------------------------
    // The request validator, in plain and MediatR modes, under each not-found policy
    // ------------------------------------------------------------------

    public static TheoryData<bool, string> AppModes()
    {
        var data = new TheoryData<bool, string>();
        foreach (var mediatr in new[] { false, true })
        {
            foreach (var notFound in Enum.GetNames<CSharpNotFound>())
            {
                data.Add(mediatr, notFound);
            }
        }

        return data;
    }

    private const string ValidatedCommand = """
              command add(p: Decimal?) {
                requires p.isPresent "p is needed"
                requires p > 0 "p must be positive"
                total -> p * 2
              }
        """;

    /// <summary>
    /// Compiles <paramref name="command"/> with the application layer and returns its request validator's
    /// source and a function from parameter values (by name, the others defaulted) to its failures.
    /// </summary>
    private static (string Source, Func<Dictionary<string, object?>, string[]> Failures) Validator(
        string command, string requestName, bool mediatr, string notFound)
    {
        var options = CSharpEmitterOptions.Empty with
        {
            Layers = new HashSet<CSharpLayer> { CSharpLayer.Domain, CSharpLayer.Application },
            ApplicationMediatr = mediatr,
            NotFound = Enum.Parse<CSharpNotFound>(notFound),
        };
        CompileResult result = Compile(Model("", "", command), options);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        string source = result.Files.Single(f => f.RelativePath.EndsWith(requestName + "Validator.cs", StringComparison.Ordinal)).Contents;
        var (assembly, errors) = TestSupport.Compile(result.Files);
        errors.ShouldBeEmpty();

        Type request = assembly!.GetTypes().Single(t => t.Name == requestName);
        var validator = (FluentValidation.IValidator)Activator.CreateInstance(
            assembly.GetTypes().Single(t => t.Name == requestName + "Validator"))!;

        string[] Failures(Dictionary<string, object?> values)
        {
            var ctor = request.GetConstructors().Single();
            object?[] args = ctor.GetParameters().Select(x => values.TryGetValue(x.Name!.ToLowerInvariant(), out var v)
                ? v
                : x.ParameterType.IsValueType ? Activator.CreateInstance(x.ParameterType) : null).ToArray();
            var instance = ctor.Invoke(args);
            return validator.Validate(new FluentValidation.ValidationContext<object>(instance)).Errors.Select(e => e.ErrorMessage).ToArray();
        }

        return (source, Failures);
    }

    [Theory]
    [MemberData(nameof(AppModes))]
    public void The_request_validator_reports_the_missing_parameter_without_throwing(bool mediatr, string notFound)
    {
        var (source, failures) = Validator(ValidatedCommand, "QuoteAddRequest", mediatr, notFound);
        source.ShouldContain(".When(x => (x.P is not null))");

        failures(new() { ["p"] = null }).ShouldBe(["p is needed"]);
        failures(new() { ["p"] = -1m }).ShouldBe(["p must be positive"]);
        failures(new() { ["p"] = 5m }).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(AppModes))]
    public void The_request_validator_leaves_out_a_rule_whose_check_is_not_one_of_its_rules(bool mediatr, string notFound)
    {
        // `p` is checked by a `requires` that also reads the aggregate, so that `requires` is not a
        // validator rule. The rule that reads `p` cannot be guarded, so it is left out; the aggregate's
        // own `requires` still enforce both.
        const string command = """
                  command setB(p: Decimal?) {
                    requires p.isPresent && total >= 0 "needs p"
                    requires p > 0 "p positive"
                    total -> p
                  }
            """;
        var (source, failures) = Validator(command, "QuoteSetBRequest", mediatr, notFound);
        source.ShouldNotContain("checked by isPresent");

        failures(new() { ["p"] = null }).ShouldBeEmpty();
        failures(new() { ["p"] = -1m }).ShouldBeEmpty();
        failures(new() { ["p"] = 5m }).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(AppModes))]
    public void A_rule_guarded_by_a_guarded_rule_runs_only_when_both_hold(bool mediatr, string notFound)
    {
        const string command = """
                  command chain(p: Decimal?, q: Decimal?) {
                    requires p.isPresent "p needed"
                    requires p > 0 && q.isPresent "q needed"
                    requires q > 1 "q big"
                    total -> p + q
                  }
            """;
        var (_, failures) = Validator(command, "QuoteChainRequest", mediatr, notFound);

        failures(new() { ["p"] = null, ["q"] = null }).ShouldBe(["p needed"]);
        failures(new() { ["p"] = -1m, ["q"] = 2m }).ShouldBe(["q needed"]);
        failures(new() { ["p"] = 1m, ["q"] = null }).ShouldBe(["q needed"]);
        failures(new() { ["p"] = 1m, ["q"] = 0m }).ShouldBe(["q big"]);
        failures(new() { ["p"] = 1m, ["q"] = 2m }).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(AppModes))]
    public void A_missing_parameter_reports_only_its_presence_rule(bool mediatr, string notFound)
    {
        // Before P29 both rules failed for an absent `t`; the comparison now runs only once `t` is present.
        const string command = """
                  command set(t: Decimal?) {
                    requires t.isPresent "needs t"
                    requires t == 5 "must be five"
                    n -> 1
                  }
            """;
        var (_, failures) = Validator(command, "QuoteSetRequest", mediatr, notFound);

        failures(new() { ["t"] = null }).ShouldBe(["needs t"]);
        failures(new() { ["t"] = 3m }).ShouldBe(["must be five"]);
        failures(new() { ["t"] = 5m }).ShouldBeEmpty();
    }

    // ------------------------------------------------------------------
    // Other targets: KOI1708 for what the old rules refused, nothing for what they accepted
    // ------------------------------------------------------------------

    private static readonly EmitterRegistry Registry = new(BuiltInEmitterProviders.All);

    public static TheoryData<string> OtherTargets() => new("typescript", "python", "php", "java", "kotlin", "rust");

    private static CompileResult CompileFor(string target, string source, DiagnosticFilterOptions? filter = null)
    {
        Registry.TryCreate(target, new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal)), out var emitter).ShouldBeTrue();
        return filter is null
            ? new KoineCompiler().Compile([new SourceFile("pricing.koi", source)], emitter!)
            : new KoineCompiler().Compile([new SourceFile("pricing.koi", source)], emitter!, filter);
    }

    // Each newly accepted form, with the line and column the old rules reported at.
    private static readonly string NewlyAccepted = Model("      amt: Decimal?\n      other: Decimal?", """
              a: Bool = amt.isPresent && amt > 5
              b: Bool = amt.isNone || amt > 5
        """, """
              command add() {
                requires amt.isPresent "amt"
                total -> total + amt
              }
              command later() {
                amt -> 5
                publish PricedOut(v: amt)
              }
        """);

    [Theory]
    [MemberData(nameof(OtherTargets))]
    public void Other_targets_refuse_the_reads_the_old_rules_refused(string target)
    {
        CompileResult result = CompileFor(target, NewlyAccepted);
        result.Success.ShouldBeFalse();
        var refusals = result.Diagnostics.Where(d => d.Code == DiagnosticCodes.NarrowedReadUnsupportedByTarget).ToList();
        refusals.Select(d => (d.Line, d.Severity)).ShouldBe(
            // Line 23, a publish after the assignment it reads (#1840), is not refused: every target
            // raises events after the assignments, so the older rules check it there too.
            [(14, DiagnosticSeverity.Error), (15, DiagnosticSeverity.Error), (19, DiagnosticSeverity.Error)],
            string.Join("\n", result.Diagnostics));
        refusals.ShouldAllBe(d => d.Properties!["target"] == target && d.Properties["construct"] == nameof(EmitConstruct.NarrowedRead));
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
            .ShouldAllBe(d => d.Code == DiagnosticCodes.NarrowedReadUnsupportedByTarget);
    }

    [Fact]
    public void Csharp_accepts_the_reads_the_other_targets_refuse() => CompilesToCSharp(NewlyAccepted);

    [Theory]
    [MemberData(nameof(OtherTargets))]
    public void Other_targets_keep_the_reads_the_old_rules_accepted(string target)
    {
        var source = Model("      amt: Decimal?\n      other: Decimal?", """
              a: Bool = amt.isPresent && amt == 5
              b: Decimal = if amt.isPresent then amt else 0
              c: Decimal? = amt * 2 when amt.isPresent
        """, """
              command keep() {
                requires amt.isPresent "amt"
                other -> amt
              }
        """);
        CompileResult result = CompileFor(target, source);
        result.Diagnostics.ShouldNotContain(d => d.Code == DiagnosticCodes.NarrowedReadUnsupportedByTarget);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
    }

    // A value built from a read an `if` or a value guard checks: the old rules accepted only a bare read.
    public static TheoryData<string, string> BuiltFromACheckedRead()
    {
        var data = new TheoryData<string, string>();
        string[] members =
        [
            "d: Decimal = if amt.isPresent then amt * 2 else 0",
            "d: Decimal = if amt.isNone then 0 else amt + total",
            "d: Decimal = if amt.isPresent then parts.sum(p => amt + p) else 0",
        ];
        foreach (string target in new[] { "typescript", "python", "php", "java", "kotlin", "rust" })
        {
            foreach (string member in members)
            {
                data.Add(target, member);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(BuiltFromACheckedRead))]
    public void Other_targets_refuse_a_value_built_from_a_checked_read(string target, string member)
    {
        string source = Model("      amt: Decimal?\n      parts: List<Decimal>", "      " + member);
        NarrowingMode.RunLegacy(() => new KoineCompiler().Diagnose(source))
            .ShouldContain(d => d.Severity == DiagnosticSeverity.Error);
        CompilesToCSharp(source);

        CompileResult result = CompileFor(target, source);
        result.Success.ShouldBeFalse();
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
            .ShouldAllBe(d => d.Code == DiagnosticCodes.NarrowedReadUnsupportedByTarget, string.Join("\n", result.Diagnostics));
        result.Diagnostics.ShouldContain(d => d.Code == DiagnosticCodes.NarrowedReadUnsupportedByTarget && d.Line == 14);
    }

    [Theory]
    [InlineData("d: Decimal = if amt.isPresent then (let amt = other in amt.abs) else 0")]
    [InlineData("d: Bool = if amt.isPresent then opts.all(amt => amt > 0) else false")]
    public void A_name_reused_for_an_optional_is_refused_on_every_target_and_the_old_rules_accept_it(string member)
    {
        // The listed break: the old rules took the reused name as checked. Run without P29's narrowing,
        // the checker reproduces that (so the KOI1708 comparison sees no difference here); with it, the
        // read is refused with KOI0402 on every target, C# included, and never as KOI1708.
        string source = Model("      amt: Decimal?\n      other: Decimal?\n      opts: List<Decimal?>", "      " + member);
        NarrowingMode.RunLegacy(() => new KoineCompiler().Diagnose(source))
            .ShouldNotContain(d => d.Severity == DiagnosticSeverity.Error);

        foreach (string target in new[] { "csharp", "typescript", "python", "php", "java", "kotlin", "rust" })
        {
            CompileResult result = CompileFor(target, source);
            result.Success.ShouldBeFalse(target);
            result.Diagnostics.ShouldContain(d => d.Code == DiagnosticCodes.OptionalDereference, target);
            result.Diagnostics.ShouldNotContain(d => d.Code == DiagnosticCodes.NarrowedReadUnsupportedByTarget, target);
        }
    }

    // A form whose older-rules error is not about an optional read as such: a checked optional Bool
    // used as a condition through an `if` (KOI0228), and use-case arguments (KOI1219).
    private static readonly string OtherOldCodes = Model(
        "      ok: Bool?\n      amt: Decimal?\n      flag: Bool = false",
        "      x: Bool = (if ok.isPresent then ok else false) && flag",
        "      command setT(v: Decimal) { total -> v }",
        """
          service Desk {
            usecase SetT(q: QuoteId, d: Decimal?) = Quote[q].setT(v: if d.isPresent then d * 2 else 0)
            usecase SetU(q: QuoteId, d: Decimal?) = Quote[q].setT(v: if d.isPresent then (let e = d in e) else 0)
          }
        """);

    [Theory]
    [MemberData(nameof(OtherTargets))]
    public void Other_targets_refuse_every_form_the_older_rules_refused(string target)
    {
        CompileResult result = CompileFor(target, OtherOldCodes);
        result.Success.ShouldBeFalse();
        var refusals = result.Diagnostics.Where(d => d.Code == DiagnosticCodes.NarrowedReadUnsupportedByTarget).ToList();
        refusals.Select(d => (d.Line, d.Properties!["old"])).OrderBy(r => r.Line).ToList().ShouldBe(
            [(8, "KOI1219"), (9, "KOI1219"), (18, DiagnosticCodes.ConditionNotBool)],
            string.Join("\n", result.Diagnostics));
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
            .ShouldAllBe(d => d.Code == DiagnosticCodes.NarrowedReadUnsupportedByTarget);
    }

    [Fact]
    public void Csharp_accepts_and_runs_every_form_the_other_targets_refuse()
    {
        var options = CSharpEmitterOptions.Empty with
        {
            Layers = new HashSet<CSharpLayer> { CSharpLayer.Domain, CSharpLayer.Application },
        };
        CompilesToCSharp(OtherOldCodes, options);
        var (executed, interpreted) = Both(OtherOldCodes, Quote("touch", new Dictionary<string, ScenarioValue>
        {
            ["ok"] = ScenarioValue.FromBool(true), ["flag"] = ScenarioValue.FromBool(true),
        }));
        executed.ResultingState["x"].ShouldBe("true");
        interpreted.ResultingState["x"].ShouldBe("true");
    }

    [Theory]
    [InlineData("csharp")]
    [InlineData("typescript")]
    [InlineData("python")]
    [InlineData("php")]
    [InlineData("java")]
    [InlineData("kotlin")]
    [InlineData("rust")]
    public void A_let_copy_of_a_checked_optional_Bool_is_still_never_a_condition(string target)
    {
        // The copy keeps the optional Bool's type, so D2's rule applies to it as it did before P29.
        string source = Model("      ok: Bool?\n      flag: Bool = false", """
                  x: Int = if ok.isPresent then (let b = ok in if b then 1 else 0) else 0
                  y: Bool = ok.isPresent && (let b = ok in b && flag)
            """);
        CompileResult result = CompileFor(target, source);
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code)
            .ShouldBe([DiagnosticCodes.ConditionNotBool, DiagnosticCodes.ConditionNotBool], string.Join("\n", result.Diagnostics));
    }

    // #1840: an emit is checked after the command's assignments, on every target. Since P30 (D15) it is
    // also written after them: written before one, it is refused for its order (KOI0511), never as KOI1708.
    [Theory]
    [MemberData(nameof(OtherTargets))]
    public void An_emit_after_an_assignment_is_never_refused_by_its_place(string target)
    {
        const string inOrder = """
                  command a2() {
                    amt -> 5
                    emit Priced(v: amt)
                  }
            """;
        const string outOfOrder = """
                  command a2() {
                    emit Priced(v: amt)
                    amt -> 5
                  }
            """;
        foreach (string member in new[] { "", "      x: Decimal = if amt.isPresent then amt else 0" })
        {
            CompileResult result = CompileFor(target, Model("      amt: Decimal?", member, inOrder));
            result.Diagnostics.ShouldNotContain(d => d.Code == DiagnosticCodes.NarrowedReadUnsupportedByTarget, member);
            result.Success.ShouldBeTrue(member + "\n" + string.Join("\n", result.Diagnostics));

            CompileResult refused = CompileFor(target, Model("      amt: Decimal?", member, outOfOrder));
            refused.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Code)
                .ShouldBe([DiagnosticCodes.StatementOutOfOrder], member + "\n" + string.Join("\n", refused.Diagnostics));
        }
    }

    [Fact]
    public void The_refusal_repeats_the_older_message_as_a_sentence()
    {
        CompileResult result = CompileFor("rust", NewlyAccepted);
        var refusal = result.Diagnostics.First(d => d.Code == DiagnosticCodes.NarrowedReadUnsupportedByTarget);
        refusal.Message.ShouldStartWith("The 'rust' target keeps the older rules for optional values, which refuse this: ");
        refusal.Message.ShouldContain(". Only the C# target reads an optional value out where a check proves it present. Write 'value ?? fallback' instead.");
        refusal.Message.ShouldNotContain("..");
        refusal.Message.ShouldNotContain("after a check that it is present");
    }

    [Theory]
    [MemberData(nameof(OtherTargets))]
    public void The_refusal_cannot_be_lowered(string target)
    {
        var filter = new DiagnosticFilterOptions(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DiagnosticCodes.NarrowedReadUnsupportedByTarget] = "warning",
        });
        CompileResult result = CompileFor(target, NewlyAccepted, filter);
        result.Success.ShouldBeFalse();
        result.Diagnostics.Where(d => d.Code == DiagnosticCodes.NarrowedReadUnsupportedByTarget)
            .ShouldAllBe(d => d.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [MemberData(nameof(OtherTargets))]
    public void A_read_in_something_the_target_leaves_out_is_not_refused(string target)
    {
        // A policy's reaction is only sketched in a doc comment.
        var source = """
            context Pricing {
              event Priced { v: Decimal? }
              aggregate Quotes root Quote {
                entity Quote identified by QuoteId {
                  total: Decimal = 0
                  command set(v: Decimal) { total -> v }
                }
              }
              policy Echo when Priced then Quotes.set(v: if v.isPresent && v > 0 then v else 0)
            }
            """;
        // The old rules refuse the read, so only the left-out filter keeps it from being refused.
        NarrowingMode.RunLegacy(() => new KoineCompiler().Diagnose(source))
            .Select(d => d.Code).ShouldContain(DiagnosticCodes.OptionalDereference);
        CompileResult result = CompileFor(target, source);
        result.Diagnostics.ShouldNotContain(d => d.Code == DiagnosticCodes.NarrowedReadUnsupportedByTarget);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
    }

    [Fact]
    public void The_refusal_is_catalogued_as_an_error()
    {
        DiagnosticCodes.Catalogue[DiagnosticCodes.NarrowedReadUnsupportedByTarget].DefaultSeverity.ShouldBe(DiagnosticSeverity.Error);
        new CSharpEmitter().UnsupportedConstructs.ShouldNotContain(EmitConstruct.NarrowedRead);
    }
}
