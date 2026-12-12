using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;

namespace Koine.Compiler.Services;

/// <summary>
/// Compares what a model uses (and what a build requests) against the chosen emitter's own
/// <see cref="IEmitter.UnsupportedConstructs"/> declaration and reports one
/// <see cref="DiagnosticCodes.ConstructUnsupportedByTarget"/> warning per occurrence, with the
/// declaration's source span (issue #2221, ADR 0033). Option-driven constructs (a <c>--layers</c>
/// value, the layout, reference-only, source maps) have no source, so they carry
/// <see cref="SourceSpan.None"/>.
///
/// <para>It also reports the opposite case, <see cref="DiagnosticCodes.UnboundUseCaseNeedsHandler"/>:
/// a use case the target <i>could</i> implement, because it emits bindings, but which the model leaves
/// unbound while the build asks for the application layer. The generated service then delegates it to
/// a handler the target does not generate, and nothing else in the build says one has to be written.</para>
/// </summary>
internal static class TargetCapabilityCheck
{
    public static IReadOnlyList<Diagnostic> Check(
        KoineModel model, IEmitter emitter, EmitterOptions options, ModelIndex index,
        IReadOnlyList<Diagnostic>? narrowedOnly = null)
    {
        narrowedOnly ??= [];
        var unsupported = emitter.UnsupportedConstructs;

        // An unbound use case needs a hand-written handler only where the application layer is both
        // asked for and emitted. The warning is kept to targets that emit a binding, so that binding the
        // use case, which is what it suggests, is something the target can act on.
        // The api and realtime layers are built on the application layer's handlers, so they bring it in.
        var unboundThrows = emitter.DelegatesUnboundUseCases && EmitConstructs.RequestedBy(options).Any(c =>
                c is EmitConstruct.ApplicationLayer or EmitConstruct.ApiLayer or EmitConstruct.RealtimeLayer)
            && !unsupported.Contains(EmitConstruct.ApplicationLayer)
            && !unsupported.Contains(EmitConstruct.UseCase)
            && !unsupported.Contains(EmitConstruct.UseCaseBinding);
        if (unsupported.Count == 0 && !unboundThrows)
        {
            return [];
        }

        var target = emitter.TargetName;
        var diagnostics = new List<Diagnostic>();

        void Report(EmitConstruct construct, string what, SourceSpan span)
        {
            if (unsupported.Contains(construct))
            {
                diagnostics.Add(Diagnostic.Warning(
                    DiagnosticCodes.ConstructUnsupportedByTarget,
                    $"The '{target}' target cannot emit {what} yet; it is left out of the generated code (see the target feature matrix).",
                    span) with
                {
                    // Machine-readable for tooling (and the tests): which construct, for which target.
                    Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["construct"] = construct.ToString(),
                        ["target"] = target,
                    },
                });
            }
        }

        // The one construct a target cannot leave out (ADR 0035): without it the assignment would be
        // emitted unconditionally, so its use is an error, not the KOI1701 notice.
        void Refuse(EntityDecl entity, CommandDecl command, Transition transition)
        {
            if (unsupported.Contains(EmitConstruct.ConditionalAssignment))
            {
                // The `if … else field` spelling is not a literal state, so on a field a `states` block
                // governs it would be written with no legal-transition check: not a rewrite to suggest.
                string advice = entity.States.Any(s => s.Field == transition.Field)
                    ? $"'{transition.Field}' is governed by a 'states' block, and an 'if ... then ... else' value is not checked against it, so split the command in two or build a target that implements conditional assignment (see the target feature matrix)."
                    : $"Write '{transition.Field} -> if <condition> then <value> else {transition.Field}' (see the target feature matrix).";
                diagnostics.Add(Diagnostic.Error(
                    DiagnosticCodes.ConditionalAssignmentUnsupportedByTarget,
                    $"The '{target}' target does not implement conditional assignment yet, and would assign '{transition.Field}' in '{entity.Name}.{command.Name}' whether or not the condition holds. " +
                    advice,
                    transition.Value.Span) with
                {
                    Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["construct"] = nameof(EmitConstruct.ConditionalAssignment),
                        ["target"] = target,
                    },
                });
            }
        }

        foreach (var ctx in model.Contexts)
        {
            VisitTypes(ctx.Types, Report, Refuse);

            foreach (var spec in ctx.Specs)
            {
                Report(EmitConstruct.Specification, $"specification '{spec.Name}'", spec.Span);
            }

            foreach (var service in ctx.Services)
            {
                if (service.Operations.Count > 0)
                {
                    Report(EmitConstruct.DomainService, $"domain service '{service.Name}'", service.Span);
                }

                foreach (var useCase in service.UseCases)
                {
                    Report(EmitConstruct.UseCase, $"use case '{service.Name}.{useCase.Name}'", useCase.Span);

                    if (unboundThrows && useCase.Binding is null)
                    {
                        diagnostics.Add(Diagnostic.Warning(
                            DiagnosticCodes.UnboundUseCaseNeedsHandler,
                            $"Use case '{service.Name}.{useCase.Name}' is not bound to an aggregate behavior, so the '{target}' application layer delegates it to a handler it does not generate: write that handler (and, unless the build uses MediatR, which finds it by scanning, name it where you register the application layer), or bind the use case ('= Aggregate[id].command(...)' or '= Aggregate.factory(...)'). Set diagnostics.{DiagnosticCodes.UnboundUseCaseNeedsHandler} = none once the handler exists.",
                            useCase.Span) with
                        {
                            Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                            {
                                ["useCase"] = $"{service.Name}.{useCase.Name}",
                                ["target"] = target,
                            },
                        });
                    }

                    // A target that leaves the whole use case out has already said so on the line above.
                    if (useCase.Binding is { } binding && !unsupported.Contains(EmitConstruct.UseCase))
                    {
                        Report(
                            EmitConstruct.UseCaseBinding,
                            $"the binding of use case '{service.Name}.{useCase.Name}' to '{binding.TargetType}.{binding.BehaviorName}'",
                            binding.Span);
                    }
                }
            }

            foreach (var policy in ctx.Policies)
            {
                Report(EmitConstruct.Policy, $"policy '{policy.Name}'", policy.Span);
            }

            foreach (var subscribe in ctx.Subscribes)
            {
                Report(EmitConstruct.Subscriber, $"the subscription to '{subscribe.Context}.{subscribe.EventName}'", subscribe.Span);
            }
        }

        foreach (var relation in model.ContextMap?.Relations ?? [])
        {
            foreach (var acl in relation.AclMappings)
            {
                Report(
                    EmitConstruct.AclTranslator,
                    $"the ACL translator '{acl.UpstreamContext}.{acl.UpstreamType}' -> '{acl.LocalContext}.{acl.LocalType}'",
                    acl.Span);
            }
        }

        // Numeric operations on a single value. The checker recorded each one it resolved (it alone
        // knows `x.abs` is the built-in and not a user member named `abs`). An expression cannot be
        // left out of the output, so this is an error, not the KOI1701 notice.
        // The one place an expression IS left out is a use-case binding on a target that does not emit
        // bindings (reported above as KOI1701): its arguments are never written, so an operation or a
        // call in them is nothing the target has to implement. The same set serves both refusals below.
        var leftOut = new NodesIn();
        if ((unsupported.Contains(EmitConstruct.NumericOperation) || unsupported.Contains(EmitConstruct.OperationCall))
            && (unsupported.Contains(EmitConstruct.UseCaseBinding) || unsupported.Contains(EmitConstruct.UseCase)))
        {
            foreach (var binding in model.Contexts
                .SelectMany(ctx => ctx.Services)
                .SelectMany(service => service.UseCases)
                .Select(useCase => useCase.Binding)
                .OfType<BehaviorCall>())
            {
                if (binding.Instance is { } instance)
                {
                    leftOut.Visit(instance);
                }

                foreach (var arg in binding.Args)
                {
                    leftOut.Visit(arg.Value);
                }
            }
        }

        if (unsupported.Contains(EmitConstruct.NumericOperation))
        {
            foreach (var use in index.NumericOperations)
            {
                if (leftOut.Nodes.Contains(use))
                {
                    continue;
                }

                var op = use is CallExpr call ? call.Method : ((MemberAccessExpr)use).MemberName;
                diagnostics.Add(Diagnostic.Error(
                    DiagnosticCodes.NumericOperationUnsupportedByTarget,
                    $"The '{target}' target does not implement the numeric operation '{op}' yet, and an expression cannot be left out of the generated code (see the target feature matrix).",
                    use.Span) with
                {
                    Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["construct"] = nameof(EmitConstruct.NumericOperation),
                        ["target"] = target,
                        ["operation"] = op,
                    },
                });
            }
        }

        // Calls of a domain-service operation from an expression, refused for the same reason.
        if (unsupported.Contains(EmitConstruct.OperationCall))
        {
            foreach (var call in index.OperationCalls)
            {
                if (leftOut.Nodes.Contains(call))
                {
                    continue;
                }

                var operation = index.TryGetOperationCall(call, out var called)
                    ? $"{called.Service.Name}.{called.Operation.Name}"
                    : call.Method;
                diagnostics.Add(Diagnostic.Error(
                    DiagnosticCodes.OperationCallUnsupportedByTarget,
                    $"The '{target}' target does not implement a call of the operation '{operation}' from an expression yet, and an expression cannot be left out of the generated code (see the target feature matrix).",
                    call.Span) with
                {
                    Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["construct"] = nameof(EmitConstruct.OperationCall),
                        ["target"] = target,
                        ["operation"] = operation,
                    },
                });
            }
        }

        // Two values a target may have no spelling for, both noted by the checker: an integer literal
        // outside the 32-bit range, where Int is 32 bits (P26, D5), and a Guid or sequence key's `value`,
        // which Koine has no type for yet (P27, D8). Only what the target writes into code is refused: a
        // binding's arguments are left out when the target does not emit bindings or the build does not
        // ask for the layer that holds them; a policy's reaction is only sketched in a doc comment; and a
        // reference-only build keeps a stored field's default (a constructor parameter default) and enum
        // data, but stubs every body.
        var refusesWide = unsupported.Contains(EmitConstruct.WideIntegerLiteral);
        var refusesKeys = unsupported.Contains(EmitConstruct.UntypedIdentityValue);
        var refusesNarrowed = unsupported.Contains(EmitConstruct.NarrowedRead) && narrowedOnly.Count > 0;
        if (refusesWide || refusesKeys || refusesNarrowed)
        {
            var bindingsEmitted = !unsupported.Contains(EmitConstruct.UseCaseBinding)
                && !unsupported.Contains(EmitConstruct.UseCase)
                && !unsupported.Contains(EmitConstruct.ApplicationLayer)
                && EmitConstructs.RequestedBy(options).Any(c =>
                    c is EmitConstruct.ApplicationLayer or EmitConstruct.ApiLayer or EmitConstruct.RealtimeLayer);
            var wideLeftOut = new NodesIn();
            // The roots of what is left out, for a refusal reported at a span rather than at a node.
            var leftOutRoots = new List<Expr>();
            void LeaveOut(Expr e)
            {
                wideLeftOut.Visit(e);
                leftOutRoots.Add(e);
            }

            if (!bindingsEmitted)
            {
                foreach (var binding in model.Contexts
                    .SelectMany(ctx => ctx.Services)
                    .SelectMany(service => service.UseCases)
                    .Select(useCase => useCase.Binding)
                    .OfType<BehaviorCall>())
                {
                    if (binding.Instance is { } instance)
                    {
                        LeaveOut(instance);
                    }

                    foreach (var arg in binding.Args)
                    {
                        LeaveOut(arg.Value);
                    }
                }
            }

            foreach (var arg in model.Contexts.SelectMany(ctx => ctx.Policies).SelectMany(p => p.Reaction.Args))
            {
                LeaveOut(arg.Value);
            }

            // A `states` rule's guard is written only into a transition of that field to one of the
            // rule's targets, named as a bare state; with no such transition it is never written. The
            // model is walked only when the checker noted something a guard could hold.
            var noted = index.WideIntegerLiterals.Count > 0 || index.WideConstants.Count > 0
                || index.UntypedIdentityValues.Count > 0 || refusesNarrowed;
            foreach (var entity in noted
                ? model.Contexts.SelectMany(ctx => NodeWalker.Descendants(ctx)).OfType<EntityDecl>()
                : [])
            {
                foreach (var states in entity.States)
                {
                    foreach (var rule in states.Rules)
                    {
                        if (rule.Guard is { } guard && !TransitionsTo(entity, states.Field, rule))
                        {
                            LeaveOut(guard);
                        }
                    }
                }
            }

            HashSet<Expr>? kept = null;
            List<Expr>? keptRoots = null;
            if (options.ReferenceOnly)
            {
                var defaults = new NodesIn();
                keptRoots = [];
                foreach (var initializer in model.Contexts.SelectMany(ctx => StoredDefaults(ctx.Types)))
                {
                    defaults.Visit(initializer);
                    keptRoots.Add(initializer);
                }

                kept = defaults.Nodes;
            }

            bool Written(Expr e) => !wideLeftOut.Nodes.Contains(e) && (kept is null || kept.Contains(e));

            static bool Within(SourceSpan span, Expr root) =>
                root.Span.File == span.File && root.Span.Length > 0
                && span.Offset >= root.Span.Offset && span.Offset < root.Span.Offset + root.Span.Length;

            bool WrittenAt(SourceSpan span) =>
                !leftOutRoots.Any(r => Within(span, r)) && (keptRoots is null || keptRoots.Any(r => Within(span, r)));

            // P29 (D6): a read the old rules refused and the new rules accept, which this target does not
            // read out (KOI1708).
            var narrowed = refusesNarrowed
                ? narrowedOnly.Where(d => WrittenAt(d.Span)).DistinctBy(d => d.Span)
                    .OrderBy(d => d.Span.File, StringComparer.Ordinal).ThenBy(d => d.Span.Offset)
                : Enumerable.Empty<Diagnostic>();
            foreach (var old in narrowed)
            {
                diagnostics.Add(Diagnostic.Error(
                    DiagnosticCodes.NarrowedReadUnsupportedByTarget,
                    $"The '{target}' target keeps the older rules for optional values, which refuse this: {old.Message.TrimEnd('.')}. Only the C# target reads an optional value out where a check proves it present. Write 'value ?? fallback' instead.",
                    old.Span) with
                {
                    Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["construct"] = nameof(EmitConstruct.NarrowedRead),
                        ["target"] = target,
                        ["old"] = old.Code,
                    },
                });
            }

            var keys = refusesKeys ? index.UntypedIdentityValues.Where(k => Written(k.Read)) : [];
            foreach (var (read, strategy) in keys)
            {
                var text = ExprDescriber.Describe(read);
                var (spelling, kind) = strategy == IdentityStrategy.Sequence
                    ? ("a 64-bit integer", "sequence")
                    : ("a Guid", "Guid");
                diagnostics.Add(Diagnostic.Error(
                    DiagnosticCodes.IdentityValueUnsupportedByTarget,
                    $"The '{target}' target writes the key in '{text}' as {spelling}, and Koine has no type for it yet; '{text}' can only be compared, with '==' or '!=', with another {kind} key's value.",
                    read.Span) with
                {
                    Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["construct"] = nameof(EmitConstruct.UntypedIdentityValue),
                        ["target"] = target,
                        ["key"] = kind,
                    },
                });
            }

            // P30 (D7): a constant computed from literals that each fit, as the target computes it at
            // compile time. Its literals are all in the same place, so the first one says whether it is
            // written.
            var constants = refusesWide
                ? index.WideConstants.Where(c => Written(NodeWalker.Descendants(c.Constant).OfType<LiteralExpr>().First()))
                : [];
            var wide = (refusesWide
                    ? index.WideIntegerLiterals.Where(Written).Concat(model.Contexts.SelectMany(ctx => WideEnumArguments(ctx.Types)))
                    : [])
                .Distinct(ReferenceEqualityComparer.Instance)
                .Cast<LiteralExpr>()
                .Select(l => (Expr: (Expr)l, IsDecimal: false))
                .Concat(constants.Select(c => (Expr: c.Constant, c.IsDecimal)))
                .OrderBy(l => l.Expr.Span.File, StringComparer.Ordinal).ThenBy(l => l.Expr.Span.Offset);
            foreach (var (value, isDecimal) in wide)
            {
                var properties = new Dictionary<string, string>(StringComparer.Ordinal)
                {
                    ["construct"] = nameof(EmitConstruct.WideIntegerLiteral),
                    ["target"] = target,
                };
                string message;
                if (value is LiteralExpr { Kind: LiteralKind.Int } literal)
                {
                    properties["literal"] = literal.Text;
                    message = $"The '{target}' target writes Int as a 32-bit integer, so the integer literal '{literal.Text}' does not fit (-2147483648 to 2147483647). A Decimal value can be written '{literal.Text}.0'; an Int value this large cannot be generated for '{target}'.";
                }
                else if (value is LiteralExpr { Kind: LiteralKind.Decimal }
                    or UnaryExpr { Op: UnaryOp.Negate, Operand: LiteralExpr { Kind: LiteralKind.Decimal } })
                {
                    // One literal, negated or not, is worded as P26 words a wide integer literal: nothing is
                    // computed.
                    var text = ExprDescriber.Describe(value);
                    properties["literal"] = text;
                    message = $"The '{target}' target writes Decimal as a 96-bit decimal, so the decimal literal '{text}' does not fit (about -7.9e28 to 7.9e28); a Decimal value this large cannot be generated for '{target}'.";
                }
                else
                {
                    var text = ExprDescriber.Describe(value);
                    properties["constant"] = text;
                    message = isDecimal
                        ? $"The '{target}' target computes the Decimal constant '{text}' when it compiles, and this constant does not fit its 96-bit decimal (about -7.9e28 to 7.9e28) at some step; a Decimal value this large cannot be generated for '{target}'."
                        : $"The '{target}' target computes the Int constant '{text}' when it compiles, and this constant does not fit its 32-bit int (-2147483648 to 2147483647) at some step; an Int value this large cannot be generated for '{target}'.";
                }

                diagnostics.Add(Diagnostic.Error(DiagnosticCodes.IntegerLiteralUnsupportedByTarget, message, value.Span) with
                {
                    Properties = properties,
                });
            }
        }

        foreach (var requested in EmitConstructs.RequestedBy(options).Distinct())
        {
            Report(requested, OptionLabel(requested), SourceSpan.None);
        }

        return diagnostics;
    }

    private static void VisitTypes(
        IReadOnlyList<TypeDecl> types,
        Action<EmitConstruct, string, SourceSpan> report,
        Action<EntityDecl, CommandDecl, Transition> refuse)
    {
        foreach (var type in types)
        {
            switch (type)
            {
                case AggregateDecl aggregate:
                    if (aggregate.IsVersioned)
                    {
                        report(EmitConstruct.VersionedAggregate, $"the optimistic concurrency of versioned aggregate '{aggregate.Name}'", aggregate.Span);
                    }

                    foreach (var spec in aggregate.Specs)
                    {
                        report(EmitConstruct.Specification, $"specification '{spec.Name}'", spec.Span);
                    }

                    VisitTypes(aggregate.Types, report, refuse);
                    break;

                case EntityDecl entity:
                    foreach (var states in entity.States)
                    {
                        report(EmitConstruct.StateMachine, $"the transition guards of '{entity.Name}.{states.Field}'", states.Span);
                    }

                    foreach (var command in entity.Commands)
                    {
                        foreach (var transition in command.Body.OfType<Transition>().Where(t => t.GetCondition() is not null))
                        {
                            refuse(entity, command, transition);
                        }
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// The integer literals outside the 32-bit range among the associated data of the enums in
    /// <paramref name="types"/>, nested aggregates included. The expression checker does not see these
    /// values: <see cref="Semantics.SemanticValidator"/> checks them as literals of the enum's signature.
    /// </summary>
    private static IEnumerable<LiteralExpr> WideEnumArguments(IReadOnlyList<TypeDecl> types)
    {
        foreach (var type in types)
        {
            switch (type)
            {
                case AggregateDecl aggregate:
                    foreach (var literal in WideEnumArguments(aggregate.Types))
                    {
                        yield return literal;
                    }

                    break;

                case EnumDecl en:
                    foreach (var arg in en.Members.SelectMany(m => m.Args))
                    {
                        var (literal, negated) = arg switch
                        {
                            LiteralExpr l => (l, false),
                            UnaryExpr { Op: UnaryOp.Negate, Operand: LiteralExpr l } => (l, true),
                            _ => ((LiteralExpr?)null, false),
                        };
                        if (literal is { Kind: LiteralKind.Int } && !FitsInt(literal.Text, negated))
                        {
                            yield return literal;
                        }
                    }

                    break;
            }
        }
    }

    /// <summary>
    /// The initializers of the stored fields in <paramref name="types"/>, nested aggregates included:
    /// a field whose initializer reads no sibling member, which a target writes as a default value
    /// rather than as a derived member's body.
    /// </summary>
    private static IEnumerable<Expr> StoredDefaults(IReadOnlyList<TypeDecl> types)
    {
        foreach (var type in types)
        {
            IReadOnlyList<Member> members = type switch
            {
                EntityDecl e => e.Members,
                ValueObjectDecl v => v.Members,
                EventDecl ev => ev.Members,
                IntegrationEventDecl ie => ie.Members,
                _ => [],
            };
            var names = members.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
            foreach (var member in members)
            {
                if (member.Initializer is { } initializer && !MemberAnalysis.IsDerived(member, names))
                {
                    yield return initializer;
                }
            }

            if (type is AggregateDecl aggregate)
            {
                foreach (var initializer in StoredDefaults(aggregate.Types))
                {
                    yield return initializer;
                }
            }
        }
    }

    /// <summary>True when the digits <paramref name="text"/>, negated or not, fit a 32-bit integer.</summary>
    private static bool FitsInt(string text, bool negated) =>
        long.TryParse(negated ? "-" + text : text, System.Globalization.NumberStyles.AllowLeadingSign,
            System.Globalization.CultureInfo.InvariantCulture, out var value)
        && value is >= int.MinValue and <= int.MaxValue;

    private static string OptionLabel(EmitConstruct construct) => construct switch
    {
        EmitConstruct.ApplicationLayer => "the 'application' layer",
        EmitConstruct.InfrastructureLayer => "the 'infrastructure' layer",
        EmitConstruct.ApiLayer => "the 'api' layer",
        EmitConstruct.RealtimeLayer => "the 'realtime' layer",
        EmitConstruct.LayerFirstLayout => "the 'layerFirst' layout",
        EmitConstruct.ReferenceOnly => "a reference-only surface",
        EmitConstruct.SourceMaps => "source maps",
        _ => construct.ToString(),
    };

    /// <summary>Every call and member access under the expressions it is shown, by reference.</summary>
    private sealed class NodesIn : ExprWalker
    {
        public HashSet<Expr> Nodes { get; } = new(ReferenceEqualityComparer.Instance);

        protected override void VisitCall(CallExpr n)
        {
            Nodes.Add(n);
            base.VisitCall(n);
        }

        protected override void VisitMemberAccess(MemberAccessExpr n)
        {
            Nodes.Add(n);
            base.VisitMemberAccess(n);
        }

        protected override void VisitLiteral(LiteralExpr n) => Nodes.Add(n);
    }

    /// <summary>
    /// True when a transition anywhere in <paramref name="entity"/> sets <paramref name="field"/> to a
    /// state <paramref name="rule"/> leads to, written as a bare state: the only form whose state-machine
    /// check, and so the rule's guard, is written.
    /// </summary>
    private static bool TransitionsTo(EntityDecl entity, string field, StateRule rule) =>
        NodeWalker.Descendants(entity).OfType<Transition>().Any(t =>
            string.Equals(t.Field, field, StringComparison.Ordinal)
            && t.GetAssigned() is IdentifierExpr state
            && rule.To.Contains(state.Name));
}
