using Koine.Cli.Commands;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>
/// Proposal P27, defect D10: an executed scenario (<c>koine scenario-exec</c>, which the editor's
/// language server runs in a sandboxed child) only parsed the model before compiling its C#. A model the
/// build refuses therefore reached the C# compiler, and its errors came back as an "emitter bug". The
/// model is now checked as <c>koine build --target csharp</c> checks it, and the errors are the notes.
/// </summary>
public class ScenarioModelCheckTests
{
    private static string Ledger(string members) => string.Join("\n",
        "context Ledger {",
        "  aggregate Accounts root Account {",
        "    entity Account identified by AccountId {",
        "      n: Int",
        members,
        "      command bump() {",
        "        n -> n + 1",
        "      }",
        "    }",
        "  }",
        "}",
        "");

    private static readonly Scenario Bump = new(
        Target: "Account",
        Operation: "bump",
        Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal) { ["n"] = ScenarioValue.FromInt(1) },
        Args: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal));

    private static IReadOnlyDictionary<string, object?> Run(string source) =>
        ScenarioExecCommand.RunScenario(
            ScenarioExecutionProtocol.WriteRequest([new SourceFile("model.koi", source)], Bump));

    private static string[] Notes(IReadOnlyDictionary<string, object?> result) =>
        ((object?[])result["notes"]!).Cast<string>().ToArray();

    [Fact]
    public void A_model_the_csharp_target_refuses_is_not_run_and_the_refusal_is_the_note()
    {
        var result = Run(Ledger("      big: Int = 3000000000"));

        result["ok"].ShouldBe(false);
        result["mode"].ShouldBe(ScenarioService.ExecutedMode);
        string[] notes = Notes(result);
        notes.Length.ShouldBe(2, string.Join("\n", notes));
        notes[0].ShouldBe("The model has errors, so 'bump' was not run.");
        notes[1].ShouldStartWith("model.koi:5:");
        notes[1].ShouldContain(DiagnosticCodes.IntegerLiteralUnsupportedByTarget);
        notes[1].ShouldContain("does not fit");
        notes.ShouldAllBe(n => !n.Contains("emitter bug") && !n.Contains("CS1750"));
    }

    [Fact]
    public void A_model_with_a_semantic_error_reports_it()
    {
        var result = Run(Ledger("      bad: Int = nosuch"));

        result["ok"].ShouldBe(false);
        string[] notes = Notes(result);
        notes.Length.ShouldBe(2, string.Join("\n", notes));
        notes[1].ShouldContain(DiagnosticCodes.UnknownField);
        notes.ShouldAllBe(n => !n.Contains("emitter bug") && !n.Contains("CS0103"));
    }

    [Fact]
    public void A_model_that_reads_a_Guid_key_s_value_reports_the_refusal()
    {
        var result = Run(Ledger("      label: String\n      command tag() {\n        label -> id.value\n      }"));

        result["ok"].ShouldBe(false);
        string[] notes = Notes(result);
        notes.Length.ShouldBe(2, string.Join("\n", notes));
        notes[1].ShouldContain(DiagnosticCodes.IdentityValueUnsupportedByTarget);
    }

    [Fact]
    public void Every_error_is_listed_with_its_position()
    {
        // The target refusals are reported only for a model that validates, as `koine build` reports
        // them, so two semantic errors stand for "every error".
        var result = Run(Ledger("      bad: Int = nosuch\n      worse: Int = nothing"));

        // One note says the operation was not run, then one note per error.
        string[] notes = Notes(result);
        notes.Length.ShouldBe(3, string.Join("\n", notes));
        notes[1].ShouldStartWith("model.koi:5:");
        notes[2].ShouldStartWith("model.koi:6:");
        notes.Skip(1).ShouldAllBe(n => n.Contains(DiagnosticCodes.UnknownField) && !n.Contains('\n'));
    }

    [Fact]
    public void A_model_with_a_syntax_error_is_not_run()
    {
        var result = Run(Ledger("      big: Int = ("));

        result["ok"].ShouldBe(false);
        string[] notes = Notes(result);
        notes.Length.ShouldBeGreaterThan(1, string.Join("\n", notes));
        notes.Skip(1).ShouldContain(n => n.Contains(DiagnosticCodes.SyntaxError));
    }

    [Fact]
    public void A_model_with_only_warnings_still_runs()
    {
        // KOI0806: a factory that leaves a field without a value is a warning, not an error.
        string source = string.Join("\n",
            "context Ledger {",
            "  aggregate Accounts root Account {",
            "    entity Account identified by AccountId {",
            "      n: Int",
            "      label: String",
            "      command bump() {",
            "        n -> n + 1",
            "      }",
            "      create open() {",
            "        n -> 0",
            "      }",
            "    }",
            "  }",
            "}",
            "");
        new KoineCompiler().Diagnose(source).ShouldContain(d => d.Severity == DiagnosticSeverity.Warning);
        var scenario = Bump with
        {
            Given = new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
            {
                ["n"] = ScenarioValue.FromInt(1),
                ["label"] = ScenarioValue.FromString("a"),
            },
        };
        var result = ScenarioExecCommand.RunScenario(
            ScenarioExecutionProtocol.WriteRequest([new SourceFile("model.koi", source)], scenario));

        result["ok"].ShouldBe(true, string.Join(" | ", Notes(result)));
        ((IReadOnlyDictionary<string, object?>)result["resultingState"]!)["n"].ShouldBe("2");
    }

    [Fact]
    public void An_error_in_another_file_of_the_request_is_reported_at_its_file()
    {
        var sources = new[]
        {
            new SourceFile("a.koi", Ledger("")),
            new SourceFile("b.koi", "context Ledger {\n  value Note {\n    big: Int = 3000000000\n  }\n}\n"),
        };
        var result = ScenarioExecCommand.RunScenario(ScenarioExecutionProtocol.WriteRequest(sources, Bump));

        result["ok"].ShouldBe(false);
        string[] notes = Notes(result);
        notes.Length.ShouldBe(2, string.Join("\n", notes));
        notes[1].ShouldStartWith("b.koi:3:");
        notes[1].ShouldContain(DiagnosticCodes.IntegerLiteralUnsupportedByTarget);
    }

    [Fact]
    public void A_context_split_over_two_files_with_an_unreadable_version_is_not_run()
    {
        var sources = new[]
        {
            new SourceFile("a.koi", Ledger("")),
            new SourceFile("b.koi", "context Ledger version 3000000000 {\n  value Note {\n    v: Int\n  }\n}\n"),
        };
        var result = ScenarioExecCommand.RunScenario(ScenarioExecutionProtocol.WriteRequest(sources, Bump));

        result["ok"].ShouldBe(false);
        Notes(result).Skip(1).ShouldHaveSingleItem().ShouldContain(DiagnosticCodes.UnreadableEvolutionAnnotation);
    }

    public static TheoryData<string> CheckedModels => new()
    {
        Ledger(""),
        Ledger("      big: Int = 3000000000"),
        Ledger("      bad: Int = nosuch"),
        Ledger("      big: Int = ("),
        Ledger("      label: String\n      command tag() {\n        label -> id.value\n      }"),
        Ledger("      @since(3000000001) v: Int"),
    };

    [Theory]
    [MemberData(nameof(CheckedModels))]
    public void Checking_without_emitting_reports_what_compiling_reports(string source)
    {
        // The scenario runner checks the model without emitting it (the executor emits it once); the
        // check must report exactly what a build reports before its emit.
        var compiler = new KoineCompiler();
        var files = new[] { new SourceFile("model.koi", source) };
        var compiled = compiler.Compile(KoineCompilation.Create(files), new CSharpEmitter(), DiagnosticFilterOptions.None, EmitterOptions.Empty);
        var checkedOnly = compiler.Check(KoineCompilation.Create(files), new CSharpEmitter(), DiagnosticFilterOptions.None, EmitterOptions.Empty);

        checkedOnly.Select(d => d.ToString()).ShouldBe(compiled.Diagnostics.Select(d => d.ToString()));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("warning")]
    public void A_syntax_error_the_configuration_lowers_still_stops_the_emit(string severity)
    {
        // Splitting the check from the emit must keep "broken input never emits".
        var filter = new DiagnosticFilterOptions(new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DiagnosticCodes.SyntaxError] = severity,
        });
        var compiler = new KoineCompiler();
        var files = new[] { new SourceFile("model.koi", Ledger("      big: Int = (")) };
        var compiled = compiler.Compile(KoineCompilation.Create(files), new CSharpEmitter(), filter, EmitterOptions.Empty);
        var checkedOnly = compiler.Check(KoineCompilation.Create(files), new CSharpEmitter(), filter, EmitterOptions.Empty);

        compiled.Files.ShouldBeEmpty();
        checkedOnly.Select(d => d.ToString()).ShouldBe(compiled.Diagnostics.Select(d => d.ToString()));
    }

    [Fact]
    public void A_model_the_csharp_target_accepts_runs_as_before()
    {
        var result = Run(Ledger(""));

        result["ok"].ShouldBe(true, string.Join(" | ", Notes(result)));
        ((IReadOnlyDictionary<string, object?>)result["resultingState"]!)["n"].ShouldBe("2");
    }
}

/// <summary>The same check through the sandboxed child process the language server uses.</summary>
[Collection(ScenarioSandboxCollection.Name)]
public class ScenarioModelCheckSandboxTests
{
    [Fact]
    public void The_sandboxed_child_reports_the_refusal_rather_than_an_emitter_bug()
    {
        string source = string.Join("\n",
            "context Ledger {",
            "  aggregate Accounts root Account {",
            "    entity Account identified by AccountId {",
            "      n: Int",
            "      big: Int = 3000000000",
            "      command bump() {",
            "        n -> n + 1",
            "      }",
            "    }",
            "  }",
            "}",
            "");
        var scenario = new Scenario(
            "Account", "bump",
            new Dictionary<string, ScenarioValue>(StringComparer.Ordinal) { ["n"] = ScenarioValue.FromInt(1) },
            new Dictionary<string, ScenarioValue>(StringComparer.Ordinal));

        ScenarioChildRun run = ScenarioExecutionHost.RunDetailed([new SourceFile("model.koi", source)], scenario, TimeSpan.FromMinutes(2));

        run.Result["ok"].ShouldBe(false);
        string notes = string.Join("\n", ((object?[])run.Result["notes"]!).Cast<string>());
        notes.ShouldContain(DiagnosticCodes.IntegerLiteralUnsupportedByTarget);
        notes.ShouldNotContain("emitter bug");
    }
}
