using Koine.Compiler.Diagnostics;
using Koine.Compiler.Formatting;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Proposal P27, defect D9: a context <c>version</c>, an <c>@since</c> or a <c>@deprecated</c> that the
/// model builder could not read was dropped in silence, so the model said something Koine did not
/// honour. Each is now an error (<c>KOI1502</c>) at the number or the annotation.
/// </summary>
public class UnreadableAnnotationTests
{
    private static IReadOnlyList<Diagnostic> Diagnose(string source) => new KoineCompiler().Diagnose(source);

    private static List<Diagnostic> Unreadable(IReadOnlyList<Diagnostic> diagnostics) =>
        diagnostics.Where(d => d.Code == DiagnosticCodes.UnreadableEvolutionAnnotation).ToList();

    /// <summary>A context with one of each declaration an evolution annotation can stand on.</summary>
    private static string Sales(string version, Func<string, string> at) => string.Join("\n",
        $"context Sales{version} {{",
        "  enum OrderStatus { Draft, Placed }",
        "  enum MassUnit { Gram, Kilogram }",
        $"  {at("enum")}enum Tier {{ Gold, Basic }}",
        $"  {at("value")}value Money {{",
        "    amount: Decimal",
        $"    {at("member")}bonus: Decimal",
        "  }",
        $"  {at("quantity")}quantity Weight {{",
        "    amount: Decimal",
        "    unit: MassUnit",
        "  }",
        $"  {at("integration")}integration event Shipped {{",
        "    orderId: String",
        "  }",
        $"  {at("aggregate")}aggregate Sales root Order {{",
        $"    {at("event")}event Placed {{",
        "      n: Int",
        "    }",
        $"    {at("entity")}entity Order identified by OrderId {{",
        "      status: OrderStatus = Draft",
        "    }",
        "  }",
        "  readmodel OrderSummary from Order {",
        "    id",
        "    status",
        "  }",
        $"  {at("query")}query OrderById(id: OrderId): OrderSummary",
        "}",
        "");

    public static TheoryData<string> Places => new()
    {
        "enum", "value", "member", "quantity", "integration", "aggregate", "event", "entity", "query",
    };

    [Theory]
    [MemberData(nameof(Places))]
    public void A_since_too_large_for_an_Int_is_refused_at_the_number(string place)
    {
        var source = Sales("", p => p == place ? "@since(3000000002) " : "");
        var diagnostics = Diagnose(source);

        Diagnostic error = Unreadable(diagnostics).ShouldHaveSingleItem(string.Join("\n", diagnostics));
        error.Severity.ShouldBe(DiagnosticSeverity.Error);
        error.Message.ShouldContain("@since(3000000002) is too large");
        int line = source.Split('\n').ToList().FindIndex(l => l.Contains("@since")) + 1;
        error.Line.ShouldBe(line);
        error.Column.ShouldBe(source.Split('\n')[line - 1].IndexOf("3000000002", StringComparison.Ordinal) + 1);
    }

    [Theory]
    [InlineData("@since(\"4\") ", "@since takes one whole number")]
    [InlineData("@since ", "@since takes one whole number")]
    [InlineData("@deprecated(7) ", "@deprecated takes one string")]
    [InlineData("@deprecated ", "@deprecated takes one string")]
    public void An_annotation_with_the_wrong_argument_is_refused_at_the_annotation(string annotation, string message)
    {
        var source = Sales("", p => p == "member" ? annotation : "");
        var diagnostics = Diagnose(source);

        Diagnostic error = Unreadable(diagnostics).ShouldHaveSingleItem(string.Join("\n", diagnostics));
        error.Message.ShouldContain(message);
        int line = source.Split('\n').ToList().FindIndex(l => l.Contains('@')) + 1;
        error.Line.ShouldBe(line);
        error.Column.ShouldBe(source.Split('\n')[line - 1].IndexOf('@') + 1);
    }

    [Fact]
    public void A_context_version_too_large_for_an_Int_is_refused_at_the_number()
    {
        var diagnostics = Diagnose(Sales(" version 3000000000", _ => ""));

        Diagnostic error = Unreadable(diagnostics).ShouldHaveSingleItem(string.Join("\n", diagnostics));
        error.Message.ShouldContain("'3000000000' is too large");
        error.Line.ShouldBe(1);
        error.Column.ShouldBe("context Sales version ".Length + 1);
    }

    [Fact]
    public void Every_unreadable_annotation_is_reported_whether_or_not_the_context_is_versioned()
    {
        var unversioned = Diagnose(Sales("", p => p is "member" or "entity" ? "@since(3000000002) " : ""));
        var tooLarge = Diagnose(Sales(" version 3000000000", p => p is "member" ? "@since(3000000002) " : ""));

        Unreadable(unversioned).Count.ShouldBe(2);
        Unreadable(tooLarge).Count.ShouldBe(2);
    }

    private const string FirstPart = "context Sales {\n  value A {\n    x: Int\n  }\n}\n";

    private const string SecondPart =
        "context Sales version 3000000000 {\n"
        + "  @since(3000000001)\n"
        + "  value B {\n"
        + "    @since(\"4\") y: Int\n"
        + "    @deprecated(7) z: Int\n"
        + "  }\n"
        + "}\n";

    [Fact]
    public void A_context_declared_twice_in_one_file_reports_every_part()
    {
        // The parts of a context are merged into one; the second part's unreadable annotations used to
        // be lost in the merge.
        var errors = Unreadable(Diagnose(FirstPart + SecondPart));

        errors.Count.ShouldBe(4, string.Join("\n", errors));
        errors.Select(e => e.Line).OrderBy(l => l).ShouldBe([6, 7, 9, 10]);
    }

    [Fact]
    public void A_context_split_over_two_files_reports_every_part()
    {
        var diagnostics = new KoineCompiler().DiagnoseWorkspace(
            [new SourceFile("a.koi", FirstPart), new SourceFile("b.koi", SecondPart)]);
        var errors = Unreadable(diagnostics);

        errors.Count.ShouldBe(4, string.Join("\n", diagnostics));
        errors.ShouldAllBe(e => e.File == "b.koi");
    }

    [Fact]
    public void A_context_split_over_two_files_blocks_the_build()
    {
        var result = new KoineCompiler().Compile(
            [new SourceFile("a.koi", FirstPart), new SourceFile("b.koi", SecondPart)], new CSharpEmitter());

        result.Success.ShouldBeFalse();
        result.Files.ShouldBeEmpty();
    }

    [Fact]
    public void The_largest_Int_is_still_a_version()
    {
        var diagnostics = Diagnose(Sales(" version 2147483647", p => p == "member" ? "@since(2147483647) " : ""));

        diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public void A_readable_since_above_the_version_still_warns_and_does_not_also_error()
    {
        var diagnostics = Diagnose(Sales(" version 2", p => p == "member" ? "@since(5) " : ""));

        Unreadable(diagnostics).ShouldBeEmpty();
        diagnostics.ShouldContain(d => d.Code == DiagnosticCodes.AnnotationVersionAboveContext);
    }

    [Theory]
    [InlineData("@since(3000000002)")]
    [InlineData("@since(\"4\")")]
    [InlineData("@deprecated(7)")]
    public void An_unreadable_annotation_on_a_command_keeps_only_its_own_refusal(string annotation)
    {
        var source = string.Join("\n",
            "context Sales {",
            "  aggregate Sales root Order {",
            "    entity Order identified by OrderId {",
            "      n: Int",
            $"      {annotation}",
            "      command bump() {",
            "        n -> n + 1",
            "      }",
            "    }",
            "  }",
            "}",
            "");
        var diagnostics = Diagnose(source);

        Unreadable(diagnostics).ShouldBeEmpty();
        diagnostics.ShouldContain(d => d.Code == DiagnosticCodes.VersionAnnotationOnCommand);
    }

    [Fact]
    public void An_unreadable_annotation_blocks_the_build()
    {
        CompileResult result = new KoineCompiler().Compile(Sales(" version 3000000000", _ => ""), new CSharpEmitter());

        result.Success.ShouldBeFalse();
        result.Files.ShouldBeEmpty();
    }

    [Fact]
    public void The_formatter_keeps_an_unreadable_version_as_written()
    {
        var source = Sales(" version 3000000000", p => p == "member" ? "@since(3000000002) " : "");

        string text = new KoineFormatter().Format(source).Text;

        text.ShouldContain("version 3000000000");
        text.ShouldContain("@since(3000000002)");
    }
}
