using Koine.Compiler.Ast;

namespace Koine.Compiler.Emit;

/// <summary>
/// Shared, target-agnostic expression-to-string renderer for the Markdown documentation surfaces
/// (the glossary and the living docs). Renders guards, invariants, preconditions, and conditions
/// in compact source-like syntax. Exhaustive over every <see cref="Expr"/> subclass via the
/// <see cref="ExprVisitor{T}"/> base dispatch — including <c>let … in …</c> — so nothing collapses
/// to an ellipsis placeholder. Both <c>GlossaryEmitter</c> and <c>DocsEmitter</c> consume this one
/// implementation rather than duplicating it.
/// </summary>
public sealed class ExprDescriber : ExprVisitor<string>
{
    private static readonly ExprDescriber Instance = new();

    private ExprDescriber() { }

    /// <summary>A compact, target-agnostic rendering of an expression.</summary>
    public static string Describe(Expr e) => Instance.Visit(e);

    protected override string VisitIdentifier(IdentifierExpr n) => n.Name;

    protected override string VisitLiteral(LiteralExpr n) =>
        n.Kind == LiteralKind.String ? $"\"{n.Text}\"" : n.Text;

    protected override string VisitMemberAccess(MemberAccessExpr n) =>
        $"{Operand(n.Target, ExprPrecedence.Postfix)}.{n.MemberName}";

    protected override string VisitCall(CallExpr n) =>
        $"{Operand(n.Target, ExprPrecedence.Postfix)}.{n.Method}({string.Join(", ", n.Args.Select(Visit))})";

    /// <summary>
    /// An operand keeps the parentheses its position needs, which the model does not store:
    /// <c>(a - b).abs</c> must not print as <c>a - b.abs</c>, nor <c>(a - b) * 2</c> as
    /// <c>a - b * 2</c>; each is a different formula.
    /// </summary>
    private string Operand(Expr operand, int minimum) => ExprPrecedence.Wrap(operand, Visit(operand), minimum);

    protected override string VisitLambda(LambdaExpr n) => $"{n.Parameter} => {Visit(n.Body)}";

    protected override string VisitConditional(ConditionalExpr n) =>
        $"if {Operand(n.Condition, ExprPrecedence.Conditional)} then {Operand(n.Then, ExprPrecedence.Conditional)} else {Operand(n.Else, ExprPrecedence.Conditional)}";

    protected override string VisitCoalesce(CoalesceExpr n) =>
        $"{Operand(n.Left, ExprPrecedence.Coalesce)} ?? {Operand(n.Right, ExprPrecedence.Coalesce + 1)}";

    protected override string VisitUnary(UnaryExpr n) => n.Op.Symbol() + Operand(n.Operand, ExprPrecedence.Unary);

    protected override string VisitBinary(BinaryExpr n)
    {
        var level = ExprPrecedence.Of(n);
        return $"{Operand(n.Left, level)} {n.Op.Symbol()} {Operand(n.Right, level + 1)}";
    }

    protected override string VisitMatch(MatchExpr n) =>
        $"{Operand(n.Target, ExprPrecedence.Additive)} matches /{n.Pattern}/";

    protected override string VisitGuard(GuardExpr n) =>
        $"{Operand(n.Body, ExprPrecedence.Conditional)} when {Operand(n.Condition, ExprPrecedence.Conditional)}";

    protected override string VisitLet(LetExpr n) =>
        $"let {string.Join(", ", n.Bindings.Select(b => $"{b.Name} = {Visit(b.Value)}"))} in {Visit(n.Body)}";
}
