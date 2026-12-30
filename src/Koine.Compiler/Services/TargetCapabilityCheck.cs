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
/// <see cref="SourceSpan.None"/>. Child entities are the exception (ADR 0035): a command that leaves
/// such a statement out is a wrong command, so the target refuses the model with an error (KOI1702).
/// </summary>
internal static class TargetCapabilityCheck
{
    public static IReadOnlyList<Diagnostic> Check(KoineModel model, IEmitter emitter, EmitterOptions options)
    {
        var unsupported = emitter.UnsupportedConstructs;
        if (unsupported.Count == 0)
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

        // Like child entities, not a construct a target can leave out (ADR 0036): without it the assignment would be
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
            if (unsupported.Contains(EmitConstruct.ChildEntities))
            {
                VisitChildEntities(ctx, (what, span) => diagnostics.Add(Diagnostic.Error(
                    DiagnosticCodes.ChildEntitiesUnsupportedByTarget,
                    $"The '{target}' target cannot {what} yet, so it cannot generate this model (see the target feature matrix).",
                    span) with
                {
                    Properties = new Dictionary<string, string>(StringComparer.Ordinal)
                    {
                        ["construct"] = nameof(EmitConstruct.ChildEntities),
                        ["target"] = target,
                    },
                }));
            }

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

        foreach (var requested in EmitConstructs.RequestedBy(options).Distinct())
        {
            Report(requested, OptionLabel(requested), SourceSpan.None);
        }

        return diagnostics;
    }

    /// <summary>Every place that adds a child entity, finds one by its id, or changes one.</summary>
    private static void VisitChildEntities(KoineNode node, Action<string, SourceSpan> report)
    {
        switch (node)
        {
            case ChildAdd add:
                report($"add a child entity '{add.EntityName}' to '{add.Field}'", add.Span);
                break;
            case ChildCall call:
                report($"run '{call.CommandName}' of a child entity in '{call.Field}'", call.Span);
                break;
            case CallExpr { Method: BuiltinOps.ChildLookupOp } lookup:
                report("find a child entity by its id", lookup.Span);
                break;
        }

        foreach (var child in ChildNodes.Of(node))
        {
            VisitChildEntities(child, report);
        }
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
}
