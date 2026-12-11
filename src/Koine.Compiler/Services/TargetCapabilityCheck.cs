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
        KoineModel model, IEmitter emitter, EmitterOptions options, ModelIndex index)
    {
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
    }
}
