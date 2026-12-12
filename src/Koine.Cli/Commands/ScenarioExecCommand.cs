using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;
using Koine.Execution;
using Spectre.Console.Cli;

namespace Koine.Cli.Commands;

/// <summary>
/// The sandbox child of the executed scenario runner (issue #236, ADR 0011) — HIDDEN, because it is a
/// protocol endpoint spoken by <see cref="ScenarioExecutionHost"/>, not a command a human runs.
///
/// <para>It reads one JSON request on stdin (the model's <c>.koi</c> sources plus target / operation /
/// given / args), parses, emits, Roslyn-compiles and EXECUTES the model's C# here — in this disposable
/// process rather than in the editor backend — and writes the resulting <c>ScenarioResult</c> tree to
/// stdout.</para>
///
/// <para>It always exits <c>0</c>: every failure, including one it cannot attribute, is reported inside
/// the tree as <c>ok: false</c> plus a note. A non-zero exit would only tell the host that something
/// went wrong without telling the user what.</para>
/// </summary>
internal sealed class ScenarioExecCommand : Command<ScenarioExecCommand.Settings>
{
    internal sealed class Settings : CommandSettings;

    public override int Execute(CommandContext context, Settings settings, CancellationToken cancellationToken)
    {
        // Read/write the pipes with an explicit UTF-8 encoding rather than through Console's ambient
        // one: the result tree carries non-ASCII markers (∅, ⚠, …) that a console code page would mangle.
        var encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        string request;
        using (var input = new StreamReader(Console.OpenStandardInput(), encoding))
        {
            request = input.ReadToEnd();
        }

        using var output = new StreamWriter(Console.OpenStandardOutput(), encoding) { AutoFlush = false };
        output.Write(ScenarioService.WriteJson(RunScenario(request)));
        output.Flush();
        return 0;
    }

    /// <summary>Runs the request and shapes the outcome. Never throws — the host is waiting on a tree.</summary>
    internal static IReadOnlyDictionary<string, object?> RunScenario(string request)
    {
        ScenarioExecRequest parsed;
        try
        {
            parsed = ScenarioExecutionProtocol.ReadRequest(request);
        }
        catch (Exception ex)
        {
            return Failed("", "", $"The scenario request could not be read: {ex.Message}");
        }

        try
        {
            // The scenario runs the model's C#, so the model is checked as `koine build --target csharp`
            // checks it: syntax, semantics and the C# target's refusals (P27, D10). Parsing alone let a
            // model the build refuses reach the C# compiler, and its errors were then reported as an
            // emitter bug. The target check reads what semantic validation noted, so both must run. The
            // check emits nothing: the executor emits the model itself, once.
            var compilation = KoineCompilation.Create(parsed.Sources);
            var errors = new KoineCompiler()
                .Check(compilation, new CSharpEmitter(), DiagnosticFilterOptions.None, EmitterOptions.Empty)
                .Where(d => d.Severity == DiagnosticSeverity.Error)
                .ToList();
            if (compilation.Model is not { } model || errors.Count > 0)
            {
                return ScenarioService.Error(parsed.Target, parsed.Operation,
                    ModelErrorsNotes(parsed.Operation, errors), ScenarioService.ExecutedMode);
            }

            IReadOnlyDictionary<string, string> sourcesByFile =
                parsed.Sources.ToDictionary(s => s.Path, s => s.Source, StringComparer.Ordinal);
            return ScenarioService.Shape(
                ScenarioExecutor.Run(new SemanticModel(model), parsed.ToScenario(), sourcesByFile),
                ScenarioService.ExecutedMode);
        }
        catch (OutOfMemoryException) when (ScenarioSandbox.HeapCeilingNote() is not null)
        {
            // The sandbox's memory ceiling (issue #1759) reached OUTSIDE the executor — parsing a
            // pathological model, say. The executor catches its own (it wraps both the emit/compile step
            // and the reflective invoke, so an OOM in there never reaches here) and reports the ceiling
            // itself; this is the backstop for everything else in this method.
            return Failed(parsed.Target, parsed.Operation, ScenarioSandbox.HeapCeilingNote()!);
        }
        catch (Exception ex)
        {
            return Failed(parsed.Target, parsed.Operation, $"The scenario could not be run: {ex.Message}");
        }
    }

    /// <summary>
    /// The notes for a model the C# build refuses: a first note saying the operation was not run, then
    /// one note per error, each with its file, position and code, so the scenario says what to fix
    /// rather than that something failed.
    /// </summary>
    private static IReadOnlyList<string> ModelErrorsNotes(string operation, IReadOnlyList<Diagnostic> errors) =>
        [
            $"The model has errors, so '{operation}' was not run.",
            .. errors.Select(e => (e.File is { } file ? $"{file}:" : "") + e),
        ];

    /// <summary>A not-ok tree from this process. Everything the child answers is EXECUTED-mode — that is
    /// the only engine it runs — including the failures, so the caller is never told an answer was
    /// interpreted when nothing interpreted it.</summary>
    private static IReadOnlyDictionary<string, object?> Failed(string target, string operation, string note) =>
        ScenarioService.Error(target, operation, note, ScenarioService.ExecutedMode);
}
