using System.Globalization;
using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Ast.Bound;

namespace Koine.Compiler;

/// <summary>
/// Translates the target-agnostic <see cref="Expr"/> sublanguage into C#
/// expression source. Two naming modes select whether a member identifier renders
/// as its constructor parameter (camelCase) or its property (PascalCase).
/// </summary>
internal sealed class CSharpExpressionTranslator
{
    /// <summary>How a member identifier should be rendered.</summary>
    public enum NameMode
    {
        /// <summary>Constructor/invariant context: member -> camelCase parameter.</summary>
        Parameter,
        /// <summary>Property-body context (derived props, defaults): member -> PascalCase property.</summary>
        Property
    }

    /// <summary>
    /// C#-target rendering for each target-agnostic nullary value builtin declared in
    /// <see cref="BuiltinOps.NullaryValueOps"/> (e.g. <c>now</c> -> <c>DateTimeOffset.UtcNow</c>).
    /// The registry owns the surface names; this table owns only their C# spelling.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> NullaryValueOpsCSharp =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["now"] = "DateTimeOffset.UtcNow" };

    private readonly ModelIndex _index;
    private readonly CSharpEmitterOptions _options;
    private readonly TypeResolver _resolver;

    // The declared types, ignoring checked reads (P29): whether a guard is a rule or a value, and
    // whether a recorded read is still nullable in C#, are judged on them.
    private readonly TypeResolver _declared;
    private readonly TypeScope _scope;
    private readonly ISet<string> _memberNames;
    private readonly IReadOnlyDictionary<string, string> _enumMemberToType;

    // Local names currently in scope (lambda parameters, command/factory parameters):
    // rendered verbatim (camelCase, escaped) rather than as members.
    private readonly HashSet<string> _locals = new(StringComparer.Ordinal);

    // Declared types of locals (when known), so type-directed emission (e.g. choosing
    // a value-object `sum` fold over a numeric Sum) can resolve a parameter's element
    // type — the member-only _scope does not know about command/factory parameters.
    private readonly Dictionary<string, TypeRef> _localTypes = new(StringComparer.Ordinal);

    // Emitted C# identifier for a local whose Koine name collides with a member of the enclosing
    // type. Absent => the local is emitted verbatim (the common case, and no snapshot churn).
    private readonly Dictionary<string, string> _localRenames = new(StringComparer.Ordinal);

    /// <summary>The C# identifier a currently-bound local is emitted as.</summary>
    private string EmittedLocalName(string name) =>
        _localRenames.TryGetValue(name, out var renamed) ? renamed : CSharpNaming.ToCamelCase(name);

    /// <summary>
    /// A collision-free emitted name for a binding that shadows a member. Koine's Identifier rule
    /// (`[a-zA-Z_] [a-zA-Z0-9_]*`) permits a leading underscore, so an author can legally write
    /// `__rate`; the candidate is checked rather than assumed unique. Built from the camel-cased name
    /// with any `@` keyword-escape stripped first — <see cref="CSharpNaming.ToCamelCase"/> escapes a
    /// keyword-spelled name to e.g. `@base`, and prefixing `__` onto THAT yields `__@base`, which is not
    /// a valid C# identifier (`@` is only legal as the first character). A `__`-prefixed identifier can
    /// never itself collide with a bare keyword, so no re-escaping is needed after the prefix.
    /// </summary>
    private string MangleBinding(string name)
    {
        var camelCased = CSharpNaming.ToCamelCase(name);
        var unescaped = camelCased.Length > 0 && camelCased[0] == '@' ? camelCased[1..] : camelCased;
        var baseName = "__" + unescaped;
        if (IsFoldAccumulatorName(baseName))
        {
            baseName += "_"; // `__mm0` + digit suffixes would stay inside the reserved family
        }

        var candidate = baseName;
        for (var n = 2; Collides(candidate); n++)
        {
            candidate = baseName + n.ToString(CultureInfo.InvariantCulture);
        }

        return candidate;

        bool Collides(string c) =>
            _memberNames.Any(m => string.Equals(CSharpNaming.ToCamelCase(m), c, StringComparison.Ordinal))
            || _locals.Any(l => string.Equals(EmittedLocalName(l), c, StringComparison.Ordinal));
    }

    // WriteSum/WriteMinMax mint `__sumN`/`__mmN` pattern bindings from a counter that advances AFTER a
    // let/lambda is mangled, so a candidate cannot be checked against "currently allocated" names;
    // reserve the whole spelling family instead (#1819).
    private static bool IsFoldAccumulatorName(string c) =>
        (c.StartsWith("__sum", StringComparison.Ordinal) && c[5..].All(char.IsAsciiDigit))
        || (c.StartsWith("__mm", StringComparison.Ordinal) && c[4..].All(char.IsAsciiDigit));

    /// <summary>Registers a local (e.g. a command/factory parameter) for the body about to be translated.</summary>
    public void PushLocal(string name, TypeRef? type = null)
    {
        _locals.Add(name);
        if (type is not null)
        {
            _localTypes[name] = type;
        }
    }

    /// <summary>Removes a previously-registered local.</summary>
    public void PopLocal(string name)
    {
        _locals.Remove(name);
        _localTypes.Remove(name);
    }

    /// <summary>The member scope extended with any known local (parameter) types.</summary>
    private TypeScope EffectiveScope()
    {
        TypeScope scope = _scope;
        foreach (KeyValuePair<string, TypeRef> kv in _localTypes)
        {
            scope = scope.WithRef(kv.Key, kv.Value, _index);
        }

        return scope;
    }

    // The enum type the whole expression is expected to produce (a derived/default
    // member of enum type). Used to qualify a bare shared enum member in positions
    // a comparison hint doesn't reach (conditional/coalesce branches, a bare value).
    private string? _expectedEnum;

    // VO-path rendering (Commit 6): when set, resolved types come from the lowered BoundExpression tree
    // (keyed by syntactic origin) instead of re-inferring via _resolver. The values ARE the same
    // TypeResolver results — precomputed in the lowerer with the same member scope + bounded context — so
    // rendering is byte-identical; the bound tree simply becomes the source of the resolved types instead
    // of the translator re-deriving them. Null for the non-VO callers (entities/commands/factories/specs),
    // which keep the resolver path unchanged.
    private IReadOnlyDictionary<Expr, KoineType>? _boundTypes;

    /// <summary>
    /// Renders a VO bound subtree (an invariant condition or a derived-member body), reading every resolved
    /// type from the lowered <see cref="BoundExpression"/> tree rather than re-inferring it. Delegates to
    /// <see cref="TranslateTopLevel"/> over the bound node's syntactic origin (the structure is 1:1), with
    /// the bound type map active for the duration.
    /// </summary>
    public string TranslateTopLevelBound(BoundExpression bound, NameMode mode, string? expectedEnum = null)
    {
        EnterBoundScope(bound);
        try
        {
            return TranslateTopLevel((Expr)bound.Syntax, mode, expectedEnum);
        }
        finally
        {
            ExitBoundScope();
        }
    }

    /// <summary>Activates bound-tree type lookup for the given root and all its descendants (Commit 6).</summary>
    public void EnterBoundScope(BoundExpression root)
    {
        var map = new Dictionary<Expr, KoineType>(ReferenceEqualityComparer.Instance);
        CollectBoundTypes(root, map);
        _boundTypes = map;
    }

    /// <summary>Deactivates bound-tree type lookup; subsequent queries re-infer via the resolver.</summary>
    public void ExitBoundScope() => _boundTypes = null;

    // Recurse directly over bound children rather than materializing an enumerable per node:
    // the old `BoundChildren` switch allocated a small array (and a Concat/Select/Append iterator)
    // for every node visited while building the bound-type map.
    private static void CollectBoundTypes(BoundExpression node, Dictionary<Expr, KoineType> map)
    {
        if (node.Syntax is Expr e)
        {
            map[e] = node.Type;
        }

        switch (node)
        {
            case BoundBinary b:
                CollectBoundTypes(b.Left, map);
                CollectBoundTypes(b.Right, map);
                break;
            case BoundUnary u:
                CollectBoundTypes(u.Operand, map);
                break;
            case BoundMemberAccess m:
                CollectBoundTypes(m.Receiver, map);
                break;
            case BoundCall c:
                CollectBoundTypes(c.Receiver, map);
                foreach (BoundExpression arg in c.Args)
                {
                    CollectBoundTypes(arg, map);
                }

                break;
            case BoundConditional cd:
                CollectBoundTypes(cd.Condition, map);
                CollectBoundTypes(cd.Then, map);
                CollectBoundTypes(cd.Else, map);
                break;
            case BoundCoalesce co:
                CollectBoundTypes(co.Left, map);
                CollectBoundTypes(co.Right, map);
                break;
            case BoundMatch ma:
                CollectBoundTypes(ma.Target, map);
                break;
            case BoundGuard g:
                CollectBoundTypes(g.Body, map);
                CollectBoundTypes(g.Condition, map);
                break;
            case BoundLambda l:
                CollectBoundTypes(l.Body, map);
                break;
            case BoundLet let:
                foreach (BoundLetBinding binding in let.Bindings)
                {
                    CollectBoundTypes(binding.Value, map);
                }

                CollectBoundTypes(let.Body, map);
                break;
        }
    }

    /// <summary>
    /// The resolved type of a syntactic expression — from the lowered bound tree when rendering a VO bound
    /// subtree (Commit 6), else re-inferred via the resolver (the unchanged path for non-VO callers). The
    /// bound value is byte-identical to the resolver result (same scope + context).
    /// </summary>
    /// <summary>
    /// True when <paramref name="value"/> is a bare read of an optional member passed to a NON-optional
    /// payload field. The validator only admits that shape after a transition in the same command body
    /// narrowed the member (#1840), so the caller unwraps it with <see cref="Unwrap"/>.
    /// </summary>
    public bool IsNarrowedOptionalRead(Expr value, TypeRef field) =>
        value is IdentifierExpr && !field.IsOptional && InferType(value) is { IsOptional: true };

    /// <summary>Unwraps a narrowed optional; <c>?? throw</c> is correct for both nullable value and reference types.</summary>
    public static string Unwrap(string rendered) =>
        $"({rendered} ?? throw new InvalidOperationException(\"narrowed by transition\"))";

    private TypeRef? InferType(Expr expr) =>
        _boundTypes is not null && _boundTypes.TryGetValue(expr, out KoineType? t)
            ? t.ToTypeRef()
            : _resolver.Infer(expr, _scope);

    /// <summary>
    /// Whether <paramref name="expr"/> is a non-optional Bool, seen with the locals in scope (command
    /// parameters, a lambda's parameter) as well as the members, and with the specs named alone.
    /// </summary>
    private bool IsPlainBool(Expr expr) =>
        _declared.Infer(expr, EffectiveScope().WithSpecs(_specBodies.Keys, _index, Context, _locals.Contains)) is { Name: "Bool", IsOptional: false };

    /// <summary>
    /// True when <paramref name="read"/> is a read the checker recorded as checked by <c>isPresent</c>
    /// (P29, D6) and is still nullable in C#: it is written with its value read out.
    /// </summary>
    private bool IsCheckedNullableRead(Expr read) =>
        _index.IsCheckedRead(read) && _declared.Infer(read, EffectiveScope()) is { IsOptional: true };

    /// <summary>Reads the value out of a checked read; the throw cannot happen, because the read is checked.</summary>
    private static string ReadOut(string rendered) =>
        $"({rendered} ?? throw new InvalidOperationException(\"checked by isPresent\"))";

    // Spec bodies referenceable by name in the current target type (R10.1); a bare
    // reference to one is inlined (the spec is a named boolean expression).
    private readonly IReadOnlyDictionary<string, Expr> _specBodies;
    private readonly HashSet<string> _inliningSpecs = new(StringComparer.Ordinal);

    /// <summary>
    /// A derived member's defining expression, plus the enum type it is expected to produce when the
    /// member is enum-typed (<c>null</c> otherwise) — the same hint the derived-property path passes.
    /// </summary>
    private readonly record struct DerivedMember(Expr Body, string? ExpectedEnum);

    // Derived members of the current type (`name: T = <expr over siblings>`). A derived member has NO
    // constructor parameter — it is emitted as a get-only property computed from the stored ones — so
    // in NameMode.Parameter a reference to one is inlined the way a spec reference is, rather than
    // rendered as a camelCase name that binds to nothing (issue #1756). Empty for a type with no
    // derived members.
    private readonly IReadOnlyDictionary<string, DerivedMember> _derivedBodies;
    private readonly HashSet<string> _inliningDerived = new(StringComparer.Ordinal);

    // Issue #1774: while a guard is being written (BeginHoist..FlushHoist), a derived member is bound
    // ONCE as a local ahead of the guard and referenced by name, instead of re-inlining its whole body at
    // every reference (O(2^N) for a chain of clamps). Null outside a guard: inline as before.
    private List<(string Name, string Value)>? _hoisted;

    private static string HoistedName(string name) => CSharpNaming.ToCamelCase(name) + "Derived";

    // Hoist only a derived member that is cheap to evaluate eagerly: it cannot fault (so evaluation order
    // vs the guard's short-circuit is unobservable) and is a Copy scalar (no move/`var` inference issues).
    private bool CanHoist(DerivedMember member) =>
        InferType(member.Body) is { IsOptional: false, Name: "Int" or "Decimal" or "Bool" }
        && MemberAnalysis.IsFaultFree(member.Body, n => _derivedBodies.TryGetValue(n, out DerivedMember d) ? d.Body : null);

    /// <summary>Starts collecting hoisted derived-member bindings for one guard (#1774).</summary>
    internal void BeginHoist()
    {
        _hoisted = new();
        if (!HoistScopeOpen)
        {
            _emittedDerived.Clear();
        }
    }

    // C# forbids redeclaring a local, so within one constructor (HoistScopeOpen) a derived member is
    // declared by the first guard that needs it and merely referenced by the later ones.
    private readonly HashSet<string> _emittedDerived = new(StringComparer.Ordinal);

    internal bool HoistScopeOpen { get; set; }

    internal void ResetHoistScope() => _emittedDerived.Clear();

    /// <summary>Ends the guard: writes one local per distinct derived member it referenced.</summary>
    internal void FlushHoist(StringBuilder sb, string indent)
    {
        foreach (var (name, value) in _hoisted ?? [])
        {
            _emittedDerived.Add(name);
            sb.Append(indent).Append("var ").Append(HoistedName(name)).Append(" = ").Append(value).Append(";\n");
        }

        _hoisted = null;
    }

    // When set, member identifiers render as `<receiver>.Member` (used inside the
    // generated static specification methods, where members hang off a parameter `x`).
    private readonly string? _memberReceiver;

    // Monotonic counter giving each emitted value-object `sum` fold a unique pattern
    // binding name (`__sum0`, `__sum1`, …), so sibling folds in one expression never collide.
    private int _sumCounter;

    // Issue #795: under RegexMode.SourceGenerated, each `matches` guard rendered for the current type is
    // lowered to a cached `[GeneratedRegex]` partial-method call (`<Name>().IsMatch(target)`) instead of the
    // inline `Regex.IsMatch(...)`. The translator collects the (method name, pattern, timeout) of every such
    // method so the value-object / entity emitter can append the partial-method declarations and stamp the
    // containing type `partial`. The index that names each method (`<PascalField>Regex<i>`) is just the
    // collection count, so multiple `matches` in one type get distinct, deterministic names; the translator is
    // constructed once per type, so the collection naturally resets per type.
    private readonly List<(string MethodName, string Pattern, int TimeoutMs)> _generatedRegexMethods = new();

    // Only the value-object and entity emitters DECLARE the collected methods and stamp the type `partial`, so
    // only they opt this translator into the source-generated form (via EnableGeneratedRegexForm). A `matches`
    // rendered through any other translator (specs, services, application validators, …) keeps the inline form,
    // which is always valid — otherwise it would call a partial method nothing ever declares (issue #795).
    private bool _emitGeneratedRegexForm;

    /// <summary>
    /// The cached <c>[GeneratedRegex]</c> methods collected while rendering the current type's guards under
    /// <see cref="RegexMode.SourceGenerated"/> (issue #795). Empty under the default <see cref="RegexMode.Inline"/>
    /// — and when <see cref="EnableGeneratedRegexForm"/> was never called — so the value-object / entity emitter
    /// emits no partial methods and stamps no <c>partial</c> modifier.
    /// </summary>
    public IReadOnlyList<(string MethodName, string Pattern, int TimeoutMs)> GeneratedRegexMethods => _generatedRegexMethods;

    /// <summary>
    /// Opts this translator into the source-generated <c>matches</c> form (issue #795): when
    /// <see cref="RegexMode.SourceGenerated"/> is active, a <c>matches</c> guard lowers to a cached
    /// <c>[GeneratedRegex]</c> partial-method call and the method is collected in <see cref="GeneratedRegexMethods"/>
    /// for the emitter to declare. ONLY the value-object and entity emitters call this, because only they emit the
    /// partial-method declarations and stamp the containing type <c>partial</c>; every other translator keeps the
    /// always-valid inline form.
    /// </summary>
    public void EnableGeneratedRegexForm() => _emitGeneratedRegexForm = true;

    /// <param name="index">The model index, used to classify/resolve type references.</param>
    /// <param name="members">The members of the type being emitted.</param>
    /// <param name="enumMemberToType">Map from an enum member name to its owning enum type name.</param>
    /// <param name="specBodies">Spec name -&gt; body, for inlining spec references (R10.1).</param>
    /// <param name="memberReceiver">When set, members render as <c>receiver.Member</c>.</param>
    /// <param name="context">The bounded context (namespace) the expression is resolved within.</param>
    /// <param name="options">The configured C# emitter options.</param>
    public CSharpExpressionTranslator(
        ModelIndex index,
        IReadOnlyList<Member> members,
        IReadOnlyDictionary<string, string> enumMemberToType,
        IReadOnlyDictionary<string, Expr>? specBodies = null,
        string? memberReceiver = null,
        string? context = null,
        CSharpEmitterOptions? options = null)
    {
        _index = index;
        _options = options ?? CSharpEmitterOptions.Empty;
        // A read the checker recorded as checked is typed as present (P29), so nothing built on it is
        // unwrapped a second time.
        _resolver = new TypeResolver(index, context).WithCheckedReads();
        _declared = _resolver.Declared();
        _scope = TypeScope.FromMembers(members, index);
        var memberNames = new HashSet<string>(members.Select(m => m.Name), StringComparer.Ordinal);
        _memberNames = memberNames;
        _enumMemberToType = enumMemberToType;
        _specBodies = specBodies ?? EmptySpecs;
        _memberReceiver = memberReceiver;

        // Classified with the SAME MemberAnalysis.IsDerived the lowerer uses to build
        // BoundField.Kind, so the translator and the emitted property set never disagree
        // about which members are computed (issue #1756).
        Dictionary<string, DerivedMember>? derived = null;
        foreach (Member m in members)
        {
            if (m.Initializer is not null && MemberAnalysis.IsDerived(m, memberNames))
            {
                // Classified in the bounded context this translator resolves within (R13.2): a
                // same-named type in a sibling context must not decide whether THIS member is an
                // enum, which is what the flat, last-declaration-wins overload let it do (#1870).
                var expectedEnum = index.Classify(context, m.Type.Name) == TypeKind.Enum ? m.Type.Name : null;
                (derived ??= new Dictionary<string, DerivedMember>(StringComparer.Ordinal))[m.Name] =
                    new DerivedMember(m.Initializer, expectedEnum);
            }
        }

        _derivedBodies = derived ?? EmptyDerived;
    }

    private static readonly IReadOnlyDictionary<string, Expr> EmptySpecs = new Dictionary<string, Expr>();

    private static readonly IReadOnlyDictionary<string, DerivedMember> EmptyDerived = new Dictionary<string, DerivedMember>();

    /// <summary>
    /// The bounded context this translator resolves type names within (null = global/legacy mode),
    /// mirroring the property the Python/PHP/Java/Kotlin translators already expose. Emitter code that
    /// has to resolve a NAME to a declaration — not just render an expression — must go through it, so
    /// the emitter resolves the same declaration the validator validated against (R13.2 lets two
    /// contexts declare the same simple name, and the flat view is last-write-wins).
    /// </summary>
    internal string? Context => _resolver.Context;

    public string Translate(Expr expr, NameMode mode, string? expectedEnum = null)
    {
        var result = "";
        WithExpectedEnum(expectedEnum, () => result = Render(expr, mode));
        return result;
    }

    /// <summary>
    /// Translates an expression that already sits in a parenthesized position
    /// (e.g. the operand of <c>!(...)</c> or an <c>if</c> condition), omitting the
    /// redundant outer parentheses a top-level binary operator would otherwise add.
    /// </summary>
    public string TranslateTopLevel(Expr expr, NameMode mode, string? expectedEnum = null)
    {
        var sb = new StringBuilder();
        WithExpectedEnum(expectedEnum, () => WriteTopLevelExpected(expr, mode, sb));
        return sb.ToString();
    }

    private void WriteTopLevelExpected(Expr expr, NameMode mode, StringBuilder sb)
    {
        // `cond ? true : false` is just `cond`; `cond ? false : true` is `!(cond)`.
        if (expr is ConditionalExpr c && TryBoolLiterals(c, out var whenTrue))
        {
            if (whenTrue)
            {
                WriteTopLevel(c.Condition, mode, sb);
            }
            else
            {
                sb.Append("!(");
                Write(c.Condition, mode, sb);
                sb.Append(')');
            }
        }
        else
        {
            WriteTopLevel(expr, mode, sb);
        }
    }

    /// <summary>
    /// Translates an expression that will sit as the LEFT operand of a C# <c>&amp;&amp;</c> — the
    /// <c>when</c> condition of a guarded invariant/requires, emitted as <c>cond &amp;&amp; !(body)</c>.
    /// Unlike <see cref="TranslateTopLevel"/> (which assumes an already-parenthesized slot and so drops
    /// the outer parentheses), this keeps them whenever the expression binds looser than <c>&amp;&amp;</c>:
    /// <c>a || b</c> renders as <c>(a || b)</c>, so <c>(a || b) &amp;&amp; !(rule)</c> is not misread as
    /// <c>a || (b &amp;&amp; !(rule))</c>. A comparison or an <c>&amp;&amp;</c> chain stays unparenthesized.
    /// </summary>
    public string TranslateAsAndOperand(Expr expr, NameMode mode, string? expectedEnum = null)
    {
        var sb = new StringBuilder();
        WithExpectedEnum(expectedEnum, () => WriteBinaryChild(expr, mode, sb, enumHint: null, BinaryOp.And, rightOperand: false));
        return sb.ToString();
    }

    /// <summary>
    /// Renders the logical negation of a boolean condition idiomatically, for guard
    /// emission where the assertion's failure must be tested. A leading <c>!</c> is
    /// peeled (<c>!lines.isEmpty</c> → <c>Lines.Count == 0</c>), a top-level comparison
    /// has its operator flipped (<c>amount &gt;= 0</c> → <c>amount &lt; 0</c>), and only a
    /// compound/other expression falls back to wrapping in <c>!(...)</c>. This avoids the
    /// double negations and redundant wrappers a blanket <c>!(...)</c> would produce.
    /// </summary>
    public string TranslateNegated(Expr expr, NameMode mode, string? expectedEnum = null)
    {
        var sb = new StringBuilder();
        WithExpectedEnum(expectedEnum, () => WriteNegated(expr, mode, sb));
        return sb.ToString();
    }

    private void WriteNegated(Expr expr, NameMode mode, StringBuilder sb)
    {
        switch (expr)
        {
            // !(X)  ->  X   (peel the negation rather than stacking a second one).
            case UnaryExpr { Op: UnaryOp.Not } un:
                WriteTopLevel(un.Operand, mode, sb);
                break;

            // a <cmp> b  ->  a <flipped cmp> b   (flip rather than wrap in !(...)).
            case BinaryExpr bin when Flip(bin.Op) is { } flipped:
                {
                    // Each operand is typed against the other, not the expected enum (D16, P30); the
                    // expected enum stays when the other operand's enum is not known.
                    var leftHint = EnumTypeName(bin.Right);
                    var rightHint = EnumTypeName(bin.Left);
                    WithExpectedEnum(leftHint ?? _expectedEnum, () => WriteOperand(bin.Left, mode, sb, leftHint));
                    sb.Append(' ').Append(flipped).Append(' ');
                    WithExpectedEnum(rightHint ?? _expectedEnum, () => WriteOperand(bin.Right, mode, sb, rightHint));
                    break;
                }

            // `cond ? true : false` => `!(cond)`; `cond ? false : true` => `cond`.
            case ConditionalExpr c when TryBoolLiterals(c, out var whenTrue):
                if (whenTrue)
                {
                    sb.Append("!(");
                    Write(c.Condition, mode, sb);
                    sb.Append(')');
                }
                else
                {
                    WriteTopLevel(c.Condition, mode, sb);
                }
                break;

            // Compound (&&/||) or anything else: negate by wrapping once.
            default:
                sb.Append("!(");
                WriteTopLevel(expr, mode, sb);
                sb.Append(')');
                break;
        }
    }

    /// <summary>The negated form of a comparison operator, or <c>null</c> for a non-comparison.</summary>
    private static string? Flip(BinaryOp op) => op switch
    {
        BinaryOp.Eq => "!=",
        BinaryOp.Neq => "==",
        BinaryOp.Lt => ">=",
        BinaryOp.Le => ">",
        BinaryOp.Gt => "<=",
        BinaryOp.Ge => "<",
        _ => null
    };

    /// <summary>Renders an expression in a parenthesized position, omitting the outer parens a top-level binary operator would add.</summary>
    private void WriteTopLevel(Expr expr, NameMode mode, StringBuilder sb)
    {
        if (expr is BinaryExpr bin)
        {
            // A String-typed Add routes through WriteStringConcatChild so any Bool-typed
            // leaf gets the canonical (boolExpr ? "true" : "false") ternary (#806).
            if (IsStringConcat(bin))
            {
                WriteStringConcatChild(bin.Left, mode, sb, bin.Op, rightOperand: false);
                sb.Append(' ').Append(OperatorOf(bin.Op)).Append(' ');
                WriteStringConcatChild(bin.Right, mode, sb, bin.Op, rightOperand: true);
            }
            else
            {
                WriteBinaryChild(bin.Left, mode, sb, EnumTypeName(bin.Right), bin.Op, rightOperand: false);
                sb.Append(' ').Append(OperatorOf(bin.Op)).Append(' ');
                WriteBinaryChild(bin.Right, mode, sb, EnumTypeName(bin.Left), bin.Op, rightOperand: true);
            }
        }
        else
        {
            Write(expr, mode, sb);
        }
    }

    /// <summary>
    /// True when <paramref name="bin"/> is a <c>+</c> whose inferred type is <c>String</c> —
    /// i.e. a string concatenation. Used to route Bool-typed operands through
    /// <see cref="WriteStringConcatChild"/> so they are lowered to the canonical
    /// <c>(expr ? "true" : "false")</c> ternary instead of relying on <c>bool.ToString()</c>
    /// (which yields <c>"True"</c>/<c>"False"</c>, diverging from the canonical cross-target
    /// <c>"true"</c>/<c>"false"</c> strings) (#806).
    /// </summary>
    private bool IsStringConcat(BinaryExpr bin)
        => bin.Op == BinaryOp.Add && InferType(bin) is { Name: "String" };

    /// <summary>
    /// Writes one operand of a String-typed <c>+</c> (string concatenation), lowering any
    /// <c>Bool</c>-typed leaf to <c>(boolExpr ? "true" : "false")</c> so the emitted C# yields
    /// the canonical lowercase strings rather than <c>bool.ToString()</c>'s
    /// <c>"True"</c>/<c>"False"</c>. The String-concat context propagates into nested
    /// associative <c>+</c> chains so every Bool leaf in a chain is lowered (#806).
    /// </summary>
    private void WriteStringConcatChild(Expr expr, NameMode mode, StringBuilder sb, BinaryOp parentOp, bool rightOperand)
    {
        // Propagate the String-concat context through nested associative chains.
        if (expr is BinaryExpr child && !NeedsParens(child.Op, parentOp, rightOperand))
        {
            if (IsStringConcat(child))
            {
                WriteStringConcatChild(child.Left, mode, sb, child.Op, rightOperand: false);
                sb.Append(' ').Append(OperatorOf(child.Op)).Append(' ');
                WriteStringConcatChild(child.Right, mode, sb, child.Op, rightOperand: true);
            }
            else
            {
                // Non-concat nested binary: use regular precedence-aware rendering.
                WriteBinaryChild(child.Left, mode, sb, EnumTypeName(child.Right), child.Op, rightOperand: false);
                sb.Append(' ').Append(OperatorOf(child.Op)).Append(' ');
                WriteBinaryChild(child.Right, mode, sb, EnumTypeName(child.Left), child.Op, rightOperand: true);
            }
            return;
        }

        // Bool leaf → canonical "true"/"false" ternary.
        if (InferType(expr) is { Name: "Bool", IsOptional: false })
        {
            sb.Append('(');
            Write(expr, mode, sb);
            sb.Append(" ? \"true\" : \"false\")");
            return;
        }

        // All other operand types: regular rendering (no enum hint needed in concat context).
        WriteOperand(expr, mode, sb, enumHint: null);
    }

    /// <summary>
    /// Renders one operand of a binary expression, parenthesizing a nested binary
    /// child only when C# precedence/associativity actually requires it. A
    /// higher-precedence child (e.g. <c>&gt;</c> under <c>||</c>) and a same-precedence
    /// left child of a left-associative operator (e.g. <c>a + b</c> under <c>+ c</c>)
    /// drop their redundant parens, flattening associative chains.
    /// </summary>
    private void WriteBinaryChild(Expr expr, NameMode mode, StringBuilder sb, string? enumHint, BinaryOp parentOp, bool rightOperand)
    {
        // D16 (P30): a comparison operand is typed against the other operand, as the checker types it,
        // not with the enum the whole value is expected to be: in `(let y = Active in y) == phase` the
        // `let` is a Phase although the member it decides is a Status. The other operand is typed with the
        // locals in scope (a parameter, a `let` or lambda name); when its enum is still not known, the
        // expected enum stays.
        if (IsComparison(parentOp))
        {
            WithExpectedEnum(enumHint ?? _expectedEnum, () => WriteBinaryChildCore(expr, mode, sb, enumHint, parentOp, rightOperand));
            return;
        }

        WriteBinaryChildCore(expr, mode, sb, enumHint, parentOp, rightOperand);
    }

    private static bool IsComparison(BinaryOp op) =>
        op is BinaryOp.Eq or BinaryOp.Neq or BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge;

    /// <summary>
    /// Runs <paramref name="write"/> with <paramref name="expectedEnum"/> as the expected enum, restoring
    /// the outer one afterwards, even when the write throws.
    /// </summary>
    private void WithExpectedEnum(string? expectedEnum, Action write)
    {
        var outer = _expectedEnum;
        _expectedEnum = expectedEnum;
        try
        {
            write();
        }
        finally
        {
            _expectedEnum = outer;
        }
    }

    private void WriteBinaryChildCore(Expr expr, NameMode mode, StringBuilder sb, string? enumHint, BinaryOp parentOp, bool rightOperand)
    {
        if (expr is BinaryExpr child && !NeedsParens(child.Op, parentOp, rightOperand))
        {
            // Render the child binary without its own wrapping parens (recurse top-level).
            WriteBinaryChild(child.Left, mode, sb, EnumTypeName(child.Right), child.Op, rightOperand: false);
            sb.Append(' ').Append(OperatorOf(child.Op)).Append(' ');
            WriteBinaryChild(child.Right, mode, sb, EnumTypeName(child.Left), child.Op, rightOperand: true);
            return;
        }
        WriteOperand(expr, mode, sb, enumHint);
    }

    /// <summary>
    /// True when a nested binary <paramref name="childOp"/> must be parenthesized inside
    /// a parent binary <paramref name="parentOp"/>. A strictly lower-precedence child
    /// always needs parens; a same-precedence child needs them only as the right operand
    /// of a left-associative operator (to preserve the original grouping).
    /// </summary>
    private static bool NeedsParens(BinaryOp childOp, BinaryOp parentOp, bool rightOperand)
    {
        var childPrec = Precedence(childOp);
        var parentPrec = Precedence(parentOp);
        if (childPrec < parentPrec)
        {
            return true;
        }

        // Equal precedence: all C# binary operators here are left-associative, so the
        // right operand keeps parens (a - (b - c) != a - b - c), the left drops them.
        return childPrec == parentPrec && rightOperand;
    }

    /// <summary>C# binary-operator precedence tiers (higher binds tighter), for redundant-paren elision.</summary>
    private static int Precedence(BinaryOp op) => op switch
    {
        BinaryOp.Or => 1,
        BinaryOp.And => 2,
        BinaryOp.Eq or BinaryOp.Neq => 3,
        BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge => 4,
        BinaryOp.Add or BinaryOp.Sub => 5,
        BinaryOp.Mul or BinaryOp.Div => 6,
        _ => 0
    };

    /// <summary>True when a conditional's two branches are the bool literals true/false (in either order).</summary>
    private static bool TryBoolLiterals(ConditionalExpr c, out bool whenTrue)
    {
        whenTrue = false;
        if (c.Then is LiteralExpr { Kind: LiteralKind.Bool } t
            && c.Else is LiteralExpr { Kind: LiteralKind.Bool } e
            && t.Text != e.Text)
        {
            whenTrue = t.Text == "true";
            return true;
        }
        return false;
    }

    /// <summary>Writes an operand, passing an enum-type hint when it is a bare identifier.</summary>
    private void WriteOperand(Expr expr, NameMode mode, StringBuilder sb, string? enumHint)
    {
        if (expr is IdentifierExpr id && !IsCheckedNullableRead(id))
        {
            WriteIdentifier(id.Name, mode, sb, enumHint);
        }
        else
        {
            Write(expr, mode, sb);
        }
    }

    /// <summary>
    /// The enum type name an expression resolves to, else <c>null</c>. Typed where it stands, with the
    /// locals in scope (a command parameter, a <c>let</c> or lambda name), as the checker types it (P30, D16).
    /// </summary>
    private string? EnumTypeName(Expr expr)
    {
        TypeRef? type = OperandType(expr);
        // Context-aware (R13.2, #1870): the hint decides how the OTHER operand's bare enum member is
        // qualified, so a same-named value object in an unrelated context must not erase it.
        return type is not null && _index.Classify(Context, type.Name) == TypeKind.Enum ? type.Name : null;
    }

    private string Render(Expr expr, NameMode mode)
    {
        var sb = new StringBuilder();
        Write(expr, mode, sb);
        return sb.ToString();
    }

    private void Write(Expr expr, NameMode mode, StringBuilder sb)
    {
        switch (expr)
        {
            case IdentifierExpr id when IsCheckedNullableRead(id):
                {
                    var read = new StringBuilder();
                    WriteIdentifier(id.Name, mode, read);
                    sb.Append(ReadOut(read.ToString()));
                    break;
                }

            case IdentifierExpr id:
                WriteIdentifier(id.Name, mode, sb);
                break;

            case LiteralExpr lit:
                WriteLiteral(lit, sb);
                break;

            case BinaryExpr bin:
                // Keep the outer parens (this node may be embedded in a unary/conditional
                // operand) but elide redundant inner parens within associative chains.
                // A String-typed Add routes through WriteStringConcatChild so any Bool-typed
                // leaf is lowered to (boolExpr ? "true" : "false") — C#'s native bool.ToString()
                // yields "True"/"False" which diverges from the canonical cross-target "true"/"false"
                // (PHP lowers the same way; TypeScript's + already produces lowercase) (#806).
                sb.Append('(');
                if (IsStringConcat(bin))
                {
                    WriteStringConcatChild(bin.Left, mode, sb, bin.Op, rightOperand: false);
                    sb.Append(' ').Append(OperatorOf(bin.Op)).Append(' ');
                    WriteStringConcatChild(bin.Right, mode, sb, bin.Op, rightOperand: true);
                }
                else
                {
                    WriteBinaryChild(bin.Left, mode, sb, EnumTypeName(bin.Right), bin.Op, rightOperand: false);
                    sb.Append(' ').Append(OperatorOf(bin.Op)).Append(' ');
                    WriteBinaryChild(bin.Right, mode, sb, EnumTypeName(bin.Left), bin.Op, rightOperand: true);
                }
                sb.Append(')');
                break;

            case UnaryExpr un:
                sb.Append(un.Op.Symbol());
                // Parenthesize unless the operand is a bare identifier/literal or a
                // node that already self-parenthesizes. This keeps `!a` simple while
                // making `!lines.isEmpty` -> `!(Lines.Count == 0)` (not `!Lines.Count == 0`)
                // and `- -x` -> `-(-X)`.
                if (un.Operand is IdentifierExpr or LiteralExpr or BinaryExpr or ConditionalExpr or CoalesceExpr)
                {
                    Write(un.Operand, mode, sb);
                }
                else
                {
                    sb.Append('(');
                    Write(un.Operand, mode, sb);
                    sb.Append(')');
                }
                break;

            case ConditionalExpr cond when TryBoolLiterals(cond, out var whenTrue):
                // `cond ? true : false` => `cond`; `cond ? false : true` => `!(cond)`.
                if (whenTrue)
                {
                    Write(cond.Condition, mode, sb); // Write parenthesizes a binary condition
                }
                else
                {
                    sb.Append("!(");
                    Write(cond.Condition, mode, sb);
                    sb.Append(')');
                }
                break;

            case ConditionalExpr cond:
                {
                    // Each branch is written with the other branch's concrete enum, or else the expected
                    // enum, as the checker types it (P32, D23): in `if u then (let y = Active in y) else
                    // Draft` the `let` is a Status, whichever enum declaring `Active` comes last.
                    var thenEnum = ConcreteEnumName(cond.Else) ?? _expectedEnum;
                    var elseEnum = ConcreteEnumName(cond.Then) ?? _expectedEnum;
                    sb.Append('(');
                    Write(cond.Condition, mode, sb);
                    sb.Append(" ? ");
                    WithExpectedEnum(thenEnum, () => Write(cond.Then, mode, sb));
                    sb.Append(" : ");
                    WithExpectedEnum(elseEnum, () => Write(cond.Else, mode, sb));
                    sb.Append(')');
                    break;
                }

            case CoalesceExpr co when OperandType(co.Left) is { IsOptional: false } never:
                // P32, D18: a left side that is never absent makes the fallback unreachable, and C# refuses
                // `??` on a non-nullable value type (CS0019), so only the left side is written, as the Java,
                // PHP and Rust targets write it. Its type is the checker's: the left operand of `??` is
                // never a checked read (P29), so `amt ?? 0` inside `if amt.isPresent` keeps its `??`. An
                // Int joined with a Decimal fallback is a Decimal (TypeResolver.VisitCoalesce), so it is
                // widened to keep the arithmetic it takes part in decimal.
                sb.Append('(');
                if (never.Name == "Int" && OperandType(co) is { Name: "Decimal" })
                {
                    sb.Append("(decimal)(");
                    Write(co.Left, mode, sb);
                    sb.Append(')');
                }
                else
                {
                    Write(co.Left, mode, sb);
                }

                sb.Append(')');
                break;

            case CoalesceExpr co:
                {
                    sb.Append('(');
                    Write(co.Left, mode, sb);
                    sb.Append(" ?? ");

                    // The fallback is written as the left side's enum, as the checker types it (P32, D19):
                    // `sp ?? (let y = Active in y)` is a Status wherever it stands.
                    TypeRef? left = AsExpectedEnum(co.Left, OperandType(co.Left));
                    var fallbackEnum = left is not null && _index.Classify(Context, left.Name) == TypeKind.Enum ? left.Name : null;
                    WithExpectedEnum(fallbackEnum ?? _expectedEnum, () => Write(co.Right, mode, sb));
                    sb.Append(')');
                    break;
                }

            case MemberAccessExpr ma when IsCheckedNullableRead(ma):
                {
                    var read = new StringBuilder();
                    WriteMemberAccess(ma, mode, read);
                    sb.Append(ReadOut(read.ToString()));
                    break;
                }

            case MemberAccessExpr ma:
                WriteMemberAccess(ma, mode, sb);
                break;

            case CallExpr call:
                WriteCall(call, mode, sb);
                break;

            case MatchExpr m:
                WriteMatch(m, mode, sb);
                break;

            case GuardExpr g when IsPlainBool(g.Body):
                // A guard at the top of an invariant or a `requires` is written by the guard emitter
                // (`if (cond && !(body))`). One below the top (inside a lambda, on one side of `&&`,
                // in a spec body) is a rule that must hold only when its condition does, so it is
                // written `!cond || body`, the meaning the scenario interpreter gives it.
                sb.Append("(!");
                if (g.Condition is IdentifierExpr or LiteralExpr or BinaryExpr or ConditionalExpr or CoalesceExpr)
                {
                    Write(g.Condition, mode, sb); // already a single operand, or parenthesizes itself
                }
                else
                {
                    sb.Append('(');
                    Write(g.Condition, mode, sb);
                    sb.Append(')');
                }

                sb.Append(" || ");
                WriteBinaryChild(g.Body, mode, sb, enumHint: null, BinaryOp.Or, rightOperand: true);
                sb.Append(')');
                break;

            case GuardExpr g:
                // A value guard (`half: Int? = qty / 2 when qty.isPresent`, `v: Decimal? = x when flag`)
                // is absent when its condition is false, and its body is not evaluated then: a call, a
                // numeric operation or a rounding takes its operand unwrapped. The cast gives both
                // branches one nullable type; with no known type, C# infers it from the target.
                sb.Append('(').Append(Render(g.Condition, mode)).Append(" ? ");
                if (GuardedType(g.Body) is { } guarded)
                {
                    sb.Append('(').Append(guarded).Append(')');
                }

                sb.Append('(');
                Write(g.Body, mode, sb);
                sb.Append(") : null)");
                break;

            case LetExpr let:
                WriteLet(let, mode, sb);
                break;

            default:
                sb.Append("/* unsupported expression */");
                break;
        }
    }

    /// <summary>
    /// Lowers <c>let x = e (, y = e)* in body</c> to an immediately-invoked lambda
    /// with <c>var</c> locals, preserving evaluation order and giving each binding a
    /// genuinely private C# local (not a public property):
    /// <code>((Func&lt;RET&gt;)(() => { var x = EXPR; var y = EXPR; return BODY; }))()</code>
    /// Binding references render verbatim (camelCase) via the existing local machinery,
    /// exactly like lambda parameters. Bindings are registered sequentially so each
    /// value sees the previous ones, matching the language's scoping.
    /// </summary>
    private void WriteLet(LetExpr let, NameMode mode, StringBuilder sb)
    {
        // Infer the body's type to name the IIFE's delegate. On the VO bound path the let's own resolved
        // type IS its body type (the lowerer's resolver threads the binding scope when typing the whole
        // let), so read it directly; otherwise fold the bindings into the scope and re-infer.
        TypeRef? bodyType;
        if (_boundTypes is not null && _boundTypes.TryGetValue(let, out KoineType? letType))
        {
            bodyType = letType.ToTypeRef();
        }
        else
        {
            TypeScope scope = EffectiveScope();
            foreach (LetBinding b in let.Bindings)
            {
                scope = scope.With(b.Name, _resolver.TypeOf(b.Value, scope));
            }

            bodyType = _resolver.Infer(let.Body, scope);
        }

        // A bare enum member several enums declare is rendered as the expected enum's own (the hint the
        // checker types it with, P28); the delegate must return that enum too, not the one the member
        // name resolves to without a hint.
        bodyType = AsExpectedEnum(let, bodyType);

        var ret = bodyType is not null ? new CSharpTypeMapper(_index, _options).Map(bodyType) : "object";

        // Fully-qualify Func so the lowering never depends on a `using System;` in the
        // generated file's fixed using-set.
        sb.Append("((System.Func<").Append(ret).Append(">)(() => { ");

        // Emit each binding as a `var` local, registering it so later bindings and the
        // body render references to it verbatim. Save/restore guards against shadowing
        // an outer local of the same name.
        var pushed = new List<(string Name, bool WasPresent, TypeRef? Type, bool HadRename, string? PriorRename)>();
        foreach (LetBinding b in let.Bindings)
        {
            var wasPresent = _locals.Contains(b.Name);
            TypeRef? prevType = _localTypes.TryGetValue(b.Name, out TypeRef? pt) ? pt : null;

            // A binding that shadows a member of the enclosing type is emitted under a mangled
            // name, freeing the member name for a derived member's substituted body to splice
            // into (issue #1768) — same hygiene as a lambda parameter (RenderLambda).
            var hadRename = _localRenames.TryGetValue(b.Name, out var priorRename);
            if (_memberNames.Contains(b.Name))
            {
                _localRenames[b.Name] = MangleBinding(b.Name);
            }

            sb.Append("var ").Append(EmittedLocalName(b.Name)).Append(" = ");
            sb.Append(Render(b.Value, mode));
            sb.Append("; ");
            // Register only AFTER rendering the value (the value must not see itself). The local takes the
            // type its value is written as, with the expected enum as the hint, as the checker binds it
            // (P28): `let y = Active in if y == Draft then y else Active` binds a Status for a Status
            // target, so the `if` reads `y` as the concrete branch it is (P32, D23).
            PushLocal(b.Name, _resolver.Infer(b.Value, EffectiveScope(), _expectedEnum is null ? null : new TypeRef(_expectedEnum)));
            pushed.Add((b.Name, wasPresent, prevType, hadRename, priorRename));
        }

        sb.Append("return ").Append(Render(let.Body, mode)).Append("; }))()");

        // Restore the local stack in reverse so an outer binding of the same name survives.
        for (var i = pushed.Count - 1; i >= 0; i--)
        {
            (var name, var wasPresent, TypeRef? prevType, var hadRename, var priorRename) = pushed[i];
            if (wasPresent)
            {
                _locals.Add(name);
                if (prevType is not null)
                {
                    _localTypes[name] = prevType;
                }
                else
                {
                    _localTypes.Remove(name);
                }
            }
            else
            {
                PopLocal(name);
            }

            if (hadRename)
            {
                _localRenames[name] = priorRename!;
            }
            else
            {
                _localRenames.Remove(name);
            }
        }
    }

    /// <summary>
    /// The C# spelling of an enum type picked for a BARE member reference (issue #1799): its simple name
    /// for this context's own enum, and the fully namespace-qualified <c>&lt;Namespace&gt;.&lt;Enum&gt;</c>
    /// when the enum is owned by a <em>different</em> bounded context. Owner selection goes through the
    /// same shared <see cref="ModelIndex.ResolveOwner(string, string)"/> policy the DECLARED type of a
    /// member already uses, and the namespace through the same
    /// <see cref="ModelIndex.NamespaceOfTypeIn"/> + <see cref="CSharpEmitterOptions.RemapNamespace"/>
    /// pair — so a bare member and its own member's declared type always name the same C# type.
    ///
    /// <para>Fully-qualified rather than a registered <c>using</c>, mirroring
    /// <c>CSharpTypeMapper</c>'s qualified-reference branch: it needs no collector pass, never collides
    /// with a same-named local or imported type, and — the case a <c>using</c> could not fix — still
    /// resolves when a property of the enclosing type shares the enum's name, where a bare
    /// <c>Kind.Active</c> binds to the property and Roslyn reports CS0176.</para>
    /// </summary>
    private string QualifyEnumType(string enumName)
    {
        if (_resolver.Context is not { } context
            || _index.ResolveOwner(enumName, context).Owner is not { } owner
            || string.Equals(owner, context, StringComparison.Ordinal))
        {
            return enumName;
        }

        var ns = _options.RemapNamespace(_index.NamespaceOfTypeIn(owner, enumName) ?? owner);
        return ns + "." + enumName;
    }

    private void WriteIdentifier(string name, NameMode mode, StringBuilder sb, string? enumHint = null)
    {
        // Lambda parameter: rendered verbatim (escaped if a C# keyword), or under its mangled
        // name if it shadows a member (see EmittedLocalName / MangleBinding).
        if (_locals.Contains(name))
        {
            sb.Append(EmittedLocalName(name));
            return;
        }

        // Nullary value builtin such as `now` (unless shadowed by a real member).
        if (BuiltinOps.IsNullaryValueOp(name) && !_memberNames.Contains(name)
            && NullaryValueOpsCSharp.TryGetValue(name, out var csharp))
        {
            sb.Append(csharp);
            return;
        }

        // Enum member reference -> qualify as EnumName.Member, resolving a shared
        // member against the comparison context (enumHint) or the expected enum
        // type of the surrounding expression, when available. Owners are scoped to
        // what's visible from this translator's own context (#1739) so an enum only
        // reachable through an unrelated context can't win the last-write-wins fallback.
        if (!_memberNames.Contains(name))
        {
            IReadOnlyList<string> owners = _index.EnumsDeclaring(_resolver.Context, name);
            if (owners.Count > 0)
            {
                var hint = enumHint ?? _expectedEnum;
                var enumType = hint is not null && owners.Contains(hint)
                    ? hint
                    : owners.Count == 1
                        ? owners[0]
                        : _enumMemberToType.TryGetValue(name, out var fallback) && owners.Contains(fallback)
                            ? fallback
                            : owners[0];
                sb.Append(QualifyEnumType(enumType)).Append('.').Append(CSharpNaming.EscapeIdentifier(name));
                return;
            }
        }

        if (_memberNames.Contains(name))
        {
            // A receiver (the static-spec `x`) makes members property accesses on it.
            if (_memberReceiver is not null)
            {
                sb.Append(_memberReceiver).Append('.').Append(CSharpNaming.ToPascalCase(name));
            }
            else if (mode == NameMode.Parameter)
            {
                // A stored field IS the constructor parameter of the same name; a derived member is
                // not a parameter at all, so its derivation is substituted instead (issue #1756).
                if (!TryWriteDerivedBody(name, sb))
                {
                    sb.Append(CSharpNaming.ToCamelCase(name));
                }
            }
            else
            {
                sb.Append(CSharpNaming.ToPascalCase(name));
            }

            return;
        }

        // A spec reference (R10.1): inline its body, recursively, in the current mode.
        // Cycle detection at validation time guarantees this terminates.
        if (_specBodies.TryGetValue(name, out Expr? specBody) && _inliningSpecs.Add(name))
        {
            sb.Append('(');
            Write(specBody, mode, sb);
            sb.Append(')');
            _inliningSpecs.Remove(name);
            return;
        }

        // Unknown identifier: emit as-is (best effort).
        sb.Append(name);
    }

    /// <summary>
    /// Substitutes a <b>derived</b> member's defining expression at its reference site, parenthesized
    /// and translated in the same (parameter) scope, returning <c>false</c> when
    /// <paramref name="name"/> is not derived.
    /// <para>
    /// Issue #1756. A value object's <c>invariant</c> guards are emitted at the TOP of the constructor,
    /// before the backing fields are assigned — deliberately, so an invalid instance is never even
    /// partially constructed — and every member reference in them renders as the constructor parameter
    /// of the same name. That is exact for a <em>stored</em> field, which IS a parameter, but a derived
    /// member has neither a parameter nor an assigned property to read at that point: the guard used to
    /// emit a bare name that bound to nothing (<c>CS0103</c>). Inlining the derivation over the
    /// parameters keeps the validate-before-assign ordering and evaluates exactly what the property
    /// will later compute.
    /// </para>
    /// <para>
    /// Substitution recurses (a derived member may be defined over another one) and is bounded by a
    /// visited set. The set is scoped to the path currently being expanded — released in the
    /// <c>finally</c> — so a diamond (one guard reaching a derivation along two paths) substitutes on
    /// both, and only genuine re-entry, i.e. a <em>cyclic</em> derivation, hits the bail-out. A cycle is
    /// NOT rejected upstream today (the only cycle validator is <c>KOI1003</c>, for specs), so that
    /// bail-out degrades to the pre-#1756 bare name and its <c>CS0103</c> rather than recursing forever
    /// — a loud failure on a model that is already broken (it also emits mutually-recursive get-only
    /// properties). Tracked separately; the emitter's job here is only to not hang.
    /// </para>
    /// <para>
    /// Substitution is also refused where the reference site would <b>capture</b> the derivation's free
    /// names — but only when that capture cannot be fixed by renaming. A lambda/<c>let</c> binding that
    /// shadows a member of the enclosing type (<c>lines.all(rate =&gt; rate &lt; total)</c>, where the
    /// lambda's own <c>rate</c> would otherwise shadow the constructor parameter of the same name) is
    /// itself emitted under a mangled name (issue #1768, <see cref="RenderLambda"/>/<c>WriteLet</c>), so
    /// the member name stays free and substitution proceeds safely. Only a local the emitter genuinely
    /// cannot rename — a command/factory/service parameter pushed directly via <see cref="PushLocal"/>,
    /// whose name IS the emitted public C# signature — still forces the bail-out, leaving the pre-#1756
    /// bare name and its loud <c>CS0103</c> instead of trading a build break for an unsound aggregate
    /// (<see cref="WouldBeCaptured"/> draws exactly this line). A binding that shadows nothing the body
    /// needs (<c>lines.all(x =&gt; x &lt; total)</c>) was never renamed and still substitutes, as before.
    /// </para>
    /// </summary>
    private bool TryWriteDerivedBody(string name, StringBuilder sb)
    {
        if (!_derivedBodies.TryGetValue(name, out DerivedMember member) || !_inliningDerived.Add(name))
        {
            return false;
        }

        if (_locals.Count > 0 && WouldBeCaptured(member.Body, new HashSet<string>(StringComparer.Ordinal)))
        {
            _inliningDerived.Remove(name);
            return false;
        }

        // A derived member of enum type expects its own enum, exactly as the property body does
        // (`EnumExpected` on the derived-property path), so a bare shared member qualifies correctly.
        var outerExpectedEnum = _expectedEnum;
        _expectedEnum = member.ExpectedEnum;

        // member.Body is defined at the enclosing type's OWN top level, so every free name inside it
        // is a member reference — never a locally-scoped binding. WouldBeCaptured just proved no
        // UNRENAMED local collides with one of those names, so the only local state that could still
        // match is a RENAMED lambda/let binding (issue #1768): it is emitted under a DIFFERENT
        // identifier, which is exactly why the original name is safe to give to the member. But
        // WriteIdentifier resolves purely by name, with no notion of "this identifier came from a
        // spliced-in outer body, not the current lambda" — left as-is, a name shared with an active
        // renamed local would still be rendered under ITS rename (reading the lambda's element, not
        // the member) here. Suppress the outer local/type/rename scope for the splice so free names in
        // member.Body resolve as members, then restore it immediately after so the rest of the
        // surrounding expression keeps seeing the active locals unchanged.
        var savedLocals = new HashSet<string>(_locals, StringComparer.Ordinal);
        var savedLocalTypes = new Dictionary<string, TypeRef>(_localTypes, StringComparer.Ordinal);
        var savedLocalRenames = new Dictionary<string, string>(_localRenames, StringComparer.Ordinal);
        _locals.Clear();
        _localTypes.Clear();
        _localRenames.Clear();

        try
        {
            if (_hoisted is { } hoisted && CanHoist(member))
            {
                // Dependencies hoist while rendering the body, so they land in the list first (topo order).
                if (!_emittedDerived.Contains(name) && !hoisted.Exists(h => h.Name == name))
                {
                    var inner = new StringBuilder();
                    Write(member.Body, NameMode.Parameter, inner);
                    hoisted.Add((name, inner.ToString()));
                }

                sb.Append(HoistedName(name));
                return true;
            }

            sb.Append('(');
            Write(member.Body, NameMode.Parameter, sb);
            sb.Append(')');
        }
        finally
        {
            _locals.Clear();
            _locals.UnionWith(savedLocals);
            _localTypes.Clear();
            foreach (KeyValuePair<string, TypeRef> kv in savedLocalTypes)
            {
                _localTypes[kv.Key] = kv.Value;
            }

            _localRenames.Clear();
            foreach (KeyValuePair<string, string> kv in savedLocalRenames)
            {
                _localRenames[kv.Key] = kv.Value;
            }

            _expectedEnum = outerExpectedEnum;
            _inliningDerived.Remove(name);
        }

        return true;
    }

    /// <summary>
    /// Whether any name reachable from <paramref name="body"/> — following references to further derived
    /// members — is currently bound as a local THE EMITTER COULD NOT RENAME, i.e. whether splicing the
    /// body here would rebind it. A local the emitter renamed (a lambda/<c>let</c> binding shadowing a
    /// member, mangled by <see cref="RenderLambda"/>/<c>WriteLet</c>, issue #1768) is emitted under a
    /// different identifier, so it can no longer capture anything — only a local present in
    /// <see cref="_locals"/> with no entry in <see cref="_localRenames"/> (an externally
    /// <see cref="PushLocal"/>'d command/factory/service parameter, whose name is a public signature and
    /// so is never renamed) still forces a refusal.
    /// </summary>
    private bool WouldBeCaptured(Expr body, HashSet<string> visited)
    {
        foreach (var referenced in MemberAnalysis.ReferencedIdentifiers(body))
        {
            // A local the emitter renamed (a lambda/let binding shadowing a member) is emitted under a
            // mangled name, so it can no longer capture the derivation's free names. Only a local the
            // emitter cannot rename — a command/factory parameter, whose name is a public signature —
            // still forces the loud refusal.
            if (_locals.Contains(referenced) && !_localRenames.ContainsKey(referenced))
            {
                return true;
            }

            if (_derivedBodies.TryGetValue(referenced, out DerivedMember nested)
                && visited.Add(referenced)
                && WouldBeCaptured(nested.Body, visited))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Renders a <c>matches</c> guard. Under the default <see cref="RegexMode.Inline"/> this is the bounded
    /// <c>Regex.IsMatch(target, @"pat", RegexOptions.None, TimeSpan.FromMilliseconds(N))</c>: the match
    /// timeout bounds catastrophic backtracking so an author-supplied pattern in a value-object/entity guard
    /// cannot run unbounded on adversarial input (a ReDoS sink, #641); a timed-out match throws a contained
    /// <c>RegexMatchTimeoutException</c> rather than hanging. Under the opt-in
    /// <see cref="RegexMode.SourceGenerated"/> AND on a translator opted in via
    /// <see cref="EnableGeneratedRegexForm"/> (the value-object / entity emitters), it instead calls a cached,
    /// allocation-free <c>[GeneratedRegex]</c> partial method (<c>&lt;Name&gt;().IsMatch(target)</c>) compiled
    /// once ahead of time — the SAME pattern, <c>RegexOptions.None</c> and timeout, so match behavior is
    /// identical; only the evaluation strategy differs (issue #795). The collected method is recorded for the
    /// emitter to declare and to stamp the containing type <c>partial</c>. Every other translator keeps the
    /// inline form, so a <c>matches</c> in a spec/service/validator never calls an undeclared method.
    /// </summary>
    private void WriteMatch(MatchExpr m, NameMode mode, StringBuilder sb)
    {
        if (_emitGeneratedRegexForm && _options.RegexMode == RegexMode.SourceGenerated)
        {
            var methodName = CSharpNaming.EscapeIdentifier(MatchBaseName(m.Target) + "Regex" + _generatedRegexMethods.Count);
            _generatedRegexMethods.Add((methodName, m.Pattern, _options.RegexMatchTimeoutMs));
            sb.Append(methodName).Append("().IsMatch(");
            Write(m.Target, mode, sb);
            sb.Append(')');
            return;
        }

        sb.Append("Regex.IsMatch(");
        Write(m.Target, mode, sb);
        sb.Append(", @\"").Append(CSharpNaming.VerbatimContent(m.Pattern))
            .Append("\", RegexOptions.None, TimeSpan.FromMilliseconds(")
            .Append(_options.RegexMatchTimeoutMs).Append("))");
    }

    /// <summary>
    /// The PascalCase base for a generated regex method name, taken from the matched target: the field name
    /// when the target is a bare identifier (<c>raw matches /…/</c> → <c>Raw</c>), else a generic
    /// <c>Match</c> fallback for a compound target. Combined with the per-type counter and run through
    /// <see cref="CSharpNaming.EscapeIdentifier"/>, this yields a deterministic, collision-free method name.
    /// </summary>
    private static string MatchBaseName(Expr target) =>
        target is IdentifierExpr id ? CSharpNaming.ToPascalCase(id.Name) : "Match";

    private void WriteMemberAccess(MemberAccessExpr ma, NameMode mode, StringBuilder sb)
    {
        // Explicitly qualified enum-member access: `Kind.Active` -> `Other.Kind.Active`. Context-first
        // (R13.2): a same-named enum in another context must not shadow this one's own declaration.
        // Routes through the same QualifyEnumType helper as the bare-member branch (#1799) so both
        // spellings of a reference to the same foreign enum render identically (#1802).
        if (ma.Target is IdentifierExpr qualifier && !_memberNames.Contains(qualifier.Name)
            && !_locals.Contains(qualifier.Name) && _index.Classify(_resolver.Context, qualifier.Name) == TypeKind.Enum)
        {
            sb.Append(QualifyEnumType(qualifier.Name)).Append('.').Append(CSharpNaming.EscapeIdentifier(ma.MemberName));
            return;
        }

        var t = Render(ma.Target, mode);

        // A user type that declares a member named after a built-in member-op (isEmpty/trim/…)
        // shadows the op shortcut — emit a plain property access, exactly mirroring the #605
        // semantic resolution one layer down. Without this, a field named e.g. `isEmpty` would
        // resolve correctly yet still emit `t.Count == 0`, which fails to compile (#672).
        if (_resolver.Infer(ma.Target, EffectiveScope()) is { } receiverType
            && _index.TryGetMemberType(receiverType.Qualifier ?? _resolver.Context, receiverType.Name, ma.MemberName, out _))
        {
            sb.Append(t).Append('.').Append(CSharpNaming.ToPascalCase(ma.MemberName));
            return;
        }

        switch (ma.MemberName)
        {
            // Collection ops.
            case "isEmpty":
                sb.Append(t).Append(".Count == 0");
                return;
            case "isNotEmpty":
                sb.Append(t).Append(".Count != 0");
                return;
            case "count":
                sb.Append(t).Append(".Count");
                return;
            // String ops.
            case "length":
                sb.Append(t).Append(".Length");
                return;
            case "trim":
                sb.Append(t).Append(".Trim()");
                return;
            case "lower":
                sb.Append(t).Append(".ToLowerInvariant()");
                return;
            case "upper":
                sb.Append(t).Append(".ToUpperInvariant()");
                return;
            case "isBlank":
                sb.Append("string.IsNullOrWhiteSpace(").Append(t).Append(')');
                return;
            // Numeric op on a single value. System.Math is spelled out: the using-collector does not
            // key off `Math`, and the overloads cover both int and decimal.
            // Only on a receiver known to be an Int or a Decimal: by name alone `abs` could be a member
            // the resolver cannot see, and that stays a plain member access (the default below).
            case "abs" when IsNumericUse(ma, ma.Target):
                sb.Append("System.Math.Abs(").Append(NumericOperand(ma.Target, t)).Append(')');
                return;
            // Optional presence checks.
            case "isPresent":
                sb.Append(t).Append(" is not null");
                return;
            case "isNone":
                sb.Append(t).Append(" is null");
                return;
            // Plain field access.
            default:
                sb.Append(t).Append('.').Append(CSharpNaming.ToPascalCase(ma.MemberName));
                return;
        }
    }

    /// <summary>
    /// True when <paramref name="receiver"/> is known to be an Int or a Decimal, which is what makes
    /// <c>.abs</c>, <c>.min(b)</c>, <c>.max(b)</c> and <c>.clamp(low, high)</c> the numeric built-ins.
    /// </summary>
    private bool IsNumericReceiver(Expr receiver) =>
        _resolver.Infer(receiver, EffectiveScope()) is { } type && BuiltinOps.IsNumeric(type.Name);

    /// <summary>
    /// True when <paramref name="use"/> is a numeric operation. The checker's own answer comes first: it
    /// recorded each node it validated as one, so the emitter cannot disagree with it where its scope
    /// here lacks a type. Inferring the receiver covers an expression the checker never saw.
    /// </summary>
    /// <summary>
    /// The C# literal for a member default that holds a numeric operation (<c>2.125.round(2)</c>,
    /// <c>(-3).abs</c>), or <c>null</c> when the default holds none or cannot be worked out here. C#
    /// writes these operations as calls to <c>System.Math</c>, and a call is not a constant, so it
    /// cannot be a parameter default (CS1736). A default reads no member, so its value is known now:
    /// it is computed with the same <c>System.Math</c> calls and the same <c>decimal</c> arithmetic
    /// the emitted call would use, and written as a literal.
    /// </summary>
    public string? ConstantDefault(Expr initializer)
    {
        var finder = new NumericOperationFinder(this);
        finder.Visit(initializer);
        if (!finder.Found || FoldNumeric(initializer) is not { } folded)
        {
            return null;
        }

        var text = folded.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return folded.IsInt ? text : text + "m";
    }

    /// <summary>The value of a numeric expression over literals, as the emitted C# computes it; <c>null</c> for anything else.</summary>
    private (decimal Value, bool IsInt)? FoldNumeric(Expr expr)
    {
        try
        {
            switch (expr)
            {
                case LiteralExpr { Kind: LiteralKind.Int } i
                    when int.TryParse(i.Text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var whole):
                    return (whole, true);
                case LiteralExpr { Kind: LiteralKind.Decimal } d
                    when decimal.TryParse(d.Text, System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var number):
                    return (number, false);
                case UnaryExpr { Op: UnaryOp.Negate } neg when FoldNumeric(neg.Operand) is { } operand:
                    return Whole(-operand.Value, operand.IsInt);
                case BinaryExpr b when FoldNumeric(b.Left) is { } l && FoldNumeric(b.Right) is { } r:
                    var bothInt = l.IsInt && r.IsInt;
                    return b.Op switch
                    {
                        BinaryOp.Add => Whole(l.Value + r.Value, bothInt),
                        BinaryOp.Sub => Whole(l.Value - r.Value, bothInt),
                        BinaryOp.Mul => Whole(l.Value * r.Value, bothInt),
                        // int / int truncates in C#; a zero divisor is left to the unfolded expression.
                        BinaryOp.Div when r.Value != 0 => bothInt
                            ? Whole(decimal.Truncate(l.Value / r.Value), true)
                            : (l.Value / r.Value, false),
                        _ => null
                    };
                case MemberAccessExpr { MemberName: "abs" } abs when FoldNumeric(abs.Target) is { } target:
                    return Whole(System.Math.Abs(target.Value), target.IsInt);
                case CallExpr { Method: "min", Args: [var other] } min when FoldNumeric(min.Target) is { } a && FoldNumeric(other) is { } b2:
                    return (System.Math.Min(a.Value, b2.Value), a.IsInt && b2.IsInt);
                case CallExpr { Method: "max", Args: [var other] } max when FoldNumeric(max.Target) is { } a && FoldNumeric(other) is { } b2:
                    return (System.Math.Max(a.Value, b2.Value), a.IsInt && b2.IsInt);
                case CallExpr { Method: "clamp", Args: [var low, var high] } clamp
                    when FoldNumeric(clamp.Target) is { } x && FoldNumeric(low) is { } lo && FoldNumeric(high) is { } hi:
                    return (System.Math.Max(lo.Value, System.Math.Min(x.Value, hi.Value)), x.IsInt && lo.IsInt && hi.IsInt);
                case CallExpr round when RoundingCall.Resolve(round, _index) is { } rounding && FoldNumeric(round.Target) is { } unrounded:
                    return (System.Math.Round(unrounded.Value, rounding.Places,
                        rounding.Mode == RoundingMode.HalfEven ? System.MidpointRounding.ToEven : System.MidpointRounding.AwayFromZero), false);
                default:
                    return null;
            }
        }
        catch (System.OverflowException)
        {
            return null;
        }

        // An Int result must fit C#'s int, as the emitted arithmetic would have to.
        static (decimal, bool)? Whole(decimal value, bool isInt) =>
            isInt && value is < int.MinValue or > int.MaxValue ? null : (value, isInt);
    }

    private sealed class NumericOperationFinder(CSharpExpressionTranslator owner) : ExprWalker
    {
        public bool Found { get; private set; }

        protected override void VisitMemberAccess(MemberAccessExpr n)
        {
            Found |= BuiltinOps.NumericMemberOps.Contains(n.MemberName) && owner.IsNumericUse(n, n.Target);
            base.VisitMemberAccess(n);
        }

        protected override void VisitCall(CallExpr n)
        {
            Found |= (BuiltinOps.IsNumericCallShape(n) || RoundingCall.IsWrittenAsRounding(n)) && owner.IsNumericUse(n, n.Target);
            base.VisitCall(n);
        }
    }

    private bool IsNumericUse(Expr use, Expr receiver) =>
        _index.IsNumericOperation(use) || IsNumericReceiver(receiver);

    /// <summary>
    /// An operand of a numeric operation, as a non-nullable C# value. The checker only admits an optional
    /// one where <c>isPresent</c> narrowed it, and <c>System.Math</c> has no overload for <c>decimal?</c>
    /// or <c>int?</c>, so a narrowed optional is read through <c>.Value</c>.
    /// </summary>
    private string NumericOperand(Expr operand, string rendered)
    {
        if (OperandType(operand) is not { IsOptional: true })
        {
            return rendered;
        }

        return operand is IdentifierExpr or MemberAccessExpr ? rendered + ".Value" : "(" + rendered + ").Value";
    }

    /// <summary>
    /// The type of an operand or an argument where it stands. The bound types of a value object know
    /// its members only, so a <c>let</c> or lambda name has none there; it is then inferred with the
    /// locals in scope, as it is for an entity.
    /// </summary>
    private TypeRef? OperandType(Expr operand)
    {
        // A local that has a member's name hides it. The bound type was worked out with the member in
        // view, so for an operand that reads such a name the locals decide.
        if (_boundTypes is not null && !ReadsLocal(operand) && _boundTypes.TryGetValue(operand, out KoineType? bound)
            && bound.ToTypeRef() is { } known)
        {
            return known;
        }

        return _resolver.Infer(operand, EffectiveScope());
    }

    private bool ReadsLocal(Expr expr)
    {
        if (_localTypes.Count == 0)
        {
            return false;
        }

        var names = new IdentifierNames();
        names.Visit(expr);
        return names.Found.Any(_localTypes.ContainsKey);
    }

    private sealed class IdentifierNames : ExprWalker
    {
        public HashSet<string> Found { get; } = new(StringComparer.Ordinal);

        protected override void VisitIdentifier(IdentifierExpr n) => Found.Add(n.Name);
    }

    /// <summary>
    /// The service operation <paramref name="call"/> names, if it is a call of one. What the checker
    /// resolved is taken first; an emitter run without validation resolves it the same way.
    /// </summary>
    private OperationCall.Resolved? ResolveOperationCall(CallExpr call)
    {
        if (_index.TryGetOperationCall(call, out OperationCall.Resolved noted))
        {
            return noted;
        }

        return call.Target is IdentifierExpr receiver && !EffectiveScope().Contains(receiver.Name)
            ? OperationCall.Resolve(call, _index, Context)
            : null;
    }

    /// <summary>
    /// <c>Rates.commission(gross, rate)</c>: the generated service class is stateless and, since every
    /// operation of a callable service has a body, concrete, so the call is made on a new instance.
    /// </summary>
    private void WriteOperationCall(CallExpr call, OperationCall.Resolved called, NameMode mode, StringBuilder sb)
    {
        sb.Append("new ").Append(QualifyService(called.Service)).Append("().")
          .Append(CSharpNaming.ToPascalCase(called.Operation.Name)).Append('(');
        var outerExpectedEnum = _expectedEnum;
        try
        {
            WriteOperationArguments(call, called, mode, sb);
        }
        finally
        {
            _expectedEnum = outerExpectedEnum;
        }

        sb.Append(')');
    }

    /// <summary>
    /// The nullable C# type a guarded value has, or <c>null</c> when its type is not known here. A body
    /// whose own type cannot pick an enum (a bare member several enums declare) takes the expected enum,
    /// the one its member is written with (P32, D21): <c>Active when u</c> for a <c>Status?</c> is a
    /// <c>Status?</c>, not the <c>Phase?</c> declared last.
    /// </summary>
    private string? GuardedType(Expr body) =>
        AsExpectedEnum(body, OperandType(body)) is { } type
            ? new CSharpTypeMapper(_index, _options).Map(type with { IsOptional = true })
            : null;

    /// <summary>
    /// The enum <paramref name="expr"/> is whatever enum it is read with, or <c>null</c> when it is not an
    /// enum or its enum is only the guess a bare shared member gives (<see cref="TypeResolver.ConcreteEnum"/>),
    /// typed with the locals in scope.
    /// </summary>
    private string? ConcreteEnumName(Expr expr) =>
        _resolver.ConcreteEnum(expr, EffectiveScope()) is { } type && _index.Classify(Context, type.Name) == TypeKind.Enum
            ? type.Name
            : null;

    /// <summary>
    /// <paramref name="type"/>, the type of <paramref name="expr"/>, as the expected enum when the
    /// expression's own type is only the guess a bare shared member gives without a hint and the expected
    /// enum is one the expression can be (P28, P32): the enum its members are written with.
    /// </summary>
    private TypeRef? AsExpectedEnum(Expr expr, TypeRef? type)
    {
        if (_expectedEnum is not null && type is not null && type.Name != _expectedEnum
            && _index.Classify(Context, type.Name) == TypeKind.Enum
            && _resolver.Infer(expr, EffectiveScope(), new TypeRef(_expectedEnum))?.Name == _expectedEnum)
        {
            return type with { Name = _expectedEnum };
        }

        return type;
    }

    /// <summary>
    /// The C# spelling of the service class a call is made on: its simple name where the expression is
    /// emitted for the service's own context, whose namespace the class is in, and the full
    /// <c>global::</c> name anywhere else. That is a shared-kernel type, emitted into the kernel's
    /// namespace, and another context's request validator restating an imported value's invariant;
    /// there the simple name would not resolve, or would name that context's own service.
    /// </summary>
    private string QualifyService(ServiceDecl service) =>
        OperationCall.ContextOf(service, _index) is { } owner && !string.Equals(owner, Context, StringComparison.Ordinal)
            ? "global::" + _options.RemapNamespace(owner) + "." + service.Name
            : service.Name;

    private void WriteOperationArguments(CallExpr call, OperationCall.Resolved called, NameMode mode, StringBuilder sb)
    {
        for (var i = 0; i < call.Args.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            Expr arg = call.Args[i];
            TypeRef parameter = called.Operation.Parameters[i].Type;

            // A bare enum member is qualified by the parameter's own enum, as an assignment's is.
            _expectedEnum = _index.Classify(Context, parameter.Name) == TypeKind.Enum ? parameter.Name : null;
            var rendered = Render(arg, mode);

            // The checker admits an optional argument for a required parameter only where `isPresent`
            // narrowed it, so the value is there; C# still needs it unwrapped.
            TypeRef? type = OperandType(arg);
            if (!parameter.IsOptional && type is { IsOptional: true })
            {
                rendered = BuiltinOps.IsNumeric(type.Name)
                    ? NumericOperand(arg, rendered)
                    : $"({rendered} ?? throw new System.InvalidOperationException(\"narrowed by isPresent\"))";
            }

            sb.Append(rendered);
        }
    }

    private void WriteCall(CallExpr call, NameMode mode, StringBuilder sb)
    {
        if (ResolveOperationCall(call) is { } called)
        {
            WriteOperationCall(call, called, mode, sb);
            return;
        }

        var t = Render(call.Target, mode);
        var op = call.Method;

        switch (op)
        {
            // String / collection membership (both map to .Contains).
            case "startsWith":
                sb.Append(t).Append(".StartsWith(").Append(Render(call.Args[0], mode)).Append(')');
                return;
            case "endsWith":
                sb.Append(t).Append(".EndsWith(").Append(Render(call.Args[0], mode)).Append(')');
                return;
            case "contains":
                {
                    // The argument is typed against the collection's element, not the expected enum (D16, P30);
                    // the collection is typed with the locals in scope, and when it is not known the expected
                    // enum stays.
                    string? element = TypeResolver.ElementOf(OperandType(call.Target)) is { } e
                        ? _index.Classify(e.Qualifier ?? Context, e.Name) == TypeKind.Enum ? e.Name : null
                        : _expectedEnum;
                    string argument = "";
                    WithExpectedEnum(element, () => argument = Render(call.Args[0], mode));
                    sb.Append(t).Append(".Contains(").Append(argument).Append(')');
                    return;
                }

            // Collection predicates / aggregations (lambda argument).
            case "all":
                sb.Append(t).Append(".All(").Append(RenderLambda(call, mode)).Append(')');
                return;
            case "any":
                sb.Append(t).Append(".Any(").Append(RenderLambda(call, mode)).Append(')');
                return;
            case "none":
                sb.Append('!').Append(t).Append(".Any(").Append(RenderLambda(call, mode)).Append(')');
                return;
            // Numeric calls on a single value. An Int argument beside a Decimal one converts
            // implicitly, so the decimal overload is chosen exactly as Koine's promotion rule says.
            // Only on a receiver known to be numeric: a spec named `clamp`, `min` or `max` on another
            // type keeps its own lowering (the default below).
            case "min" when BuiltinOps.IsNumericCallShape(call) && IsNumericUse(call, call.Target):
                sb.Append("System.Math.Min(").Append(NumericOperand(call.Target, t)).Append(", ")
                  .Append(NumericOperand(call.Args[0], Render(call.Args[0], mode))).Append(')');
                return;
            case "max" when BuiltinOps.IsNumericCallShape(call) && IsNumericUse(call, call.Target):
                sb.Append("System.Math.Max(").Append(NumericOperand(call.Target, t)).Append(", ")
                  .Append(NumericOperand(call.Args[0], Render(call.Args[0], mode))).Append(')');
                return;
            case RoundingCall.Op when IsNumericUse(call, call.Target) && RoundingCall.Resolve(call, _index) is { } rounding:
                // The places and the mode are those the model states; nothing is left to a default
                // of the runtime (System.Math.Round's own default happens to be half to even).
                sb.Append("System.Math.Round(").Append(NumericOperand(call.Target, t)).Append(", ")
                  .Append(rounding.Places.ToString(System.Globalization.CultureInfo.InvariantCulture))
                  .Append(rounding.Mode == RoundingMode.HalfEven
                      ? ", System.MidpointRounding.ToEven)"
                      : ", System.MidpointRounding.AwayFromZero)");
                return;
            case "clamp" when IsNumericUse(call, call.Target):
                // low.max(x.min(high)), not System.Math.Clamp: that one throws when low > high, and
                // Koine's clamp is total (the result is then `low`).
                sb.Append("System.Math.Max(").Append(NumericOperand(call.Args[0], Render(call.Args[0], mode)))
                  .Append(", System.Math.Min(").Append(NumericOperand(call.Target, t)).Append(", ")
                  .Append(NumericOperand(call.Args[1], Render(call.Args[1], mode))).Append("))");
                return;
            case "min":
                WriteMinMax(call, t, mode, sb, isMin: true);
                return;
            case "max":
                WriteMinMax(call, t, mode, sb, isMin: false);
                return;
            case "sum":
                WriteSum(call, t, mode, sb);
                return;
            case "distinctBy":
                // "all distinct by the selector": count of distinct keys equals count.
                sb.Append(t).Append(".Select(").Append(RenderLambda(call, mode))
                  .Append(").Distinct().Count() == ").Append(t).Append(".Count");
                return;

            default:
                // A spec call: `o.IsLarge()` invokes a declared spec (a boolean predicate) on a
                // parameter of the spec's target type. Specs emit as boolean extension methods on
                // that type, so the call translates to the same extension-method invocation —
                // keeping the named, single-source-of-truth predicate at the call site.
                if (call.Args.Count == 0
                    && _resolver.Infer(call.Target, EffectiveScope()) is { } receiverType
                    && _index.TryGetSpec(receiverType.Name, op, out SpecDecl spec))
                {
                    sb.Append(t).Append('.').Append(CSharpNaming.ToPascalCase(spec.Name)).Append("()");
                    return;
                }

                // Unreachable for a validated model (every call is a builtin or a declared spec).
                throw new NotSupportedException($"C# emitter has no lowering for call '{op}'.");
        }
    }

    private void WriteSum(CallExpr call, string target, NameMode mode, StringBuilder sb)
    {
        // Numeric selector -> LINQ Sum (returns 0 for an empty sequence).
        // Value-object selector -> fold with the generated operator+. A value object
        // has no identity/zero element, so an EMPTY collection cannot fold; rather than
        // leak LINQ's opaque "Sequence contains no elements" InvalidOperationException,
        // we guard the fold and throw a DomainInvariantViolationException with a clear
        // message. (Until Koine models a zero — roadmap R9 — there is no neutral seed.)
        TypeRef? selectorType = InferSelectorType(call);
        if (_resolver.IsValueLike(selectorType))
        {
            // Materialize the projection, then guard emptiness with a list pattern: a
            // non-empty list folds with the generated operator+ (over NON-nullable elements,
            // so no nullable warnings), while an empty list throws a clear domain error
            // rather than leaking LINQ's opaque "Sequence contains no elements".
            // The whole thing is parenthesized so the low-precedence `throw`/`?:` stays
            // self-contained when this sum is embedded in a larger expression.
            var voName = selectorType!.Name;
            var rule = $"cannot sum an empty collection of {voName} (no zero value)";
            // Unique binding name so sibling sums in one expression never collide.
            var bind = "__sum" + _sumCounter++;
            sb.Append('(').Append(target).Append(".Select(").Append(RenderLambda(call, mode))
              .Append(").ToList() is { Count: > 0 } ").Append(bind)
              .Append(" ? ").Append(bind).Append(".Aggregate((a, b) => a + b)")
              .Append(" : throw new DomainInvariantViolationException(type: \"")
              .Append(voName).Append("\", rule: \"").Append(rule).Append("\"))");
        }
        else
        {
            sb.Append(target).Append(".Sum(").Append(RenderLambda(call, mode)).Append(')');
        }
    }

    private void WriteMinMax(CallExpr call, string target, NameMode mode, StringBuilder sb, bool isMin)
    {
        // The semantic checker constrains min/max selectors to comparable scalars (numeric
        // value types, incl. Decimal — see ExpressionChecker), so the projected sequence is
        // always a NON-nullable value type and LINQ's .Min()/.Max() throws the opaque
        // InvalidOperationException("Sequence contains no elements") on an EMPTY collection.
        // Mirror WriteSum (and the TS #610 / Python / Rust targets): materialize the
        // projection once, then a list pattern folds a non-empty list with .Min()/.Max() and
        // an empty one throws a clear DomainInvariantViolationException instead of leaking
        // LINQ's exception. Parenthesized so the low-precedence throw/?: stays self-contained
        // when this min/max is embedded in a larger expression.
        var op = isMin ? "min" : "max";
        var fold = isMin ? "Min" : "Max";
        var rule = $"cannot take {op} of an empty collection (no value)";
        // Unique binding name (sharing _sumCounter) so sibling aggregates in one expression never collide.
        var bind = "__mm" + _sumCounter++;
        sb.Append('(').Append(target).Append(".Select(").Append(RenderLambda(call, mode))
          .Append(").ToList() is { Count: > 0 } ").Append(bind)
          .Append(" ? ").Append(bind).Append('.').Append(fold).Append("()")
          .Append(" : throw new DomainInvariantViolationException(type: \"collection\", rule: \"")
          .Append(rule).Append("\"))");
    }

    /// <summary>The inferred type a collection call's lambda selector produces.</summary>
    private TypeRef? InferSelectorType(CallExpr call)
    {
        // On the VO bound path the aggregate call's own resolved type IS the selector type (the lowerer's
        // resolver threads the lambda-parameter scope when typing the whole call), so read it directly.
        if (_boundTypes is not null && _boundTypes.TryGetValue(call, out KoineType? bound))
        {
            return bound.ToTypeRef();
        }

        TypeScope scope = EffectiveScope();
        TypeRef? element = TypeResolver.ElementOf(_resolver.Infer(call.Target, scope));
        if (element is not null && call.Args is [LambdaExpr lambda])
        {
            return _resolver.Infer(lambda.Body, scope.With(lambda.Parameter, KoineType.From(element, _index)));
        }

        return null;
    }

    private string RenderLambda(CallExpr call, NameMode mode)
    {
        if (call.Args is not [LambdaExpr lambda])
        {
            return "/* expected lambda */";
        }

        // Save/restore: a lambda parameter that shadows an outer local (e.g. a
        // command parameter of the same name) must not delete the outer binding.
        var wasPresent = _locals.Contains(lambda.Parameter);
        var hadType = _localTypes.TryGetValue(lambda.Parameter, out TypeRef? priorType);
        _locals.Add(lambda.Parameter);

        // A parameter that shadows a member of the enclosing type is emitted under a mangled
        // name, freeing the member name so a derived member's substituted body (TryWriteDerivedBody)
        // can splice in without this lambda's own binding capturing it (issue #1768).
        var hadRename = _localRenames.TryGetValue(lambda.Parameter, out var priorRename);
        if (_memberNames.Contains(lambda.Parameter))
        {
            _localRenames[lambda.Parameter] = MangleBinding(lambda.Parameter);
        }

        // Register the lambda parameter's element type so a spec call on it
        // (`os.any(o => o.IsLarge())`) resolves its receiver the same way the validator does.
        TypeRef? element = TypeResolver.ElementOf(_resolver.Infer(call.Target, EffectiveScope()));
        if (element is not null)
        {
            _localTypes[lambda.Parameter] = element;
        }

        var body = Render(lambda.Body, mode);

        // Capture the emitted header name BEFORE restoring — the restore below drops the
        // rename mapping the header needs.
        var emittedParameter = EmittedLocalName(lambda.Parameter);

        if (!wasPresent)
        {
            _locals.Remove(lambda.Parameter);
        }

        if (hadType)
        {
            _localTypes[lambda.Parameter] = priorType!;
        }
        else
        {
            _localTypes.Remove(lambda.Parameter);
        }

        if (hadRename)
        {
            _localRenames[lambda.Parameter] = priorRename!;
        }
        else
        {
            _localRenames.Remove(lambda.Parameter);
        }

        return $"{emittedParameter} => {body}";
    }

    private static void WriteLiteral(LiteralExpr lit, StringBuilder sb)
    {
        switch (lit.Kind)
        {
            case LiteralKind.Int:
            case LiteralKind.Bool:
                sb.Append(lit.Text);
                break;
            case LiteralKind.Decimal:
                sb.Append(lit.Text).Append('m');
                break;
            case LiteralKind.String:
                sb.Append('"').Append(EscapeString(lit.Text)).Append('"');
                break;
        }
    }

    private static string EscapeString(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '"':
                    sb.Append("\\\"");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    private static string OperatorOf(BinaryOp op) => op switch
    {
        BinaryOp.Or => "||",
        BinaryOp.And => "&&",
        BinaryOp.Eq => "==",
        BinaryOp.Neq => "!=",
        BinaryOp.Lt => "<",
        BinaryOp.Le => "<=",
        BinaryOp.Gt => ">",
        BinaryOp.Ge => ">=",
        BinaryOp.Add => "+",
        BinaryOp.Sub => "-",
        BinaryOp.Mul => "*",
        BinaryOp.Div => "/",
        _ => "?"
    };
}
