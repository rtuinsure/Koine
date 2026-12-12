using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// P30, defect D7: the C# compiler folds an expression made only of integer literals with <c>int</c>
/// rules (truncating division, a range check at each step) and refuses one that overflows
/// (<c>CS0220</c>), and refuses a <c>decimal</c> constant over its range (<c>CS0463</c>). The C# target
/// now refuses such a constant itself (<c>KOI1706</c>, construct <c>WideIntegerLiteral</c>), wherever it
/// writes it; the other targets keep it.
/// </summary>
public class ConstantRangeTests
{
    private static CompileResult Compile(string source, string layers = "domain")
    {
        var options = new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), Layers: layers);
        new EmitterRegistry(BuiltInEmitterProviders.All).TryCreate("csharp", options, out var emitter).ShouldBeTrue();
        return new KoineCompiler().Compile([new SourceFile("model.koi", source)], emitter, DiagnosticFilterOptions.None, options);
    }

    private static List<Diagnostic> Refusals(CompileResult result) =>
        result.Diagnostics.Where(d => d.Code == DiagnosticCodes.IntegerLiteralUnsupportedByTarget).ToList();

    private static void ShouldCompile(CompileResult result)
    {
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        var (assembly, errors) = TestSupport.Compile(result.Files);
        errors.ShouldBeEmpty();
        assembly.ShouldNotBeNull();
    }

    private static string Ledger(string members, string extra = "") => string.Join("\n",
        "context Ledger {",
        extra,
        "  aggregate Accounts root Account {",
        "    event Done {",
        "      v: Int",
        "    }",
        "    entity Account identified by AccountId {",
        "      n: Int",
        "      d: Decimal",
        "      ns: List<Int>",
        members,
        "      command set(v: Int) {",
        "        n -> v",
        "      }",
        "    }",
        "  }",
        "}",
        "");

    public static readonly string[] Overflowing =
    [
        "65536 * 65536",
        "2147483647 + 1",
        "-2147483648 - 1",
        "46341 * 46341",
        "-(-2147483648)",
        "-2147483648 / -1",
        "7 / 2 * 1000000000",
    ];

    /// <summary>Each position C# writes, with E for the constant (an Int).</summary>
    public static readonly (string Name, string Members, string Extra, string Layers)[] Positions =
    [
        ("derived member", "      m: Int = n + (E)", "", "domain"),
        ("stored default", "      m: Int = E", "", "domain"),
        ("command assignment", "      command c() {\n        n -> E\n      }", "", "domain"),
        ("requires", "      command c() {\n        requires n < E \"r\"\n        n -> 1\n      }", "", "domain"),
        ("when", "      command c() {\n        n -> 1 when n < E\n      }", "", "domain"),
        ("emit", "      command c() {\n        emit Done(v: E)\n      }", "", "domain"),
        ("result", "      command c(): Int {\n        result E\n      }", "", "domain"),
        ("invariant", "      invariant n < E \"cap\"", "", "domain"),
        ("spec", "", "  spec Big on Account = n > E", "domain"),
        ("operation body", "", "  service Caps {\n    operation cap(x: Int): Bool = x < E\n  }", "domain"),
        ("lambda", "      ok: Bool = ns.any(x => x < E)", "", "domain"),
        ("let", "      k: Int = let z = E in z + n", "", "domain"),
        ("use-case binding", "", "  service Desk {\n    usecase Reset(account: AccountId) = Account[account].set(v: E)\n  }", "application"),
        ("request validator", "", "  value Limit {\n    v: Int\n    invariant v < E \"cap\"\n  }\n  service Desk {\n    usecase Cap(account: AccountId, l: Limit)\n  }", "application"),
    ];

    public static TheoryData<string, string> OverflowEverywhere()
    {
        var data = new TheoryData<string, string>();
        foreach (var (name, _, _, _) in Positions)
        {
            foreach (var e in Overflowing)
            {
                data.Add(name, e);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(OverflowEverywhere))]
    public void An_Int_constant_that_overflows_at_any_step_is_refused_where_csharp_writes_it(string position, string constant)
    {
        var (_, members, extra, layers) = Positions.Single(p => p.Name == position);
        var source = Ledger(members.Replace("E", constant, StringComparison.Ordinal), extra.Replace("E", constant, StringComparison.Ordinal));
        CompileResult result = Compile(source, layers);

        result.Success.ShouldBeFalse();
        Diagnostic error = Refusals(result).ShouldHaveSingleItem(source + "\n" + string.Join("\n", result.Diagnostics));
        error.Severity.ShouldBe(DiagnosticSeverity.Error);
        error.Message.ShouldContain("computes the Int constant");
        error.Message.ShouldContain("does not fit its 32-bit int (-2147483648 to 2147483647) at some step");
        error.Message.ShouldNotContain(".0'");
        error.Properties!["construct"].ShouldBe(nameof(EmitConstruct.WideIntegerLiteral));
        error.Properties.ShouldContainKey("constant");
        result.Diagnostics.Count(d => d.Severity == DiagnosticSeverity.Error).ShouldBe(1);

        // The refusal points at the constant: its first character is the constant's first character.
        var line = source.Split('\n')[error.Line - 1];
        line[(error.Column - 1)..].ShouldStartWith(constant[..1]);
    }

    [Theory]
    [InlineData("5 / 2 * 1000000000", 2000000000)]
    [InlineData("2147483647", 2147483647)]
    [InlineData("-2147483648", -2147483648)]
    [InlineData("65535 * 32768", 2147450880)]
    [InlineData("-2147483647 - 1", -2147483648)]
    [InlineData("-(-2147483647)", 2147483647)]
    public void An_Int_constant_that_fits_at_every_step_is_accepted_and_keeps_its_value(string constant, int expected)
    {
        CompileResult result = Compile($"context Ledger {{\n  value V {{\n    q: Int\n    m: Int = {constant}\n    k: Int = q + ({constant})\n  }}\n}}\n");
        ShouldCompile(result);
        Refusals(result).ShouldBeEmpty();

        var (assembly, _) = TestSupport.Compile(result.Files);
        Type v = assembly!.GetTypes().Single(t => t.Name == "V");
        var ctor = v.GetConstructors().Single(c => c.GetParameters().Length == 2);
        object instance = ctor.Invoke(System.Reflection.BindingFlags.OptionalParamBinding, null, [0, Type.Missing], null);
        v.GetProperty("M")!.GetValue(instance).ShouldBe(expected);
        v.GetProperty("K")!.GetValue(instance).ShouldBe(expected);
    }

    [Theory]
    [InlineData("      m: Int = n + 2147483647 + 1")]
    [InlineData("      m: Int = 1 + n + 2147483647")]
    public void An_expression_that_is_not_one_constant_is_accepted(string member)
    {
        // `n + 2147483647 + 1` parses as `(n + 2147483647) + 1`: no literal-only subtree overflows. It wraps
        // at run time in C#, which P30 leaves out of scope.
        CompileResult result = Compile(Ledger(member));
        ShouldCompile(result);
        Refusals(result).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("      m: Int = n + (2147483647 + 1)", "Int")]
    [InlineData("      m: Int = n + 2147483647 * 2 / 2", "Int")]
    [InlineData("      m: Int = (65536 * 65536).abs", "Int")]
    [InlineData("      m: Decimal = d * (65536 * 65536 * 1.0)", "Int")]
    [InlineData("      m: Decimal = d + 79228162514264337593543950335.0 * 2", "Decimal")]
    [InlineData("      m: Decimal = -79228162514264337593543950335.0 - 1", "Decimal")]
    [InlineData("      m: Decimal = 79228162514264337593543950336.0 + 0", "Decimal")]
    public void A_constant_subtree_inside_a_larger_expression_is_refused(string member, string kind)
    {
        CompileResult result = Compile(Ledger(member));
        Diagnostic error = Refusals(result).ShouldHaveSingleItem(string.Join("\n", result.Diagnostics));
        error.Message.ShouldContain($"computes the {kind} constant");
        error.Message.ShouldContain("at some step");
        error.Message.ShouldNotContain("literal");
        error.Properties!.ShouldContainKey("constant");
        error.Properties!.ShouldNotContainKey("literal");
        if (kind == "Decimal")
        {
            error.Message.ShouldContain("does not fit its 96-bit decimal");
        }
    }

    [Theory]
    [InlineData("      m: Decimal = 79228162514264337593543950336.0", "79228162514264337593543950336.0")]
    [InlineData("      m: Decimal = -79228162514264337593543950336.0", "-79228162514264337593543950336.0")]
    [InlineData("      m: Bool = d > 79228162514264337593543950336.0", "79228162514264337593543950336.0")]
    [InlineData("      m: Decimal = d + 99999999999999999999999999999999.5", "99999999999999999999999999999999.5")]
    public void A_single_decimal_literal_that_does_not_fit_is_worded_as_a_literal(string member, string literal)
    {
        // Review of P30 (finding 5): one literal computes nothing, so the refusal names the literal, as
        // P26's refusal of a wide integer literal does, not a constant that overflows "at some step".
        CompileResult result = Compile(Ledger(member));
        result.Success.ShouldBeFalse();
        Diagnostic error = Refusals(result).ShouldHaveSingleItem(string.Join("\n", result.Diagnostics));
        error.Message.ShouldBe($"The 'csharp' target writes Decimal as a 96-bit decimal, so the decimal literal '{literal}' does not fit (about -7.9e28 to 7.9e28); a Decimal value this large cannot be generated for 'csharp'.");
        error.Properties!["literal"].ShouldBe(literal);
        error.Properties.ShouldNotContainKey("constant");
        error.Properties["construct"].ShouldBe(nameof(EmitConstruct.WideIntegerLiteral));
    }

    [Theory]
    [InlineData("      m: Int = n + 65536 * 65536")]
    [InlineData("      m: Decimal = d + 79228162514264337593543950335.0 * 2")]
    [InlineData("      m: Decimal = 79228162514264337593543950336.0")]
    public void An_error_suppressed_elsewhere_does_not_switch_the_refusal_off(string member)
    {
        // src/Koine.Compiler/Services/CLAUDE.md, rule 1: an error suppressed by a comment elsewhere in the
        // model leaves validation passing, and the target check still runs.
        CompileResult result = Compile(Ledger(member + "\n      odd: Int = nothing // koine:disable KOI0201"));
        result.Success.ShouldBeFalse();
        result.Files.ShouldBeEmpty();
        Refusals(result).ShouldHaveSingleItem(string.Join("\n", result.Diagnostics));
    }

    [Theory]
    [InlineData("      m: Int = n + 65536 * 65536", "none")]
    [InlineData("      m: Int = n + 65536 * 65536", "warning")]
    [InlineData("      m: Decimal = d + 79228162514264337593543950335.0 * 2", "none")]
    [InlineData("      m: Decimal = 79228162514264337593543950336.0", "info")]
    public void An_error_lowered_by_configuration_elsewhere_does_not_switch_the_refusal_off(string member, string severity)
    {
        // The same with the other error lowered in koine.config rather than suppressed by a comment.
        var options = new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), Layers: "domain");
        new EmitterRegistry(BuiltInEmitterProviders.All).TryCreate("csharp", options, out var emitter).ShouldBeTrue();
        var filter = new DiagnosticFilterOptions(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DiagnosticCodes.UnknownField] = severity,
        });
        CompileResult result = new KoineCompiler().Compile(
            [new SourceFile("model.koi", Ledger(member + "\n      odd: Int = nothing"))], emitter, filter, options);
        result.Success.ShouldBeFalse();
        result.Files.ShouldBeEmpty();
        Refusals(result).ShouldHaveSingleItem(string.Join("\n", result.Diagnostics));
    }

    [Fact]
    public void The_refusal_of_a_constant_cannot_be_suppressed_itself()
    {
        CompileResult result = Compile(Ledger("      m: Int = n + 65536 * 65536 // koine:disable KOI1706"));
        result.Success.ShouldBeFalse();
        Refusals(result).ShouldHaveSingleItem();
    }

    [Theory]
    [InlineData("none")]
    [InlineData("warning")]
    public void The_refusal_of_a_constant_cannot_be_lowered_by_configuration(string severity)
    {
        var options = new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), Layers: "domain");
        new EmitterRegistry(BuiltInEmitterProviders.All).TryCreate("csharp", options, out var emitter).ShouldBeTrue();
        var filter = new DiagnosticFilterOptions(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DiagnosticCodes.IntegerLiteralUnsupportedByTarget] = severity,
        });
        CompileResult result = new KoineCompiler().Compile(
            [new SourceFile("model.koi", Ledger("      m: Int = n + 65536 * 65536"))], emitter, filter, options);
        result.Success.ShouldBeFalse();
        Refusals(result).ShouldHaveSingleItem().Severity.ShouldBe(DiagnosticSeverity.Error);
    }

    [Fact]
    public void A_decimal_constant_that_fits_is_accepted()
    {
        CompileResult result = Compile(Ledger("      m: Decimal = d + 79228162514264337593543950335.0 - 1\n      k: Decimal = 39614081257132168796771975167.0 * 2"));
        ShouldCompile(result);
        Refusals(result).ShouldBeEmpty();
    }

    [Fact]
    public void Each_overflowing_constant_is_reported_once_in_source_order()
    {
        CompileResult result = Compile(Ledger(
            "      a: Int = n + 65536 * 65536\n      b: Bool = n < 2147483647 + 1\n      c: Int = 3000000000"));
        Refusals(result).Select(d => d.Line).ShouldBe([11, 12, 13]);
        Refusals(result)[2].Properties!["literal"].ShouldBe("3000000000");
    }

    [Theory]
    [InlineData("typescript")]
    [InlineData("python")]
    [InlineData("php")]
    [InlineData("java")]
    [InlineData("kotlin")]
    [InlineData("rust")]
    public void Other_targets_keep_the_constant(string target)
    {
        new EmitterRegistry(BuiltInEmitterProviders.All).TryCreate(target, EmitterOptions.Empty, out var emitter).ShouldBeTrue();
        CompileResult result = new KoineCompiler().Compile(
            [new SourceFile("model.koi", Ledger("      m: Int = n + 65536 * 65536\n      k: Int = -(-2147483648)\n      z: Decimal = d + 79228162514264337593543950335.0 * 2"))], emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        Refusals(result).ShouldBeEmpty();
    }

    [Fact]
    public void A_constant_in_a_policy_reaction_is_not_refused_because_csharp_only_documents_it()
    {
        string source = Ledger("", "") .Replace("context Ledger {\n", "context Ledger {\n  policy React when Done then Accounts.set(v: 65536 * 65536)\n", StringComparison.Ordinal);
        CompileResult result = Compile(source, "domain,application");
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        Refusals(result).ShouldBeEmpty();
    }

    [Fact]
    public void A_constant_in_a_use_case_binding_the_build_leaves_out_is_not_refused()
    {
        var (_, members, extra, _) = Positions.Single(p => p.Name == "use-case binding");
        CompileResult result = Compile(Ledger(members, extra.Replace("E", "65536 * 65536", StringComparison.Ordinal)), "domain");
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        Refusals(result).ShouldBeEmpty();
    }

    [Fact]
    public void A_constant_in_a_doc_comment_is_not_refused()
    {
        CompileResult result = Compile(Ledger("      /// up to 65536 * 65536\n      m: Int = 1"));
        ShouldCompile(result);
        Refusals(result).ShouldBeEmpty();
    }

    [Fact]
    public void A_constant_in_a_states_guard_no_command_triggers_is_not_refused()
    {
        const string source = """
            context Ledger {
              enum Phase { Open, Closed }
              aggregate Accounts root Account {
                entity Account identified by AccountId {
                  n: Int
                  phase: Phase
                  states phase {
                    Open -> Closed when n < 65536 * 65536
                  }
                }
              }
            }
            """;
        CompileResult result = Compile(source);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        Refusals(result).ShouldBeEmpty();
    }
}
