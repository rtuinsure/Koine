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

        var optionConstructs = Enum.GetValues<EmitConstruct>().Except(ModelConstructs);
        Koi1701(result).Select(d => Enum.Parse<EmitConstruct>(d.Properties!["construct"])).Order()
            .ShouldBe(emitter.UnsupportedConstructs.Intersect(optionConstructs).Order());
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
