using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// P30, defect D13: two type references are the same type only if they resolve to the same declaration.
/// Context <c>B</c>'s own <c>Money</c> is not <c>A.Money</c>, in every typed position, on every target;
/// a member's type is read in the context that declares its owner, so <c>w.m</c> with <c>w: A.Wallet</c>
/// is <c>A.Money</c>; a factory parameter binds to a field only when their types are the same
/// declaration; and a message that names two same-named types names their contexts.
/// </summary>
public class SameNamedTypeAcrossContextsTests
{
    private static readonly EmitterRegistry Registry = new(BuiltInEmitterProviders.All);

    private static CompileResult CompileFor(string target, string source)
    {
        Registry.TryCreate(target, EmitterOptions.Empty, out var emitter).ShouldBeTrue();
        return new KoineCompiler().Compile([new SourceFile("model.koi", source)], emitter!);
    }

    private static List<Diagnostic> Errors(CompileResult result) =>
        result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();

    private static void ShouldCompile(CompileResult result)
    {
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        TestSupport.Compile(result.Files).Errors.ShouldBeEmpty();
    }

    /// <summary>A kind of declared type that two contexts can both declare: its name and its declaration.</summary>
    public sealed record Kind(string Name, string Type, string Declaration)
    {
        public override string ToString() => Name;
    }

    public static readonly Kind[] Kinds =
    [
        new("value object", "Money", "value Money {\n    amount: Decimal\n  }"),
        new("enum", "Status", "enum Status { Draft, Active }"),
        new("identity", "TagId", "aggregate Tags root Tag {\n    entity Tag identified by TagId {\n      n: Int\n    }\n  }"),
    ];

    /// <summary>
    /// Each position, written in context <c>B</c> with <c>a</c> of <c>A</c>'s type and <c>local</c> of
    /// <c>B</c>'s own: the B-context declarations it needs (X is the type) and the code it is refused with.
    /// </summary>
    public static readonly (string Name, string Body, string Code)[] Positions =
    [
        ("member initializer", "value Holder {\n    a: A.X\n    local: X = a\n  }", DiagnosticCodes.MemberInitializerTypeMismatch),
        ("list member initializer", "value Holder {\n    a: List<A.X>\n    local: List<X> = a\n  }", DiagnosticCodes.MemberInitializerTypeMismatch),
        ("optional member initializer", "value Holder {\n    a: A.X?\n    local: X? = a\n  }", DiagnosticCodes.MemberInitializerTypeMismatch),
        ("command assignment", "aggregate Items root Item {\n    entity Item identified by ItemId {\n      local: X?\n      command go(a: A.X) {\n        local -> a\n      }\n    }\n  }", DiagnosticCodes.TransitionTypeMismatch),
        ("factory initialization", "aggregate Items root Item {\n    entity Item identified by ItemId {\n      local: X\n      create make(a: A.X) {\n        local -> a\n      }\n    }\n  }", DiagnosticCodes.InitializationTypeMismatch),
        ("emit field", "aggregate Items root Item {\n    event Seen {\n      v: X\n    }\n    entity Item identified by ItemId {\n      n: Int\n      command go(a: A.X) {\n        emit Seen(v: a)\n      }\n    }\n  }", DiagnosticCodes.EmitPayloadMismatch),
        ("command result", "aggregate Items root Item {\n    entity Item identified by ItemId {\n      n: Int\n      command go(a: A.X): X {\n        result a\n      }\n    }\n  }", DiagnosticCodes.CommandResultMismatch),
        ("operation body", "service S {\n    operation f(a: A.X): X = a\n  }", DiagnosticCodes.ServiceReturnMismatch),
        ("operation argument", "service S {\n    operation g(v: X): Int = 1\n  }\n  value Holder {\n    a: A.X\n    k: Int = S.g(a)\n  }", DiagnosticCodes.InvalidOperationCall),
        ("use-case binding", "aggregate Items root Item {\n    entity Item identified by ItemId {\n      local: X?\n      command set(v: X) {\n        local -> v\n      }\n    }\n  }\n  service Desk {\n    usecase U(item: ItemId, a: A.X) = Item[item].set(v: a)\n  }", DiagnosticCodes.UseCaseArgType),
        ("policy argument", "aggregate Items root Item {\n    event Seen {\n      a: A.X\n    }\n    entity Item identified by ItemId {\n      local: X?\n      command go(a: A.X) {\n        emit Seen(a: a)\n      }\n      command set(v: X) {\n        local -> v\n      }\n    }\n  }\n  policy Copy when Seen then Items.set(v: a)", DiagnosticCodes.PolicyArgType),
        ("read-model projection", "aggregate Items root Item {\n    entity Item identified by ItemId {\n      a: A.X\n    }\n  }\n  readmodel Row from Item {\n    id\n    v: X = a\n  }", DiagnosticCodes.ReadModelFieldTypeMismatch),
        ("comparison", "value Holder {\n    a: A.X\n    local: X\n    same: Bool = a == local\n  }", DiagnosticCodes.IncomparableTypes),
        ("conditional", "value Holder {\n    a: A.X\n    local: X\n    f: Bool\n    c: X = if f then a else local\n  }", DiagnosticCodes.IncompatibleConditionalBranches),
        ("contains", "value Holder {\n    a: A.X\n    list: List<X>\n    has: Bool = list.contains(a)\n  }", DiagnosticCodes.OperationArgument),
    ];

    private static string Model(Kind kind, string body) =>
        $"context A {{\n  {kind.Declaration}\n}}\ncontext B {{\n  {kind.Declaration}\n  {body.Replace("X", kind.Type, StringComparison.Ordinal)}\n}}\n";

    public static TheoryData<Kind, string, string> Refused()
    {
        var data = new TheoryData<Kind, string, string>();
        foreach (Kind kind in Kinds)
        {
            foreach (var (name, _, _) in Positions)
            {
                data.Add(kind, name, kind.Type);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void Another_contexts_same_named_type_is_refused_in_every_position_on_every_target(Kind kind, string position, string type)
    {
        var (_, body, code) = Positions.Single(p => p.Name == position);
        _ = type;
        var source = Model(kind, body);
        foreach (string target in new[] { "csharp", "typescript", "python", "php", "java", "kotlin", "rust" })
        {
            CompileResult result = CompileFor(target, source);
            Errors(result).Select(d => d.Code).ShouldBe([code], $"{target}\n{source}\n{string.Join("\n", result.Diagnostics)}");
        }
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void The_same_model_with_the_same_declaration_on_both_sides_is_accepted(Kind kind, string position, string type)
    {
        _ = type;
        var (_, body, _) = Positions.Single(p => p.Name == position);
        // `A.X` into `A.X`: the same declaration, written qualified on both sides.
        var same = body.Replace("A.X", "\u0001", StringComparison.Ordinal).Replace("X", "A.X", StringComparison.Ordinal).Replace("\u0001", "A.X", StringComparison.Ordinal);
        var source = Model(kind, same);
        CompileResult result = CompileFor("csharp", source);
        Errors(result).ShouldBeEmpty($"{source}\n{string.Join("\n", result.Diagnostics)}");
    }

    [Theory]
    [InlineData("member initializer", "cannot initialize member 'local' of type 'B.Money' with a value of type 'A.Money'")]
    [InlineData("list member initializer", "cannot initialize member 'local' of type 'List<B.Money>' with a value of type 'List<A.Money>'")]
    [InlineData("optional member initializer", "cannot initialize member 'local' of type 'B.Money?' with a value of type 'A.Money?'")]
    [InlineData("command assignment", "cannot assign a value of type 'A.Money' to field 'local' of type 'B.Money?'")]
    [InlineData("factory initialization", "of type 'B.Money' with a value of type 'A.Money'")]
    [InlineData("emit field", "expects 'B.Money', but got 'A.Money'")]
    [InlineData("command result", "result of type 'A.Money' is not assignable to return type 'B.Money'")]
    [InlineData("operation body", "operation body of type 'A.Money' is not assignable to return type 'B.Money'")]
    [InlineData("operation argument", "is 'A.Money', which is not assignable to 'B.Money'")]
    [InlineData("use-case binding", "argument 'v' expects 'B.Money', but the value is 'A.Money'")]
    [InlineData("policy argument", "argument 'v' expects 'B.Money', but the value is 'A.Money'")]
    [InlineData("read-model projection", "is declared 'B.Money' but projects a 'A.Money'")]
    [InlineData("comparison", "cannot compare 'A.Money' with 'B.Money'")]
    [InlineData("conditional", "conditional branches have incompatible types 'A.Money' and 'B.Money'")]
    [InlineData("contains", "collection 'contains' expects an argument of type 'B.Money', but got 'A.Money'")]
    public void A_message_for_two_same_named_types_names_both_contexts(string position, string message)
    {
        var (_, body, _) = Positions.Single(p => p.Name == position);
        Errors(CompileFor("csharp", Model(Kinds[0], body))).ShouldHaveSingleItem().Message.ShouldContain(message);
    }

    [Fact]
    public void A_message_for_two_differently_named_types_is_unchanged()
    {
        const string source = """
            context B {
              value Money {
                amount: Decimal
              }
              value Other {
                amount: Decimal
              }
              value Holder {
                a: Other
                local: Money = a
              }
            }
            """;
        Errors(CompileFor("csharp", source)).ShouldHaveSingleItem().Message
            .ShouldBe("cannot initialize member 'local' of type 'Money' with a value of type 'Other'");
    }

    // ------------------------------------------------------------------
    // A member's type is read in its owner's context
    // ------------------------------------------------------------------

    private const string Wallets = """
        context A {
          value Money {
            amount: Decimal
          }
          value Wallet {
            m: Money
          }
        }
        context B {
          value Money {
            cents: Int
          }
          value Holder {
            w: A.Wallet
            MEMBER
          }
        }
        """;

    [Theory]
    [InlineData("keep: A.Money = w.m")]
    [InlineData("amt: Decimal = w.m.amount")]
    [InlineData("big: Bool = w.m.amount > 10")]
    [InlineData("same: Bool = w.m == w.m")]
    public void A_member_read_through_another_contexts_type_has_that_contexts_type(string member)
    {
        CompileResult result = CompileFor("csharp", Wallets.Replace("MEMBER", member));
        ShouldCompile(result);
    }

    [Fact]
    public void A_member_read_through_another_contexts_type_is_not_the_reading_contexts_type()
    {
        CompileResult result = CompileFor("csharp", Wallets.Replace("MEMBER", "wrong: Money = w.m"));
        Diagnostic error = Errors(result).ShouldHaveSingleItem();
        error.Code.ShouldBe(DiagnosticCodes.MemberInitializerTypeMismatch);
        error.Message.ShouldBe("cannot initialize member 'wrong' of type 'B.Money' with a value of type 'A.Money'");
    }

    private const string Holdings = """
        context A {
          enum Status { Draft, Active }
          aggregate Things root Thing {
            entity Thing identified by ThingId {
              n: Int
            }
          }
          value Wallet {
            s: Status
            t: ThingId
            ts: List<ThingId>
          }
        }
        context B {
          enum Status { Draft, Active }
          aggregate Things root Thing {
            entity Thing identified by ThingId {
              n: Int
            }
          }
          value Holder {
            w: A.Wallet
            MEMBER
          }
        }
        """;

    [Theory]
    [InlineData("ks: A.Status = w.s")]
    [InlineData("kt: A.ThingId = w.t")]
    [InlineData("kts: List<A.ThingId> = w.ts")]
    [InlineData("has: Bool = w.ts.contains(w.t)")]
    public void An_enum_or_identity_read_through_another_contexts_type_has_that_contexts_type(string member)
    {
        ShouldCompile(CompileFor("csharp", Holdings.Replace("MEMBER", member)));
    }

    [Theory]
    [InlineData("bs: Status = w.s", "cannot initialize member 'bs' of type 'B.Status' with a value of type 'A.Status'")]
    [InlineData("bt: ThingId = w.t", "cannot initialize member 'bt' of type 'B.ThingId' with a value of type 'A.ThingId'")]
    [InlineData("bts: List<ThingId> = w.ts", "cannot initialize member 'bts' of type 'List<B.ThingId>' with a value of type 'List<A.ThingId>'")]
    public void An_enum_or_identity_read_through_another_contexts_type_is_not_the_reading_contexts_type(string member, string message)
    {
        Diagnostic error = Errors(CompileFor("csharp", Holdings.Replace("MEMBER", member))).ShouldHaveSingleItem();
        error.Code.ShouldBe(DiagnosticCodes.MemberInitializerTypeMismatch);
        error.Message.ShouldBe(message);
    }

    [Fact]
    public void Inside_the_declaring_context_its_own_type_written_qualified_or_not_is_one_type()
    {
        const string source = """
            context A {
              value Money {
                amount: Decimal
              }
              value Wallet {
                m: Money
                q: A.Money = m
                same: Bool = q == m
              }
            }
            context B {
              value Money {
                cents: Int
              }
            }
            """;
        ShouldCompile(CompileFor("csharp", source));
    }

    [Fact]
    public void An_imported_type_the_importer_does_not_redeclare_is_the_same_type_unqualified()
    {
        var files = new[]
        {
            new SourceFile("a.koi", "context A {\n  value Money {\n    amount: Decimal\n  }\n  value Wallet {\n    m: Money\n  }\n}\n"),
            new SourceFile("b.koi", "context B {\n  import A.{ Money, Wallet }\n  value Holder {\n    w: Wallet\n    x: Money\n    y: Money = x\n    z: Money = w.m\n    same: Bool = x == w.m\n  }\n}\n"),
        };
        Registry.TryCreate("csharp", EmitterOptions.Empty, out var emitter).ShouldBeTrue();
        ShouldCompile(new KoineCompiler().Compile(files, emitter!));
    }

    [Fact]
    public void A_name_neither_context_declares_or_imports_is_resolved_as_before()
    {
        // `C` sees no `Money` of its own: as before P30, each reference is refused as ambiguous (KOI1303)
        // and qualified to the first owner for the rest of the check (KOI1419), and nothing else is
        // reported: the two references are not refused as two types.
        const string source = """
            context A {
              value Money {
                amount: Decimal
              }
            }
            context B {
              value Money {
                amount: Decimal
              }
            }
            context C {
              value Holder {
                x: Money
                y: Money = x
              }
            }
            """;
        CompileResult result = CompileFor("csharp", source);
        result.Diagnostics.Select(d => d.Code).ShouldBe(
            [DiagnosticCodes.UnimportedReference, DiagnosticCodes.UnimportedReference, DiagnosticCodes.AmbiguousMultiOwnerReference, DiagnosticCodes.AmbiguousMultiOwnerReference],
            ignoreOrder: true);
    }

    // ------------------------------------------------------------------
    // A shared kernel's type is one type (review of P30, finding 2)
    // ------------------------------------------------------------------

    /// <summary>The kinds a shared kernel holds: an identity is never put in a kernel (the index skips it).</summary>
    public static readonly Kind[] KernelKinds = [Kinds[0], Kinds[1]];

    private const string AllTargets = "csharp typescript python php java kotlin rust";

    /// <summary>
    /// <paramref name="body"/> in context <c>B</c>, with <c>A &lt;-&gt; B: shared-kernel { X }</c>: both
    /// partners declare <c>X</c> (<paramref name="both"/>), or only <c>A</c> does.
    /// </summary>
    private static string KernelModel(Kind kind, string body, bool both) =>
        $"contextmap {{\n  A <-> B: shared-kernel {{ {kind.Type} }}\n}}\n"
        + $"context A {{\n  {kind.Declaration}\n}}\n"
        + $"context B {{\n  {(both ? kind.Declaration : "")}\n  {body.Replace("X", kind.Type, StringComparison.Ordinal)}\n}}\n";

    public static TheoryData<Kind, string, bool> KernelPositions()
    {
        var data = new TheoryData<Kind, string, bool>();
        foreach (Kind kind in KernelKinds)
        {
            foreach (var (name, _, _) in Positions)
            {
                data.Add(kind, name, true);
                data.Add(kind, name, false);
            }
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(KernelPositions))]
    public void A_shared_kernel_type_is_one_type_in_every_position_on_every_target(Kind kind, string position, bool declaredByBoth)
    {
        // Both partners' declarations of a kernel type are emitted once, into the kernel's namespace, so
        // `A.X` and B's own `X` are the same type and every position accepts one for the other. A target
        // refusal of the construct itself (an operation call on a target that has none, KOI17xx) is not
        // about the types.
        var (_, body, _) = Positions.Single(p => p.Name == position);
        var source = KernelModel(kind, body, declaredByBoth);
        foreach (string target in AllTargets.Split(' '))
        {
            CompileResult result = CompileFor(target, source);
            Errors(result).Where(d => !d.Code.StartsWith("KOI17", StringComparison.Ordinal))
                .ShouldBeEmpty($"{target}\n{source}\n{string.Join("\n", result.Diagnostics)}");
            if (target == "csharp")
            {
                ShouldCompile(result);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void A_type_the_kernel_does_not_hold_is_still_another_contexts_type(Kind kind, string position, string type)
    {
        // The two partners share a kernel, but not this type: their two declarations are two types.
        var (_, body, code) = Positions.Single(p => p.Name == position);
        _ = type;
        var source = "contextmap {\n  A <-> B: shared-kernel { Shared }\n}\n"
            + Model(kind, body).Replace("context A {\n", "context A {\n  value Shared {\n    n: Int\n  }\n", StringComparison.Ordinal);
        foreach (string target in AllTargets.Split(' '))
        {
            CompileResult result = CompileFor(target, source);
            Errors(result).Select(d => d.Code).ShouldBe([code], $"{target}\n{source}\n{string.Join("\n", result.Diagnostics)}");
        }
    }

    [Theory]
    [MemberData(nameof(KernelKindData))]
    public void A_third_contexts_same_named_type_is_not_the_kernels(Kind kind)
    {
        // C is no partner of the kernel: its own X is another type than the kernel's.
        var source = KernelModel(kind, "", both: true)
            + $"context C {{\n  {kind.Declaration}\n  value Holder {{\n    a: A.{kind.Type}\n    local: {kind.Type} = a\n  }}\n}}\n";
        Diagnostic error = Errors(CompileFor("csharp", source)).ShouldHaveSingleItem();
        error.Code.ShouldBe(DiagnosticCodes.MemberInitializerTypeMismatch);
        error.Message.ShouldBe($"cannot initialize member 'local' of type 'C.{kind.Type}' with a value of type 'A.{kind.Type}'");
    }

    public static TheoryData<Kind> KernelKindData() => new(KernelKinds);

    [Fact]
    public void An_identity_listed_in_a_shared_kernel_is_still_each_contexts_own()
    {
        // A kernel does not hold an identity: each partner's entity emits its own id type (A.TagId and
        // B.TagId in C#), so one is not the other (the C# failed CS0029 before P30).
        var source = KernelModel(Kinds[2], "value Holder {\n    a: A.X\n    local: X = a\n  }", both: true);
        Diagnostic error = Errors(CompileFor("csharp", source)).ShouldHaveSingleItem();
        error.Code.ShouldBe(DiagnosticCodes.MemberInitializerTypeMismatch);
        error.Message.ShouldBe("cannot initialize member 'local' of type 'B.TagId' with a value of type 'A.TagId'");
        ShouldCompile(CompileFor("csharp", source.Replace("local: TagId", "local: A.TagId", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_member_of_a_kernel_type_read_through_the_partners_type_is_the_kernel_type(bool declaredByBoth)
    {
        // The reviewer's sk1: `p.c` (Price in A, `c: Currency`) is the kernel's Currency in B, and so is B's own.
        var source = "contextmap {\n  A <-> B: shared-kernel { Currency }\n}\n"
            + "context A {\n  enum Currency { Eur, Usd }\n  value Price {\n    c: Currency\n  }\n}\n"
            + "context B {\n  " + (declaredByBoth ? "enum Currency { Eur, Usd }" : "") + "\n  value Holder {\n    p: A.Price\n    a: A.Currency\n"
            + "    own: Currency = a\n    fromMember: Currency = p.c\n    same: Bool = a == own\n    mixed: Bool = p.c == own\n  }\n}\n";
        foreach (string target in AllTargets.Split(' '))
        {
            CompileResult result = CompileFor(target, source);
            result.Diagnostics.ShouldBeEmpty($"{target}\n{string.Join("\n", result.Diagnostics)}");
        }

        ShouldCompile(CompileFor("csharp", source));
    }

    [Theory]
    [InlineData("A.Money", true)]
    [InlineData("Money", true)]
    [InlineData("A.Money", false)]
    [InlineData("Money", false)]
    public void A_factory_parameter_of_the_kernel_type_binds_to_the_partners_field_and_sets_it(string parameterType, bool declaredByBoth)
    {
        // The reviewer's sk3: `create make(m: A.Money)` for B's `m: Money`, Money in the kernel, binds on
        // every target; the C# passes it to the field, so the field holds it at run time.
        const string body = "aggregate Items root Item {\n    entity Item identified by ItemId {\n      m: X\n      create make(m: PARAM) {\n      }\n    }\n  }";
        var source = KernelModel(Kinds[0], body.Replace("PARAM", parameterType, StringComparison.Ordinal), declaredByBoth);
        foreach (string target in AllTargets.Split(' '))
        {
            CompileResult result = CompileFor(target, source);
            result.Diagnostics.ShouldNotContain(d => d.Code == DiagnosticCodes.UninitializedFactoryField, $"{target}\n{source}");
            Errors(result).ShouldBeEmpty($"{target}\n{string.Join("\n", result.Diagnostics)}");
        }

        CompileResult csharp = CompileFor("csharp", source);
        csharp.Files.Single(f => f.RelativePath.EndsWith("Item.cs", StringComparison.Ordinal)).Contents.ShouldContain("new Item(id, m: m)");
        var (assembly, errors) = TestSupport.Compile(csharp.Files);
        errors.ShouldBeEmpty();
        Type money = assembly!.GetTypes().Single(t => t.Name == "Money");
        Type item = assembly.GetTypes().Single(t => t.Name == "Item");
        object amount = Activator.CreateInstance(money, 12.5m)!;
        object made = item.GetMethod("Make")!.Invoke(null, [amount])!;
        item.GetProperty("M")!.GetValue(made).ShouldBeSameAs(amount);
    }

    // ------------------------------------------------------------------
    // A read model over another context's source (review of P30, finding 3)
    // ------------------------------------------------------------------

    /// <summary>
    /// Context <c>B</c> imports <c>A</c>'s <c>Item</c>, whose member <c>m</c> is <c>A</c>'s X (wrapped as
    /// <c>W</c> says), and declares its own X; its read model projects <c>m</c> into a field of type T.
    /// </summary>
    private static string ReadModelOverImport(Kind kind, string wrapped, string fieldType) =>
        $"context A {{\n  {kind.Declaration}\n  aggregate Items root Item {{\n    entity Item identified by ItemId {{\n      m: {wrapped.Replace("X", kind.Type, StringComparison.Ordinal)}\n    }}\n  }}\n}}\n"
        + $"context B {{\n  import A.{{ Item }}\n  {kind.Declaration}\n  readmodel Row from Item {{\n    id\n    v: {fieldType.Replace("X", kind.Type, StringComparison.Ordinal)} = m\n  }}\n}}\n";

    public static TheoryData<Kind, string, string, string?> ReadModels()
    {
        var data = new TheoryData<Kind, string, string, string?>();
        foreach (Kind kind in Kinds)
        {
            // The source's own type, written qualified: accepted.
            data.Add(kind, "X", "A.X", null);
            data.Add(kind, "List<X>", "List<A.X>", null);
            data.Add(kind, "X?", "A.X?", null);

            // The reading context's own same-named type: refused, naming both.
            data.Add(kind, "X", "X", $"is declared 'B.{kind.Type}' but projects a 'A.{kind.Type}'");
            data.Add(kind, "List<X>", "List<X>", $"is declared 'List<B.{kind.Type}>' but projects a 'List<A.{kind.Type}>'");
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(ReadModels))]
    public void A_read_model_over_an_imported_source_types_its_members_as_the_source_context_does(Kind kind, string memberType, string fieldType, string? refusal)
    {
        // The reviewer's rm2 (`v: A.Money = m`, refused before this fix) and rm3 (`v: Money = m`, accepted
        // before this fix and the C# failed CS1503).
        var source = ReadModelOverImport(kind, memberType, fieldType);
        foreach (string target in AllTargets.Split(' '))
        {
            CompileResult result = CompileFor(target, source);
            if (refusal is null)
            {
                Errors(result).ShouldBeEmpty($"{target}\n{source}\n{string.Join("\n", result.Diagnostics)}");
            }
            else
            {
                Diagnostic error = Errors(result).ShouldHaveSingleItem($"{target}\n{source}\n{string.Join("\n", result.Diagnostics)}");
                error.Code.ShouldBe(DiagnosticCodes.ReadModelFieldTypeMismatch);
                error.Message.ShouldContain(refusal);
            }
        }

        if (refusal is null)
        {
            Registry.TryCreate("csharp", new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), Layers: "domain,application"), out var emitter).ShouldBeTrue();
            ShouldCompile(new KoineCompiler().Compile([new SourceFile("model.koi", source)], emitter!));
        }
    }

    private const string SpecOverImport = """
        context A {
          value Money {
            amount: Decimal
          }
          aggregate Items root Item {
            entity Item identified by ItemId {
              m: Money
              k: Money
            }
          }
        }
        context B {
          import A.{ Item }
          value Money {
            cents: Int
          }
          SPEC
        }
        """;

    [Theory]
    [InlineData("spec Rich on Item = m.amount > 1")]
    [InlineData("spec Same on Item = m == k")]
    [InlineData("spec Both on Item = m.amount > k.amount")]
    public void A_spec_on_an_imported_type_reads_its_members_as_their_context_does(string spec)
    {
        // The same scope a read model builds: before this fix `m` was B's Money here, so `m.amount` was
        // refused (KOI0202).
        var source = SpecOverImport.Replace("SPEC", spec, StringComparison.Ordinal);
        foreach (string target in AllTargets.Split(' '))
        {
            CompileResult result = CompileFor(target, source);
            Errors(result).ShouldBeEmpty($"{target}\n{string.Join("\n", result.Diagnostics)}");
        }

        ShouldCompile(CompileFor("csharp", source));
    }

    [Fact]
    public void A_spec_on_an_imported_type_cannot_read_a_member_of_the_reading_contexts_same_named_type()
    {
        // Before this fix `m.cents` was accepted and the C# failed CS1061.
        var source = SpecOverImport.Replace("SPEC", "spec Rich on Item = m.cents > 1", StringComparison.Ordinal);
        Diagnostic error = Errors(CompileFor("csharp", source)).ShouldHaveSingleItem();
        error.Code.ShouldBe(DiagnosticCodes.UnknownMember);
        error.Message.ShouldContain("'cents'");
    }

    [Fact]
    public void A_message_for_two_same_named_generic_types_shows_their_arguments()
    {
        // Where a message shows only a type's name, two lists of same-named types are shown in full.
        const string body = "value Holder {\n    a: List<A.X>\n    local: List<X>\n    same: Bool = a == local\n  }";
        Errors(CompileFor("csharp", Model(Kinds[0], body))).ShouldHaveSingleItem().Message
            .ShouldBe("cannot compare 'List<A.Money>' with 'List<B.Money>'");
    }

    // ------------------------------------------------------------------
    // Factory auto-binding
    // ------------------------------------------------------------------

    private const string Factories = """
        context B {
          value Money {
            cents: Int
          }
        }
        context A {
          value Money {
            amount: Decimal
          }
          aggregate Things root Thing {
            entity Thing identified by ThingId {
              m: Money
              FACTORY
            }
          }
        }
        """;

    [Theory]
    [InlineData("create make(m: A.Money) {\n      }")]
    [InlineData("create make(m: Money) {\n      }")]
    public void A_factory_parameter_of_the_fields_own_type_binds_to_it(string factory)
    {
        CompileResult result = CompileFor("csharp", Factories.Replace("FACTORY", factory));
        result.Diagnostics.ShouldNotContain(d => d.Code == DiagnosticCodes.UninitializedFactoryField);
        ShouldCompile(result);
    }

    [Theory]
    [InlineData("csharp")]
    [InlineData("typescript")]
    [InlineData("python")]
    [InlineData("php")]
    [InlineData("java")]
    [InlineData("kotlin")]
    [InlineData("rust")]
    public void A_factory_parameter_of_another_contexts_same_named_type_does_not_bind(string target)
    {
        CompileResult result = CompileFor(target, Factories.Replace("FACTORY", "create bad(m: B.Money) {\n      }"));
        Diagnostic warning = result.Diagnostics.ShouldHaveSingleItem(string.Join("\n", result.Diagnostics));
        warning.Code.ShouldBe(DiagnosticCodes.UninitializedFactoryField);
        warning.Message.ShouldContain("'m'");
    }

    [Fact]
    public void The_csharp_of_an_unbound_factory_parameter_compiles_and_does_not_pass_it_to_the_field()
    {
        CompileResult result = CompileFor("csharp", Factories.Replace("FACTORY", "create bad(m: B.Money) {\n      }"));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        TestSupport.Compile(result.Files).Errors.ShouldBeEmpty();
        string thing = result.Files.Single(f => f.RelativePath.EndsWith("Thing.cs", StringComparison.Ordinal)).Contents;
        thing.ShouldNotContain("m: m");
    }
}
