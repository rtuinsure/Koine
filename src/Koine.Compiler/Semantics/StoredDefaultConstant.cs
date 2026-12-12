using Koine.Compiler.Ast;

namespace Koine.Compiler.Semantics;

/// <summary>
/// D14 (P30): whether a scalar stored default is a constant. A member whose initializer reads no other
/// member is a stored default, and a stored default of a scalar type (<c>Int</c>, <c>Decimal</c>,
/// <c>String</c>, <c>Bool</c>, <c>Instant</c>, optional or not) is written by the C# target as a
/// constructor parameter's default value, which must be a C# constant (<c>CS1736</c>). The rule is the
/// language's, so every target refuses the same models (<c>KOI0302</c>). An enum- or value-object-typed
/// stored default is not restricted: the C# fills it in in the constructor body.
/// </summary>
/// <remarks>
/// A constant is a literal (a percent literal is a Decimal literal); <c>-</c>, <c>!</c>, arithmetic,
/// a comparison, <c>&amp;&amp;</c>, <c>||</c> or <c>if</c> over constants; or, where the whole default is
/// numeric, <c>abs</c>, <c>min</c>, <c>max</c>, <c>clamp</c> and <c>round</c> over numeric constants,
/// which the C# target folds to a literal (<c>CSharpExpressionTranslator.ConstantDefault</c>). A
/// String <c>+</c> is a constant only when both sides are Strings or Bools: C# does not fold
/// <c>"a" + 1</c>. Not constant: a name of any kind (a <c>let</c> name, an enum member, a nullary
/// built-in), <c>let</c>, a value guard, <c>??</c>, a member access other than a folded numeric one, a
/// match and any other call.
/// </remarks>
internal static class StoredDefaultConstant
{
    /// <summary>True when a stored default of type <paramref name="type"/> must be a constant.</summary>
    public static bool AppliesTo(TypeRef type, ModelIndex index, string? context) =>
        index.Classify(context, type.Name) == TypeKind.Primitive;

    /// <summary>True when <paramref name="initializer"/> is a constant the C# target can write as a parameter default.</summary>
    public static bool IsConstant(Expr initializer, ModelIndex index, TypeResolver resolver, TypeScope scope)
    {
        var finder = new NumericOperationFinder(index);
        finder.Visit(initializer);
        return finder.Found ? IsNumericFold(initializer, index) : IsPlainConstant(initializer, resolver, scope);
    }

    /// <summary>
    /// A numeric expression the C# target folds whole: literals, <c>-</c>, <c>+ - * /</c>, <c>abs</c>,
    /// <c>min</c>, <c>max</c>, <c>clamp</c> and <c>round</c>. Mirrors the shapes
    /// <c>CSharpExpressionTranslator.FoldNumeric</c> accepts.
    /// </summary>
    private static bool IsNumericFold(Expr expr, ModelIndex index) => expr switch
    {
        LiteralExpr { Kind: LiteralKind.Int or LiteralKind.Decimal } => true,
        UnaryExpr { Op: UnaryOp.Negate } neg => IsNumericFold(neg.Operand, index),
        BinaryExpr { Op: BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div } b =>
            IsNumericFold(b.Left, index) && IsNumericFold(b.Right, index),
        MemberAccessExpr { MemberName: "abs" } abs => IsNumericFold(abs.Target, index),
        CallExpr { Method: "min" or "max", Args: [var other] } call when BuiltinOps.IsNumericCallShape(call) =>
            IsNumericFold(call.Target, index) && IsNumericFold(other, index),
        CallExpr { Method: "clamp", Args: [var low, var high] } call when BuiltinOps.IsNumericCallShape(call) =>
            IsNumericFold(call.Target, index) && IsNumericFold(low, index) && IsNumericFold(high, index),
        CallExpr round when RoundingCall.Resolve(round, index) is not null => IsNumericFold(round.Target, index),
        _ => false,
    };

    private static bool IsPlainConstant(Expr expr, TypeResolver resolver, TypeScope scope)
    {
        switch (expr)
        {
            case LiteralExpr:
                return true;
            case UnaryExpr u:
                return IsPlainConstant(u.Operand, resolver, scope);
            case BinaryExpr b:
                if (!IsPlainConstant(b.Left, resolver, scope) || !IsPlainConstant(b.Right, resolver, scope))
                {
                    return false;
                }

                if (b.Op == BinaryOp.Add)
                {
                    var left = resolver.Infer(b.Left, scope)?.Name;
                    var right = resolver.Infer(b.Right, scope)?.Name;
                    if (left == "String" || right == "String")
                    {
                        return left is "String" or "Bool" && right is "String" or "Bool";
                    }
                }

                return true;
            case ConditionalExpr c:
                return IsPlainConstant(c.Condition, resolver, scope)
                    && IsPlainConstant(c.Then, resolver, scope)
                    && IsPlainConstant(c.Else, resolver, scope);
            default:
                return false;
        }
    }

    /// <summary>Finds a numeric operation (<c>abs</c>, <c>min</c>, <c>max</c>, <c>clamp</c>, <c>round</c>) the checker recorded.</summary>
    private sealed class NumericOperationFinder(ModelIndex index) : ExprWalker
    {
        public bool Found { get; private set; }

        protected override void VisitMemberAccess(MemberAccessExpr n)
        {
            Found |= index.IsNumericOperation(n);
            base.VisitMemberAccess(n);
        }

        protected override void VisitCall(CallExpr n)
        {
            Found |= index.IsNumericOperation(n);
            base.VisitCall(n);
        }
    }
}
