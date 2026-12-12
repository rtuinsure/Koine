using Koine.Cli.Commands;
using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;
using Shouldly;
using Xunit;

namespace Koine.Compiler.Tests;

/// <summary>
/// Issue #2221 / ADR 0033: a code target that cannot emit a construct reports a KOI1701 warning per
/// occurrence instead of silently dropping it, from the emitter's own
/// <see cref="IEmitter.UnsupportedConstructs"/> declaration, and that declaration stays in step with
/// the target feature matrix page.
/// </summary>
public class TargetCapabilityTests
{
    /// <summary>The matrix's code-target columns, in page order.</summary>
    private static readonly string[] MatrixTargets = ["csharp", "typescript", "python", "php", "rust", "java", "kotlin"];

    /// <summary>Which construct each matrix row stands for.</summary>
    private static readonly Dictionary<string, EmitConstruct[]> RowConstructs = new(StringComparer.Ordinal)
    {
        ["T12"] = [EmitConstruct.VersionedAggregate],
        ["T15"] = [EmitConstruct.StateMachine],
        ["T17"] = [EmitConstruct.Specification],
        ["T18"] = [EmitConstruct.DomainService],
        ["T23"] = [EmitConstruct.ConditionalAssignment],
        ["T24"] = [EmitConstruct.NumericOperation],
        ["T25"] = [EmitConstruct.OperationCall],
        ["T26"] = [EmitConstruct.WideIntegerLiteral],
        ["T27"] = [EmitConstruct.UntypedIdentityValue],
        ["T28"] = [EmitConstruct.NarrowedRead],
        ["A02"] = [EmitConstruct.UseCase],
        ["A05"] = [EmitConstruct.Policy],
        ["A08"] = [EmitConstruct.Subscriber],
        ["S04"] = [EmitConstruct.AclTranslator],
        ["A09"] = [EmitConstruct.ApplicationLayer],
        ["A10"] = [EmitConstruct.UseCaseBinding],
        ["O01"] = [EmitConstruct.InfrastructureLayer],
        ["O02"] = [EmitConstruct.InfrastructureLayer],
        ["O03"] = [EmitConstruct.InfrastructureLayer],
        ["O04"] = [EmitConstruct.ApiLayer],
        ["O05"] = [EmitConstruct.RealtimeLayer],
        ["O06"] = [EmitConstruct.LayerFirstLayout],
        ["O07"] = [EmitConstruct.ReferenceOnly, EmitConstruct.SourceMaps],
    };

    private static readonly EmitConstruct[] ModelConstructs =
    [
        EmitConstruct.VersionedAggregate, EmitConstruct.StateMachine, EmitConstruct.Specification,
        EmitConstruct.DomainService, EmitConstruct.UseCase, EmitConstruct.UseCaseBinding, EmitConstruct.Policy,
        EmitConstruct.Subscriber, EmitConstruct.AclTranslator,
    ];

    /// <summary>
    /// Constructs a target cannot leave out, so a use of one is refused with its own error (ADR 0035,
    /// ADR 0037) instead of the <c>KOI1701</c> notice the two lists above are about.
    /// </summary>
    private static readonly EmitConstruct[] RefusedConstructs =
        [EmitConstruct.ConditionalAssignment, EmitConstruct.NumericOperation, EmitConstruct.OperationCall, EmitConstruct.WideIntegerLiteral, EmitConstruct.UntypedIdentityValue, EmitConstruct.NarrowedRead];

    /// <summary>
    /// The model constructs the pizzeria template uses: all of them but a use-case binding, which the
    /// bound-use-case tests below cover with their own model.
    /// </summary>
    private static readonly EmitConstruct[] PizzeriaConstructs =
        ModelConstructs.Except([EmitConstruct.UseCaseBinding]).ToArray();

    private static readonly EmitterRegistry Registry = new(BuiltInEmitterProviders.All);

    private static IEmitter Create(string target, EmitterOptions? options = null)
    {
        Registry.TryCreate(target, options ?? EmitterOptions.Empty, out var emitter).ShouldBeTrue(target);
        return emitter;
    }

    private static string RepoRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Koine.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException($"no Koine.slnx above {AppContext.BaseDirectory}");
    }

    /// <summary>Row id (e.g. <c>T12</c>) → the seven cells, read off the matrix page's tables.</summary>
    private static Dictionary<string, string[]> MatrixRows()
    {
        var page = File.ReadAllLines(Path.Combine(
            RepoRoot(), "website", "src", "content", "docs", "reference", "target-feature-matrix.md"));
        var rows = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var line in page.Where(l => l.StartsWith("| [", StringComparison.Ordinal)))
        {
            // | [T12](#ev-t12) | Name | C# | TS | Python | PHP | Rust | Java | Kotlin |
            var cells = line.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray();
            var id = cells[0][1..cells[0].IndexOf(']', StringComparison.Ordinal)];
            rows[id] = cells[2..(2 + MatrixTargets.Length)];
        }

        rows.ShouldNotBeEmpty();
        return rows;
    }

    private static List<SourceFile> Pizzeria() =>
        Directory.GetFiles(Path.Combine(RepoRoot(), "templates", "pizzeria"), "*.koi")
            .Order(StringComparer.Ordinal)
            .Select(f => new SourceFile(f, File.ReadAllText(f)))
            .ToList();

    private static List<Diagnostic> Koi1701(CompileResult result) =>
        result.Diagnostics.Where(d => d.Code == DiagnosticCodes.ConstructUnsupportedByTarget).ToList();

    [Fact]
    public void Every_construct_is_tied_to_a_matrix_row()
    {
        RowConstructs.Values.SelectMany(c => c).Distinct().Order()
            .ShouldBe(Enum.GetValues<EmitConstruct>().Order());
    }

    [Fact]
    public void Every_unsupported_matrix_cell_has_a_construct()
    {
        foreach (var (id, cells) in MatrixRows())
        {
            if (cells.Any(c => c.StartsWith('❌')))
            {
                RowConstructs.ShouldContainKey(id, $"matrix row {id} has a ❌ cell but no EmitConstruct stands for it");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void Each_emitter_declares_exactly_its_unsupported_matrix_cells(string target)
    {
        var column = Array.IndexOf(MatrixTargets, target);
        var rows = MatrixRows();
        var expected = RowConstructs
            .Where(r => rows.TryGetValue(r.Key, out var cells) && cells[column].StartsWith('❌'))
            .SelectMany(r => r.Value)
            .Distinct()
            .Order()
            .ToList();

        Create(target).UnsupportedConstructs.Order().ToList().ShouldBe(
            expected,
            $"'{target}' must declare an EmitConstruct exactly where its target-feature-matrix cell is ❌: "
            + "flip the cell and edit <Target>Emitter.Capabilities.cs together");
    }

    public static TheoryData<string> Targets() => new(MatrixTargets);

    [Theory]
    [MemberData(nameof(Targets))]
    public void A_model_construct_the_target_cannot_emit_is_a_warning_with_its_source_span(string target)
    {
        var emitter = Create(target);
        var result = new KoineCompiler().Compile(Pizzeria(), emitter);

        result.Success.ShouldBeTrue();
        var warnings = Koi1701(result);
        warnings.ShouldAllBe(d => d.Severity == DiagnosticSeverity.Warning && d.Line > 0 && d.File != null);
        warnings.ShouldAllBe(d => d.Properties!["target"] == target);

        // The pizzeria uses every model construct but a use-case binding, so each declared one of those
        // is reported and nothing else.
        warnings.Select(d => Enum.Parse<EmitConstruct>(d.Properties!["construct"])).Distinct().Order()
            .ShouldBe(emitter.UnsupportedConstructs.Intersect(PizzeriaConstructs).Order());
    }

    [Fact]
    public void Csharp_reports_nothing_for_the_full_feature_set()
    {
        var options = new EmitterOptions(
            new Dictionary<string, string>(StringComparer.Ordinal),
            Layout: "layerFirst",
            EmitSourceMaps: true,
            Layers: "domain,application,infrastructure,api,realtime",
            EmitArchTest: true);

        var result = new KoineCompiler().Compile(
            Pizzeria(), Create("csharp", options), DiagnosticFilterOptions.None, options);

        Koi1701(result).ShouldBeEmpty();
    }

    [Fact]
    public void A_requested_option_the_target_cannot_honour_is_a_spanless_warning()
    {
        var options = new EmitterOptions(
            new Dictionary<string, string>(StringComparer.Ordinal),
            Layers: "domain,infrastructure,application,api,realtime");
        const string src = "context C {\n  value Money { amount: Decimal }\n}\n";

        var result = new KoineCompiler().Compile(
            [new SourceFile("c.koi", src)], new StubEmitter(EmitConstruct.ApiLayer, EmitConstruct.RealtimeLayer), DiagnosticFilterOptions.None, options);

        var warnings = Koi1701(result);
        warnings.Select(d => d.Properties!["construct"]).ShouldBe(
            [nameof(EmitConstruct.ApiLayer), nameof(EmitConstruct.RealtimeLayer)]);
        warnings.ShouldAllBe(d => d.Span == SourceSpan.None);
    }

    [Fact]
    public void Strict_target_makes_the_warnings_errors_and_blocks_emit()
    {
        var filter = new DiagnosticFilterOptions(BuildSettings.WithStrictTarget(
            new Dictionary<string, string> { [DiagnosticCodes.ConstructUnsupportedByTarget] = "none" }));

        var options = new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), Layers: "application");

        // A stub target lacking the application layer (every built-in code target now emits it, or lacks more).
        var result = new KoineCompiler().Compile(Pizzeria(), new StubEmitter(EmitConstruct.ApplicationLayer), filter, options);

        result.Success.ShouldBeFalse();
        result.Files.ShouldBeEmpty();
        Koi1701(result).ShouldNotBeEmpty();
        Koi1701(result).ShouldAllBe(d => d.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void Every_requested_option_the_target_cannot_honour_is_reported(string target)
    {
        var options = new EmitterOptions(
            new Dictionary<string, string>(StringComparer.Ordinal),
            Layout: "layerFirst",
            EmitSourceMaps: true,
            ReferenceOnly: true,
            Layers: "domain,application,infrastructure,api,realtime");
        const string src = "context C {\n  value Money { amount: Decimal }\n}\n";
        var emitter = Create(target, options);

        var result = new KoineCompiler().Compile(
            [new SourceFile("c.koi", src)], emitter, DiagnosticFilterOptions.None, options);

        var optionConstructs = Enum.GetValues<EmitConstruct>().Except(ModelConstructs).Except(RefusedConstructs);
        Koi1701(result).Select(d => Enum.Parse<EmitConstruct>(d.Properties!["construct"])).Order()
            .ShouldBe(emitter.UnsupportedConstructs.Intersect(optionConstructs).Order());
    }

    // ------------------------------------------------------------------
    // Conditional assignment (ADR 0035): refused, never left out
    // ------------------------------------------------------------------

    private const string ConditionalAssignmentModel =
        "context Billing {\n" +
        "  aggregate Payments root Payment {\n" +
        "    entity Payment identified by PaymentId {\n" +
        "      amount: Decimal\n" +
        "      flagged: Bool = false\n" +
        "      command review(limit: Decimal) {\n" +
        "        flagged -> true when amount > limit\n" +
        "      }\n" +
        "    }\n" +
        "  }\n" +
        "}\n";

    private static List<Diagnostic> Koi1703(CompileResult result) =>
        result.Diagnostics.Where(d => d.Code == DiagnosticCodes.ConditionalAssignmentUnsupportedByTarget).ToList();

    [Theory]
    [MemberData(nameof(Targets))]
    public void A_conditional_assignment_is_emitted_or_refused_never_left_out(string target)
    {
        var emitter = Create(target);
        var result = new KoineCompiler().Compile([new SourceFile("billing.koi", ConditionalAssignmentModel)], emitter);

        if (emitter.UnsupportedConstructs.Contains(EmitConstruct.ConditionalAssignment))
        {
            // An error with no flag set: the target would assign unconditionally.
            result.Success.ShouldBeFalse();
            result.Files.ShouldBeEmpty();
            Diagnostic refused = Koi1703(result).ShouldHaveSingleItem();
            refused.Severity.ShouldBe(DiagnosticSeverity.Error);
            (refused.Line, refused.Column).ShouldBe((7, 20));
            refused.Message.ShouldContain($"'{target}'");
            refused.Message.ShouldContain("flagged -> if <condition> then <value> else flagged");
            refused.Properties!["construct"].ShouldBe(nameof(EmitConstruct.ConditionalAssignment));
        }
        else
        {
            result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
            Koi1703(result).ShouldBeEmpty();
        }

        // Never the "left out of the generated code" notice.
        Koi1701(result).ShouldBeEmpty();
    }

    [Fact]
    public void The_refusal_follows_the_declared_capabilities_not_the_target_name()
    {
        var sources = new[] { new SourceFile("billing.koi", ConditionalAssignmentModel) };

        Koi1703(new KoineCompiler().Compile(sources, new StubEmitter(EmitConstruct.ConditionalAssignment)))
            .ShouldHaveSingleItem();
        Koi1703(new KoineCompiler().Compile(sources, new StubEmitter())).ShouldBeEmpty();
    }

    [Fact]
    public void An_unconditional_assignment_is_never_refused()
    {
        var src = ConditionalAssignmentModel.Replace("flagged -> true when amount > limit", "flagged -> amount > limit");

        var result = new KoineCompiler().Compile(
            [new SourceFile("billing.koi", src)], new StubEmitter(EmitConstruct.ConditionalAssignment));

        result.Success.ShouldBeTrue();
    }

    [Fact]
    public void The_arch_test_alone_requests_the_layer_first_layout()
    {
        var options = new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), EmitArchTest: true);

        EmitConstructs.RequestedBy(options).ShouldBe([EmitConstruct.LayerFirstLayout]);
    }

    [Fact]
    public void A_use_case_is_reported_at_its_line()
    {
        // No built-in target lacks use cases any more, so a stub target declares them unsupported.
        const string src =
            "context Sales {\n" +
            "  service Pricing {\n" +
            "    usecase Quote(amount: Int): Int\n" +
            "  }\n" +
            "}\n";

        var result = new KoineCompiler().Compile([new SourceFile("sales.koi", src)], new StubEmitter(EmitConstruct.UseCase));

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        var warning = Koi1701(result).ShouldHaveSingleItem();
        warning.Properties!["construct"].ShouldBe(nameof(EmitConstruct.UseCase));
        warning.Line.ShouldBe(3);
    }

    [Fact]
    public void Each_occurrence_is_reported_not_just_each_construct()
    {
        // Three contexts, each in its own file, each declaring a use case (unsupported by the stub target).
        static SourceFile Ctx(string name) => new(name + ".koi",
            "context " + name + " {\n" +
            "  service Pricing {\n" +
            "    usecase Quote(amount: Int): Int\n" +
            "  }\n" +
            "}\n");
        var useCases = Koi1701(new KoineCompiler().Compile([Ctx("Sales"), Ctx("Billing"), Ctx("Shipping")], new StubEmitter(EmitConstruct.UseCase)))
            .Where(d => d.Properties!["construct"] == nameof(EmitConstruct.UseCase))
            .ToList();

        useCases.Count.ShouldBe(3);
        useCases.Select(d => d.File).Distinct().Count().ShouldBe(3);
    }

    // ------------------------------------------------------------------
    // Numeric operations on a single value (ADR 0037): refused, never left out
    // ------------------------------------------------------------------

    private const string NumericOperationModel =
        "context Pricing {\n" +
        "  value Reading {\n" +
        "    abs: Decimal\n" +
        "  }\n" +
        "  aggregate Quotes root Quote {\n" +
        "    entity Quote identified by QuoteId {\n" +
        "      net: Decimal\n" +
        "      reading: Reading\n" +
        "      lines: List<Decimal>\n" +
        "      spread: Decimal = net.abs\n" +
        "      capped: Decimal = net.clamp(0, 5000)\n" +
        "      declared: Decimal = reading.abs\n" +
        "      smallest: Decimal = lines.min(l => l)\n" +
        "      rate: Decimal = 20%\n" +
        "    }\n" +
        "  }\n" +
        "}\n";

    private static List<Diagnostic> Koi1704(CompileResult result) =>
        result.Diagnostics.Where(d => d.Code == DiagnosticCodes.NumericOperationUnsupportedByTarget).ToList();

    [Theory]
    [MemberData(nameof(Targets))]
    public void A_numeric_operation_is_emitted_or_refused_never_left_out(string target)
    {
        var emitter = Create(target);
        var result = new KoineCompiler().Compile([new SourceFile("pricing.koi", NumericOperationModel)], emitter);

        if (emitter.UnsupportedConstructs.Contains(EmitConstruct.NumericOperation))
        {
            // An error with no flag set: an expression cannot be dropped from the output.
            result.Success.ShouldBeFalse();
            result.Files.ShouldBeEmpty();
            var refused = Koi1704(result);
            refused.ShouldAllBe(d => d.Severity == DiagnosticSeverity.Error && d.Properties!["target"] == target);

            // Exactly the two built-in uses, in source order. Not `reading.abs` (a declared member
            // named abs), not the collection aggregate `lines.min(l => l)`, not the percent literal.
            refused.Select(d => (d.Line, d.Column, d.Properties!["operation"])).ShouldBe([(10, 25, "abs"), (11, 25, "clamp")]);
            refused[0].Message.ShouldContain($"'{target}'");
            refused[0].Properties!["construct"].ShouldBe(nameof(EmitConstruct.NumericOperation));
        }
        else
        {
            result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
            Koi1704(result).ShouldBeEmpty();
        }

        // Never the "left out of the generated code" notice.
        Koi1701(result).Where(d => d.Properties!["construct"] == nameof(EmitConstruct.NumericOperation)).ShouldBeEmpty();
    }

    /// <summary>
    /// A <c>round</c> is a numeric operation like the others: C# emits it, and a target with no
    /// lowering refuses each use. A rounding point that nothing uses is not a reason to refuse.
    /// </summary>
    [Theory]
    [MemberData(nameof(Targets))]
    public void A_round_is_emitted_or_refused_never_left_out(string target)
    {
        var source = string.Join("\n",
            "context Pricing {",
            "  rounding Gross { places: 2, mode: halfEven }",
            "  value Row {",
            "    net: Decimal",
            "    gross: Decimal = net.round(Gross)",
            "    legacy: Decimal = net.round(2, halfAwayFromZero)",
            "  }",
            "}",
            "");
        var emitter = Create(target);
        var result = new KoineCompiler().Compile([new SourceFile("pricing.koi", source)], emitter);

        if (emitter.UnsupportedConstructs.Contains(EmitConstruct.NumericOperation))
        {
            result.Success.ShouldBeFalse();
            result.Files.ShouldBeEmpty();
            Koi1704(result).Select(d => (d.Line, d.Column, d.Properties!["operation"]))
                .ShouldBe([(5, 22, "round"), (6, 23, "round")]);
        }
        else
        {
            result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
            Koi1704(result).ShouldBeEmpty();
        }

        var unused = source.Replace("net.round(Gross)", "net", StringComparison.Ordinal)
            .Replace("net.round(2, halfAwayFromZero)", "net", StringComparison.Ordinal);
        new KoineCompiler().Compile([new SourceFile("pricing.koi", unused)], Create(target))
            .Success.ShouldBeTrue();
    }

    /// <summary>
    /// The refusal is not a notice: a severity override or a <c>koine:disable</c> comment that could
    /// lower it would send the model on to an emitter with no lowering for the operation.
    /// </summary>
    [Theory]
    [InlineData("none")]
    [InlineData("warning")]
    [InlineData("info")]
    public void The_numeric_refusal_cannot_be_lowered_by_configuration(string severity)
    {
        var overrides = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DiagnosticCodes.NumericOperationUnsupportedByTarget] = severity,
        };
        var result = new KoineCompiler().Compile(
            NumericOperationModel, new PythonEmitter(), new DiagnosticFilterOptions(overrides));

        result.Success.ShouldBeFalse();
        result.Files.ShouldBeEmpty();
        Koi1704(result).Count.ShouldBe(2);
        Koi1704(result).ShouldAllBe(d => d.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void The_numeric_refusal_cannot_be_disabled_by_a_comment()
    {
        var disabled = NumericOperationModel
            .Replace("= net.abs\n", "= net.abs // koine:disable KOI1704\n", StringComparison.Ordinal)
            .Replace("= net.clamp(0, 5000)\n", "= net.clamp(0, 5000) // koine:disable KOI1704\n", StringComparison.Ordinal);
        disabled.ShouldNotBe(NumericOperationModel);
        var result = new KoineCompiler().Compile(disabled, new PythonEmitter());

        result.Success.ShouldBeFalse();
        Koi1704(result).Count.ShouldBe(2);
    }

    [Fact]
    public void The_numeric_refusal_follows_the_declared_capabilities_not_the_target_name()
    {
        var sources = new[] { new SourceFile("pricing.koi", NumericOperationModel) };

        // The stub emits through the Rust backend, which has no lowering for these and would throw:
        // the refusal is what stops the build before that.
        var refused = new KoineCompiler().Compile(sources, new StubEmitter(EmitConstruct.NumericOperation));
        Koi1704(refused).Count.ShouldBe(2);
        refused.Files.ShouldBeEmpty();

        Koi1704(new KoineCompiler().Compile(sources, new CSharpEmitter())).ShouldBeEmpty();
    }

    private const string NumericOperationInABinding =
        "context Lending {\n" +
        "  aggregate Loans root Loan {\n" +
        "    entity Loan identified by LoanId {\n" +
        "      days: Int = 0\n" +
        "      command extend(by: Int) {\n" +
        "        days -> days + by\n" +
        "      }\n" +
        "    }\n" +
        "  }\n" +
        "  service LoanService {\n" +
        "    usecase Extend(loan: LoanId, by: Int) = Loan[loan].extend(by: by.abs)\n" +
        "  }\n" +
        "}\n";

    [Theory]
    [MemberData(nameof(Targets))]
    public void A_numeric_operation_in_a_binding_the_target_leaves_out_is_not_refused(string target)
    {
        var emitter = Create(target);
        var result = new KoineCompiler().Compile([new SourceFile("lending.koi", NumericOperationInABinding)], emitter);

        // The binding is either emitted (with the operation) or left out with its arguments (KOI1701).
        // Either way there is no expression the target was asked to write and cannot.
        Koi1704(result).ShouldBeEmpty();
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        if (emitter.UnsupportedConstructs.Contains(EmitConstruct.UseCaseBinding))
        {
            Koi1701(result).ShouldContain(d => d.Properties!["construct"] == nameof(EmitConstruct.UseCaseBinding));
        }
    }

    /// <summary>
    /// Every kind of expression a target may refuse, written in a binding's argument: the target that
    /// leaves the binding out writes none of them, so none is refused there.
    /// </summary>
    public static TheoryData<string, string> TargetsAndBindingArguments()
    {
        var data = new TheoryData<string, string>();
        foreach (var target in MatrixTargets)
        {
            foreach (var argument in new[]
            {
                "by.abs",
                "Rates.fee(by)",
                "Rates.fee(by).abs",
                "if by > 1 then Rates.fee(by) else 0",
                "let n = by in Rates.fee(n)",
                "Rates.fee(by) when by > 1",
            })
            {
                data.Add(target, argument);
            }
        }

        return data;
    }

    private const string CallInABinding =
        "context Lending {\n" +
        "  aggregate Loans root Loan {\n" +
        "    entity Loan identified by LoanId {\n" +
        "      days: Int = 0\n" +
        "      command extend(by: Int?) {\n" +
        "        days -> days + (by ?? 0)\n" +
        "      }\n" +
        "    }\n" +
        "  }\n" +
        "  service Rates {\n" +
        "    operation fee(x: Int): Int = x * 2\n" +
        "  }\n" +
        "  service LoanService {\n" +
        "    usecase Extend(loan: LoanId, by: Int) = Loan[loan].extend(by: ARGUMENT)\n" +
        "  }\n" +
        "}\n";

    [Theory]
    [MemberData(nameof(TargetsAndBindingArguments))]
    public void Nothing_in_a_binding_the_target_leaves_out_is_refused(string target, string argument)
    {
        var emitter = Create(target);
        var result = new KoineCompiler().Compile(
            [new SourceFile("lending.koi", CallInABinding.Replace("ARGUMENT", argument))], emitter);

        result.Diagnostics.ShouldNotContain(d => d.Code == DiagnosticCodes.NumericOperationUnsupportedByTarget
            || d.Code == DiagnosticCodes.OperationCallUnsupportedByTarget);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        if (emitter.UnsupportedConstructs.Contains(EmitConstruct.UseCaseBinding))
        {
            Koi1701(result).ShouldContain(d => d.Properties!["construct"] == nameof(EmitConstruct.UseCaseBinding));
        }

        if (target == "csharp")
        {
            // C# writes the binding with the application layer on, so the generated code must stand.
            var withBinding = new KoineCompiler().Compile(
                [new SourceFile("lending.koi", CallInABinding.Replace("ARGUMENT", argument))],
                new CSharpEmitter(R18CSharpApplicationTests.AppOn));
            withBinding.Success.ShouldBeTrue(string.Join("\n", withBinding.Diagnostics));
            withBinding.Files.ShouldContain(f => f.RelativePath.EndsWith("LoanServiceApplication.cs", StringComparison.Ordinal));
            TestSupport.Compile(withBinding.Files).Errors.ShouldBeEmpty();
        }
    }

    [Theory]
    [MemberData(nameof(TargetsWithoutUseCaseBinding))]
    public void A_call_outside_the_binding_is_still_refused(string target)
    {
        string source = CallInABinding
            .Replace("ARGUMENT", "Rates.fee(by)")
            .Replace("days -> days + (by ?? 0)", "days -> Rates.fee(days)");

        var result = new KoineCompiler().Compile([new SourceFile("lending.koi", source)], Create(target));

        result.Success.ShouldBeFalse();
        result.Diagnostics.Where(d => d.Code == DiagnosticCodes.OperationCallUnsupportedByTarget)
            .Select(d => (d.Line, d.Column)).ShouldBe([(6, 17)]);
    }

    [Fact]
    public void A_numeric_operation_outside_the_binding_is_still_refused()
    {
        string source = NumericOperationInABinding.Replace("days -> days + by", "days -> (days + by).abs");
        source.ShouldNotBe(NumericOperationInABinding);

        var result = new KoineCompiler().Compile([new SourceFile("lending.koi", source)], Create("typescript"));

        result.Success.ShouldBeFalse();
        Koi1704(result).ShouldHaveSingleItem().Properties!["operation"].ShouldBe("abs");
    }

    /// <summary>
    /// A call of a service operation is part of an expression too (ADR 0039): C# emits it, and a target
    /// with no lowering refuses each call with its own error. A service nothing calls is no reason to refuse.
    /// </summary>
    [Theory]
    [MemberData(nameof(Targets))]
    public void An_operation_call_is_emitted_or_refused_never_left_out(string target)
    {
        var source = string.Join("\n",
            "context Pricing {",
            "  service Rates {",
            "    operation commission(gross: Decimal, rate: Decimal): Decimal = gross * rate",
            "    operation twice(x: Decimal): Decimal = Rates.commission(x, 2)",
            "  }",
            "  value Row {",
            "    gross: Decimal",
            "    rate: Decimal",
            "    commission: Decimal = Rates.commission(gross, rate)",
            "  }",
            "}",
            "");
        var emitter = Create(target);
        var result = new KoineCompiler().Compile([new SourceFile("pricing.koi", source)], emitter);
        var refused = result.Diagnostics.Where(d => d.Code == DiagnosticCodes.OperationCallUnsupportedByTarget).ToList();

        if (emitter.UnsupportedConstructs.Contains(EmitConstruct.OperationCall))
        {
            result.Success.ShouldBeFalse();
            result.Files.ShouldBeEmpty();
            refused.ShouldAllBe(d => d.Severity == DiagnosticSeverity.Error && d.Properties!["target"] == target);
            refused.Select(d => (d.Line, d.Column, d.Properties!["operation"]))
                .ShouldBe([(4, 44, "Rates.commission"), (9, 27, "Rates.commission")]);
            refused[0].Properties!["construct"].ShouldBe(nameof(EmitConstruct.OperationCall));
        }
        else
        {
            result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
            refused.ShouldBeEmpty();
        }

        Koi1701(result).Where(d => d.Properties!["construct"] == nameof(EmitConstruct.OperationCall)).ShouldBeEmpty();

        // The same services with no call build for every target.
        var uncalled = source.Replace("Rates.commission(gross, rate)", "gross * rate").Replace("Rates.commission(x, 2)", "x * 2");
        new KoineCompiler().Compile([new SourceFile("pricing.koi", uncalled)], Create(target))
            .Diagnostics.ShouldNotContain(d => d.Code == DiagnosticCodes.OperationCallUnsupportedByTarget);
    }

    [Fact]
    public void Only_csharp_implements_operation_calls_for_now()
    {
        MatrixTargets.Where(t => !Create(t).UnsupportedConstructs.Contains(EmitConstruct.OperationCall))
            .ShouldBe(["csharp"]);
    }

    [Fact]
    public void Only_csharp_implements_numeric_operations_for_now()
    {
        MatrixTargets.Where(t => !Create(t).UnsupportedConstructs.Contains(EmitConstruct.NumericOperation))
            .ShouldBe(["csharp"]);
    }

    [Fact]
    public void A_percent_literal_needs_nothing_from_a_target()
    {
        const string src = "context C {\n  value Rate {\n    share: Decimal = 17.5%\n  }\n}\n";

        foreach (var target in MatrixTargets)
        {
            var result = new KoineCompiler().Compile([new SourceFile("c.koi", src)], Create(target));

            result.Success.ShouldBeTrue($"{target}: {string.Join("\n", result.Diagnostics)}");
            string.Concat(result.Files.Select(f => f.Contents)).ShouldContain("0.175", Case.Sensitive, target);
        }
    }

    private const string BoundUseCase =
        "context Lending {\n" +
        "  aggregate Loans root Loan {\n" +
        "    entity Loan identified by LoanId {\n" +
        "      renewals: Int = 0\n" +
        "      command renew(): Int {\n" +
        "        renewals -> renewals + 1\n" +
        "        result renewals\n" +
        "      }\n" +
        "    }\n" +
        "  }\n" +
        "  service LoanService {\n" +
        "    usecase RenewLoan(loan: LoanId): Int = Loan[loan].renew()\n" +
        "    usecase WriteOff(loan: LoanId)\n" +
        "  }\n" +
        "}\n";

    private static CompileResult CompileBound(IEmitter emitter, DiagnosticFilterOptions? filter = null) =>
        new KoineCompiler().Compile(
            [new SourceFile("lending.koi", BoundUseCase)], emitter, filter ?? DiagnosticFilterOptions.None, EmitterOptions.Empty);

    public static TheoryData<string> TargetsWithoutUseCaseBinding() => new(MatrixTargets.Where(t => t != "csharp"));

    [Theory]
    [MemberData(nameof(TargetsWithoutUseCaseBinding))]
    public void A_bound_use_case_the_target_leaves_unbound_is_reported_at_the_binding(string target)
    {
        var result = CompileBound(Create(target));

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        result.Files.ShouldNotBeEmpty();

        // One warning: the bound use case. The unbound one on the next line is not reported.
        var warning = Koi1701(result).ShouldHaveSingleItem();
        warning.Severity.ShouldBe(DiagnosticSeverity.Warning);
        warning.Properties!["construct"].ShouldBe(nameof(EmitConstruct.UseCaseBinding));
        warning.Properties!["target"].ShouldBe(target);
        warning.Line.ShouldBe(12);
        warning.Message.ShouldContain("the binding of use case 'LoanService.RenewLoan' to 'Loan.renew'");
    }

    [Fact]
    public void Csharp_reports_nothing_for_a_bound_use_case()
    {
        Koi1701(CompileBound(Create("csharp"))).ShouldBeEmpty();
    }

    [Fact]
    public void Strict_target_refuses_a_bound_use_case_the_target_leaves_unbound()
    {
        var filter = new DiagnosticFilterOptions(BuildSettings.WithStrictTarget(new Dictionary<string, string>()));

        var result = CompileBound(Create("typescript"), filter);

        result.Success.ShouldBeFalse();
        result.Files.ShouldBeEmpty();
        Koi1701(result).ShouldHaveSingleItem().Severity.ShouldBe(DiagnosticSeverity.Error);
    }

    [Fact]
    public void A_target_without_use_cases_reports_the_use_case_and_not_its_binding_as_well()
    {
        var result = CompileBound(new StubEmitter(EmitConstruct.UseCase, EmitConstruct.UseCaseBinding));

        // Two use cases, one of them bound: two warnings, not three.
        Koi1701(result).Select(d => d.Properties!["construct"])
            .ShouldBe([nameof(EmitConstruct.UseCase), nameof(EmitConstruct.UseCase)]);
    }

    private static List<Diagnostic> Koi1702(CompileResult result) =>
        result.Diagnostics.Where(d => d.Code == DiagnosticCodes.UnboundUseCaseNeedsHandler).ToList();

    private static CompileResult CompileBoundWithLayers(IEmitter emitter, string layers, DiagnosticFilterOptions? filter = null)
    {
        var options = new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), Layers: layers);
        return new KoineCompiler().Compile(
            [new SourceFile("lending.koi", BoundUseCase)], emitter, filter ?? DiagnosticFilterOptions.None, options);
    }

    private static CompileResult CompileBoundWithLayers(string target, string layers, DiagnosticFilterOptions? filter = null)
    {
        var options = new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), Layers: layers);
        return new KoineCompiler().Compile(
            [new SourceFile("lending.koi", BoundUseCase)], Create(target, options), filter ?? DiagnosticFilterOptions.None, options);
    }

    [Theory]
    [InlineData("domain,application")]
    [InlineData("domain,api")]
    [InlineData("domain,realtime")]
    public void An_unbound_use_case_is_a_warning_where_it_needs_a_hand_written_handler(string layers)
    {
        var result = CompileBoundWithLayers("csharp", layers);

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));

        // One warning: the unbound use case. The bound one on the line above is not reported.
        var warning = Koi1702(result).ShouldHaveSingleItem();
        warning.Severity.ShouldBe(DiagnosticSeverity.Warning);
        warning.Line.ShouldBe(13);
        warning.Properties!["useCase"].ShouldBe("LoanService.WriteOff");
        warning.Properties!["target"].ShouldBe("csharp");
        warning.Message.ShouldContain("delegates it to a handler it does not generate");
    }

    [Fact]
    public void An_unbound_use_case_is_not_reported_without_the_application_layer()
    {
        // Domain only: the use case is an interface member, a seam the model's author implements.
        Koi1702(CompileBound(Create("csharp"))).ShouldBeEmpty();
        Koi1702(CompileBoundWithLayers("csharp", "domain,infrastructure")).ShouldBeEmpty();
    }

    [Theory]
    [MemberData(nameof(TargetsWithoutUseCaseBinding))]
    public void An_unbound_use_case_is_not_reported_on_a_target_that_could_not_bind_it(string target)
    {
        // The warning tells the author to bind the use case, which these targets would then leave out.
        Koi1702(CompileBoundWithLayers(target, "domain,application")).ShouldBeEmpty();
    }

    [Fact]
    public void The_unbound_warning_follows_the_declared_capabilities_not_the_target_name()
    {
        Koi1702(CompileBoundWithLayers(new StubEmitter(), "application")).ShouldHaveSingleItem();
        Koi1702(CompileBoundWithLayers(new StubEmitter(EmitConstruct.UseCaseBinding), "application")).ShouldBeEmpty();
        Koi1702(CompileBoundWithLayers(new StubEmitter(EmitConstruct.ApplicationLayer), "application")).ShouldBeEmpty();
        Koi1702(CompileBoundWithLayers(new StubEmitter(EmitConstruct.UseCase), "application")).ShouldBeEmpty();

        // A target says so itself: declaring nothing unsupported is not the same as having an
        // application layer that delegates (the documentation and contract targets declare nothing).
        Koi1702(CompileBoundWithLayers(new StubEmitter { DelegatesUnboundUseCases = false }, "application")).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("docs")]
    [InlineData("glossary")]
    [InlineData("openapi")]
    [InlineData("asyncapi")]
    public void An_unbound_use_case_is_not_reported_on_a_target_with_no_application_layer(string target)
    {
        Koi1702(CompileBoundWithLayers(target, "domain,application")).ShouldBeEmpty();
    }

    [Fact]
    public void The_unbound_warning_says_what_to_do_in_both_application_modes()
    {
        // With MediatR the handler is found by scanning and there is nowhere to name it.
        Koi1702(CompileBoundWithLayers("csharp", "domain,application")).ShouldHaveSingleItem()
            .Message.ShouldContain("unless the build uses MediatR");
    }

    [Fact]
    public void Strict_target_does_not_refuse_an_unbound_use_case()
    {
        // --strict-target is about what a target cannot emit. Leaving a use case unbound is the author's choice.
        var filter = new DiagnosticFilterOptions(BuildSettings.WithStrictTarget(new Dictionary<string, string>()));

        var result = CompileBoundWithLayers("csharp", "domain,application", filter);

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        result.Files.ShouldNotBeEmpty();
        Koi1702(result).ShouldHaveSingleItem().Severity.ShouldBe(DiagnosticSeverity.Warning);
    }

    [Fact]
    public void The_unbound_warning_can_be_switched_off_by_its_code()
    {
        var filter = new DiagnosticFilterOptions(new Dictionary<string, string> { [DiagnosticCodes.UnboundUseCaseNeedsHandler] = "none" });

        Koi1702(CompileBoundWithLayers("csharp", "domain,application", filter)).ShouldBeEmpty();
    }

    /// <summary>A target whose only gaps are the given constructs (it emits through the Rust backend).</summary>
    private sealed class StubEmitter(params EmitConstruct[] unsupported) : IEmitter
    {
        private readonly RustEmitter _inner = new();

        public string TargetName => "stub";

        public IReadOnlySet<EmitConstruct> UnsupportedConstructs { get; } = unsupported.ToHashSet();

        /// <summary>Stands for a target whose application layer delegates an unbound use case.</summary>
        public bool DelegatesUnboundUseCases { get; init; } = true;

        public IReadOnlyList<EmittedFile> Emit(KoineModel model) => _inner.Emit(model);
    }
}
