namespace Koine.Compiler.Ast;

/// <summary>
/// How tightly each expression form binds, in the order of the grammar's expression rules
/// (<c>Grammar/KoineParser.g4</c>, <c>letExpr</c> down to <c>primary</c>). The model does not store
/// the parentheses a formula was written with, so a printer needs this to put back the ones the
/// formula's meaning depends on: <c>(a - b) * 2</c> must not print as <c>a - b * 2</c>.
/// </summary>
internal static class ExprPrecedence
{
    /// <summary><c>if c then a else b</c>; also what the two sides of a <c>when</c> must reach.</summary>
    internal const int Conditional = 2;

    /// <summary><c>a ?? b</c>.</summary>
    internal const int Coalesce = 3;

    /// <summary><c>a + b</c>, <c>a - b</c>; also what the target of <c>matches</c> must reach.</summary>
    internal const int Additive = 9;

    /// <summary><c>-a</c>, <c>!a</c>.</summary>
    internal const int Unary = 11;

    /// <summary><c>a.member</c>, <c>a.op(args)</c>.</summary>
    internal const int Postfix = 12;

    /// <summary>The level of <paramref name="expr"/>; a higher level binds tighter.</summary>
    internal static int Of(Expr expr) => expr switch
    {
        LetExpr or LambdaExpr => 0,
        GuardExpr => 1,
        ConditionalExpr => Conditional,
        CoalesceExpr => Coalesce,
        BinaryExpr { Op: BinaryOp.Or } => 4,
        BinaryExpr { Op: BinaryOp.And } => 5,
        BinaryExpr { Op: BinaryOp.Eq or BinaryOp.Neq } => 6,
        BinaryExpr { Op: BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge } => 7,
        MatchExpr => 8,
        BinaryExpr { Op: BinaryOp.Add or BinaryOp.Sub } => Additive,
        BinaryExpr => 10,
        UnaryExpr => Unary,
        MemberAccessExpr or CallExpr => Postfix,
        _ => 13,
    };

    /// <summary>
    /// <paramref name="text"/>, the printed form of <paramref name="operand"/>, in parentheses when the
    /// operand binds more loosely than <paramref name="minimum"/>, the level its position requires.
    /// The operators are left-associative, so a right operand passes its operator's level plus one:
    /// <c>a - (b - c)</c> keeps its parentheses and <c>(a - b) - c</c> needs none.
    /// </summary>
    internal static string Wrap(Expr operand, string text, int minimum) =>
        Of(operand) < minimum ? $"({text})" : text;
}
