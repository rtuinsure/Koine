using System.Globalization;
using Koine.Compiler.Ast;

namespace Koine.Compiler.Semantics;

/// <summary>
/// D7 (P30): the value of an expression made only of numeric literals, computed as a target whose
/// <c>Int</c> is 32 bits computes a constant at compile time: <c>Int</c> arithmetic truncates a
/// division and must fit 32 bits at every step, a unary minus included; a <c>Decimal</c> step must fit
/// a 96-bit decimal. Operands are grouped as written (<c>q + 2147483647 + 1</c> is
/// <c>(q + 2147483647) + 1</c>, which holds a name and is not a constant). Whether the result can be
/// written is the target's question: the checker only notes a constant that does not fit, and the C#
/// target refuses it (<c>KOI1706</c>). The rules are those <c>CSharpExpressionTranslator.FoldNumeric</c>
/// applies to a stored default.
/// </summary>
internal static class ConstantRange
{
    /// <summary>What folding an expression gives.</summary>
    internal enum Outcome
    {
        /// <summary>A constant that fits at every step.</summary>
        Fits,

        /// <summary>Not made only of numeric literals (a name, a call, a zero divisor), so not a constant here.</summary>
        NotConstant,

        /// <summary>A constant holding an integer literal that does not fit on its own; the literal is noted by itself (P26).</summary>
        WideLiteral,

        /// <summary>A constant whose <c>Int</c> value does not fit 32 bits at some step.</summary>
        IntOverflow,

        /// <summary>A constant whose <c>Decimal</c> value does not fit a 96-bit decimal at some step.</summary>
        DecimalOverflow,
    }

    private readonly record struct Folded(Outcome Outcome, decimal Value = 0, bool IsInt = false);

    /// <summary>Folds <paramref name="expr"/>; <see cref="Outcome.NotConstant"/> for anything but literal arithmetic.</summary>
    internal static Outcome Fold(Expr expr) => FoldCore(expr).Outcome;

    private static Folded FoldCore(Expr expr)
    {
        switch (expr)
        {
            case LiteralExpr { Kind: LiteralKind.Int } i:
                return int.TryParse(i.Text, NumberStyles.None, CultureInfo.InvariantCulture, out var whole)
                    ? new Folded(Outcome.Fits, whole, IsInt: true)
                    : new Folded(Outcome.WideLiteral);

            case LiteralExpr { Kind: LiteralKind.Decimal } d:
                return decimal.TryParse(d.Text, NumberStyles.Number, CultureInfo.InvariantCulture, out var number)
                    ? new Folded(Outcome.Fits, number)
                    : new Folded(Outcome.DecimalOverflow);

            // `-2147483648` is the lowest Int: that one literal is read under its minus sign (P26).
            case UnaryExpr { Op: UnaryOp.Negate, Operand: LiteralExpr { Kind: LiteralKind.Int, Text: var digits } }
                when digits.TrimStart('0') == "2147483648":
                return new Folded(Outcome.Fits, int.MinValue, IsInt: true);

            case UnaryExpr { Op: UnaryOp.Negate } neg:
                {
                    Folded operand = FoldCore(neg.Operand);
                    return operand.Outcome != Outcome.Fits ? operand : Whole(-operand.Value, operand.IsInt);
                }

            case BinaryExpr { Op: BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div } b:
                {
                    Folded l = FoldCore(b.Left);
                    Folded r = FoldCore(b.Right);

                    // A name anywhere makes the whole no constant: the constant is a smaller part.
                    if (l.Outcome == Outcome.NotConstant || r.Outcome == Outcome.NotConstant)
                    {
                        return new Folded(Outcome.NotConstant);
                    }

                    if (l.Outcome != Outcome.Fits)
                    {
                        return l;
                    }

                    if (r.Outcome != Outcome.Fits)
                    {
                        return r;
                    }

                    // A zero divisor is reported by the checker as a division by zero, not here.
                    if (b.Op == BinaryOp.Div && r.Value == 0)
                    {
                        return new Folded(Outcome.NotConstant);
                    }

                    var bothInt = l.IsInt && r.IsInt;
                    try
                    {
                        return b.Op switch
                        {
                            BinaryOp.Add => Whole(l.Value + r.Value, bothInt),
                            BinaryOp.Sub => Whole(l.Value - r.Value, bothInt),
                            BinaryOp.Mul => Whole(l.Value * r.Value, bothInt),
                            _ => bothInt
                                ? Whole(decimal.Truncate(l.Value / r.Value), true)
                                : new Folded(Outcome.Fits, l.Value / r.Value),
                        };
                    }
                    catch (OverflowException)
                    {
                        // Two Int operands never overflow a decimal; a Decimal step does.
                        return new Folded(Outcome.DecimalOverflow);
                    }
                }

            default:
                return new Folded(Outcome.NotConstant);
        }

        static Folded Whole(decimal value, bool isInt) =>
            isInt && value is < int.MinValue or > int.MaxValue
                ? new Folded(Outcome.IntOverflow)
                : new Folded(Outcome.Fits, value, isInt);
    }
}
