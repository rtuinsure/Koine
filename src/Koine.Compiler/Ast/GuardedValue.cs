namespace Koine.Compiler.Ast;

/// <summary>
/// A value guarded by <c>when</c> (<c>half: Decimal? = qty / 2 when qty.isPresent</c>) is absent when
/// its condition is false. Arithmetic over the optional it guards is absent by itself. A service
/// operation, a numeric operation (<c>abs</c>, <c>min</c>, <c>max</c>, <c>clamp</c>) and a rounding are
/// not: each takes its operand present, which the guard's condition is what proves. The type resolver
/// and the emitters ask here whether a guarded value reaches one, so that the value is typed optional
/// and the operation is not run when the condition is false.
/// </summary>
internal static class GuardedValue
{
    /// <summary>Whether <paramref name="body"/> reaches an operation that takes its operand present.</summary>
    internal static bool TakesAnOperandPresent(Expr body, ModelIndex index, string? context)
    {
        var walker = new Walker(index, context);
        walker.Visit(body);
        return walker.Found;
    }

    private sealed class Walker(ModelIndex index, string? context) : ExprWalker
    {
        public bool Found { get; private set; }

        protected override void VisitCall(CallExpr n)
        {
            Found |= RoundingCall.IsWrittenAsRounding(n)
                || BuiltinOps.IsNumericCallShape(n)
                || index.TryGetOperationCall(n, out _)
                || OperationCall.Resolve(n, index, context) is not null;
            base.VisitCall(n);
        }

        protected override void VisitMemberAccess(MemberAccessExpr n)
        {
            Found |= BuiltinOps.NumericMemberOps.Contains(n.MemberName);
            base.VisitMemberAccess(n);
        }
    }
}
