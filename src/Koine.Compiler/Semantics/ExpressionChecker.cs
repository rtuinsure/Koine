using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;

namespace Koine.Compiler.Semantics;

/// <summary>
/// Scope- and type-aware validation of a single expression. Reports unknown
/// identifiers (honouring lambda-bound parameters), unknown/misapplied built-in
/// operations, conditional branch type mismatches, and Instant comparison
/// mismatches. Type knowledge is best-effort: when a sub-expression's type can't
/// be inferred, no type diagnostic is raised (avoiding false positives).
/// </summary>
internal sealed class ExpressionChecker
{
    private readonly ModelIndex _index;
    private readonly TypeResolver _resolver;

    // The declared types, ignoring checked reads (P29): D2's rule that an optional Bool is never a
    // condition, and the choice between a value guard and a rule, are judged on them.
    private readonly TypeResolver _declared;
    private readonly IReadOnlySet<string> _enumMembers;
    private readonly List<Diagnostic> _diagnostics;
    // Names of specs valid in the current expression's target type (R10.1); a bare
    // reference to one resolves (as a boolean) rather than being an unknown field.
    private readonly IReadOnlySet<string> _specNames;

    // Optional field names currently known to be non-null via a guard/condition
    // (flow narrowing). Saved/restored around guarded sub-expressions.
    private HashSet<string> _present = new(StringComparer.Ordinal);

    // Reads that need not be present, so are never recorded as checked (P29): the left operand of `??`
    // and the receiver of `isPresent` or `isNone`.
    private readonly HashSet<Expr> _notReads = new(ReferenceEqualityComparer.Instance);

    // Value-object/entity arithmetic sub-expressions (by reference) already reported as a type
    // mismatch by one of the checks below. TypeResolver's best-effort inference deliberately does
    // NOT collapse a mismatched BinaryExpr to ErrorType (only VisitUnary does this, #1501) — other,
    // unrelated inference relies on the operand's best-guess type still flowing through. So an OUTER
    // check inspecting the SAME mismatched sub-expression as its own operand would otherwise
    // independently "discover" and re-report the identical defect (#1525, an echo, not a second
    // defect); consulting this set lets it recognize "already reported" and skip.
    private readonly HashSet<Expr> _reportedInvalid = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The literal <c>2147483648</c> directly under a minus sign: <c>-2147483648</c> is the lowest
    /// <c>Int</c>, so that one literal is allowed although it does not fit on its own (P26, D5).
    /// </summary>
    private readonly HashSet<Expr> _lowestIntLiterals = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The nodes inside a constant already folded whole (P30, D7), so only the largest constant of an
    /// expression is noted, not each part of it.
    /// </summary>
    private readonly HashSet<Expr> _foldedConstantParts = new(ReferenceEqualityComparer.Instance);

    public ExpressionChecker(
        ModelIndex index,
        TypeResolver resolver,
        IReadOnlySet<string> enumMembers,
        List<Diagnostic> diagnostics,
        IReadOnlySet<string>? specNames = null)
    {
        _index = index;
        _resolver = resolver.WithCheckedReads();
        _declared = resolver.Declared();
        _enumMembers = enumMembers;
        _diagnostics = diagnostics;
        _specNames = specNames ?? EmptySet;
    }

    private static readonly IReadOnlySet<string> EmptySet = new HashSet<string>();

    public void Check(Expr expr, TypeScope scope, TypeRef? expected = null)
    {
        switch (expr)
        {
            case IdentifierExpr id:
                // Resilient syntax: an empty-named identifier is the placeholder the builder fills
                // in for an expression the parser couldn't recover; reporting "unknown field ''"
                // would be a spurious cascade off an already-diagnosed syntax error.
                if (SemanticValidator.IsPlaceholder(id.Name))
                {
                    break;
                }

                if (!scope.Contains(id.Name) && !_enumMembers.Contains(id.Name) && !BuiltinOps.IsNullaryValueOp(id.Name)
                    && !_specNames.Contains(id.Name))
                {
                    // A name that is a spec — just not one valid here — gets a clearer message.
                    if (_index.IsAnySpec(id.Name))
                    {
                        Report(DiagnosticCodes.SpecTargetMismatch,
                            $"spec '{id.Name}' is not defined on the enclosing type", id);
                    }
                    else
                    {
                        var fieldCandidates = scope.Names.Concat(_enumMembers).Concat(_specNames).ToList();
                        Report(DiagnosticCodes.UnknownField,
                            $"unknown field '{id.Name}'{Suggestions.For(id.Name, fieldCandidates)}", id,
                            Suggestions.Best(id.Name, fieldCandidates));
                    }
                }
                else
                {
                    NoteIfChecked(id, scope);
                }

                break;

            case LiteralExpr lit:
                CheckIntegerLiteralRange(lit);
                CheckConstantRange(lit);
                break;

            case UnaryExpr u:
                if (u.Op == UnaryOp.Not)
                {
                    // A non-Bool operand is KOI0222's (CheckUnaryOperandType); an optional Bool is this check's.
                    Check(u.Operand, scope);
                    CheckCondition(u.Operand, scope, presenceOnly: true);
                    CheckUnaryOperandType(u, scope);
                    break;
                }

                if (u.Op == UnaryOp.Negate && u.Operand is LiteralExpr { Kind: LiteralKind.Int, Text: var digits }
                    && digits.TrimStart('0') == "2147483648")
                {
                    _lowestIntLiterals.Add(u.Operand);
                }

                CheckConstantRange(u);

                Check(u.Operand, scope);
                CheckUnaryOperandType(u, scope);
                break;

            case MatchExpr m:
                Check(m.Target, scope);
                break;

            case GuardExpr g:
                // `body when cond`: the body is only evaluated when cond holds, so a
                // presence check in cond narrows the body's optional fields.
                if (ReferenceEquals(g, _assignmentCondition))
                {
                    // The assignment's own condition is not part of the value; KOI0510 judges it.
                    string? assigned = _assignedField;
                    _assignedField = null;
                    try
                    {
                        Check(g.Condition, scope);
                    }
                    finally
                    {
                        _assignedField = assigned;
                    }
                }
                else
                {
                    Check(g.Condition, scope);
                    CheckCondition(g.Condition, scope);
                    if (_declared.Infer(g.Body, scope) is { } bodyType && bodyType is not { Name: "Bool", IsOptional: false })
                    {
                        _index.NoteValueGuard(g);
                    }
                }

                CheckNarrowed(g.Body, scope, g.Condition, positive: true, expected);
                CheckGuardInsideAssignedValue(g, scope, expected);
                break;

            case BinaryExpr b:
                CheckConstantRange(b);
                if (b.Op is BinaryOp.Eq or BinaryOp.Neq)
                {
                    MarkComparableIdentityValues(b, scope);
                }

                // A comparison operand is checked with the other operand's concrete enum as its expected
                // type (P32, D20), so a shared member inside a `let` or an `if` resolves the way the
                // comparison reads it, whichever enum is declared last.
                var isComparison = IsComparisonOp(b.Op);
                Check(b.Left, scope, isComparison ? ConcreteEnumType(b.Right, scope) : null);
                if (b.Op is BinaryOp.And or BinaryOp.Or && !NarrowingMode.Legacy)
                {
                    // The right operand runs only when the left is true (`&&`) or false (`||`), so what
                    // that proves present is checked there (P29).
                    CheckNarrowed(b.Right, scope, b.Left, positive: b.Op == BinaryOp.And);
                }
                else
                {
                    Check(b.Right, scope, isComparison ? ConcreteEnumType(b.Left, scope) : null);
                }

                if (b.Op is BinaryOp.And or BinaryOp.Or)
                {
                    CheckCondition(b.Left, scope);
                    CheckCondition(b.Right, scope);
                }

                CheckComparison(b, scope, expected);
                CheckArithmeticNullSafety(b, scope);
                CheckValueObjectScalarArithmetic(b, scope);
                CheckValueObjectTypeMismatch(b, scope);
                CheckValueObjectMulDivMismatch(b, scope);
                CheckEntityOperandArithmetic(b, scope);
                CheckConstantDivisionByZero(b);
                break;

            case CoalesceExpr co:
                {
                    _notReads.Add(co.Left);

                    // The left side is typed and checked with the fallback's concrete enum (or the expected
                    // type) as its hint, as an `if`'s branch is (P32, D23): `(Active when u) ?? Draft` is a
                    // Status whichever enum declaring `Active` comes last.
                    TypeRef? leftHint = ConcreteEnumType(co.Right, scope) ?? expected;
                    Check(co.Left, scope, leftHint);

                    // The fallback is read as the left side's type (P32, D19): a bare shared member, a
                    // `let`, an `if` or a guard after `??` resolves against the left side's enum.
                    TypeRef? leftType = _resolver.Infer(co.Left, scope, leftHint);
                    // Only an enum is a hint: any other left side leaves the expected type flowing in.
                    TypeRef? rightHint = leftType is not null && ResolveDecl(leftType) is EnumDecl
                        ? leftType with { IsOptional = false }
                        : expected;
                    Check(co.Right, scope, rightHint);

                    // Resolve a bare shared enum member against the other side / expected type.
                    CheckEnumMemberResolvable(co.Left, leftHint, scope);
                    CheckEnumMemberResolvable(co.Right, ConcreteEnumType(co.Left, scope) ?? expected, scope);
                    CheckCoalesceFallback(co, leftType, scope);
                    break;
                }

            case ConditionalExpr c:
                Check(c.Condition, scope);
                CheckCondition(c.Condition, scope);

                // Each branch is typed and checked with the other branch's concrete enum type (or the
                // expected type) as its hint, so a shared enum member doesn't depend on declaration
                // order, whether the branch is the bare member or a `let`, a guard, a nested `if` or a
                // `??` holding it (P32, D23); flag genuinely unresolvable members (KOI0213). A branch
                // whose enum is only a guess (TypeResolver.ConcreteEnum) gives the other no hint, so
                // two such branches with no expected type leave a bare member KOI0213, as a comparison
                // does.
                TypeRef? thenCtx = ConcreteEnumType(c.Else, scope) ?? expected;
                TypeRef? elseCtx = ConcreteEnumType(c.Then, scope) ?? expected;

                // `if cond then a else b`: cond narrows a (true) / b (false).
                CheckNarrowed(c.Then, scope, c.Condition, positive: true, thenCtx);
                CheckNarrowed(c.Else, scope, c.Condition, positive: false, elseCtx);
                NoteGuardedMemberPath(c.Then, c.Condition, positive: true, scope);
                NoteGuardedMemberPath(c.Else, c.Condition, positive: false, scope);

                CheckEnumMemberResolvable(c.Then, thenCtx, scope);
                CheckEnumMemberResolvable(c.Else, elseCtx, scope);
                TypeRef? thenType = ResolveEnumOperand(c.Then, thenCtx, scope) ?? _resolver.Infer(c.Then, scope, thenCtx);
                TypeRef? elseType = ResolveEnumOperand(c.Else, elseCtx, scope) ?? _resolver.Infer(c.Else, scope, elseCtx);
                if (thenType is not null && elseType is not null && !Compatible(thenType, elseType)
                    && !HoldsRefusedCoalesce(c.Then) && !HoldsRefusedCoalesce(c.Else))
                {
                    var (thenName, elseName) = Names(thenType, elseType, full: false, optional: false);
                    Report(DiagnosticCodes.IncompatibleConditionalBranches,
                        $"conditional branches have incompatible types '{thenName}' and '{elseName}'", c);
                }

                break;

            case MemberAccessExpr ma:
                CheckMember(ma, scope);
                break;

            case CallExpr call:
                CheckCall(call, scope);
                break;

            case LetExpr let:
                CheckLet(let, scope, expected);
                break;
        }
    }

    /// <summary>
    /// The <c>??</c> expressions refused by <see cref="CheckCoalesceFallback"/> (P32, D19). The position
    /// the value is written in (an assignment, an <c>emit</c> argument, a member's default, a comparison)
    /// does not judge it again: <see cref="TypeWhereExpected"/> gives it no type.
    /// </summary>
    private readonly HashSet<Expr> _refusedCoalesces = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// True when <paramref name="value"/> is, or holds, a <c>??</c> already refused with <c>KOI0230</c>
    /// (P32, D19): its type is built on a fallback that does not fit, so no check judges it again until
    /// the fallback is fixed (<c>-(os ?? 5)</c>, <c>(os ?? 5) ?? 3</c>, <c>(oi ?? "x").length</c>).
    /// </summary>
    internal bool HoldsRefusedCoalesce(Expr value) => _refusedCoalesces.Count > 0 && Holds(value);

    private bool Holds(KoineNode node) =>
        (node is Expr e && _refusedCoalesces.Contains(e)) || ChildNodes.Of(node).Any(Holds);

    /// <summary>
    /// Refuses a <c>??</c> whose fallback does not fit the left side's type without its <c>?</c> (P32,
    /// D19): the same declaration, or two numbers, either way round, as <see cref="Compatible"/> judges a
    /// comparison. The fallback is typed with the left side's type as its hint, so a bare shared enum
    /// member, a <c>let</c>, an <c>if</c> or a guard resolves against the left side's enum. An optional
    /// fallback fits (the result is then optional), and a side whose type is not known is not judged.
    /// </summary>
    private void CheckCoalesceFallback(CoalesceExpr co, TypeRef? leftType, TypeScope scope)
    {
        // A side that holds a refused `??` has no type to judge: `(os ?? 5) ?? 3` is reported once.
        if (leftType is null || HoldsRefusedCoalesce(co.Left) || HoldsRefusedCoalesce(co.Right))
        {
            return;
        }

        TypeRef left = leftType with { IsOptional = false };
        TypeRef? fallback = _resolver.Infer(co.Right, scope, left);
        if (fallback is null || Compatible(left, fallback))
        {
            return;
        }

        var (fallbackName, leftName) = Names(fallback, left);
        Report(DiagnosticCodes.CoalesceFallbackMismatch,
            $"the fallback after '??' is '{fallbackName}', which does not fit '{leftName}' before it", co);
        _refusedCoalesces.Add(co);
    }

    private static bool IsComparisonOp(BinaryOp op) =>
        op is BinaryOp.Eq or BinaryOp.Neq or BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge;

    /// <summary>
    /// Checks a <c>let x = e (, y = e)* in body</c>: each binding's value is checked
    /// in the accumulating scope (so it sees earlier bindings but not itself or later
    /// ones), then the body is checked in the fully-extended scope. A binding name that
    /// repeats within the same <c>let</c> is reported as a duplicate.
    /// </summary>
    private void CheckLet(LetExpr let, TypeScope scope, TypeRef? expected)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        TypeScope bound = scope;
        HashSet<string> saved = _present;
        try
        {
            foreach (LetBinding binding in let.Bindings)
            {
                // A copy of a checked read (`let y = amt in …`) is not read out: the local keeps the
                // optional's declared type and is itself checked (P29). So `y ?? 0` and `y.isPresent`
                // mean what they meant before, and a read such as `y * 2` is read out.
                var copiesCheckedRead = !NarrowingMode.Legacy
                    && binding.Value is IdentifierExpr copied
                    && _present.Contains(copied.Name)
                    && _declared.Infer(copied, bound) is { IsOptional: true };
                if (copiesCheckedRead)
                {
                    _notReads.Add(binding.Value);
                }

                Check(binding.Value, bound);
                if (!seen.Add(binding.Name))
                {
                    Report(DiagnosticCodes.DuplicateLetBinding,
                        $"duplicate let binding '{binding.Name}'", let);
                }

                // The binding's value is in scope for the bindings that follow and the body
                // (an undeterminable value resolves to ErrorType). It takes the value's type, which sees a
                // checked read as present (P29), with the let's expected type as the hint, as the resolver
                // and the C# type it (P28): `let x = Active in if u then x else Draft` binds a Status for a
                // Status target.
                bound = bound.With(binding.Name, _resolver.TypeOf(binding.Value, bound, expected));

                // A binding that reuses a checked name is a new value; the check does not cover it (P29),
                // unless the value is itself a checked read.
                if (copiesCheckedRead)
                {
                    _present = new HashSet<string>(_present, StringComparer.Ordinal) { binding.Name };
                }
                else if (_present.Contains(binding.Name) && !NarrowingMode.Legacy)
                {
                    _present = new HashSet<string>(_present, StringComparer.Ordinal);
                    _present.Remove(binding.Name);
                }
            }

            Check(let.Body, bound, expected);
        }
        finally
        {
            _present = saved;
        }
    }

    /// <summary>
    /// Records <paramref name="id"/> as a checked read when it reads an optional value whose name a
    /// condition has proved present (P29, D6). The left operand of <c>??</c> and the receiver of
    /// <c>isPresent</c> or <c>isNone</c> are not reads that need the value.
    /// </summary>
    private void NoteIfChecked(IdentifierExpr id, TypeScope scope)
    {
        if (NarrowingMode.Legacy || !_present.Contains(id.Name) || _notReads.Contains(id))
        {
            return;
        }

        if (_declared.Infer(id, scope) is { IsOptional: true })
        {
            _index.NoteCheckedRead(id);
        }
    }

    /// <summary>
    /// Records the branch of an <c>if</c> that reads the member path its condition checks,
    /// <c>if tg.d.isPresent then tg.d else 0</c>, which <see cref="EffectiveType"/> already accepts (P29).
    /// </summary>
    private void NoteGuardedMemberPath(Expr branch, Expr cond, bool positive, TypeScope scope)
    {
        if (!NarrowingMode.Legacy && branch is MemberAccessExpr && !_notReads.Contains(branch)
            && IsGuardedRead(branch, cond, positive) && _declared.Infer(branch, scope) is { IsOptional: true })
        {
            _index.NoteCheckedRead(branch);
        }
    }

    /// <summary>
    /// Runs <paramref name="check"/> with <paramref name="names"/> proved present, as a command's
    /// <c>requires</c> proves them for the statements it covers (P29).
    /// </summary>
    internal void CheckPresuming(IEnumerable<string> names, Action check)
    {
        HashSet<string> saved = _present;
        _present = new HashSet<string>(saved, StringComparer.Ordinal);
        if (!NarrowingMode.Legacy)
        {
            _present.UnionWith(names);
        }

        try
        {
            check();
        }
        finally
        {
            _present = saved;
        }
    }

    /// <summary>The names <paramref name="cond"/> proves present when it is true (P29).</summary>
    internal static IReadOnlyList<string> ProvedPresent(Expr cond) => CollectPresent(cond, positive: true).ToList();

    /// <summary>
    /// The names of the checked reads in <paramref name="expr"/> that its own checks do not prove: an
    /// earlier <c>requires</c> proved them (P29). The C# request validator uses it, since FluentValidation
    /// runs every rule and such a read would throw when the earlier rule failed.
    /// </summary>
    internal static IReadOnlySet<string> CheckedNamesProvedElsewhere(Expr expr, ModelIndex index)
    {
        var walker = new ProvedElsewhereWalker(index);
        walker.Visit(expr);
        return walker.Names;
    }

    private sealed class ProvedElsewhereWalker(ModelIndex index) : ExprWalker
    {
        private HashSet<string> _local = new(StringComparer.Ordinal);

        public HashSet<string> Names { get; } = new(StringComparer.Ordinal);

        private void VisitProving(Expr e, IEnumerable<string> proved)
        {
            HashSet<string> saved = _local;
            _local = new HashSet<string>(_local, StringComparer.Ordinal);
            _local.UnionWith(proved);
            try
            {
                Visit(e);
            }
            finally
            {
                _local = saved;
            }
        }

        protected override void VisitBinary(BinaryExpr n)
        {
            switch (n.Op)
            {
                case BinaryOp.And:
                    Visit(n.Left);
                    VisitProving(n.Right, CollectPresent(n.Left, positive: true));
                    break;
                case BinaryOp.Or:
                    Visit(n.Left);
                    VisitProving(n.Right, CollectPresent(n.Left, positive: false));
                    break;
                default:
                    base.VisitBinary(n);
                    break;
            }
        }

        protected override void VisitConditional(ConditionalExpr n)
        {
            Visit(n.Condition);
            VisitProving(n.Then, CollectPresent(n.Condition, positive: true));
            VisitProving(n.Else, CollectPresent(n.Condition, positive: false));
        }

        protected override void VisitGuard(GuardExpr n)
        {
            Visit(n.Condition);
            VisitProving(n.Body, CollectPresent(n.Condition, positive: true));
        }

        protected override void VisitIdentifier(IdentifierExpr n)
        {
            if (index.IsCheckedRead(n) && !_local.Contains(n.Name))
            {
                Names.Add(n.Name);
            }

            base.VisitIdentifier(n);
        }
    }

    private void CheckComparison(BinaryExpr b, TypeScope scope, TypeRef? expected = null)
    {
        var isRelational = b.Op is BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge;
        if (!isRelational && b.Op is not (BinaryOp.Eq or BinaryOp.Neq))
        {
            return;
        }

        // Disambiguating context must come from a CONCRETE enum source (a field, a
        // qualified ref, or an unambiguous member) — not another ambiguous member.
        TypeRef? concreteLeft = ConcreteEnumType(b.Left, scope);
        TypeRef? concreteRight = ConcreteEnumType(b.Right, scope);

        // Each operand is typed with the other's concrete enum as its hint (P32, D20), so a shared member
        // inside a `let` or an `if` is read as the enum it is compared with.
        TypeRef? rawLeft = _resolver.Infer(b.Left, scope, concreteRight ?? expected);
        TypeRef? rawRight = _resolver.Infer(b.Right, scope, concreteLeft ?? expected);

        // A bare enum member shared by ≥2 enums must be resolvable from the other
        // operand's concrete type or, failing that, the expected type flowing in
        // (the enclosing default/return/transition enum). This matches the
        // conditional/coalesce paths and the emitter; KOI0213 fires only when
        // neither context selects exactly one declaring enum.
        CheckEnumMemberResolvable(b.Left, concreteRight ?? expected, scope);
        CheckEnumMemberResolvable(b.Right, concreteLeft ?? expected, scope);

        // Resolve a bare enum member against the other operand's enum type (or the
        // expected type) so a shared member name (e.g. two enums with `Cancelled`)
        // compares correctly.
        TypeRef? left = ResolveEnumOperand(b.Left, concreteRight ?? expected, scope) ?? rawLeft;
        TypeRef? right = ResolveEnumOperand(b.Right, concreteLeft ?? expected, scope) ?? rawRight;

        // An operand holding a refused `??` (KOI0230) has no type to compare (P32, D19).
        if (HoldsRefusedCoalesce(b.Left) || HoldsRefusedCoalesce(b.Right))
        {
            return;
        }

        // Operands must be comparable to each other: same type, or both numeric.
        // (Subsumes the Instant rule: Instant is only comparable to Instant.)
        if (left is not null && right is not null && !Compatible(left, right))
        {
            var (leftName, rightName) = Names(left, right, full: false, optional: false);
            Report(DiagnosticCodes.IncomparableTypes, $"cannot compare '{leftName}' with '{rightName}'", b);
            return;
        }

        // Relational (< <= > >=) additionally requires an ordered operand type;
        // value objects, strings and bools have no relational operators in C#.
        if (isRelational)
        {
            // A lifted relational op on a null operand is silently false — a trap. #1589: guard
            // per-operand against IsAlreadyInvalid, mirroring CheckArithmeticNullSafety, so comparing
            // an already-reported unguarded compound operand (e.g. `surcharge + fee < threshold` where
            // the inner arithmetic check already flagged it) doesn't echo the same KOI0402 again.
            var leftIsNewViolation = IsUnguardedOptional(b.Left, left, scope) && !IsAlreadyInvalid(b.Left);
            var rightIsNewViolation = IsUnguardedOptional(b.Right, right, scope) && !IsAlreadyInvalid(b.Right);
            if (leftIsNewViolation || rightIsNewViolation)
            {
                Report(DiagnosticCodes.OptionalDereference,
                    "optional value may be null; guard with isPresent or use '??' before comparing", b);
                MarkInvalid(b);
                return;
            }

            TypeRef? operand = !IsOrderable(left) ? left : !IsOrderable(right) ? right : null;
            if (operand is not null)
            {
                Report(DiagnosticCodes.RelationalOnNonOrderable, $"relational operator cannot be applied to '{operand.Name}'", b);
            }
        }
    }

    /// <summary>
    /// Rejects a <c>Neg</c> (<c>-</c>) operand that isn't numeric (<c>Int</c>/<c>Decimal</c>, optionally
    /// optional) or a <c>Not</c> (<c>!</c>) operand that isn't <c>Bool</c> (optionally optional) — every
    /// target's <c>WriteUnary</c> only ever generates the corresponding native operator for those operand
    /// types, so anything else (a <c>String</c>, a value object, an entity reference) fails inside the
    /// target's own compiler instead of Koine's. An undeterminable operand type (already reported
    /// elsewhere, e.g. an unknown field) is skipped to avoid a redundant cascading diagnostic — as is
    /// an operand a value-object/entity arithmetic check already reported invalid (#1525), since
    /// <see cref="TypeResolver"/> still resolves such a mismatch to a non-error best-guess type here.
    /// </summary>
    private void CheckUnaryOperandType(UnaryExpr u, TypeScope scope)
    {
        if (IsAlreadyInvalid(u.Operand))
        {
            return;
        }

        TypeRef? operand = _resolver.Infer(u.Operand, scope);
        if (operand is null)
        {
            return;
        }

        var ok = u.Op == UnaryOp.Not ? TypeResolver.IsBool(operand) : TypeResolver.IsNumeric(operand);
        if (!ok)
        {
            var symbol = u.Op.Symbol();
            Report(DiagnosticCodes.UnaryOperandTypeMismatch,
                $"unary operator '{symbol}' cannot be applied to '{operand.Name}'", u);
            MarkInvalid(u);
        }
    }

    /// <summary>
    /// Rejects scalar add/subtract against a value object (e.g. <c>5.0 + money</c>, <c>money - 1</c>),
    /// and a scalar divided BY a value object (e.g. <c>2 / fee</c>). A value object SCALES by a scalar
    /// (<c>money * 2</c>, <c>money / 2</c> — handled by the multiply/divide paths), but there is no
    /// <c>operator +/-(value-object, scalar)</c> in any target — the C# emitter would produce
    /// <c>5.0m + money</c> (CS0019) and the TypeScript emitter <c>new Decimal('5.0').add(money)</c>
    /// (a <c>tsc</c> type error). Division is additionally non-commutative: #832 demand-generates only
    /// <c>operator /(value-object, scalar)</c>, so the reversed <c>scalar / value-object</c> has no
    /// operator to lower to either. <see cref="TypeResolver.Infer"/> infers such expressions as the
    /// value-object type, so without this check they slip through to the emitters as non-compiling
    /// code. Rejecting them here keeps the reversed-additive path (#804, follow-up to the
    /// reversed-multiply fixes #788/#797) and the reversed-division path (#878) unreachable across
    /// every emitter. Scalar multiply/divide of a value object is a first-class, supported operation
    /// (multiply is commutative; <c>vo / scalar</c> scales down) — EXCEPT when the value object has no
    /// numeric stored field to scale: every emitter demand-generates the scalar operator only for a
    /// value object with a numeric field, so scaling a purely non-numeric value object references an
    /// operator no target emits (CS0019). Those supported scaling forms are therefore rejected with
    /// <see cref="DiagnosticCodes.ValueObjectScalarArithmeticNoNumericField"/> (KOI0216, #939) when the
    /// value object declares zero stored numeric fields. (Direct same-type <c>+</c>/<c>-</c> that no
    /// <c>sum</c> fold generated an operator for is tracked separately, not here — #833.)
    /// </summary>
    private void CheckValueObjectScalarArithmetic(BinaryExpr b, TypeScope scope)
    {
        if (b.Op is not (BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div))
        {
            return;
        }

        TypeRef? left = _resolver.Infer(b.Left, scope);
        TypeRef? right = _resolver.Infer(b.Right, scope);

        // Exactly one side is a value object and the other a bare numeric scalar (Int/Decimal).
        var voOnLeft = _resolver.IsValueLike(left) && TypeResolver.IsNumeric(right);
        var voOnRight = _resolver.IsValueLike(right) && TypeResolver.IsNumeric(left);
        if (!voOnLeft && !voOnRight)
        {
            return;
        }

        TypeRef vo = voOnLeft ? left! : right!;

        // #1525: the value-object-bearing operand is itself an already-reported mismatch (e.g. the
        // inner `w + m` of `(w + m) + 5`) — TypeResolver still resolves it to its own best-guess type
        // rather than ErrorType, so without this guard this check would independently "discover" and
        // echo the same defect a sibling check already reported.
        if (IsAlreadyInvalid(voOnLeft ? b.Left : b.Right))
        {
            return;
        }

        // Supported SCALING forms: `vo * scalar` / `scalar * vo` (multiply is commutative) and
        // `vo / scalar` (division scales down; the reversed `scalar / vo` is an unsupported form
        // handled by the KOI0215 path below). Every emitter demand-generates the scalar operator
        // ONLY when the value object has a numeric field to scale (CSharpEmitter.NumericFields =
        // bound.StoredFields where Int/Decimal); with none it silently no-ops and the emitted
        // `vo * / scalar` references an operator that was never generated (C# CS0019). Reject here.
        var isScaling = b.Op == BinaryOp.Mul || (b.Op == BinaryOp.Div && voOnLeft);
        if (isScaling)
        {
            if (!HasNumericStoredField(vo))
            {
                Report(DiagnosticCodes.ValueObjectScalarArithmeticNoNumericField,
                    $"cannot scale value object '{vo.Name}' by a scalar; it has no numeric field to multiply or divide", b);
                MarkInvalid(b);
            }

            return;
        }

        // Unsupported forms: additive `vo +/- scalar` (either direction) and reversed `scalar / vo`.
        var verb = b.Op switch
        {
            BinaryOp.Add => "add a scalar to",
            BinaryOp.Sub => "subtract a scalar from",
            _ => "divide a scalar by",
        };
        var tail = b.Op == BinaryOp.Div
            ? "a value object scales by a scalar with '*'/'/', not the reverse"
            : "a value object scales by a scalar with '*', not '+'/'-'";
        Report(DiagnosticCodes.ValueObjectScalarArithmetic,
            $"cannot {verb} value object '{vo.Name}'; {tail}", b);
        MarkInvalid(b);
    }

    /// <summary>
    /// True when <paramref name="vo"/> is a value object declaring at least one STORED numeric
    /// (Int/Decimal) field — the same set the emitters scale (CSharpEmitter.NumericFields over
    /// bound.StoredFields). Derived/computed members are excluded via MemberAnalysis.IsDerived so the
    /// validator and every emitter classify members identically.
    /// </summary>
    /// <remarks>
    /// #1285: resolves <paramref name="vo"/> via <see cref="ResolveValueObject"/> — the same
    /// context-aware lookup (<c>vo.Qualifier ?? _resolver.Context</c>, R13.2) already used elsewhere in
    /// this file — NOT the flat <see cref="ModelIndex.TryGetDecl"/> alone, which is keyed by bare name
    /// across the whole model. Two different contexts may legally declare their own same-named value
    /// object; resolving without the reference site's context can silently pick the WRONG declaration.
    /// </remarks>
    private bool HasNumericStoredField(TypeRef vo)
    {
        if (ResolveValueObject(vo) is not { } v)
        {
            return false;
        }

        var names = v.Members.Select(m => m.Name).ToList();
        return v.Members.Any(m => !MemberAnalysis.IsDerived(m, names) && TypeResolver.IsNumeric(m.Type));
    }

    /// <summary>
    /// #1266/#1284: a value-object's <c>+</c>/<c>-</c> lowers to an operator/method that only ever
    /// accepts another instance of its OWN declared type (a <c>quantity</c>'s unit-checked
    /// <c>add</c>/<c>sub</c>, #1068; a plain value object's generated same-type operator, #833/#600).
    /// Nothing previously checked that both operands of a binary <c>+</c>/<c>-</c> declare the SAME
    /// type, so e.g. <c>Weight + Volume</c> or <c>Weight + Money</c> compiled with zero diagnostics and
    /// only failed downstream in a target's own toolchain (a real C# CS0019 / Rust E0308). Reject it
    /// here, target-agnostically, before any emitter ever sees the expression. #1266 introduced this
    /// scoped to quantity-vs-quantity only (<see cref="DiagnosticCodes.QuantityTypeMismatch"/>,
    /// KOI0218); #1284 generalizes it to any two value-like operands (quantity-vs-quantity,
    /// quantity-vs-plain-VO, or plain-VO-vs-plain-VO), keeping KOI0218's quantity-specific message for
    /// the quantity-vs-quantity case and a new <see cref="DiagnosticCodes.ValueObjectTypeMismatch"/>
    /// (KOI0219) for the general case.
    ///
    /// Both operands are resolved via <see cref="ResolveValueObject"/> — the SAME context-aware
    /// resolution #1266's review pass established for the (now-folded-in) former <c>IsQuantity</c>
    /// helper (<c>t.Qualifier ?? _resolver.Context</c> + <see cref="ModelIndex.TryGetDeclIn"/>, falling
    /// back to the global <see cref="ModelIndex.TryGetDecl"/>) — and type identity is compared by the
    /// resolved <see cref="ValueObjectDecl"/> reference, not by bare name. A bare-name/flat-classify
    /// comparison (the original, narrower <c>IsQuantity</c> shape this replaces) is wrong on two counts
    /// R13.2 explicitly allows: (1) two operands can share a bare name while naming DIFFERENT declared
    /// types in different contexts (e.g. qualified references <c>A.Money</c> vs <c>B.Money</c>), which a
    /// bare-name equality check would wrongly treat as "the same type" and skip; (2) an unrelated
    /// context can declare its own, differently-kinded type under the SAME bare name as an in-scope
    /// value object, which <see cref="TypeResolver.IsValueLike"/>'s flat, context-blind
    /// <see cref="ModelIndex.Classify"/> lookup can resolve instead — wrongly classifying a genuinely
    /// value-like operand as not value-like and skipping the check entirely (a regression of #1266's own
    /// guarantee, not just an #1284 gap).
    /// </summary>
    private void CheckValueObjectTypeMismatch(BinaryExpr b, TypeScope scope)
    {
        if (b.Op is not (BinaryOp.Add or BinaryOp.Sub))
        {
            return;
        }

        if (!TryResolveValueLikeOperands(b, scope, out TypeRef? left, out TypeRef? right, out ValueObjectDecl? leftDecl, out ValueObjectDecl? rightDecl))
        {
            return;
        }

        if (ReferenceEquals(leftDecl, rightDecl) || (leftDecl is null && rightDecl is null && left.Name == right.Name))
        {
            return; // same declared type
        }

        // #1525: either operand is itself an already-reported mismatch (e.g. `(w + m) + (x + y)`,
        // where BOTH `w + m` and `x + y` were already flagged) — TypeResolver still resolves each to
        // its own best-guess type, so without this guard the outer combination would independently
        // "discover" and echo a third diagnostic on top of the two real ones.
        if (IsAlreadyInvalid(b.Left) || IsAlreadyInvalid(b.Right))
        {
            return;
        }

        var verb = b.Op.Verb();
        if (leftDecl is { IsQuantity: true } && rightDecl is { IsQuantity: true })
        {
            Report(DiagnosticCodes.QuantityTypeMismatch,
                $"cannot {verb} quantities '{left.Name}' and '{right.Name}'; quantities must be the same type", b);
        }
        else
        {
            Report(DiagnosticCodes.ValueObjectTypeMismatch,
                $"cannot {verb} value objects '{left.Name}' and '{right.Name}'; a value object's '+'/'-' only combines two instances of the SAME declared type", b);
        }

        MarkInvalid(b);
    }

    /// <summary>
    /// Resolves <paramref name="t"/> to its declared <see cref="ValueObjectDecl"/> the same
    /// context-aware way member/operation lookups do elsewhere in this file (<c>t.Qualifier ??
    /// _resolver.Context</c>, R13.2) — NOT the flat <see cref="ModelIndex.TryGetDecl"/> alone, which is
    /// keyed by bare name across the whole model. Two different contexts may legally declare their own
    /// same-named type (one a value object, one not); resolving without the reference site's context can
    /// silently pick the WRONG declaration. Returns <c>null</c> when <paramref name="t"/> doesn't resolve
    /// to a value object in scope (including when it doesn't resolve to any declared type at all).
    /// </summary>
    private ValueObjectDecl? ResolveValueObject(TypeRef t) => ResolveDecl(t) as ValueObjectDecl;

    /// <summary>
    /// Resolves <paramref name="t"/> to its declaration the same context-aware way
    /// <see cref="ResolveValueObject"/> and every other lookup in this file do (<c>t.Qualifier ??
    /// _resolver.Context</c> + <see cref="ModelIndex.TryGetDeclIn"/>, falling back to the global
    /// <see cref="ModelIndex.TryGetDecl"/>, R13.2). Returns <c>null</c> when <paramref name="t"/>
    /// doesn't resolve to any declared type at all (e.g. an Id-convention synthetic type).
    /// </summary>
    private TypeDecl? ResolveDecl(TypeRef t)
    {
        var context = t.Qualifier ?? _resolver.Context;
        if (context is not null && _index.TryGetDeclIn(context, t.Name, out TypeDecl decl))
        {
            return decl;
        }

        return _index.TryGetDecl(t.Name, out decl) ? decl : null;
    }

    /// <summary>
    /// Shared resolve-and-classify prefix for <see cref="CheckValueObjectTypeMismatch"/> and
    /// <see cref="CheckValueObjectMulDivMismatch"/>: infers both operands, resolves each to its declared
    /// <see cref="ValueObjectDecl"/> via <see cref="ResolveValueObject"/> (the context-aware R13.2
    /// resolution #1266/#1284/#1285 established), and — for a side with no declared type at all (e.g. an
    /// Id-convention synthetic type) — falls back to the flat <see cref="TypeResolver.IsValueLike"/>
    /// classification so ID-typed operands stay covered. Returns <c>false</c> (bailing the caller out)
    /// when either operand can't be inferred, or when a side resolves to no declared type AND isn't
    /// value-like by the flat classification either — i.e. it isn't value-like at all.
    /// </summary>
    private bool TryResolveValueLikeOperands(
        BinaryExpr b, TypeScope scope,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TypeRef? left,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out TypeRef? right,
        out ValueObjectDecl? leftDecl, out ValueObjectDecl? rightDecl)
    {
        left = _resolver.Infer(b.Left, scope);
        right = _resolver.Infer(b.Right, scope);
        if (left is null || right is null)
        {
            leftDecl = null;
            rightDecl = null;
            return false;
        }

        leftDecl = ResolveValueObject(left);
        rightDecl = ResolveValueObject(right);

        // A resolved declaration is authoritative for its side; a side that resolves to no declared
        // type at all (e.g. an Id-convention synthetic type, which has no TypeDecl to resolve) falls
        // back to the flat IsValueLike classification so ID-typed operands stay covered.
        if (leftDecl is null && !_resolver.IsValueLike(left))
        {
            return false;
        }

        if (rightDecl is null && !_resolver.IsValueLike(right))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// #1291: the <c>*</c>/<c>/</c> sibling gap #1284's own code-review pass found but explicitly left
    /// out of its own scope (a <c>+</c>/<c>-</c>-only fix) — a binary <c>*</c>/<c>/</c> where BOTH
    /// operands are value-like (two quantities, a quantity and a plain value object, or two plain value
    /// objects) also compiles with zero diagnostics today and fails downstream with a real C# CS0019
    /// (this issue's own repro: <c>value Mix { m: Money; w: Weight; bad: Money = m * w }</c>).
    /// <see cref="CheckValueObjectScalarArithmetic"/> only fires when EXACTLY one side is value-like and
    /// the OTHER is a bare numeric scalar (Int/Decimal) — its <c>voOnLeft</c>/<c>voOnRight</c> both stay
    /// <c>false</c> when BOTH sides are value-like, so it silently no-ops for this case.
    /// <see cref="CheckValueObjectTypeMismatch"/> only guards <see cref="BinaryOp.Add"/>/
    /// <see cref="BinaryOp.Sub"/>. No existing check covers two value-like operands combined via
    /// <c>*</c>/<c>/</c>.
    ///
    /// UNLIKE <see cref="CheckValueObjectTypeMismatch"/>, this check has NO same-declared-type
    /// exception: no emitter ever generates a value-object-vs-value-object <c>*</c>/<c>/</c> operator,
    /// even for the SAME type (<c>Money * Money</c> is as meaningless dimensionally as
    /// <c>Money * Weight</c> and has no generated operator either — unlike same-type <c>+</c>/<c>-</c>,
    /// which some value objects/quantities DO support).
    ///
    /// Both operands are resolved via the shared <see cref="TryResolveValueLikeOperands"/> prefix — the
    /// same context-aware resolution <see cref="CheckValueObjectTypeMismatch"/> uses.
    /// </summary>
    private void CheckValueObjectMulDivMismatch(BinaryExpr b, TypeScope scope)
    {
        if (b.Op is not (BinaryOp.Mul or BinaryOp.Div))
        {
            return;
        }

        if (!TryResolveValueLikeOperands(b, scope, out TypeRef? left, out TypeRef? right, out _, out _))
        {
            return;
        }

        // #1525: don't echo a sibling check's already-reported mismatch on either operand.
        if (IsAlreadyInvalid(b.Left) || IsAlreadyInvalid(b.Right))
        {
            return;
        }

        var verb = b.Op.Verb();
        Report(DiagnosticCodes.ValueObjectMulDivMismatch,
            $"cannot {verb} value objects '{left.Name}' and '{right.Name}'; no target ever generates a "
            + "'*'/'/' operator between two value-like operands, even of the SAME declared type", b);
        MarkInvalid(b);
    }

    /// <summary>
    /// #1290/#1300: an entity's (or aggregate's) <c>+</c>/<c>-</c>/<c>*</c>/<c>/</c> has no lowering in
    /// ANY target — unlike a value object/quantity, which at least supports same-declared-type
    /// addition/subtraction (<see cref="CheckValueObjectTypeMismatch"/>) or scalar scaling
    /// (<see cref="CheckValueObjectScalarArithmetic"/>) in some cases, an entity NEVER has a generated
    /// arithmetic operator for ANY binary operator, regardless of what the other operand is.
    /// <see cref="TypeResolver.IsValueLike"/> returns <c>false</c> for
    /// <see cref="TypeKind.Entity"/>/<see cref="TypeKind.Aggregate"/>, so
    /// <see cref="CheckValueObjectTypeMismatch"/> and <see cref="CheckValueObjectScalarArithmetic"/> both
    /// bail out entirely as soon as either operand is an entity — entity-typed fields are legal Koine
    /// syntax (an entity may own value objects, enums, primitives, and child entities of its own
    /// aggregate as fields, per <c>ReferenceDisciplineAnalyzer.CheckEntityReferences</c>), so a
    /// <c>derived</c> member referencing such a field via any of <c>+</c>/<c>-</c>/<c>*</c>/<c>/</c>
    /// previously compiled with zero diagnostics and failed downstream with a real C# CS0019 (#1290's and
    /// this issue's own repros) or a Rust E0308. Reject it here, target-agnostically, before any emitter
    /// ever sees the expression — unconditionally of the other operand's type: unlike
    /// <see cref="CheckValueObjectTypeMismatch"/>'s same-declared-type early return, entity-vs-entity of
    /// the SAME type is ALSO rejected, since entities have no arithmetic operator regardless of a type
    /// match. <c>==</c>/<c>!=</c> (identity comparison) is untouched — this check only looks at
    /// <see cref="BinaryOp.Add"/>/<see cref="BinaryOp.Sub"/>/<see cref="BinaryOp.Mul"/>/
    /// <see cref="BinaryOp.Div"/>.
    ///
    /// Both operands are resolved via <see cref="ResolveDecl"/> — the SAME context-aware resolution
    /// <see cref="ResolveValueObject"/> and #1266/#1284 already established.
    ///
    /// The <c>or AggregateDecl</c> disjunct is NOT defensive/dead code: a field can legally be typed
    /// with an aggregate's own bare name (e.g. a cross-aggregate reference, separately also flagged by
    /// <c>ReferenceDisciplineAnalyzer</c>'s KOI1602 — see <c>DddReferenceDisciplineTests
    /// .An_entity_field_typed_as_an_aggregate_is_reported</c>), and a domain-service <c>operation</c>
    /// parameter typed with an aggregate's name is NOT covered by <c>ReferenceDisciplineAnalyzer</c> at
    /// all (it only guards entity fields, value-object members, domain-event fields, and
    /// command/factory parameters) — so this disjunct is this check's ONLY guard against an
    /// aggregate-typed <c>operation</c> parameter reaching any of these operators.
    ///
    /// #1300 widened this from Add/Sub-only to also cover Mul/Div, reusing KOI0220 rather than a new
    /// code — it's one semantic concept ("entities/aggregates never have a generated arithmetic
    /// operator"), not four.
    /// </summary>
    /// <summary>
    /// Off while a member initializer is checked: <see cref="SemanticValidator"/> reports a literal-zero
    /// divisor there itself, as <see cref="DiagnosticCodes.DivisionByZeroInConstantDefault"/>, with the
    /// member's name.
    /// </summary>
    internal bool ReportsConstantDivisionByZero { get; set; } = true;

    /// <summary>
    /// A constant divided by a constant zero (<c>10 / 0</c>, <c>6 / (2 - 2)</c>) anywhere else: an invariant,
    /// a <c>requires</c>, an assignment, a spec, a lambda. C# refuses it at compile time (CS0020, whether or
    /// not the code is reached), and no target can evaluate it. A division of a non-constant by zero
    /// (<c>total / 0</c>) compiles and fails only when it runs, so it is left alone here.
    /// </summary>
    private void CheckConstantDivisionByZero(BinaryExpr b)
    {
        if (ReportsConstantDivisionByZero
            && b.Op == BinaryOp.Div
            && LiteralZeroDivisorAnalysis.TryFoldNumericLiteral(b.Left, out _)
            && LiteralZeroDivisorAnalysis.TryFoldNumericLiteral(b.Right, out decimal divisor)
            && divisor == 0m)
        {
            Report(DiagnosticCodes.DivisionByConstantZero,
                "division by a constant zero: a constant divided by zero has no value, and the generated C# would not compile", b);
        }
    }

    private void CheckEntityOperandArithmetic(BinaryExpr b, TypeScope scope)
    {
        if (b.Op is not (BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div))
        {
            return;
        }

        TypeRef? left = _resolver.Infer(b.Left, scope);
        TypeRef? right = _resolver.Infer(b.Right, scope);
        if (left is null || right is null)
        {
            return;
        }

        string? leftKind = EntityOrAggregateKind(ResolveDecl(left));
        string? rightKind = EntityOrAggregateKind(ResolveDecl(right));
        if (leftKind is null && rightKind is null)
        {
            return;
        }

        // #1525: don't echo a sibling check's already-reported mismatch on either operand.
        if (IsAlreadyInvalid(b.Left) || IsAlreadyInvalid(b.Right))
        {
            return;
        }

        (string verb, string symbol) = (b.Op.Verb(), b.Op.Symbol());
        var culprit = leftKind is not null && rightKind is not null
            ? $"'{left.Name}' ({leftKind}) and '{right.Name}' ({rightKind})"
            : leftKind is not null
                ? $"'{left.Name}' ({leftKind})"
                : $"'{right.Name}' ({rightKind})";
        Report(DiagnosticCodes.EntityOperandArithmetic,
            $"cannot {verb} '{left.Name}' and '{right.Name}'; {culprit} — entities and aggregates never "
            + $"have a generated '{symbol}' operator, regardless of the other operand", b);
        MarkInvalid(b);
    }

    /// <summary>"entity"/"aggregate" for <see cref="DiagnosticCodes.EntityOperandArithmetic"/>'s
    /// message, naming which side is the offending operand and its exact kind; <c>null</c> when
    /// <paramref name="decl"/> is neither (the caller's early-return signal).</summary>
    private static string? EntityOrAggregateKind(TypeDecl? decl) => decl switch
    {
        EntityDecl => "entity",
        AggregateDecl => "aggregate",
        _ => null
    };

    /// <summary>
    /// #1589: a left-associative chain (<c>a + b + c</c>) visits both the inner <c>(a + b)</c> node
    /// and the outer <c>(a + b) + c</c> node, and both independently re-derive whether their LEFT
    /// operand is an unguarded optional. When the inner node already reported <c>b</c> as unguarded and
    /// marked itself invalid, the outer node's own re-derivation over that same already-reported operand
    /// would otherwise echo the identical defect a second time at a different span. Consulting
    /// <see cref="IsAlreadyInvalid"/> per-operand (not per-node, unlike the type-mismatch checks above)
    /// keeps a GENUINELY distinct violation on the other operand reportable — e.g. in <c>a + b + c</c>
    /// where both the inner <c>a</c>/<c>b</c> pair AND the outer's own <c>c</c> are independently
    /// unguarded, both must still be reported.
    /// </summary>
    private void CheckArithmeticNullSafety(BinaryExpr b, TypeScope scope)
    {
        if (b.Op is not (BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div))
        {
            return;
        }

        TypeRef? left = EffectiveType(b.Left, scope);
        TypeRef? right = EffectiveType(b.Right, scope);
        var leftIsNewViolation = IsUnguardedOptional(b.Left, left, scope) && !IsAlreadyInvalid(b.Left);
        var rightIsNewViolation = IsUnguardedOptional(b.Right, right, scope) && !IsAlreadyInvalid(b.Right);
        if (leftIsNewViolation || rightIsNewViolation)
        {
            Report(DiagnosticCodes.OptionalDereference,
                "optional value may be null; guard with isPresent or use '??' before arithmetic", b);
            MarkInvalid(b);
        }
    }

    /// <summary>
    /// Flags a bare enum member that belongs to more than one enum and cannot be
    /// resolved from the comparison's other operand type.
    /// </summary>
    private void CheckEnumMemberResolvable(Expr operand, TypeRef? otherType, TypeScope scope)
    {
        if (operand is not IdentifierExpr id || scope.Contains(id.Name))
        {
            return; // a field reference, not a bare enum member
        }

        IReadOnlyList<string> owners = _index.EnumsDeclaring(_resolver.Context, id.Name);
        if (owners.Count <= 1)
        {
            return; // unambiguous (or not an enum member)
        }

        if (otherType is not null && owners.Contains(otherType.Name))
        {
            return; // resolved by the other operand's enum type
        }

        Report(DiagnosticCodes.AmbiguousEnumMember,
            $"ambiguous enum member '{id.Name}' (declared by {string.Join(", ", owners)}); qualify as Enum.{id.Name}", operand);
    }

    /// <summary>
    /// If <paramref name="operand"/> is a bare enum member that the other operand's
    /// enum type declares, resolves it to that enum type; otherwise <c>null</c>.
    /// </summary>
    private TypeRef? ResolveEnumOperand(Expr operand, TypeRef? otherType, TypeScope scope)
    {
        if (operand is IdentifierExpr id && !scope.Contains(id.Name)
            && otherType is not null && _index.EnumsDeclaring(_resolver.Context, id.Name).Contains(otherType.Name))
        {
            return otherType;
        }

        return null;
    }

    /// <summary>
    /// The enum type an operand concretely denotes for disambiguation purposes: a
    /// field's enum type, a qualified <c>Enum.Member</c>, or an UNAMBIGUOUS bare
    /// member. An ambiguous bare member denotes no concrete type (returns null).
    /// Every candidate is confirmed via the context-aware <see cref="ResolveDecl"/>
    /// (R13.2, mirroring #1634's <see cref="CheckMember"/> fix) rather than the flat
    /// <see cref="ModelIndex.IsEnumType"/> overload — a same-named, non-enum type
    /// legally declared in another context can otherwise win the flat lookup and
    /// wrongly deny that the operand is enum-typed (#1644).
    /// </summary>
    /// <remarks>
    /// <c>internal</c> rather than <c>private</c> so <c>SemanticTests</c> can call it directly
    /// (<see cref="System.Runtime.CompilerServices.InternalsVisibleToAttribute"/> already exposes this
    /// assembly's internals to the test project). Every diagnostic that consumes this method's return
    /// value (<c>CheckEnumMemberResolvable</c>, <c>ResolveEnumOperand</c>) also depends on
    /// <see cref="ModelIndex.EnumsDeclaring(string)"/>/<see cref="ModelIndex.EnumMemberToType"/>. Those
    /// used to be built from the SAME flat, last-write-wins <c>_byName</c>/<c>AllTypes()</c> map this
    /// fix bypasses, so a same-named collision that exercises this fix also evicted the concrete enum's
    /// own members from both dictionaries — making the fix's effect unobservable end-to-end, and
    /// calling this method directly the only way to pin its contract. <b>#1632 removed that
    /// eviction</b> (<c>AllTypes()</c> now enumerates every per-context declaration), so those
    /// dictionaries no longer hide the concrete enum — but the now-longer walk left them answering
    /// GLOBALLY for every context, so a bare member's owner list here could include an enum declared by
    /// a third, unrelated context and never visible from this one. <b>#1739 closed that</b>: the
    /// <c>owners</c> lookup below now calls the context-aware
    /// <see cref="ModelIndex.EnumsDeclaring(string?, string)"/> overload, scoped to
    /// <see cref="TypeResolver.Context"/>. The direct call is kept regardless: it still pins this
    /// method's own contract in isolation from whatever its consumers do.
    /// </remarks>
    internal TypeRef? ConcreteEnumType(Expr operand, TypeScope scope)
    {
        if (operand is IdentifierExpr id)
        {
            if (scope.Contains(id.Name))
            {
                TypeRef? t = _resolver.Infer(operand, scope);
                return t is not null && ResolveDecl(t) is EnumDecl ? t : null;
            }
            IReadOnlyList<string> owners = _index.EnumsDeclaring(_resolver.Context, id.Name);
            return owners.Count == 1 ? new TypeRef(owners[0]) : null;
        }

        if (operand is MemberAccessExpr { Target: IdentifierExpr typeId } && ResolveDecl(new TypeRef(typeId.Name)) is EnumDecl)
        {
            return new TypeRef(typeId.Name);
        }

        // Any other operand: its enum, unless that is only a guess, as in `let y = Active in y` or
        // `if u then Active else Active` (P32, D20, D23). Such an operand gives the other side no hint.
        TypeRef? inferred = _resolver.ConcreteEnum(operand, scope);
        return inferred is not null && ResolveDecl(inferred) is EnumDecl ? inferred : null;
    }

    /// <summary>True when a type supports the C# relational operators (or is unknown).</summary>
    private static bool IsOrderable(TypeRef? t) =>
        t is null || TypeResolver.IsNumeric(t) || t.Name == "Instant";

    /// <summary>An optional operand that has not been narrowed to present by a guard.</summary>
    private bool IsUnguardedOptional(Expr expr, TypeRef? type, TypeScope scope) =>
        type is { IsOptional: true } && !IsNarrowed(expr, scope);

    /// <summary>
    /// Requires <paramref name="cond"/>, an expression in a condition position, to be a plain Bool
    /// (P26, D2): a <c>requires</c>, an <c>invariant</c>, a <c>states</c> guard, a spec, the condition
    /// of an <c>if</c> or a <c>when</c>, an operand of <c>&amp;&amp;</c>, <c>||</c> or <c>!</c>, and the
    /// body of an <c>all</c>, <c>any</c> or <c>none</c> predicate. An optional Bool is never a condition,
    /// even after an <c>isPresent</c> test: the model says what an absent value means, with
    /// <c>ok == true</c>, <c>ok != false</c> or <c>ok ?? false</c>, each of which every target already
    /// reads as a plain Bool. With <paramref name="presenceOnly"/>, a non-Bool is left to the caller's
    /// own diagnostic.
    /// </summary>
    public void CheckCondition(Expr cond, TypeScope scope, bool presenceOnly = false)
    {
        if (IsAlreadyInvalid(cond) || ReferenceEquals(cond, _assignmentCondition))
        {
            return;
        }

        // A checked read keeps its declared type here: an optional Bool is never a condition, even once
        // `isPresent` has checked it (D2, kept by P29).
        TypeRef? type = cond is IdentifierExpr or MemberAccessExpr && _index.IsCheckedRead(cond)
            ? _declared.Infer(cond, scope)
            : _resolver.Infer(cond, scope);
        if (type is null || _index.Classify(_resolver.Context, type.Name) == TypeKind.Unknown && type.Name != "Bool")
        {
            return; // an unresolved name is already reported as unknown
        }

        var text = ExprDescriber.Describe(cond);
        if (!TypeResolver.IsBool(type))
        {
            if (!presenceOnly)
            {
                Report(DiagnosticCodes.ConditionNotBool,
                    $"a condition must be a Bool; '{text}' is '{type.Name}'", cond);
                MarkInvalid(cond);
            }

            return;
        }

        if (!type.IsOptional)
        {
            return;
        }

        // A compound condition is parenthesised in the suggestions, or `if a then b else c == true`
        // would compare only the else branch and be refused again.
        var operand = cond is IdentifierExpr or MemberAccessExpr or CallExpr ? text : $"({text})";
        Report(DiagnosticCodes.ConditionNotBool,
            $"'{text}' is an optional Bool and cannot be a condition; say what an absent value means: '{operand} == true', '{operand} != false' or '{operand} ?? false'",
            cond);
        MarkInvalid(cond);
    }

    /// <summary>
    /// Records an integer literal outside the 32-bit range (P26, D5). It is valid Koine: Java, Kotlin
    /// and Rust write it as a 64-bit integer. The C# target, whose <c>Int</c> is 32 bits, refuses it in
    /// the target capability check (<c>KOI1706</c>).
    /// </summary>
    private void CheckIntegerLiteralRange(LiteralExpr lit)
    {
        if (lit.Kind != LiteralKind.Int || int.TryParse(lit.Text, System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out _)
            || _lowestIntLiterals.Contains(lit))
        {
            return;
        }

        _index.NoteWideIntegerLiteral(lit);
    }

    /// <summary>
    /// Records a constant made only of numeric literals that does not fit a 32-bit <c>Int</c> or a
    /// <c>Decimal</c> at some step (P30, D7): <c>65536 * 65536</c>, <c>2147483647 + 1</c>,
    /// <c>-(-2147483648)</c>. Like a wide literal it is valid Koine, and Java, Kotlin and Rust write it as
    /// a 64-bit integer; the C# target, which computes such a constant at compile time with a 32-bit
    /// <c>int</c>, refuses it in the target capability check (<c>KOI1706</c>). Only the largest constant
    /// is judged: its parts are skipped. A single integer literal is <see cref="CheckIntegerLiteralRange"/>'s.
    /// </summary>
    private void CheckConstantRange(Expr expr)
    {
        if (expr is LiteralExpr { Kind: not LiteralKind.Decimal } || _foldedConstantParts.Contains(expr))
        {
            return;
        }

        var outcome = ConstantRange.Fold(expr);
        if (outcome == ConstantRange.Outcome.NotConstant)
        {
            return;
        }

        foreach (var part in NodeWalker.Descendants(expr).OfType<Expr>())
        {
            _foldedConstantParts.Add(part);
        }

        if (outcome is ConstantRange.Outcome.IntOverflow or ConstantRange.Outcome.DecimalOverflow)
        {
            _index.NoteWideConstant(expr, outcome == ConstantRange.Outcome.DecimalOverflow);
        }
    }

    /// <summary>
    /// True when a value-object/entity arithmetic check already reported <paramref name="operand"/>
    /// itself as an invalid mismatch (#1525) — an outer check that would otherwise flag it again
    /// (via <see cref="TypeResolver"/>'s non-error best-guess type) should skip instead, since doing
    /// so would just echo the same defect.
    /// </summary>
    /// <remarks>An operand that holds a <c>??</c> refused with <c>KOI0230</c> is invalid too (P32, D19), so
    /// <c>-(os ?? 5)</c> is not also <c>KOI0222</c> and <c>(om ?? 5) + 1</c> not also <c>KOI0215</c>.</remarks>
    private bool IsAlreadyInvalid(Expr operand) => _reportedInvalid.Contains(operand) || HoldsRefusedCoalesce(operand);

    /// <summary>
    /// Marks <paramref name="expr"/> as reported so an outer check consulting
    /// <see cref="IsAlreadyInvalid"/> on it — as its own operand — skips re-reporting the same defect.
    /// </summary>
    private void MarkInvalid(Expr expr) => _reportedInvalid.Add(expr);

    /// <summary>
    /// True when <paramref name="expr"/> is safe to use as an optional operand without an explicit
    /// guard: a field already proven present in this scope, or a compound expression
    /// (<see cref="BinaryExpr"/>/<see cref="UnaryExpr"/>) built entirely from operands that are
    /// themselves narrowed (recursively) or not optional to begin with. This lets a further operand
    /// chained onto an already-guarded arithmetic sub-expression (e.g. <c>discount + qty + r</c> when
    /// both <c>discount</c> and <c>qty</c> are narrowed present, #1563) resolve as narrowed too,
    /// instead of only recognizing a bare narrowed identifier.
    /// </summary>
    private bool IsNarrowed(Expr expr, TypeScope scope) => expr switch
    {
        IdentifierExpr id => _present.Contains(id.Name),
        BinaryExpr b => IsNarrowedOperand(b.Left, scope) && IsNarrowedOperand(b.Right, scope),
        UnaryExpr u => IsNarrowedOperand(u.Operand, scope),
        _ => false
    };

    /// <summary>An operand needs no narrowing when it isn't optional to begin with; otherwise it
    /// must itself be narrowed.</summary>
    private bool IsNarrowedOperand(Expr expr, TypeScope scope) =>
        _resolver.Infer(expr, scope) is not { IsOptional: true } || IsNarrowed(expr, scope);

    /// <summary>Checks <paramref name="body"/> with the fields proven present by <paramref name="cond"/> narrowed.</summary>
    private void CheckNarrowed(Expr body, TypeScope scope, Expr cond, bool positive, TypeRef? expected = null)
    {
        HashSet<string> saved = _present;
        _present = new HashSet<string>(saved, StringComparer.Ordinal);
        foreach (var name in CollectPresent(cond, positive))
        {
            _present.Add(name);
        }

        Check(body, scope, expected);
        _present = saved;
    }

    /// <summary>
    /// The optional field names proven non-null when <paramref name="cond"/> evaluates
    /// to <paramref name="positive"/>, from <c>isPresent</c>/<c>isNone</c> guards
    /// (and their <c>&amp;&amp;</c>/<c>||</c>/<c>!</c> combinations).
    /// </summary>
    private static IEnumerable<string> CollectPresent(Expr cond, bool positive)
    {
        switch (cond)
        {
            case MemberAccessExpr { Target: IdentifierExpr id, MemberName: "isPresent" } when positive:
                yield return id.Name;
                break;
            case MemberAccessExpr { Target: IdentifierExpr id, MemberName: "isNone" } when !positive:
                yield return id.Name;
                break;
            case UnaryExpr { Op: UnaryOp.Not } u:
                foreach (var n in CollectPresent(u.Operand, !positive))
                {
                    yield return n;
                }

                break;
            case BinaryExpr { Op: BinaryOp.And } b when positive:
                foreach (var n in CollectPresent(b.Left, true))
                {
                    yield return n;
                }

                foreach (var n in CollectPresent(b.Right, true))
                {
                    yield return n;
                }

                break;
            case BinaryExpr { Op: BinaryOp.Or } b when !positive:
                foreach (var n in CollectPresent(b.Left, false))
                {
                    yield return n;
                }

                foreach (var n in CollectPresent(b.Right, false))
                {
                    yield return n;
                }

                break;
        }
    }

    /// <summary>
    /// The optionality-aware type of <paramref name="expr"/>, for callers that judge whether a value
    /// can be null (field-assignment, aggregate-selector, and arithmetic-null-safety checks): identical
    /// to <see cref="TypeResolver.Infer"/>, except for the self-contained idiom
    /// <c>if x.isPresent then x else &lt;non-optional&gt;</c> (and its <c>isNone</c> mirror) — guard and
    /// narrowed read in the SAME expression, no intervening <see cref="LambdaExpr"/> boundary — which
    /// resolves to the guarded branch's narrowed (non-optional) type instead of the raw declared-type
    /// answer (#1564). This mirrors how <c>??</c>'s inference already narrows on the fallback's
    /// optionality. Narrowing stays checker-only and does not feed back into
    /// <see cref="TypeResolver.Infer"/> itself, so #1556's cross-closure case — where the guard and the
    /// optional read live in different lambda scopes — is unaffected: the guarded branch there is a
    /// <see cref="CallExpr"/>, not the bare identifier/member the guard names, so
    /// <see cref="IsGuardedRead"/> does not match it.
    /// </summary>
    public TypeRef? EffectiveType(Expr expr, TypeScope scope) => EffectiveType(expr, scope, expected: null);

    /// <summary>
    /// <see cref="EffectiveType(Expr, TypeScope)"/> with the type the value is written into as the
    /// resolver's hint, so a bare enum member that several enums declare is read as that type's own,
    /// wherever it sits in the expression (inside an <c>if</c>, a <c>??</c> or a <c>let</c>, not only at
    /// the top), as <c>KOI1204</c> reads a read-model projection.
    /// </summary>
    private TypeRef? EffectiveType(Expr expr, TypeScope scope, TypeRef? expected)
    {
        if (expr is ConditionalExpr { Condition: var cond, Then: var then, Else: var @else })
        {
            if (IsGuardedRead(then, cond, positive: true) && _resolver.Infer(@else, scope, expected) is not { IsOptional: true })
            {
                return _resolver.Infer(then, scope, expected) is { } t ? t with { IsOptional = false } : null;
            }

            if (IsGuardedRead(@else, cond, positive: false) && _resolver.Infer(then, scope, expected) is not { IsOptional: true })
            {
                return _resolver.Infer(@else, scope, expected) is { } t ? t with { IsOptional = false } : null;
            }
        }

        return _resolver.Infer(expr, scope, expected);
    }

    /// <summary>
    /// True when <paramref name="branch"/> is exactly the identifier/member-access chain proven present
    /// (or absent, when <paramref name="positive"/> is <c>false</c>) by <paramref name="cond"/> — an
    /// <c>isPresent</c>/<c>isNone</c> guard, or its <c>&amp;&amp;</c>/<c>||</c>/<c>!</c> combination,
    /// mirroring the same combinators <see cref="CollectPresent"/> recognizes.
    /// </summary>
    private static bool IsGuardedRead(Expr branch, Expr cond, bool positive) => cond switch
    {
        MemberAccessExpr { MemberName: "isPresent" } ma when positive => SameTarget(branch, ma.Target),
        MemberAccessExpr { MemberName: "isNone" } ma when !positive => SameTarget(branch, ma.Target),
        UnaryExpr { Op: UnaryOp.Not } u => IsGuardedRead(branch, u.Operand, !positive),
        BinaryExpr { Op: BinaryOp.And } b when positive =>
            IsGuardedRead(branch, b.Left, true) || IsGuardedRead(branch, b.Right, true),
        BinaryExpr { Op: BinaryOp.Or } b when !positive =>
            IsGuardedRead(branch, b.Left, false) || IsGuardedRead(branch, b.Right, false),
        _ => false
    };

    /// <summary>Structural equality (by name, ignoring source spans) for an identifier or member-access chain.</summary>
    private static bool SameTarget(Expr a, Expr b) => (a, b) switch
    {
        (IdentifierExpr x, IdentifierExpr y) => x.Name == y.Name,
        (MemberAccessExpr x, MemberAccessExpr y) => x.MemberName == y.MemberName && SameTarget(x.Target, y.Target),
        _ => false
    };

    /// <summary>
    /// The reads of a Guid or sequence key's <c>value</c> that are compared, with <c>==</c> or <c>!=</c>,
    /// with another such read of the same kind: the one use every target can write (P27, D8).
    /// </summary>
    private readonly HashSet<Expr> _comparableIdentityValues = new(ReferenceEqualityComparer.Instance);

    private void MarkComparableIdentityValues(BinaryExpr b, TypeScope scope)
    {
        if (b is { Left: MemberAccessExpr { MemberName: "value" } left, Right: MemberAccessExpr { MemberName: "value" } right }
            && UntypedKeyStrategy(_resolver.Infer(left.Target, scope)) is { } leftKey
            && UntypedKeyStrategy(_resolver.Infer(right.Target, scope)) == leftKey)
        {
            _comparableIdentityValues.Add(left);
            _comparableIdentityValues.Add(right);
        }
    }

    /// <summary>
    /// The key strategy of <paramref name="identity"/> when it is a generated identity whose key Koine
    /// has no type for (a Guid, the default, or a sequence); otherwise <c>null</c>. An identity no entity
    /// declares is a Guid.
    /// </summary>
    private IdentityStrategy? UntypedKeyStrategy(TypeRef? identity)
    {
        if (identity is null)
        {
            return null;
        }

        var context = identity.Qualifier ?? _resolver.Context;
        if (_index.Classify(context, identity.Name) != TypeKind.IdValueObject)
        {
            return null;
        }

        var strategy = _index.EntityDeclaringIdentityVisibleFrom(context, identity.Name)?.IdStrategy ?? IdentityStrategy.Guid;
        return strategy == IdentityStrategy.Natural ? null : strategy;
    }

    private void CheckMember(MemberAccessExpr ma, TypeScope scope)
    {
        if (ma.MemberName is "isPresent" or "isNone")
        {
            _notReads.Add(ma.Target);
        }

        // Qualified enum reference `EnumType.Member`: validate the member, don't treat the enum
        // type name as a field. Resolved context-first via the same ResolveDecl(...) every other
        // lookup in this file uses (R13.2), so a same-named type legally declared in another
        // context neither misclassifies this context's own enum nor hides its member set. This path
        // is why #1632's reported KOI0106 symptom stopped reproducing before that issue was fixed:
        // ResolveDecl's per-context lookup was never built off the then-shadowed global index.
        if (ma.Target is IdentifierExpr typeId && ResolveDecl(new TypeRef(typeId.Name)) is EnumDecl enumDecl)
        {
            if (!enumDecl.MemberNames.Contains(ma.MemberName))
            {
                Report(DiagnosticCodes.UnknownEnumMemberForType,
                    $"unknown enum member '{ma.MemberName}' for type '{typeId.Name}'", ma);
            }

            return;
        }

        Check(ma.Target, scope);
        var op = ma.MemberName;
        // A receiver that holds a refused `??` (KOI0230) has no type to judge (P32, D19).
        TypeRef? target = HoldsRefusedCoalesce(ma.Target) ? null : _resolver.Infer(ma.Target, scope);

        // Presence checks require an optional receiver (else they are meaningless,
        // and `is null` on a non-nullable value type does not even compile).
        if (BuiltinOps.OptionalMemberOps.Contains(op))
        {
            if (target is not null && !target.IsOptional)
            {
                Report(DiagnosticCodes.PresenceOnNonOptional,
                    $"'{op}' can only be applied to an optional value; '{target.Name}' is not optional", ma);
            }

            return;
        }

        // Any other access on an optional value (not narrowed to present) risks null.
        if (IsUnguardedOptional(ma.Target, target, scope))
        {
            Report(DiagnosticCodes.OptionalDereference,
                $"optional value may be null; guard with isPresent or use '??' before '.{op}'", ma);
            return;
        }

        // A Guid or sequence key's `value` has no Koine type yet (P27, D8). Compared with another key's
        // value of the same kind it is fine on every target; any other read is noted, and a target that
        // cannot write it refuses it (KOI1707). A natural key's `value` is typed by the resolver.
        if (op == "value" && UntypedKeyStrategy(target) is { } strategy)
        {
            if (!_comparableIdentityValues.Contains(ma))
            {
                _index.NoteUntypedIdentityValue(ma, strategy);
            }

            return;
        }

        // A user-declared member named after a built-in member-op (count/length/…) shadows
        // the op: resolve it as an ordinary field access — no string/collection-op diagnostic
        // (#605). Mirrors the plain-field branch below and TypeResolver.VisitMemberAccess.
        if (target is not null && HasKnownMemberSet(target)
            && _index.TryGetMemberType(target.Qualifier ?? _resolver.Context, target.Name, op, out _))
        {
            return;
        }

        if (BuiltinOps.StringMemberOps.Contains(op))
        {
            if (target is not null && target.Name != "String")
            {
                Report(DiagnosticCodes.StringOperationOnNonString, $"string operation '{op}' cannot be applied to '{target.Name}'", ma);
            }
        }
        else if (BuiltinOps.CollectionMemberOps.Contains(op))
        {
            if (target is not null && !IsCollection(target))
            {
                Report(DiagnosticCodes.CollectionOperationOnNonCollection, $"collection operation '{op}' cannot be applied to '{target.Name}'", ma);
            }
        }
        else if (BuiltinOps.NumericMemberOps.Contains(op))
        {
            if (target is null)
            {
                return;
            }

            if (BuiltinOps.IsNumeric(target.Name))
            {
                _index.NoteNumericOperation(ma);
            }
            else
            {
                Report(DiagnosticCodes.NumericOperationOnNonNumeric,
                    $"numeric operation '{op}' applies to an Int or a Decimal, not to '{target.Name}'", ma);
            }
        }
        else
        {
            // A plain field access. If the receiver is known we can be strict.
            if (target is null)
            {
                return;
            }

            if (target.Name == "String")
            {
                Report(DiagnosticCodes.UnknownStringOperation, $"unknown string operation '{op}'", ma);
            }
            else if (IsCollection(target))
            {
                Report(DiagnosticCodes.UnknownCollectionOperation, $"unknown collection operation '{op}'", ma);
            }
            else if (HasKnownMemberSet(target) && !_index.TryGetMemberType(target.Qualifier ?? _resolver.Context, target.Name, op, out _))
            {
                Report(DiagnosticCodes.UnknownMember,
                    $"unknown member '{op}' on type '{target.Name}'{Suggestions.For(op, _index.MemberNames(target.Qualifier ?? _resolver.Context, target.Name))}", ma);
            }
            else if (op != "value" && _index.Classify(_resolver.Context, target.Name) == TypeKind.IdValueObject)
            // A generated identity has one member a model can read, its backing `value` (P26, D4). An
            // identity declared as a value object classifies as a Value, so its members stay readable.
            {
                Report(DiagnosticCodes.UnknownMember,
                    $"unknown member '{op}' on type '{target.Name}': '{target.Name}' is an identity, whose only member is 'value'", ma);
            }
            else if (_index.Classify(target.Name) is TypeKind.Primitive or TypeKind.Range)
            // A primitive (Int/Decimal/Bool/Instant) or a Range has no accessible members.
            {
                Report(DiagnosticCodes.UnknownMember, $"unknown member '{op}' on type '{target.Name}'", ma);
            }
        }
    }

    /// <summary>
    /// A receiver whose member set the model can enumerate, so an access naming something outside it is
    /// definitively an unknown member rather than something we simply can't check: a value/entity (its
    /// declared members) or an enum (its associated-data signature — empty for a bare-name enum, so every
    /// member access on one is unknown). All three resolve through the same <see cref="ModelIndex"/>
    /// surface <see cref="TypeResolver.Infer"/> uses, so the checker and the resolver agree on what a
    /// member access means (#1498). Classifies once — this runs per member access.
    /// </summary>
    private bool HasKnownMemberSet(TypeRef t) =>
        _index.Classify(_resolver.Context, t.Name) is TypeKind.Value or TypeKind.Entity or TypeKind.Enum;

    /// <summary>List/Set/Map — types that expose count/isEmpty/isNotEmpty.</summary>
    private bool IsCollection(TypeRef t) =>
        _index.Classify(t.Name) is TypeKind.List or TypeKind.Set or TypeKind.Map;

    /// <summary>List/Set — iterable collections that support lambda ops and <c>contains</c>.</summary>
    private bool IsIterable(TypeRef t) =>
        _index.Classify(t.Name) is TypeKind.List or TypeKind.Set;

    private void CheckCall(CallExpr call, TypeScope scope)
    {
        // `Rates.commission(gross, rate)`: the receiver is a service of this context, not a value. A
        // name bound in scope wins, so a member or parameter called `Rates` keeps its meaning.
        if (call.Target is IdentifierExpr receiver
            && !scope.Contains(receiver.Name)
            && OperationCall.ServiceOf(call, _index, _resolver.Context) is { } service)
        {
            CheckOperationCall(call, service, scope);
            return;
        }

        Check(call.Target, scope);
        var op = call.Method;
        // A receiver that holds a refused `??` (KOI0230) has no type to judge (P32, D19).
        TypeRef? target = HoldsRefusedCoalesce(call.Target) ? null : _resolver.Infer(call.Target, scope);

        // A call op on an optional receiver (not narrowed to present) risks null.
        if (IsUnguardedOptional(call.Target, target, scope))
        {
            Report(DiagnosticCodes.OptionalDereference,
                $"optional value may be null; guard with isPresent or use '??' before '.{op}'", call);
        }

        // `x.round(Gross)`, `x.round(2)`. Like the numeric calls below: only on a receiver whose type is
        // known, and a declared spec named `round` on the receiver's own type wins.
        if (op == RoundingCall.Op
            && target is not null
            && (BuiltinOps.IsNumeric(target.Name) || !_index.TryGetSpec(target.Name, op, out _)))
        {
            CheckRoundCall(call, target);
            return;
        }

        // A numeric call on a single value (`a.min(b)`, `x.clamp(low, high)`). Only a receiver whose
        // type is known takes this path: an unknown one is handled below exactly as before these
        // operations existed. `min`/`max` are also collection aggregates, so a collection receiver or
        // a lambda argument takes the aggregate path. A declared spec of the same name on the
        // receiver's type wins over the built-in, so `order.clamp()` still calls `spec clamp on Order`.
        if (BuiltinOps.NumericCallOps.Contains(op)
            && target is not null
            && (op == "clamp" || (!IsIterable(target) && call.Args is not [LambdaExpr]))
            && (BuiltinOps.IsNumeric(target.Name) || !_index.TryGetSpec(target.Name, op, out _)))
        {
            CheckNumericCall(call, target, scope);
            return;
        }

        // `x.abs()`: a numeric member op takes no parentheses, like `raw.trim`. Say so, rather than
        // the bare "unknown operation" the fall-through would give.
        if (BuiltinOps.NumericMemberOps.Contains(op) && target is not null && BuiltinOps.IsNumeric(target.Name))
        {
            Report(DiagnosticCodes.UnknownOperation,
                $"numeric operation '{op}' takes no parentheses or arguments: write '.{op}'", call);
            return;
        }

        if (BuiltinOps.TakesLambda(op))
        {
            if (target is not null && !IsIterable(target))
            {
                Report(DiagnosticCodes.CollectionOperationOnNonCollection, $"collection operation '{op}' cannot be applied to '{target.Name}'", call);
            }

            if (call.Args is [LambdaExpr lambda])
            {
                TypeRef? element = TypeResolver.ElementOf(target);
                // A null element resolves to ErrorType (the lambda parameter's type is undeterminable).
                TypeScope inner = scope.With(lambda.Parameter, KoineType.From(element, _index));

                // A parameter that reuses a checked name is a new value; the check does not cover it (P29).
                HashSet<string> saved = _present;
                if (_present.Contains(lambda.Parameter) && !NarrowingMode.Legacy)
                {
                    _present = new HashSet<string>(_present, StringComparer.Ordinal);
                    _present.Remove(lambda.Parameter);
                }

                try
                {
                    Check(lambda.Body, inner);
                    if (op is "all" or "any" or "none")
                    {
                        CheckCondition(lambda.Body, inner);
                    }

                    CheckAggregateSelector(op, lambda, inner, call);
                }
                finally
                {
                    _present = saved;
                }
            }
            else
            {
                Report(DiagnosticCodes.OperationArgument, $"operation '{op}' expects a single lambda argument", call);
                foreach (Expr arg in call.Args)
                {
                    Check(arg, scope);
                }
            }
        }
        else if (BuiltinOps.StringCallOps.Contains(op) || BuiltinOps.CollectionElementCallOps.Contains(op))
        {
            // A collection's `contains` argument is checked with the element's enum as its expected type
            // (P32, D20), as a comparison operand is: `ss.contains(let y = Active in y)` is a Status.
            var collectionContains = op == "contains" && target is not null && IsIterable(target);
            TypeRef? elementEnum = collectionContains ? ElementEnum(target) : null;
            foreach (Expr arg in call.Args)
            {
                Check(arg, scope, elementEnum);
            }

            if (target is not null && target.Name != "String" && !collectionContains)
            {
                Report(DiagnosticCodes.StringOperationOnNonString, $"string operation '{op}' cannot be applied to '{target.Name}'", call);
            }

            if (call.Args.Count != 1)
            {
                Report(DiagnosticCodes.OperationArgument, $"operation '{op}' expects a single argument", call);
            }
            else
            {
                CheckCallArgumentType(op, target, call.Args[0], collectionContains, scope, call);
            }
        }
        else if (call.Args.Count == 0 && _index.IsAnySpec(op))
        {
            // A spec call: `o.IsLarge()` invokes a declared spec on a parameter of the spec's
            // target type, translated to the spec's generated extension method. Valid only when
            // the receiver's static type is the spec's declared target; otherwise the predicate
            // would not apply. (An unresolved receiver is left to its own earlier diagnostic.)
            if (target is not null && !_index.TryGetSpec(target.Name, op, out _))
            {
                var declaredOn = string.Join("/", _index.AllSpecs().Where(s => s.Name == op).Select(s => s.TargetType).Distinct());
                Report(DiagnosticCodes.SpecCallTargetMismatch,
                    $"spec '{op}' applies to '{declaredOn}', not '{target.Name}'", call);
            }
        }
        else
        {
            Report(DiagnosticCodes.UnknownOperation, $"unknown operation '{op}'", call);
            foreach (Expr arg in call.Args)
            {
                Check(arg, scope);
            }
        }
    }

    /// <summary>
    /// <c>x.round(Point)</c>, <c>x.round(places)</c> or <c>x.round(places, mode)</c> on a Decimal. The
    /// arguments are a declared rounding point's name, a whole number and a mode's name: none is a
    /// value, so none is checked as an expression, and none may be computed.
    /// </summary>
    private void CheckRoundCall(CallExpr call, TypeRef target)
    {
        const string Shape = "a rounding point's name ('x.round(Gross)'), or a number of decimal places and optionally a mode ('x.round(2)', 'x.round(2, halfAwayFromZero)')";
        var ok = true;

        if (target.Name != "Decimal")
        {
            Report(DiagnosticCodes.NumericOperationOnNonNumeric,
                target.Name == "Int"
                    ? "operation 'round' applies to a Decimal; an Int has no decimal places to round"
                    : $"operation 'round' applies to a Decimal, not to '{target.Name}'",
                call);
            ok = false;
        }

        switch (call.Args)
        {
            case [IdentifierExpr point, ..]:
                if (!_index.TryGetRoundingPoint(point.Name, out _))
                {
                    Report(DiagnosticCodes.UnknownRoundingPoint,
                        $"'{point.Name}' is not a declared rounding point; declare 'rounding {point.Name} {{ places: 2  mode: halfEven }}' in a context, or give a number of decimal places. The places of a rounding are written in the model, never computed",
                        point);
                    ok = false;
                }

                if (call.Args.Count > 1)
                {
                    Report(DiagnosticCodes.OperationArgument,
                        $"rounding point '{point.Name}' states its own mode; 'round' at a point takes the point's name alone", call.Args[1]);
                    ok = false;
                }

                break;

            case [LiteralExpr { Kind: LiteralKind.Int } places, ..] when call.Args.Count <= 2:
                if (RoundingCall.PlacesOf(places) is null)
                {
                    Report(DiagnosticCodes.OperationArgument,
                        $"the decimal places of a 'round' are a whole number from 0 to {RoundingDecl.MaxPlaces}, not {places.Text}", places);
                    ok = false;
                }

                if (call.Args.Count == 2
                    && (call.Args[1] is not IdentifierExpr mode || RoundingDecl.ParseMode(mode.Name) is null))
                {
                    Report(DiagnosticCodes.OperationArgument,
                        "the mode of a 'round' is 'halfEven' or 'halfAwayFromZero'", call.Args[1]);
                    ok = false;
                }

                break;

            default:
                Report(DiagnosticCodes.OperationArgument, $"operation 'round' expects {Shape}", call);
                ok = false;
                break;
        }

        // A point that is declared but not well-formed is reported at its declaration (KOI0225).
        if (ok && RoundingCall.Resolve(call, _index) is not null)
        {
            _index.NoteNumericOperation(call);
        }
    }

    /// <summary>
    /// A call of a domain-service operation: <c>Rates.commission(gross, rate)</c>. The operation must
    /// have a body, as must every other operation of its service, and each argument must be assignable
    /// to its parameter. A call that passes is recorded on the index as a resolved operation call.
    /// </summary>
    private void CheckOperationCall(CallExpr call, ServiceDecl service, TypeScope scope)
    {
        var name = $"{service.Name}.{call.Method}";
        OperationDecl? operation = service.Operations.FirstOrDefault(o => o.Name == call.Method);
        if (operation is null)
        {
            Report(DiagnosticCodes.InvalidOperationCall,
                $"service '{service.Name}' has no operation '{call.Method}'", call);
            CheckArguments();
            return;
        }

        if (!OperationCall.HasCallableName(operation))
        {
            // `x.round(Gross)` is the rounding, and its arguments name a point or a mode, not values. A
            // call spelt the same way would have its arguments read as those, so it is not a call.
            Report(DiagnosticCodes.InvalidOperationCall,
                $"operation '{name}' cannot be called from an expression, because '.{RoundingCall.Op}(...)' is the rounding; give the operation another name",
                call);
            CheckArguments();
            return;
        }

        var ok = true;
        if (operation.Body is null)
        {
            Report(DiagnosticCodes.InvalidOperationCall,
                $"operation '{name}' has no body, so the model cannot call it; give it one with '= expression'", call);
            ok = false;
        }
        else if (!OperationCall.IsCallable(service))
        {
            var seam = service.Operations.First(o => o.Body is null).Name;
            Report(DiagnosticCodes.InvalidOperationCall,
                $"operation '{name}' cannot be called, because service '{service.Name}' also has '{seam}', which has no body; move the formulas to a service of their own",
                call);
            ok = false;
        }

        if (call.Args.Count != operation.Parameters.Count)
        {
            var expects = operation.Parameters.Count == 1 ? "1 argument" : $"{operation.Parameters.Count} arguments";
            Report(DiagnosticCodes.InvalidOperationCall,
                $"operation '{name}' expects {expects}, not {call.Args.Count}", call);
            CheckArguments();
            return;
        }

        for (var i = 0; i < call.Args.Count; i++)
        {
            Expr arg = call.Args[i];
            Param parameter = operation.Parameters[i];
            if (arg is LambdaExpr)
            {
                Report(DiagnosticCodes.InvalidOperationCall,
                    $"operation '{name}' takes a value for '{parameter.Name}', not a lambda", arg);
                ok = false;
                continue;
            }

            Check(arg, scope, parameter.Type);
            TypeRef? type = TypeWhereExpected(arg, parameter.Type, scope);
            if (type is null)
            {
                continue;
            }

            if (!parameter.Type.IsOptional && IsUnguardedOptional(arg, type, scope))
            {
                Report(DiagnosticCodes.OptionalDereference,
                    $"optional value may be null; guard with isPresent or use '??' before passing it as '{parameter.Name}' of '{name}'", arg);
                ok = false;
            }
            else if (!Assignable(type, parameter.Type))
            {
                Report(DiagnosticCodes.InvalidOperationCall,
                    $"argument '{parameter.Name}' of '{name}' is '{Names(type, parameter.Type).First}', which is not assignable to '{Names(type, parameter.Type).Second}'", arg);
                ok = false;
            }
        }

        if (ok)
        {
            _index.NoteOperationCall(call, new OperationCall.Resolved(service, operation));
        }

        void CheckArguments()
        {
            foreach (Expr arg in call.Args.Where(a => a is not LambdaExpr))
            {
                Check(arg, scope);
            }
        }
    }

    /// <summary>
    /// A numeric call on a single value: <c>a.min(b)</c>, <c>a.max(b)</c>, <c>x.clamp(low, high)</c>.
    /// The receiver and every argument must be a present Int or Decimal, and the argument count must
    /// match. A call that passes is recorded on the index as a resolved numeric operation.
    /// </summary>
    private void CheckNumericCall(CallExpr call, TypeRef? target, TypeScope scope)
    {
        var op = call.Method;
        var ok = true;

        if (target is not null && !BuiltinOps.IsNumeric(target.Name))
        {
            Report(DiagnosticCodes.NumericOperationOnNonNumeric,
                $"numeric operation '{op}' applies to an Int or a Decimal, not to '{target.Name}'", call);
            ok = false;
        }

        var arity = BuiltinOps.NumericCallArity(op);
        if (call.Args.Count != arity)
        {
            Report(DiagnosticCodes.OperationArgument,
                op == "clamp"
                    ? "operation 'clamp' expects two arguments: the low bound, then the high bound"
                    : $"operation '{op}' expects a single argument",
                call);
            ok = false;
        }

        foreach (Expr arg in call.Args)
        {
            if (arg is LambdaExpr)
            {
                Report(DiagnosticCodes.OperationArgument, $"numeric operation '{op}' takes a value, not a lambda", arg);
                ok = false;
                continue;
            }

            Check(arg, scope);
            TypeRef? argType = _resolver.Infer(arg, scope);
            if (argType is null)
            {
                continue;
            }

            if (!BuiltinOps.IsNumeric(argType.Name))
            {
                Report(DiagnosticCodes.NumericOperationOnNonNumeric,
                    $"an argument of numeric operation '{op}' must be an Int or a Decimal, not '{argType.Name}'", arg);
                ok = false;
            }
            else if (IsUnguardedOptional(arg, argType, scope))
            {
                Report(DiagnosticCodes.OptionalDereference,
                    $"optional value may be null; guard with isPresent or use '??' before passing it to '{op}'", arg);
                ok = false;
            }
        }

        if (ok && target is not null)
        {
            _index.NoteNumericOperation(call);
        }
    }

    /// <summary>
    /// Constrains aggregate selector result types: <c>sum</c> needs a numeric or
    /// value-object selector; <c>min</c>/<c>max</c> need a comparable scalar (value
    /// objects/entities are plain records and are not orderable in C#).
    /// </summary>
    private void CheckAggregateSelector(string op, LambdaExpr lambda, TypeScope inner, CallExpr call)
    {
        if (op is not ("sum" or "min" or "max"))
        {
            return;
        }

        TypeRef? selector = EffectiveType(lambda.Body, inner);
        if (selector is null)
        {
            return;
        }

        // Guard-narrowing (`if x.isPresent then …`) is validator-only bookkeeping that never feeds back
        // into TypeResolver, so EffectiveType only recognizes it when the guard and the narrowed read
        // live in the SAME expression (#1564) — a selector built from a guard narrowed in an OUTER,
        // different lambda scope still infers as optional here (#1556), exactly the case where an
        // emitter (e.g. TypeScript, whose own closure-scoped narrowing can't see the guard either)
        // would otherwise have to render a fold over a possibly-absent element. Reject that case
        // uniformly instead of letting the shape reach any emitter; a selector resolved with '??' first
        // is already non-optional by the time it gets here, so it's unaffected either way.
        if (selector.IsOptional)
        {
            Report(DiagnosticCodes.AggregateSelectorOptional,
                $"{op} requires a non-optional selector; guard with isPresent or use '??' before folding", call);
        }

        if (op == "sum")
        {
            if (!TypeResolver.IsNumeric(selector) && _index.Classify(_resolver.Context, selector.Name) != TypeKind.Value)
            {
                Report(DiagnosticCodes.AggregateSelector, $"sum requires a numeric or value-object selector, but got '{selector.Name}'", call);
            }
        }
        else // min / max
        {
            TypeKind kind = _index.Classify(_resolver.Context, selector.Name);
            if (_resolver.IsValueLike(selector) || kind == TypeKind.Entity)
            {
                Report(DiagnosticCodes.AggregateSelector, $"{op} requires a comparable selector; '{selector.Name}' is not orderable", call);
            }
        }
    }

    /// <summary>Type-checks the argument of a string/collection call op.</summary>
    private void CheckCallArgumentType(string op, TypeRef? target, Expr arg, bool collectionContains, TypeScope scope, CallExpr call)
    {
        // An argument holding a refused `??` (KOI0230) is not judged again (P32, D19).
        TypeRef? argType = HoldsRefusedCoalesce(arg) ? null
            : _resolver.Infer(arg, scope, collectionContains ? ElementEnum(target) : null);
        if (argType is null)
        {
            return;
        }

        if (collectionContains)
        {
            TypeRef? element = TypeResolver.ElementOf(target);
            if (element is not null && !Compatible(argType, element))
            {
                var (elementName, argName) = Names(element, argType, full: false, optional: false);
                Report(DiagnosticCodes.OperationArgument,
                    $"collection 'contains' expects an argument of type '{elementName}', but got '{argName}'", call);
            }
        }
        else if (target?.Name == "String" && argType.Name != "String")
        {
            Report(DiagnosticCodes.OperationArgument,
                $"string operation '{op}' expects a string argument, but got '{argType.Name}'", call);
        }
    }

    /// <summary>The element type of the collection <paramref name="target"/> when it is an enum, else <c>null</c>.</summary>
    private TypeRef? ElementEnum(TypeRef? target) =>
        TypeResolver.ElementOf(target) is { } element && ResolveDecl(element) is EnumDecl ? element : null;

    /// <summary>
    /// Checks the condition of a conditional assignment (<c>field -&gt; value when condition</c>) is a
    /// Bool that is always present. The condition's own operands are checked with the value, by
    /// <see cref="CheckTransitionValue"/>.
    /// </summary>
    public void CheckAssignmentCondition(Expr condition, string fieldName, TypeScope scope)
    {
        if (_resolver.Infer(condition, scope) is not { } type)
        {
            return;
        }

        if (!TypeResolver.IsBool(type))
        {
            Report(DiagnosticCodes.AssignmentConditionNotBoolean,
                $"the condition of the assignment to '{fieldName}' is '{FullName(type)}', not a Bool", condition);
        }
        else if (type.IsOptional)
        {
            // An absent condition neither holds nor fails, so "assign or keep" has no answer for it.
            Report(DiagnosticCodes.AssignmentConditionNotBoolean,
                $"the condition of the assignment to '{fieldName}' is an optional Bool, which may be absent; give it a fallback with '??'", condition);
        }
    }

    /// <summary>The field whose assigned value is being checked, or <c>null</c> outside one.</summary>
    private string? _assignedField;

    /// <summary>The <c>when</c> that is the assignment's own condition, or <c>null</c>.</summary>
    private GuardExpr? _assignmentCondition;

    /// <summary>The guards of that value which are not "inside" it: the assignment's own condition, and one the validator refuses under a <c>let</c>.</summary>
    private readonly HashSet<GuardExpr> _assignmentGuards = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// The guard of <c>let x = … in value when condition</c>: a <c>let</c> binds looser than
    /// <c>when</c>, so the guard is the let's body and not the assignment's condition. Read as the rule
    /// form it would assign unconditionally, which is never what the line says, so it is refused.
    /// </summary>
    internal static GuardExpr? GuardUnderLet(Expr value)
    {
        if (value is not LetExpr)
        {
            return null;
        }

        Expr body = value;
        while (body is LetExpr let)
        {
            body = let.Body;
        }

        return body as GuardExpr;
    }

    /// <summary>
    /// A <c>when</c> inside an assigned value (an operand, a branch of an <c>if</c>, a lambda body) is
    /// the rule form, "this holds when that does", and the emitters write it only where the value
    /// before it is a plain Bool. After anything else, an optional Bool included, they would write
    /// the value and drop the condition, so it is refused here, where the <c>let</c> and lambda names
    /// the value reads are in scope.
    /// </summary>
    private void CheckGuardInsideAssignedValue(GuardExpr guard, TypeScope scope, TypeRef? expected)
    {
        // The body is typed with the guard's expected type as its hint, so the message names the enum a
        // shared member is read as (P32, D23): `if u then (Active when u) else Draft` is a Status.
        if (_assignedField is null || _assignmentGuards.Contains(guard)
            || _resolver.Infer(guard.Body, scope, expected) is not { } type
            || type is { Name: "Bool", IsOptional: false })
        {
            return;
        }

        // A guarded call, numeric operation or rounding is written as `cond ? value : absent` by the C#
        // target, and refused (KOI1704, KOI1705) by every target that would drop the condition.
        if (GuardedValue.TakesAnOperandPresent(guard.Body, _index, _resolver.Context))
        {
            return;
        }

        var why = TypeResolver.IsBool(type)
            ? "an optional Bool, which a rule cannot be"
            : $"a '{FullName(type)}', not a Bool";
        Report(DiagnosticCodes.GuardedAssignment,
            $"the 'when' inside the value assigned to '{_assignedField}' follows {why}, so it is not a rule: it would make the value absent when its condition is false, and not every target writes that. " +
            "Write 'if <condition> then <value> else <other value>'",
            guard);
    }

    private void CheckAssignedValue(Expr value, TypeRef field, string fieldName, TypeScope scope)
    {
        _assignedField = fieldName;
        _assignmentGuards.Clear();
        if (value is GuardExpr condition)
        {
            _assignmentCondition = condition;
            _assignmentGuards.Add(condition);
            if (GuardUnderLet(condition.Body) is { } buriedInValue)
            {
                _assignmentGuards.Add(buriedInValue);
            }
        }
        else if (GuardUnderLet(value) is { } buried)
        {
            _assignmentGuards.Add(buried);
        }

        try
        {
            Check(value, scope, field);
        }
        finally
        {
            _assignedField = null;
            _assignmentCondition = null;
            _assignmentGuards.Clear();
        }
    }

    /// <summary>
    /// Validates a state-transition value against the target field's type: the
    /// value's identifiers/ops are checked, a bare enum member is resolved against
    /// the field's enum, and an incompatible or unsafely-optional value is reported.
    /// </summary>
    public void CheckTransitionValue(Expr value, TypeRef field, string fieldName, TypeScope scope)
    {
        CheckAssignedValue(value, field, fieldName, scope);

        // A conditional assignment: the guard was checked above (its condition, and its body narrowed
        // by it); the type that has to fit the field is the assigned value's, not the guard's.
        if (value is GuardExpr guard)
        {
            value = guard.Body;
        }

        TypeRef? type = TypeWhereExpected(value, field, scope);
        if (type is null)
        {
            return;
        }

        if (type is { IsOptional: true } && !field.IsOptional)
        {
            Report(DiagnosticCodes.OptionalAssignedToNonOptional,
                $"optional value assigned to non-optional field '{fieldName}'; provide a fallback with '??'", value);
        }
        else if (!Assignable(type, field))
        {
            Report(DiagnosticCodes.TransitionTypeMismatch,
                $"cannot assign a value of type '{Names(type, field).First}' to field '{fieldName}' of type '{Names(type, field).Second}'", value);
        }
    }

    /// <summary>
    /// Validates a factory initialization value (<c>field &lt;- value</c>) against the
    /// target member's declared type: identifiers/ops are checked, a bare enum member
    /// is resolved against the field's enum, and an incompatible or unsafely-optional
    /// value is reported.
    /// </summary>
    public void CheckInitializationValue(Expr value, TypeRef field, string fieldName, TypeScope scope)
    {
        CheckAssignedValue(value, field, fieldName, scope);

        TypeRef? type = TypeWhereExpected(value, field, scope);
        if (type is null)
        {
            return;
        }

        if (type is { IsOptional: true } && !field.IsOptional)
        {
            Report(DiagnosticCodes.OptionalAssignedToNonOptional,
                $"optional value assigned to non-optional field '{fieldName}'; provide a fallback with '??'", value);
        }
        else if (!Assignable(type, field))
        {
            Report(DiagnosticCodes.InitializationTypeMismatch,
                $"cannot initialize field '{fieldName}' of type '{Names(field, type).First}' with a value of type '{Names(field, type).Second}'", value);
        }
    }

    /// <summary>Validates a domain-service operation body against its declared return type.</summary>
    public void CheckOperationReturn(Expr body, TypeRef returnType, TypeScope scope)
    {
        Check(body, scope, returnType);

        TypeRef? type = TypeWhereExpected(body, returnType, scope);
        if (type is null)
        {
            return;
        }

        if (type is { IsOptional: true } && !returnType.IsOptional)
        {
            Report(DiagnosticCodes.ServiceReturnMismatch,
                $"operation returns an optional value, but its return type '{returnType.Name}' is not optional", body);
        }
        else if (!Assignable(type, returnType))
        {
            Report(DiagnosticCodes.ServiceReturnMismatch,
                $"operation body of type '{Names(type, returnType).First}' is not assignable to return type '{Names(type, returnType).Second}'", body);
        }
    }

    /// <summary>Validates a command's <c>result</c> expression against its declared return type.</summary>
    public void CheckCommandResult(Expr value, TypeRef returnType, string commandName, TypeScope scope)
    {
        Check(value, scope, returnType);

        TypeRef? type = TypeWhereExpected(value, returnType, scope);
        if (type is null)
        {
            return;
        }

        if (type is { IsOptional: true } && !returnType.IsOptional)
        {
            Report(DiagnosticCodes.CommandResultMismatch,
                $"command '{commandName}' returns an optional value, but its return type '{returnType.Name}' is not optional", value);
        }
        else if (!Assignable(type, returnType))
        {
            Report(DiagnosticCodes.CommandResultMismatch,
                $"command '{commandName}' result of type '{Names(type, returnType).First}' is not assignable to return type '{Names(type, returnType).Second}'", value);
        }
    }

    /// <summary>
    /// The type <paramref name="value"/> has where a <paramref name="target"/> is expected, read the
    /// way every assignment check here reads it: a bare enum member is the target's own enum when
    /// that enum declares it (several enums may share a member name), and a read the same expression
    /// guards with <c>isPresent</c> is present (<see cref="EffectiveType"/>). Reports nothing.
    /// </summary>
    /// <remarks>A value that is or holds a <c>??</c> refused with <c>KOI0230</c> has no type here, so the
    /// position it is written in does not report it again (P32, D19).</remarks>
    internal TypeRef? TypeWhereExpected(Expr value, TypeRef target, TypeScope scope) =>
        HoldsRefusedCoalesce(value) ? null : ResolveEnumOperand(value, target, scope) ?? EffectiveType(value, scope, target);

    /// <summary>Validates an emit payload value against the event field's declared type.</summary>
    public void CheckEmitArg(Expr value, TypeRef field, string eventName, string fieldName, TypeScope scope)
    {
        Check(value, scope, field);

        TypeRef? type = TypeWhereExpected(value, field, scope);
        if (type is null)
        {
            return;
        }

        if (type is { IsOptional: true } && !field.IsOptional)
        {
            Report(DiagnosticCodes.EmitPayloadMismatch,
                $"event '{eventName}' field '{fieldName}' is not optional, but the value may be null", value);
        }
        else if (!Assignable(type, field))
        {
            Report(DiagnosticCodes.EmitPayloadMismatch,
                $"event '{eventName}' field '{fieldName}' expects '{Names(field, type).First}', but got '{Names(field, type).Second}'", value);
        }
    }

    /// <summary>Renders a type reference in Koine source syntax for diagnostics.</summary>
    internal static string FullName(TypeRef t)
    {
        var s = t switch
        {
            { Value: not null, Element: not null } => $"{t.Name}<{FullName(t.Element)}, {FullName(t.Value)}>",
            { Element: not null } => $"{t.Name}<{FullName(t.Element)}>",
            _ => t.Name
        };
        return t.IsOptional ? s + "?" : s;
    }

    /// <summary>
    /// Symmetric comparability (for ==/!= and conditional branches): same shape or both numeric. Two
    /// same-named types are the same only when they are the same declaration (P30, D13).
    /// </summary>
    private bool Compatible(TypeRef a, TypeRef b) =>
        (SameShape(a, b) && SameDeclarations(a, b)) || (TypeResolver.IsNumeric(a) && TypeResolver.IsNumeric(b));

    private bool SameDeclarations(TypeRef a, TypeRef b) =>
        MemberAnalysis.TypeShapeEquals(a, b, _index, _resolver.Context);

    /// <summary>
    /// The two types as a message names them: as written, or, when they read the same, each qualified with
    /// the context that declares it (P30, D13), so <c>'A.Money'</c> and <c>'B.Money'</c> are told apart.
    /// <paramref name="full"/> renders generic arguments (as <see cref="FullName"/> does); otherwise only
    /// the name is shown, with a <c>?</c> when <paramref name="optional"/>; when the names alone still read
    /// the same (<c>List&lt;A.Money&gt;</c> and <c>List&lt;B.Money&gt;</c>), the generic arguments are shown too.
    /// </summary>
    internal (string First, string Second) Names(TypeRef first, TypeRef second, bool full = true, bool optional = true)
    {
        var (a, b) = (Render(first, full, optional, qualify: false), Render(second, full, optional, qualify: false));
        if (a.TrimEnd('?') != b.TrimEnd('?'))
        {
            return (a, b);
        }

        var (qa, qb) = (Render(first, full, optional, qualify: true), Render(second, full, optional, qualify: true));
        return full || qa.TrimEnd('?') != qb.TrimEnd('?') ? (qa, qb) : Names(first, second, full: true, optional);
    }

    private string Render(TypeRef t, bool full, bool optional, bool qualify)
    {
        if (full && !qualify)
        {
            return FullName(t);
        }

        var name = qualify && _index.DeclaringContextOf(_resolver.Context, t) is { } owner ? owner + "." + t.Name : t.Name;
        if (full)
        {
            name = t switch
            {
                { Value: not null, Element: not null } => $"{name}<{Render(t.Element, true, true, qualify)}, {Render(t.Value, true, true, qualify)}>",
                { Element: not null } => $"{name}<{Render(t.Element, true, true, qualify)}>",
                _ => name,
            };
        }

        return optional && t.IsOptional ? name + "?" : name;
    }

    /// <summary>
    /// Directional assignability (value -> field, for transitions/emit payloads):
    /// same shape, or an implicit numeric widening (<c>Int</c> -> <c>Decimal</c>).
    /// Unlike <see cref="Compatible"/> it does NOT allow numeric narrowing.
    /// </summary>
    private bool Assignable(TypeRef value, TypeRef field) => MemberAnalysis.IsAssignable(value, field, _index, _resolver.Context);

    /// <summary>Structural type equivalence, recursing into generic arguments (ignores optionality).</summary>
    private static bool SameShape(TypeRef a, TypeRef b)
    {
        if (a.Name != b.Name)
        {
            return false;
        }

        if ((a.Element is null) != (b.Element is null))
        {
            return false;
        }

        if (a.Element is not null && !SameShape(a.Element, b.Element!))
        {
            return false;
        }

        if ((a.Value is null) != (b.Value is null))
        {
            return false;
        }

        if (a.Value is not null && !SameShape(a.Value, b.Value!))
        {
            return false;
        }

        return true;
    }

    private void Report(string code, string message, KoineNode node) =>
        _diagnostics.Add(Diagnostic.FromSpan(code, message, node.Span));

    /// <summary>
    /// Reports a diagnostic that also carries a structured <paramref name="suggestion"/> — the bare
    /// candidate name a "Change to 'X'" code fix replaces <paramref name="node"/>'s span with. Used
    /// for "did you mean" diagnostics whose span is exactly the mistyped identifier, so the suggested
    /// name is available structurally (not scraped from the message prose).
    /// </summary>
    private void Report(string code, string message, KoineNode node, string? suggestion)
    {
        Diagnostic diagnostic = Diagnostic.FromSpan(code, message, node.Span);
        _diagnostics.Add(suggestion is { Length: > 0 } ? diagnostic with { Suggestion = suggestion } : diagnostic);
    }
}
