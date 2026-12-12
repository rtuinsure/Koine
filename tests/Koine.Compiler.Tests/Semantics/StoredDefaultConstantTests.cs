using System.Reflection;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// P30, defect D14: a stored default of a scalar type is written by the C# target as a constructor
/// parameter's default value, which must be a constant (<c>CS1736</c>). A scalar stored default that is
/// not a constant is refused on every target (<c>KOI0302</c>). Enum- and value-object-typed stored
/// defaults are filled in by the constructor body and are not restricted; a derived member, which reads
/// a sibling, is not a stored default.
/// </summary>
public class StoredDefaultConstantTests
{
    private static readonly EmitterRegistry Registry = new(BuiltInEmitterProviders.All);

    private static CompileResult CompileFor(string target, string source)
    {
        Registry.TryCreate(target, EmitterOptions.Empty, out var emitter).ShouldBeTrue();
        return new KoineCompiler().Compile([new SourceFile("shop.koi", source)], emitter!);
    }

    private static List<Diagnostic> Errors(CompileResult result) =>
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();

    private static void ShouldCompile(CompileResult result)
    {
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        TestSupport.Compile(result.Files).Errors.ShouldBeEmpty();
    }

    // The member under test is always on the third line of its declaration's body: `q` precedes it.
    public static readonly (string Name, string Model)[] Places =
    [
        ("entity", "context Shop {\n  enum Status { Draft, Active }\n  aggregate Things root Thing {\n    entity Thing identified by ThingId {\n      q: Int\n      MEMBER\n    }\n  }\n}\n"),
        ("value object", "context Shop {\n  enum Status { Draft, Active }\n  value V {\n    q: Int\n    MEMBER\n  }\n}\n"),
        ("domain event", "context Shop {\n  enum Status { Draft, Active }\n  aggregate Things root Thing {\n    event Seen {\n      q: Int\n      MEMBER\n    }\n    entity Thing identified by ThingId {\n      q: Int\n      command go() {\n        q -> 1\n      }\n    }\n  }\n}\n"),
        ("integration event", "context Shop {\n  enum Status { Draft, Active }\n  integration event Out {\n    q: Int\n    MEMBER\n  }\n  publishes Out\n}\n"),
        ("shared-kernel type", "context Shop {\n  enum Status { Draft, Active }\n  value Money {\n    q: Int\n    MEMBER\n  }\n}\ncontext Billing {\n  value Line { price: Money }\n}\ncontextmap {\n  Shop <-> Billing: shared-kernel { Money }\n}\n"),
    ];

    public static readonly string[] NotConstant =
    [
        "lt: Int = let k = 2 in k * 3",
        "g: Int? = 5 when true",
        "c: Int = (5 when true) ?? 3",
        "l: Int = \"abc\".length",
        "u: String = \"abc\".upper",
        "m: Bool = \"a\" matches /a/",
        "e: Bool = Draft == Active",
        "e2: Int = if Draft == Active then 1 else 2",
        "s: String = \"a\" + 1",
        "b: Bool = 3.min(4) > 2",
    ];

    public static TheoryData<string, string, string> NotConstantEverywhere()
    {
        var data = new TheoryData<string, string, string>();
        foreach (var (name, model) in Places)
        {
            foreach (var member in NotConstant)
            {
                data.Add(name, model, member);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(NotConstantEverywhere))]
    public void A_scalar_stored_default_that_is_not_a_constant_is_refused(string place, string model, string member)
    {
        var source = model.Replace("MEMBER", member);
        CompileResult result = CompileFor("csharp", source);
        Diagnostic error = Errors(result).ShouldHaveSingleItem(place + ": " + string.Join("\n", result.Diagnostics));
        error.Code.ShouldBe(DiagnosticCodes.StoredDefaultNotConstant);
        var line = source.Split('\n').ToList().FindIndex(l => l.Contains(member)) + 1;
        error.Line.ShouldBe(line);
        error.Column.ShouldBe(source.Split('\n')[line - 1].IndexOf(member.Split(" = ", 2)[1], StringComparison.Ordinal) + 1);
        error.Message.ShouldContain($"the default of '{member.Split(':')[0]}' is not a constant");
        error.Message.ShouldContain("write the value itself");
    }

    [Theory]
    [InlineData("typescript")]
    [InlineData("python")]
    [InlineData("php")]
    [InlineData("java")]
    [InlineData("kotlin")]
    [InlineData("rust")]
    public void Every_target_refuses_it(string target)
    {
        var source = Places[0].Model.Replace("MEMBER", "lt: Int = let k = 2 in k * 3\n      sl: Int = \"abc\".length");
        CompileResult result = CompileFor(target, source);
        result.Success.ShouldBeFalse();
        Errors(result).Select(d => d.Code).ShouldBe([DiagnosticCodes.StoredDefaultNotConstant, DiagnosticCodes.StoredDefaultNotConstant]);
    }

    [Theory]
    [InlineData("a1: Int = 5", "A1", 5)]
    [InlineData("a2: Int = -5", "A2", -5)]
    [InlineData("a3: Decimal = 1.5", "A3", "1.5")]
    [InlineData("a4: String = \"x\"", "A4", "x")]
    [InlineData("a5: Bool = true", "A5", true)]
    [InlineData("a7: Int = 2 * 3", "A7", 6)]
    [InlineData("a8: Decimal = 17.5%", "A8", "0.175")]
    [InlineData("a9: Int = if true then 1 else 2", "A9", 1)]
    [InlineData("b3: Int = (0 - 5).abs", "B3", 5)]
    [InlineData("b4: Decimal = 2.567.round(2)", "B4", "2.57")]
    [InlineData("b5: Int = 3.min(4)", "B5", 3)]
    [InlineData("c4: Int = 3.clamp(1, 2)", "C4", 2)]
    [InlineData("b6: String = \"a\" + \"b\"", "B6", "ab")]
    [InlineData("b8: Decimal = 5 / 2", "B8", "2")]
    [InlineData("b9: Bool = !(1 > 2) && true || false", "B9", true)]
    [InlineData("c3: Bool = \"a\" == \"b\"", "C3", false)]
    [InlineData("c6: String = if true then \"a\" else \"b\"", "C6", "a")]
    [InlineData("c7: Int? = 5", "C7", 5)]
    [InlineData("c8: String = \"on: \" + true", "C8", "on: true")]
    public void A_constant_stored_default_is_accepted_compiles_and_keeps_its_value(string member, string property, object expected)
    {
        var source = $"context Shop {{\n  value V {{\n    q: Int\n    {member}\n  }}\n}}\n";
        CompileResult result = CompileFor("csharp", source);
        ShouldCompile(result);

        var (assembly, _) = TestSupport.Compile(result.Files);
        Type v = assembly!.GetTypes().Single(t => t.Name == "V");
        ConstructorInfo ctor = v.GetConstructors().Single(c => c.GetParameters().Length == 2);
        object instance = ctor.Invoke(BindingFlags.OptionalParamBinding, null, [1, Type.Missing], null);
        object? actual = v.GetProperty(property)!.GetValue(instance);
        var want = expected is string text && actual is decimal
            ? decimal.Parse(text, System.Globalization.CultureInfo.InvariantCulture)
            : expected;
        actual.ShouldBe(want);
    }

    [Theory]
    [InlineData("s1: Status = Status.Active")]
    [InlineData("s2: Status = let x = Active in x")]
    [InlineData("s3: Status = if 1 > 2 then Draft else Active")]
    [InlineData("s4: Status? = Active when true")]
    public void An_enum_typed_stored_default_is_not_restricted(string member)
    {
        var source = Places[0].Model.Replace("MEMBER", member);
        foreach (string target in new[] { "csharp", "typescript", "python", "php", "java", "kotlin", "rust" })
        {
            CompileResult result = CompileFor(target, source);
            result.Diagnostics.ShouldNotContain(d => d.Code == DiagnosticCodes.StoredDefaultNotConstant, target);
            if (target == "csharp")
            {
                ShouldCompile(result);
            }
        }
    }

    [Theory]
    [InlineData("Int", true)]
    [InlineData("Decimal", true)]
    [InlineData("String", true)]
    [InlineData("Bool", true)]
    [InlineData("Instant", true)]
    [InlineData("Price", false)]
    [InlineData("Status", false)]
    [InlineData("ThingId", false)]
    [InlineData("List", false)]
    public void Only_a_scalar_typed_stored_default_is_restricted(string type, bool restricted)
    {
        // A value object or an enum default is filled in by the C# constructor body, not written as a
        // parameter default, so it is not judged (a value object default that reads no sibling cannot be
        // written today; the rule is shown on the type).
        const string source = """
            context Shop {
              enum Status { Draft, Active }
              value Price {
                amount: Decimal
              }
              aggregate Things root Thing {
                entity Thing identified by ThingId {
                  q: Int
                }
              }
            }
            """;
        var compilation = KoineCompilation.Create([new SourceFile("shop.koi", source)]);
        new KoineCompiler().DiagnoseWorkspace(compilation);
        var index = compilation.SemanticModel.Index;
        var typeRef = type == "List" ? new Ast.TypeRef("List", new Ast.TypeRef("Int")) : new Ast.TypeRef(type);
        Semantics.StoredDefaultConstant.AppliesTo(typeRef, index, "Shop").ShouldBe(restricted);
        Semantics.StoredDefaultConstant.AppliesTo(typeRef with { IsOptional = true }, index, "Shop").ShouldBe(restricted);
    }

    [Theory]
    [InlineData("d1: Int = let k = q in k * 3")]
    [InlineData("d2: Int = q + \"abc\".length")]
    [InlineData("d3: Bool = q > 0 && Draft == Active")]
    [InlineData("d4: Int = (q when q > 0) ?? 3")]
    public void A_derived_member_is_not_a_stored_default(string member)
    {
        var source = Places[0].Model.Replace("MEMBER", member);
        CompileResult result = CompileFor("csharp", source);
        result.Diagnostics.ShouldNotContain(d => d.Code == DiagnosticCodes.StoredDefaultNotConstant);
        ShouldCompile(result);
    }

    [Theory]
    [InlineData("t: Instant = now", DiagnosticCodes.NowAsStoredDefault)]
    [InlineData("f: Decimal = Rates.fee()", DiagnosticCodes.InvalidOperationCall)]
    [InlineData("z: Int = 1 / 0", DiagnosticCodes.DivisionByZeroInConstantDefault)]
    [InlineData("w: Int = \"x\"", DiagnosticCodes.MemberInitializerTypeMismatch)]
    public void A_default_already_refused_keeps_only_its_own_code(string member, string code)
    {
        var source = "context Shop {\n  service Rates {\n    operation fee(): Decimal = 1.5\n  }\n  value V {\n    q: Int\n    " + member + "\n  }\n}\n";
        CompileResult result = CompileFor("csharp", source);
        Errors(result).Select(d => d.Code).ShouldBe([code], string.Join("\n", result.Diagnostics));
    }
}
