using System.Reflection;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Proposal P26, defect D2: a condition that is not a plain Bool used to validate and then emit C# that
/// did not compile. Every condition position now requires a Bool (<c>KOI0228</c>), and an optional Bool
/// is never a condition, even after an <c>isPresent</c> test: the model says what an absent value means,
/// with <c>== true</c>, <c>!= false</c> or <c>?? false</c>, which compile and behave as written.
/// </summary>
public class ConditionNotBoolTests
{
    private static string Model(string entity, string value = "", string context = "") => string.Join("\n",
        "context Pricing {",
        "  enum Stage { Draft, Final }",
        "",
        "  value Price {",
        "    amount: Decimal",
        "    flag: Bool?",
        value,
        "  }",
        "",
        "  service Rules {",
        "    operation maybe(o: Bool?): Bool? = o",
        "  }",
        "",
        "  aggregate Quotes root Quote {",
        "    value Line {",
        "      qty: Int",
        "      taxable: Bool?",
        "    }",
        "",
        "    event Moved {",
        "      b: Bool",
        "    }",
        "",
        "    entity Quote identified by QuoteId {",
        "      approved: Bool?",
        "      other: Bool?",
        "      urgent: Bool",
        "      count: Int",
        "      label: String",
        "      stage: Stage",
        "      price: Price",
        "      lines: List<Line>",
        entity,
        "    }",
        "  }",
        context,
        "}",
        "");

    private static CompileResult Compile(string source, bool application = false)
    {
        var options = application
            ? CSharpEmitterOptions.Empty with { Layers = new HashSet<CSharpLayer> { CSharpLayer.Domain, CSharpLayer.Application } }
            : CSharpEmitterOptions.Empty;
        return new KoineCompiler().Compile([new SourceFile("pricing.koi", source)], new CSharpEmitter(options));
    }

    private static List<Diagnostic> Errors(CompileResult result) =>
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();

    private static Diagnostic TheRefusal(CompileResult result)
    {
        List<Diagnostic> errors = Errors(result);
        errors.ShouldHaveSingleItem(string.Join("\n", errors));
        return errors[0];
    }

    private static string Command(string body, string parameters = "") =>
        $"      command go({parameters}) {{\n{body}\n      }}";

    // ---- What is refused ----

    public static TheoryData<string> RefusedInTheEntity => new()
    {
        // requires, plain and in a factory
        Command("        requires approved \"must be approved\"\n        count -> 1"),
        Command("        requires count \"count\"\n        count -> 1"),
        Command("        requires label \"label\"\n        count -> 1"),
        Command("        requires 5 \"five\"\n        count -> 1"),
        Command("        requires ok \"ok\"\n        count -> 1", "ok: Bool?"),
        Command("        requires count > 0 when approved \"guarded\"\n        count -> 1"),
        Command("        requires approved when urgent \"rule body\"\n        count -> 1"),
        Command("        requires price.flag \"a value's field\"\n        count -> 1"),
        Command("        requires Rules.maybe(approved) \"an operation's result\"\n        count -> 1"),
        "      create open(o: Bool?) {\n        requires o \"o\"\n      }",
        // invariant
        "      invariant approved \"must be approved\"",
        "      invariant count \"count\"",
        // members
        "      inverted: Bool = !approved",
        "      both: Bool = approved && urgent",
        "      both: Bool = urgent && approved",
        "      either: Bool = approved || urgent",
        "      both: Bool = count && urgent",
        "      pick: Int = if approved then 1 else 2",
        "      pick: Int = if count then 1 else 2",
        "      pick: Int = if (if urgent then approved else true) then 1 else 2",
        "      pick: Int = if approved ?? other then 1 else 2",
        "      guarded: Int? = count when approved",
        "      named: Bool = let a = approved in a && urgent",
        // an isPresent test does not make an optional Bool a condition
        "      ready: Bool = approved.isPresent && approved",
        "      ready: Bool = !approved.isPresent || approved",
        "      pick: Int = if approved.isPresent then (if approved then 1 else 2) else 0",
        // predicates
        "      all: Bool = lines.all(l => l.taxable)",
        "      any: Bool = lines.any(l => l.qty)",
        "      none: Bool = lines.none(l => l.taxable)",
        "      all: Bool = lines.all(l => l.taxable.isPresent && l.taxable)",
        "      total: Int = lines.sum(l => (l.qty when l.taxable) ?? 0)",
        // inside a command: an assignment and an emit
        Command("        count -> if approved then 1 else 2"),
        Command("        count -> 1\n        emit Moved(b: approved && urgent)"),
    };

    [Theory]
    [MemberData(nameof(RefusedInTheEntity))]
    public void A_condition_that_is_not_a_plain_Bool_is_refused_in_the_entity(string member)
    {
        Diagnostic error = TheRefusal(Compile(Model(member)));

        error.Code.ShouldBeOneOf(DiagnosticCodes.ConditionNotBool, DiagnosticCodes.UnaryOperandTypeMismatch);
    }

    public static TheoryData<string, string, string> RefusedElsewhere => new()
    {
        // a value object's own invariant and member
        { "", "    invariant flag \"flag\"", "" },
        { "", "    off: Bool = !flag", "" },
        // a service operation's body
        { "", "", "  service Checks {\n    operation both(a: Bool?, b: Bool): Bool = a && b\n  }" },
        // a states rule's guard
        { "      states stage {\n        Draft -> Final when approved\n      }", "", "" },
    };

    [Theory]
    [MemberData(nameof(RefusedElsewhere))]
    public void A_condition_that_is_not_a_plain_Bool_is_refused_elsewhere(string entity, string value, string context)
    {
        Diagnostic error = TheRefusal(Compile(Model(entity, value, context)));

        error.Code.ShouldBeOneOf(DiagnosticCodes.ConditionNotBool, DiagnosticCodes.UnaryOperandTypeMismatch);
    }

    [Fact]
    public void An_optional_Bool_condition_says_what_to_write_instead()
    {
        Diagnostic error = TheRefusal(Compile(Model("      invariant approved \"must be approved\"")));

        error.Code.ShouldBe(DiagnosticCodes.ConditionNotBool);
        error.Message.ShouldContain("approved == true");
        error.Message.ShouldContain("approved != false");
        error.Message.ShouldContain("approved ?? false");
    }

    [Theory]
    [InlineData("      pick: Int = if (if urgent then approved else other) then 1 else 2", "(if urgent then approved else other)")]
    [InlineData("      pick: Int = if approved ?? other then 1 else 2", "(approved ?? other)")]
    [InlineData("      pick: Int = if price.flag then 1 else 2", "price.flag")]
    public void The_suggestion_for_a_compound_condition_is_parenthesised_and_compiles(string member, string operand)
    {
        Diagnostic error = TheRefusal(Compile(Model(member)));
        error.Message.ShouldContain($"'{operand} == true'");

        string condition = member[(member.IndexOf("if ", StringComparison.Ordinal) + 3)..member.LastIndexOf(" then 1", StringComparison.Ordinal)];
        CompileResult fixedModel = Compile(Model(member.Replace(condition, $"{operand} == true", StringComparison.Ordinal)));
        fixedModel.Success.ShouldBeTrue(string.Join("\n", fixedModel.Diagnostics));
        TestSupport.Compile(fixedModel.Files).Errors.ShouldBeEmpty();
    }

    [Fact]
    public void A_non_Bool_condition_names_its_type()
    {
        Diagnostic error = TheRefusal(Compile(Model("      invariant count \"count\"")));

        error.Code.ShouldBe(DiagnosticCodes.ConditionNotBool);
        error.Message.ShouldContain("'Int'");
    }

    [Fact]
    public void A_non_Bool_under_not_keeps_its_existing_code()
    {
        Diagnostic error = TheRefusal(Compile(Model("      inverted: Bool = !count")));

        error.Code.ShouldBe(DiagnosticCodes.UnaryOperandTypeMismatch);
    }

    [Fact]
    public void A_spec_that_is_not_a_Bool_keeps_its_existing_code()
    {
        CompileResult result = Compile(Model("", context: "  spec Big on Quote = count"));

        TheRefusal(result).Code.ShouldBe(DiagnosticCodes.SpecNotBoolean);
    }

    [Fact]
    public void A_spec_on_an_optional_Bool_is_refused()
    {
        CompileResult result = Compile(Model("", context: "  spec IsApproved on Quote = approved"));

        TheRefusal(result).Code.ShouldBe(DiagnosticCodes.ConditionNotBool);
    }

    [Fact]
    public void The_refusal_points_at_the_condition()
    {
        Diagnostic error = TheRefusal(Compile(Model("      both: Bool = urgent && approved")));

        error.Line.ShouldBe(33);
        error.Column.ShouldBe(30);
    }

    [Fact]
    public void Every_bad_condition_is_reported_once()
    {
        CompileResult result = Compile(Model(string.Join("\n",
            "      both: Bool = approved && approved",
            "      invariant approved \"a\"")));

        Errors(result).Count(d => d.Code == DiagnosticCodes.ConditionNotBool).ShouldBe(3);
    }

    [Fact]
    public void A_conditional_assignment_keeps_its_own_code()
    {
        CompileResult result = Compile(Model(Command("        count -> 1 when approved")));

        TheRefusal(result).Code.ShouldBe(DiagnosticCodes.AssignmentConditionNotBoolean);
    }

    [Fact]
    public void An_unknown_name_in_a_condition_is_reported_once()
    {
        CompileResult result = Compile(Model("      invariant nothing \"n\""));

        TheRefusal(result).Code.ShouldBe(DiagnosticCodes.UnknownField);
    }

    // ---- What is accepted, and how it behaves ----

    [Theory]
    [InlineData("      ok: Bool = approved == true")]
    [InlineData("      ok: Bool = approved != false")]
    [InlineData("      ok: Bool = approved ?? false")]
    [InlineData("      ok: Bool = (approved ?? other) == true")]
    [InlineData("      ok: Bool = approved == true && urgent")]
    [InlineData("      ok: Bool = !(approved == true)")]
    [InlineData("      ok: Int = if approved ?? false then 1 else 2")]
    [InlineData("      ok: Bool = lines.all(l => l.taxable == true)")]
    [InlineData("      ok: Bool = lines.any(l => l.taxable ?? false)")]
    [InlineData("      ok: Bool = urgent && count > 0")]
    [InlineData("      ok: Bool? = approved")]
    [InlineData("      invariant approved != false \"not refused\"")]
    [InlineData("      states stage {\n        Draft -> Final when approved == true\n      }")]
    public void A_plain_Bool_condition_compiles(string member)
    {
        CompileResult result = Compile(Model(member));

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        TestSupport.Compile(result.Files).Errors.ShouldBeEmpty();
    }

    [Fact]
    public void A_requires_on_a_parameter_compiles_with_its_request_validator()
    {
        CompileResult result = Compile(
            Model(Command("        requires ok == true \"ok\"\n        count -> 1", "ok: Bool?")), application: true);

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        result.Files.ShouldContain(f => f.Contents.Contains("Ok == true"));
    }

    private static Type CompiledQuote(string members)
    {
        CompileResult result = Compile(Model(members));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        var (assembly, errors) = TestSupport.Compile(result.Files);
        errors.ShouldBeEmpty();
        return assembly!.GetTypes().Single(t => t.Name == "Quote");
    }

    private static object NewQuote(Type quote, bool? approved)
    {
        ConstructorInfo ctor = quote.GetConstructors(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
            .Single(c => c.GetParameters().Length > 0);
        object?[] args = ctor.GetParameters().Select(p => p.Name switch
        {
            "approved" => (object?)approved,
            "urgent" => true,
            "count" => 1,
            "label" => "x",
            _ when p.ParameterType.IsInterface =>
                Activator.CreateInstance(typeof(List<>).MakeGenericType(p.ParameterType.GetGenericArguments())),
            _ when p.ParameterType.IsEnum => Enum.GetValues(p.ParameterType).GetValue(0),
            "stage" => (object?)p.ParameterType.GetField("Draft")?.GetValue(null)
                ?? p.ParameterType.GetProperty("Draft")!.GetValue(null),
            _ when p.ParameterType.IsValueType => Activator.CreateInstance(p.ParameterType),
            _ => p.ParameterType.GetConstructors().FirstOrDefault(c => c.GetParameters().Length == 2) is { } vo
                ? vo.Invoke([0m, null])
                : Activator.CreateInstance(p.ParameterType, Guid.NewGuid()),
        }).ToArray();
        return ctor.Invoke(args);
    }

    [Theory]
    [InlineData(null, false, true, false)]
    [InlineData(true, true, true, true)]
    [InlineData(false, false, false, false)]
    public void Each_form_says_what_an_absent_Bool_means(bool? approved, bool isTrue, bool notFalse, bool orFalse)
    {
        Type quote = CompiledQuote(string.Join("\n",
            "      isTrue: Bool = approved == true",
            "      notFalse: Bool = approved != false",
            "      orFalse: Bool = approved ?? false"));

        object instance = NewQuote(quote, approved);
        quote.GetProperty("IsTrue")!.GetValue(instance).ShouldBe(isTrue);
        quote.GetProperty("NotFalse")!.GetValue(instance).ShouldBe(notFalse);
        quote.GetProperty("OrFalse")!.GetValue(instance).ShouldBe(orFalse);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public void A_requires_that_needs_a_real_yes_admits_only_true(bool? approved, bool admitted)
    {
        Type quote = CompiledQuote(Command("        requires approved == true \"must be approved\"\n        count -> 2"));

        object instance = NewQuote(quote, approved);
        Exception? thrown = null;
        try
        {
            quote.GetMethod("Go")!.Invoke(instance, []);
        }
        catch (TargetInvocationException e)
        {
            thrown = e.InnerException;
        }

        (thrown is null).ShouldBe(admitted);
    }
}
