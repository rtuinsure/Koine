namespace Koine.Compiler.Ast;

/// <summary>
/// The central, target-agnostic whitelist of built-in operations the expression
/// sublanguage understands, grouped by the kind of receiver they apply to. Both
/// the semantic checker and every emitter consult this registry so the language
/// surface is defined in exactly one place (roadmap R1.2 / R1.3).
///
/// <para>An operation is either written WITHOUT parentheses (a "member op", e.g.
/// <c>raw.trim</c>, <c>lines.count</c>) or WITH parentheses (a "call op", e.g.
/// <c>code.startsWith("X")</c>, <c>lines.all(l =&gt; …)</c>).</para>
/// </summary>
public static class BuiltinOps
{
    // ---- Member ops (no parentheses) --------------------------------------

    /// <summary>No-arg string operations: <c>raw.trim</c>, <c>raw.length</c>, …</summary>
    public static readonly IReadOnlySet<string> StringMemberOps =
        new HashSet<string>(StringComparer.Ordinal) { "length", "trim", "lower", "upper", "isBlank" };

    /// <summary>No-arg collection operations: <c>lines.count</c>, <c>lines.isEmpty</c>, …</summary>
    public static readonly IReadOnlySet<string> CollectionMemberOps =
        new HashSet<string>(StringComparer.Ordinal) { "count", "isEmpty", "isNotEmpty" };

    /// <summary>Presence checks on an optional field: <c>nickname.isPresent</c> / <c>.isNone</c>.</summary>
    public static readonly IReadOnlySet<string> OptionalMemberOps =
        new HashSet<string>(StringComparer.Ordinal) { "isPresent", "isNone" };

    /// <summary>
    /// No-arg numeric operations on a single Int or Decimal value: <c>delta.abs</c>. The result has the
    /// receiver's type.
    /// </summary>
    public static readonly IReadOnlySet<string> NumericMemberOps =
        new HashSet<string>(StringComparer.Ordinal) { "abs" };

    // ---- Call ops (with parentheses) --------------------------------------

    /// <summary>
    /// Numeric operations on a single Int or Decimal value, taking plain (non-lambda) numeric
    /// arguments: <c>a.min(b)</c>, <c>a.max(b)</c>, <c>x.clamp(low, high)</c>. The result is Decimal
    /// when the receiver or any argument is, else Int. <c>min</c>/<c>max</c> share their names with the
    /// collection aggregates (<see cref="CollectionAggregateOps"/>); the two are told apart by the
    /// receiver's type and by the argument (a value here, a lambda there).
    /// <para><c>x.clamp(low, high)</c> is defined as <c>low.max(x.min(high))</c>: it is total, and when
    /// <c>low &gt; high</c> the result is <c>low</c>.</para>
    /// </summary>
    public static readonly IReadOnlySet<string> NumericCallOps =
        new HashSet<string>(StringComparer.Ordinal) { "min", "max", "clamp" };

    /// <summary>How many arguments a <see cref="NumericCallOps"/> operation takes.</summary>
    public static int NumericCallArity(string name) => name == "clamp" ? 2 : 1;

    /// <summary>True for the types the numeric operations apply to: <c>Int</c> and <c>Decimal</c>.</summary>
    public static bool IsNumeric(string? typeName) => typeName is "Int" or "Decimal";

    /// <summary>
    /// True when <paramref name="call"/> is written as a numeric call (<c>a.min(b)</c>) rather than a
    /// collection aggregate (<c>xs.min(x =&gt; …)</c>): a <see cref="NumericCallOps"/> name whose
    /// arguments include no lambda. Whether the receiver really is numeric is the checker's question.
    /// </summary>
    public static bool IsNumericCallShape(CallExpr call) =>
        NumericCallOps.Contains(call.Method) && call.Args is not [LambdaExpr];

    /// <summary>String operations taking a single string argument and returning Bool.</summary>
    public static readonly IReadOnlySet<string> StringCallOps =
        new HashSet<string>(StringComparer.Ordinal) { "startsWith", "endsWith", "contains" };

    /// <summary>Collection predicates taking a lambda and returning Bool.</summary>
    public static readonly IReadOnlySet<string> CollectionPredicateOps =
        new HashSet<string>(StringComparer.Ordinal) { "all", "any", "none", "distinctBy" };

    /// <summary>Collection aggregations taking a lambda; result follows the selector.</summary>
    public static readonly IReadOnlySet<string> CollectionAggregateOps =
        new HashSet<string>(StringComparer.Ordinal) { "sum", "min", "max" };

    /// <summary>Collection membership: <c>tags.contains(x)</c>, returning Bool.</summary>
    public static readonly IReadOnlySet<string> CollectionElementCallOps =
        new HashSet<string>(StringComparer.Ordinal) { "contains" };

    // ---- Nullary value builtins (bare identifiers) ------------------------

    /// <summary>
    /// Built-in nullary values referenced as a bare identifier (no receiver, no
    /// parentheses), mapping the surface name to its Koine result type. These are
    /// non-deterministic (re-evaluated on each use), so they may not be STORED
    /// defaults. The map is target-agnostic — each emitter owns the C#/etc.
    /// rendering (see CSharpExpressionTranslator). Today the only entry is
    /// <c>now</c> (the current instant); this is the seam for future additions
    /// such as <c>today</c> or <c>newId</c>.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, string> NullaryValueOps =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["now"] = "Instant" };

    /// <summary>True when <paramref name="name"/> is a built-in nullary value (e.g. <c>now</c>).</summary>
    public static bool IsNullaryValueOp(string name) => NullaryValueOps.ContainsKey(name);

    /// <summary>True when <paramref name="name"/> is any known no-parens member op.</summary>
    public static bool IsMemberOp(string name) =>
        StringMemberOps.Contains(name) || CollectionMemberOps.Contains(name) || OptionalMemberOps.Contains(name)
        || NumericMemberOps.Contains(name);

    /// <summary>True when <paramref name="name"/> is any known call (parens) op.</summary>
    public static bool IsCallOp(string name) =>
        StringCallOps.Contains(name)
        || CollectionPredicateOps.Contains(name)
        || CollectionAggregateOps.Contains(name)
        || CollectionElementCallOps.Contains(name)
        || NumericCallOps.Contains(name)
        || name == RoundingCall.Op;

    /// <summary>A call op whose single argument is a lambda selector/predicate.</summary>
    public static bool TakesLambda(string name) =>
        CollectionPredicateOps.Contains(name) || CollectionAggregateOps.Contains(name);

    /// <summary>
    /// True when a type supports ordering (relational comparison / range bounds):
    /// the numeric primitives and <c>Instant</c>. Used for relational-operator checks
    /// and <c>Range&lt;T&gt;</c> element validation.
    /// </summary>
    public static bool IsOrderable(string typeName) =>
        typeName is "Int" or "Decimal" or "Instant";
}
