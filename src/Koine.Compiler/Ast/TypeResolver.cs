using System.Runtime.CompilerServices;

namespace Koine.Compiler.Ast;

/// <summary>
/// A lexical scope mapping in-scope identifier names (members, plus lambda
/// parameters and let bindings) to their resolved <see cref="KoineType"/>.
/// </summary>
public sealed class TypeScope
{
    private readonly Dictionary<string, KoineType> _names;

    public TypeScope(IEnumerable<KeyValuePair<string, KoineType>> names)
    {
        // Tolerate duplicate names (e.g. an invalid model with a repeated member):
        // last writer wins, and the duplicate is reported elsewhere.
        _names = names is ICollection<KeyValuePair<string, KoineType>> coll
            ? new Dictionary<string, KoineType>(coll.Count, StringComparer.Ordinal)
            : new Dictionary<string, KoineType>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, KoineType> pair in names)
        {
            _names[pair.Key] = pair.Value;
        }
    }

    /// <summary>Takes ownership of an already-built name→type map (no defensive copy).</summary>
    private TypeScope(Dictionary<string, KoineType> names) => _names = names;

    /// <summary>A scope over a type's members, resolved against <paramref name="index"/>.</summary>
    public static TypeScope FromMembers(IEnumerable<Member> members, ModelIndex index)
    {
        var names = members is ICollection<Member> c
            ? new Dictionary<string, KoineType>(c.Count, StringComparer.Ordinal)
            : new Dictionary<string, KoineType>(StringComparer.Ordinal);
        foreach (Member m in members)
        {
            names[m.Name] = KoineType.From(m.Type, index); // last writer wins on a duplicate
        }

        return new TypeScope(names);
    }

    /// <summary>
    /// A scope over <paramref name="members"/>, declared in context <paramref name="declaredIn"/>, as context
    /// <paramref name="seenFrom"/> reads them (P30, D13): each member's type is put through
    /// <see cref="ModelIndex.SeenFrom"/>, so a <c>Money</c> member of context <c>A</c>'s type is <c>A.Money</c>
    /// in context <c>B</c> when <c>B</c> declares its own <c>Money</c>. The same as <see cref="FromMembers"/>
    /// when the two contexts are one.
    /// </summary>
    internal static TypeScope FromMembersSeenFrom(IEnumerable<Member> members, string? declaredIn, string? seenFrom, ModelIndex index) =>
        FromRefPairs(members.Select(m => new KeyValuePair<string, TypeRef>(m.Name, index.SeenFrom(m.Type, declaredIn, seenFrom))), index);

    /// <summary>A scope over operation/command parameters, resolved against <paramref name="index"/>.</summary>
    public static TypeScope FromParams(IEnumerable<Param> parameters, ModelIndex index)
    {
        var names = parameters is ICollection<Param> c
            ? new Dictionary<string, KoineType>(c.Count, StringComparer.Ordinal)
            : new Dictionary<string, KoineType>(StringComparer.Ordinal);
        foreach (Param p in parameters)
        {
            names[p.Name] = KoineType.From(p.Type, index); // last writer wins on a duplicate
        }

        return new TypeScope(names);
    }

    /// <summary>A scope over name→syntactic-type pairs, each resolved against <paramref name="index"/>.</summary>
    public static TypeScope FromRefPairs(IEnumerable<KeyValuePair<string, TypeRef>> pairs, ModelIndex index)
    {
        var names = pairs is ICollection<KeyValuePair<string, TypeRef>> c
            ? new Dictionary<string, KoineType>(c.Count, StringComparer.Ordinal)
            : new Dictionary<string, KoineType>(StringComparer.Ordinal);
        foreach (KeyValuePair<string, TypeRef> kv in pairs)
        {
            names[kv.Key] = KoineType.From(kv.Value, index); // last writer wins on a duplicate
        }

        return new TypeScope(names);
    }

    public bool TryGet(string name, out KoineType type) => _names.TryGetValue(name, out type!);

    public bool Contains(string name) => _names.ContainsKey(name);

    public IEnumerable<string> Names => _names.Keys;

    /// <summary>Returns a new scope with <paramref name="name"/> bound to <paramref name="type"/>.</summary>
    public TypeScope With(string name, KoineType type)
    {
        var copy = new Dictionary<string, KoineType>(_names, StringComparer.Ordinal) { [name] = type };
        return new TypeScope(copy);
    }

    /// <summary>Convenience: bind <paramref name="name"/> to a syntactic type resolved against <paramref name="index"/>.</summary>
    public TypeScope WithRef(string name, TypeRef type, ModelIndex index) => With(name, KoineType.From(type, index));

    /// <summary>
    /// This scope with the specs of its type as well, each a plain Bool: <c>Settled when paid</c> is a rule
    /// whose body is a spec named alone. An emitter writes a spec's name as the spec's body, but a scope
    /// over members does not hold the name, so a rule over one could not be typed. A name that a member,
    /// a local or an enum member of <paramref name="context"/> answers for is left as it is.
    /// </summary>
    internal TypeScope WithSpecs(IEnumerable<string> specs, ModelIndex index, string? context, Func<string, bool> isLocal)
    {
        TypeScope scope = this;
        foreach (var spec in specs)
        {
            if (!Contains(spec) && !isLocal(spec) && index.EnumsDeclaring(context, spec).Count == 0)
            {
                scope = scope.WithRef(spec, new TypeRef("Bool"), index);
            }
        }

        return scope;
    }
}

/// <summary>
/// Best-effort, target-agnostic inference of the resulting <see cref="TypeRef"/>
/// of an expression. Returns <c>null</c> when the type cannot be determined
/// (e.g. an unknown identifier); callers treat <c>null</c> as "don't constrain".
/// Used by the semantic checker (for type diagnostics) and by the C# emitter
/// (e.g. to tell a numeric <c>sum</c> from a value-object <c>sum</c>).
/// </summary>
public sealed class TypeResolver
{
    private static readonly KoineType Bool = new PrimitiveType("Bool");
    private static readonly KoineType Int = new PrimitiveType("Int");
    private static readonly KoineType Decimal = new PrimitiveType("Decimal");
    private static readonly KoineType String = new PrimitiveType("String");

    private readonly ModelIndex _index;

    /// <summary>The context this resolver reasons within (R13.2), so a type name shared across contexts resolves locally; null = global.</summary>
    public string? Context { get; }

    public TypeResolver(ModelIndex index, string? context = null)
    {
        _index = index;
        Context = context;
    }

    private TypeResolver(ModelIndex index, string? context, bool checkedReads)
        : this(index, context) => _usesCheckedReads = checkedReads;

    /// <summary>When set, a read the checker recorded as checked is typed as present (P29).</summary>
    private readonly bool _usesCheckedReads;

    /// <summary>
    /// This resolver, except that a read the checker recorded as checked (<see cref="ModelIndex.NoteCheckedRead"/>)
    /// is typed as present, and so is anything built from it (P29, D6). The validators and the C#
    /// translator use it; the other emitters keep the declared types, so their output for the models
    /// they accept does not change. Off while <see cref="NarrowingMode.Legacy"/> is set.
    /// </summary>
    internal TypeResolver WithCheckedReads() =>
        _usesCheckedReads ? this : new TypeResolver(_index, Context, checkedReads: true);

    /// <summary>This resolver with the declared types, ignoring checked reads (P29).</summary>
    internal TypeResolver Declared() => _usesCheckedReads ? new TypeResolver(_index, Context) : this;

    private bool TypesCheckedReads => _usesCheckedReads && !NarrowingMode.Legacy;

    public static bool IsNumeric(TypeRef? t) => t is not null && t.Name is "Int" or "Decimal";

    public static bool IsBool(TypeRef? t) => t is not null && t.Name == "Bool";

    public bool IsValueLike(TypeRef? t) =>
        t is not null && _index.Classify(Context, t.Name) is TypeKind.Value or TypeKind.IdValueObject;

    public bool IsUserType(TypeRef? t) =>
        t is not null && _index.Classify(Context, t.Name) is TypeKind.Value or TypeKind.Entity;

    /// <summary>
    /// The resolved type of an expression as a <see cref="KoineType"/> (never <c>null</c>; an
    /// undeterminable type is <see cref="ErrorType"/>). The structural-type entry point consumers
    /// should prefer.
    /// </summary>
    public KoineType TypeOf(Expr expr, TypeScope scope) => new InferVisitor(this, scope).Visit(expr);

    /// <summary>
    /// <see cref="TypeOf(Expr, TypeScope)"/> with the type the caller DECLARED for the expression as a
    /// disambiguating hint (#1886). A bare enum member (e.g. <c>Active</c>) carries no owner of its own,
    /// so a name declared by SEVERAL of the context's enums stayed ambiguous even after #1792 scoped the
    /// fallback to the referencing context, and dropped through to the flat, last-write-wins
    /// <see cref="ModelIndex.EnumMemberToType"/> — whichever enum was parsed last won, and a caller that
    /// then compared the result against its own declaration reported the mismatch it had just
    /// manufactured. When <paramref name="expected"/> names one of the enums that declare the member in
    /// this context, that enum is the answer.
    /// </summary>
    /// <remarks>
    /// The hint can only ever change the outcome for a member declared by MORE THAN ONE visible enum:
    /// with a single owner the hint either names that same owner or does not match at all and #1792's
    /// rung answers identically. So no unambiguous model can shift under it — the blast radius is
    /// exactly the arbitrary last-write-wins case. It mirrors the disambiguation
    /// <c>ExpressionChecker.Check(expr, scope, expected)</c> already performs on the diagnostic side, so
    /// validator and resolver agree rather than each guessing (#1796).
    /// </remarks>
    public KoineType TypeOf(Expr expr, TypeScope scope, TypeRef? expected) =>
        new InferVisitor(this, scope, expected).Visit(expr);

    /// <summary>
    /// A <c>TypeRef?</c> shim over <see cref="TypeOf"/> for consumers not yet migrated to
    /// <see cref="KoineType"/>: an <see cref="ErrorType"/> result maps back to <c>null</c>.
    /// </summary>
    public TypeRef? Infer(Expr expr, TypeScope scope) => TypeOf(expr, scope).ToTypeRef();

    /// <summary>
    /// A <c>TypeRef?</c> shim over <see cref="TypeOf(Expr, TypeScope, TypeRef?)"/> — the declared-type
    /// hint overload (#1886).
    /// </summary>
    public TypeRef? Infer(Expr expr, TypeScope scope, TypeRef? expected) =>
        TypeOf(expr, scope, expected).ToTypeRef();

    /// <summary>
    /// The enum <paramref name="expr"/> is whatever enum it is read with as a hint (P32, D20, D23), or
    /// <c>null</c> when it is not an enum, or when its enum is only a guess: it holds a bare member that
    /// several enums declare, and reading it with another of those enums as the hint changes its type,
    /// as <c>let y = Active in y</c>, <c>Active when u</c> and <c>if u then Active else Active</c> do.
    /// Such an expression gives the other side of a comparison, or the other branch of an <c>if</c>, no
    /// hint, as a bare shared member does not.
    /// </summary>
    internal TypeRef? ConcreteEnum(Expr expr, TypeScope scope) => new InferVisitor(this, scope).ConcreteEnum(expr);

    /// <summary>
    /// The enums that declare a bare member <paramref name="node"/> holds, for each member that more
    /// than one of this context's enums declares. A name bound in <paramref name="scope"/> is a value,
    /// not a member.
    /// </summary>
    private IEnumerable<string> SharedMemberOwners(KoineNode node, TypeScope scope) =>
        Identifiers(node)
            .Where(id => !scope.Contains(id.Name))
            .SelectMany(id => _index.EnumsDeclaring(Context, id.Name) is { Count: > 1 } owners ? owners : [])
            .Distinct(StringComparer.Ordinal);

    /// <summary>Every identifier in <paramref name="node"/>, itself included.</summary>
    private static IEnumerable<IdentifierExpr> Identifiers(KoineNode node)
    {
        if (node is IdentifierExpr id)
        {
            yield return id;
        }

        foreach (KoineNode child in ChildNodes.Of(node))
        {
            foreach (IdentifierExpr inner in Identifiers(child))
            {
                yield return inner;
            }
        }
    }

    /// <summary>
    /// The exhaustive expression-type inference. Carries the lexical <see cref="TypeScope"/> as a
    /// mutable field, pushed/restored around the sub-scopes introduced by <c>let</c> bindings and
    /// collection-aggregate lambdas. A fresh instance is created per call, so the mutable scope
    /// never leaks across the re-entrant callers (checker, translator, analyzer).
    /// </summary>
    private sealed class InferVisitor : ExprVisitor<KoineType>
    {
        private readonly TypeResolver _owner;

        /// <summary>
        /// The type the caller declared for the expression, used ONLY to disambiguate a bare enum
        /// member (#1886). Not pushed/restored like <see cref="_scope"/>: it is consulted at a single
        /// rung of <see cref="VisitIdentifier"/> that is reached only once the name is known not to be
        /// a scope binding or a builtin, and it can only change the answer when the member has several
        /// owning enums — so letting it reach a nested result position (a conditional branch, a
        /// coalesce side, a guard or let body) is exactly what the declared type should govern there.
        /// </summary>
        private readonly TypeRef? _expected;

        private TypeScope _scope;

        /// <summary>
        /// The types already worked out in this inference for an expression read in a scope with a hint
        /// (P32, D23), shared by the visitors it starts for an <c>if</c>'s branches. A branch is read
        /// once per hint that can change it, so an <c>else if</c> chain is not read again for each hint
        /// at each level. A fresh inference starts a fresh table, so a read noted checked later is seen.
        /// </summary>
        private readonly Dictionary<(Expr Expr, TypeScope Scope, string? Hint), KoineType> _memo;

        public InferVisitor(TypeResolver owner, TypeScope scope, TypeRef? expected = null)
            : this(owner, scope, expected, new Dictionary<(Expr, TypeScope, string?), KoineType>(MemoKeyComparer.Instance))
        {
        }

        private InferVisitor(TypeResolver owner, TypeScope scope, TypeRef? expected,
            Dictionary<(Expr, TypeScope, string?), KoineType> memo)
        {
            _owner = owner;
            _scope = scope;
            _expected = expected;
            _memo = memo;
        }

        private ModelIndex Index => _owner._index;

        protected override KoineType VisitLiteral(LiteralExpr n) => n.Kind switch
        {
            LiteralKind.Int => Int,
            LiteralKind.Decimal => Decimal,
            LiteralKind.String => String,
            LiteralKind.Bool => Bool,
            _ => ErrorType.Instance
        };

        protected override KoineType VisitIdentifier(IdentifierExpr n)
        {
            KoineType type = VisitIdentifierCore(n);
            return _owner.TypesCheckedReads && type.IsOptional && Index.IsCheckedRead(n) ? type.WithOptional(false) : type;
        }

        private KoineType VisitIdentifierCore(IdentifierExpr n)
        {
            // A name bound to ErrorType (e.g. a let binding / lambda parameter whose type couldn't
            // be determined) propagates as unknown.
            if (_scope.TryGet(n.Name, out KoineType bound))
            {
                return bound;
            }

            if (BuiltinOps.NullaryValueOps.TryGetValue(n.Name, out var builtinType))
            {
                return KoineType.From(new TypeRef(builtinType), Index);
            }

            // The enums that declare this member and are visible from this resolver's own Context
            // (#1739's context-aware overload) — the two rungs below both read it, so it is computed
            // once.
            IReadOnlyList<string> owners = Index.EnumsDeclaring(_owner.Context, n.Name);

            // #1886: a bare enum member declared by SEVERAL of this context's enums has no owner of its
            // own to resolve to, and the flat map below would hand back whichever enum was parsed LAST.
            // The type the caller DECLARED for this expression is the disambiguator, so prefer it — but
            // only when it is one of those visible owners, so the hint can never manufacture a match for
            // a member the declared enum does not actually declare.
            if (_expected is not null && owners.Contains(_expected.Name))
            {
                return new NamedType(_expected.Name, TypeKind.Enum);
            }

            // #1792: with no usable hint, prefer the owner unambiguously visible from this resolver's own
            // Context before falling back to the flat, last-write-wins EnumMemberToType map — otherwise a
            // bare member with no sibling-operand hint (e.g. a collection.contains(Member) call argument)
            // can resolve against an unrelated, later-declared context's same-named enum purely by .koi
            // source order.
            if (owners.Count == 1)
            {
                return new NamedType(owners[0], TypeKind.Enum);
            }

            // Still ambiguous. Consult the flat map only as a TIE-BREAK AMONG the visible owners, then
            // settle on the first of them — the exact ladder every code emitter's translator already
            // runs (CSharpExpressionTranslator.WriteIdentifier and its TS/Python/Php/Rust peers). An
            // unconstrained flat read could name an enum this context cannot even see, which is a type
            // no emitter would ever emit here — the producer/consumer split behind #1796/#1870 (#1886).
            if (owners.Count == 0)
            {
                return ErrorType.Instance;
            }

            return Index.EnumMemberToType.TryGetValue(n.Name, out var en) && owners.Contains(en)
                ? new NamedType(en, TypeKind.Enum)
                : new NamedType(owners[0], TypeKind.Enum);
        }

        // `Not` resolves to `Bool` only when the operand actually IS Bool/Bool?; `Negate` echoes the
        // operand's own (numeric) type. Either way, a MISMATCHED operand collapses to `ErrorType`
        // rather than propagating the operand's real type: ExpressionChecker.CheckUnaryOperandType
        // already reports the mismatch, and a non-null inferred type here would make every OTHER
        // declared-vs-inferred check downstream (member initializers, transitions, factory fields,
        // command results, event payloads) independently notice the "mismatch" too and pile on a
        // second, misleading diagnostic (e.g. "provide a fallback with '??'" for a `!aStringField`
        // that was never about optionality) for the very same expression.
        protected override KoineType VisitUnary(UnaryExpr n)
        {
            KoineType operand = Visit(n.Operand);
            return n.Op == UnaryOp.Not
                ? IsBoolType(operand) ? Bool : ErrorType.Instance
                : IsNumericType(operand) ? operand : ErrorType.Instance;
        }

        protected override KoineType VisitMatch(MatchExpr n) => Bool;

        protected override KoineType VisitGuard(GuardExpr n)
        {
            // A guarded value is absent when its condition is false, whatever its body: `x when flag`
            // is as optional as `x.abs when flag`. A Bool is the rule form (`!condition || body`) and
            // stays a Bool.
            KoineType body = Visit(n.Body);
            return body is not ErrorType && !IsBoolType(body)
                ? body.WithOptional(true)
                : body;
        }

        /// <summary>True when <paramref name="t"/> resolves to a numeric primitive (<c>Int</c>/<c>Decimal</c>).</summary>
        private static bool IsNumericType(KoineType t) => t.Name is "Int" or "Decimal";

        /// <summary>True when <paramref name="t"/> resolves to the <c>Bool</c> primitive.</summary>
        private static bool IsBoolType(KoineType t) => t.Name == "Bool";

        /// <summary>
        /// The common (wider) numeric type of two numeric operands — <c>Decimal</c> dominates <c>Int</c>.
        /// The single numeric-promotion rule, shared by arithmetic (<see cref="VisitBinary"/>) and
        /// conditional-branch joining (<see cref="VisitConditional"/>). Callers gate on <see cref="IsNumericType"/>.
        /// </summary>
        private static KoineType WiderNumeric(KoineType a, KoineType b) =>
            a.Name == "Decimal" || b.Name == "Decimal" ? Decimal : Int;

        protected override KoineType VisitBinary(BinaryExpr n)
        {
            switch (n.Op)
            {
                case BinaryOp.Or or BinaryOp.And
                  or BinaryOp.Eq or BinaryOp.Neq
                  or BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge:
                    return Bool;
                default: // arithmetic
                    KoineType l = Visit(n.Left);
                    KoineType r = Visit(n.Right);
                    var optional = l.IsOptional || r.IsOptional;

                    // "String wins" for `+`: a concatenation with at least one (non-optional)
                    // String operand is a String in every target language (Int + String / String + Int
                    // alike). Checked before numeric promotion so a chained mixed concat
                    // (`hours + ":" + minutes` → `(hours + ":") + minutes`) carries String forward
                    // through every join instead of losing it the moment a non-String operand leads the
                    // chain — which left the outer `+` looking numeric and emitted invalid PHP (#805).
                    // Keyed off a non-optional resolved String so it does not pre-empt the optional
                    // narrowing path (#787).
                    if (n.Op == BinaryOp.Add
                        && ((l.Name == "String" && !l.IsOptional) || (r.Name == "String" && !r.IsOptional)))
                    {
                        return String.WithOptional(optional);
                    }

                    KoineType arithmetic =
                        l.IsValueLike ? l :                               // value-object scalar arithmetic (Money * qty)
                        r.IsValueLike ? r :
                        IsNumericType(l) && IsNumericType(r) ? WiderNumeric(l, r) :  // Int/Decimal promotion (shared with VisitConditional, #975)
                        l.Name == "Decimal" || r.Name == "Decimal" ? Decimal :      // a Decimal operand still dominates a non-numeric sibling
                        !l.IsError ? l : r;                               // was `l ?? r`
                    return arithmetic.IsError ? ErrorType.Instance : arithmetic.WithOptional(optional);
            }
        }

        protected override KoineType VisitConditional(ConditionalExpr n)
        {
            // Each branch is read with the other branch's concrete enum as its hint, or else the expected
            // type, as the checker reads it (KOI0209's branch resolution, P28; P32, D23): in
            // `if u then (let y = Active in y) else Draft` the `let` is a Status, whichever of two enums
            // declaring `Active` comes last, and `if u then Active else phase` is a Phase, so a Status
            // target refuses it instead of the C# mixing `Status.Active` with a Phase. A branch with no
            // bare member several enums declare reads the same under any hint, so it is read once.
            KoineType then = TypeWithHint(n.Then, ConcreteEnumType(n.Else)?.Name ?? _expected?.Name);
            KoineType @else = TypeWithHint(n.Else, ConcreteEnumType(n.Then)?.Name ?? _expected?.Name);

            // The result is optional if EITHER branch is optional.
            bool optional = then.IsOptional || @else.IsOptional;

            // An error branch propagates as before: prefer the non-error branch, else the error itself.
            if (then.IsError || @else.IsError)
            {
                KoineType fallback = !then.IsError ? then : @else;
                return fallback.IsError ? ErrorType.Instance : fallback.WithOptional(optional);
            }

            // Both branches valid: join two numeric branches to their common (wider) type — the same
            // Int/Decimal promotion arithmetic applies (VisitBinary) — so a narrowing `else` (e.g.
            // `if p then 0 else base` with `base: Decimal`) is visible to the KOI0217 narrowing guard
            // instead of hiding behind an Int-looking `then` (#975). Non-numeric branches keep the
            // existing then-preferring behavior unchanged.
            KoineType result = IsNumericType(then) && IsNumericType(@else)
                ? WiderNumeric(then, @else)
                : then;
            return result.WithOptional(optional);
        }

        /// <summary>
        /// The enum <paramref name="expr"/> is whatever hint it is read with, in the scope this visitor has
        /// reached, or <c>null</c> (<see cref="TypeResolver.ConcreteEnum"/>).
        /// </summary>
        public TypeRef? ConcreteEnum(Expr expr) => ConcreteEnumType(expr)?.ToTypeRef();

        private KoineType? ConcreteEnumType(Expr expr)
        {
            KoineType unhinted = TypeWithHint(expr, null);
            if (unhinted.IsError || unhinted.Name is not { } name || Index.Classify(_owner.Context, name) != TypeKind.Enum)
            {
                return null;
            }

            return _owner.SharedMemberOwners(expr, _scope)
                .Where(owner => owner != name)
                .Any(owner => TypeWithHint(expr, owner).Name != name)
                ? null
                : unhinted;
        }

        /// <summary>
        /// <paramref name="expr"/>'s type read with the enum <paramref name="hint"/> as the expected type, in
        /// the scope this visitor has reached (a <c>let</c> or lambda name included). A hint is only read
        /// by a bare member it declares, so a hint no shared member in <paramref name="expr"/> belongs to
        /// reads the same as none.
        /// </summary>
        private KoineType TypeWithHint(Expr expr, string? hint)
        {
            if (hint is not null && !_owner.SharedMemberOwners(expr, _scope).Contains(hint, StringComparer.Ordinal))
            {
                hint = null;
            }

            var key = (expr, _scope, hint);
            if (!_memo.TryGetValue(key, out KoineType? type))
            {
                type = new InferVisitor(_owner, _scope, hint is null ? null : new TypeRef(hint), _memo).Visit(expr);
                _memo[key] = type;
            }

            return type;
        }

        protected override KoineType VisitCoalesce(CoalesceExpr n)
        {
            // `a ?? b` is optional only if BOTH operands could be absent — a non-optional left operand
            // guarantees a value, so the `?? b` fallback can never actually fire regardless of `b`.
            KoineType left = Visit(n.Left);
            KoineType right = Visit(n.Right);

            // Two numeric sides join to the wider one, as an `if`'s branches do (VisitConditional): the
            // value is either side, so `maybe ?? 1.5` with `maybe: Int?` is a Decimal, and the narrowing
            // checks see it (P28).
            KoineType result = !left.IsError && !right.IsError && IsNumericType(left) && IsNumericType(right)
                ? WiderNumeric(left, right)
                : !left.IsError ? left : right;
            return result.IsError ? ErrorType.Instance : result.WithOptional(left.IsOptional && (right.IsError || right.IsOptional));
        }

        protected override KoineType VisitMemberAccess(MemberAccessExpr n)
        {
            KoineType type = VisitMemberAccessCore(n);
            return _owner.TypesCheckedReads && type.IsOptional && Index.IsCheckedRead(n) ? type.WithOptional(false) : type;
        }

        private KoineType VisitMemberAccessCore(MemberAccessExpr n)
        {
            // Qualified enum reference: `EnumType.Member` -> the enum type. Resolved in this resolver's
            // own context (R13.2, #1897) — the flat IsEnumType let an `enum Phase` in ANOTHER context
            // decide this branch for a context that declares `Phase` as a value object, by source order.
            if (n.Target is IdentifierExpr typeId && Index.Classify(_owner.Context, typeId.Name) == TypeKind.Enum)
            {
                return new NamedType(typeId.Name, TypeKind.Enum);
            }

            var op = n.MemberName;

            // A field access on a value/entity type, resolved in the receiver's qualifier
            // context else this resolver's context (R13.2). A user-declared member named
            // after a built-in member-op (count/length/…) is resolved here first, so it
            // shadows the op shortcuts below and the inferred type stays the declared one
            // rather than being masked as Int/Bool/String (#605).
            // The member's type is written in the context that declares the receiver's type, so it is
            // read as that context reads it (P30, D13): `w.m` with `w: A.Wallet` and `Wallet { m: Money }`
            // is A's Money, not the Money of the context reading it.
            KoineType target = Visit(n.Target);
            if (!target.IsError && target.Name is not null
                && Index.TryGetMemberType(target.Qualifier ?? _owner.Context, target.Name, op, out TypeRef mt))
            {
                var declaredIn = Index.DeclaringContextOf(_owner.Context, new TypeRef(target.Name, Qualifier: target.Qualifier));
                return KoineType.From(Index.SeenFrom(mt, declaredIn, _owner.Context), Index);
            }

            // A natural key's `value` is the key itself: a String or an Int (P27, D8). A Guid or a sequence
            // key has no Koine type yet, so its `value` stays untyped; the checker notes it and a target
            // that cannot write it refuses it.
            if (op == "value" && NaturalKeyType(target) is { } key)
            {
                return key;
            }

            if (op == "length")
            {
                return Int;
            }

            if (op is "trim" or "lower" or "upper")
            {
                return String;
            }

            if (op == "isBlank")
            {
                return Bool;
            }

            if (op == "count")
            {
                return Int;
            }

            if (op is "isEmpty" or "isNotEmpty")
            {
                return Bool;
            }

            if (op is "isPresent" or "isNone")
            {
                return Bool;
            }

            // A numeric member op keeps its receiver's type: `delta.abs`. The result is present, as it
            // is for min, max, clamp and round: the checker admits an optional receiver only where
            // `isPresent` narrowed it.
            if (BuiltinOps.NumericMemberOps.Contains(op) && IsNumericType(target))
            {
                return target.WithOptional(false);
            }

            return ErrorType.Instance;
        }

        /// <summary>
        /// The type of a natural key's <c>value</c> when <paramref name="target"/> is a generated identity
        /// declared <c>as natural(String)</c> or <c>as natural(Int)</c>; otherwise <c>null</c>.
        /// </summary>
        private KoineType? NaturalKeyType(KoineType target)
        {
            if (target.IsError || target.Name is null)
            {
                return null;
            }

            var context = target.Qualifier ?? _owner.Context;
            if (Index.Classify(context, target.Name) != TypeKind.IdValueObject
                || Index.EntityDeclaringIdentityVisibleFrom(context, target.Name) is not { IdStrategy: IdentityStrategy.Natural } keyed)
            {
                return null;
            }

            return keyed.IdBackingType switch
            {
                "Int" => Int,
                "String" => String,
                _ => null,
            };
        }

        protected override KoineType VisitCall(CallExpr n)
        {
            // `Rates.commission(gross, rate)`: the type the operation returns. The checker's resolution
            // comes first: an expression emitted outside its service's context (a shared-kernel type,
            // another context's request validator) must not be resolved again by name there, where the
            // service may be missing or another context's service may have the same name.
            if (Index.TryGetOperationCall(n, out OperationCall.Resolved noted))
            {
                return KoineType.From(noted.Operation.ReturnType, Index);
            }

            // Not checked yet: resolve it here. A name bound in scope is a value, never a service.
            if (n.Target is IdentifierExpr serviceName
                && !_scope.Contains(serviceName.Name)
                && OperationCall.Resolve(n, Index, _owner.Context) is { } called)
            {
                return KoineType.From(called.Operation.ReturnType, Index);
            }

            var op = n.Method;
            if (BuiltinOps.StringCallOps.Contains(op))
            {
                return Bool;          // startsWith/endsWith/contains
            }

            if (BuiltinOps.CollectionPredicateOps.Contains(op))
            {
                return Bool; // all/any/none/distinctBy
            }

            // `x.round(Gross)`, `x.round(2)`: a Decimal stays a Decimal. The arguments are a rounding
            // point's name, a number of places and a mode, which are not values and are not visited.
            if (n.Method == RoundingCall.Op && Visit(n.Target) is { } rounded && rounded.Name == "Decimal")
            {
                return rounded.WithOptional(false);
            }

            // A numeric call on a single value: `a.min(b)`, `a.max(b)`, `x.clamp(low, high)`. Told apart
            // from the collection aggregates of the same name by its plain (non-lambda) arguments and
            // its numeric receiver. Int/Decimal promote exactly as arithmetic does.
            if (BuiltinOps.IsNumericCallShape(n))
            {
                KoineType receiver = Visit(n.Target);
                if (IsNumericType(receiver))
                {
                    KoineType result = receiver;
                    foreach (Expr arg in n.Args)
                    {
                        KoineType argType = Visit(arg);
                        if (!IsNumericType(argType))
                        {
                            return ErrorType.Instance;
                        }

                        result = WiderNumeric(result, argType);
                    }

                    return result.WithOptional(false);
                }
            }

            if (BuiltinOps.CollectionAggregateOps.Contains(op))             // sum/min/max
            {
                if (Visit(n.Target).SequenceElement is { } element && n.Args is [LambdaExpr lambda])
                {
                    TypeScope saved = _scope;
                    _scope = _scope.With(lambda.Parameter, element);
                    KoineType result = Visit(lambda.Body);
                    _scope = saved;
                    return result;
                }
            }

            // A 0-arg call whose receiver type declares a spec by this name is a spec invocation
            // (R10.1): a spec is a boolean predicate, so the call's type is Bool. This stays
            // target-agnostic — a spec is a Koine construct, not a C# extension method.
            if (n.Args.Count == 0)
            {
                KoineType receiver = Visit(n.Target);
                if (!receiver.IsError && Index.TryGetSpec(receiver.Name!, op, out _))
                {
                    return Bool;
                }
            }

            return ErrorType.Instance;
        }

        protected override KoineType VisitLet(LetExpr n)
        {
            // Fold bindings into the scope in order (each sees the previous; a value cannot see
            // its own name, since it is registered AFTER inference), then infer the body in the
            // extended scope. Restore on exit. An undeterminable binding value is ErrorType.
            TypeScope saved = _scope;
            foreach (LetBinding b in n.Bindings)
            {
                _scope = _scope.With(b.Name, Visit(b.Value));
            }

            KoineType result = Visit(n.Body);
            _scope = saved;
            return result;
        }

        // LambdaExpr only has meaning inside a CallExpr.
        protected override KoineType VisitLambda(LambdaExpr n) => ErrorType.Instance;
    }

    /// <summary>Compares the expression and the scope of a memo key by reference, the hint by name.</summary>
    private sealed class MemoKeyComparer : IEqualityComparer<(Expr Expr, TypeScope Scope, string? Hint)>
    {
        public static readonly MemoKeyComparer Instance = new();

        public bool Equals((Expr Expr, TypeScope Scope, string? Hint) x, (Expr Expr, TypeScope Scope, string? Hint) y) =>
            ReferenceEquals(x.Expr, y.Expr) && ReferenceEquals(x.Scope, y.Scope) && string.Equals(x.Hint, y.Hint, StringComparison.Ordinal);

        public int GetHashCode((Expr Expr, TypeScope Scope, string? Hint) key) =>
            HashCode.Combine(RuntimeHelpers.GetHashCode(key.Expr), RuntimeHelpers.GetHashCode(key.Scope), key.Hint);
    }

    /// <summary>The element type of a <c>List&lt;T&gt;</c> or <c>Set&lt;T&gt;</c> receiver, else <c>null</c>.</summary>
    public static TypeRef? ElementOf(TypeRef? type) =>
        type is { Name: ModelIndex.ListTypeName or ModelIndex.SetTypeName, Element: { } element } ? element : null;
}
