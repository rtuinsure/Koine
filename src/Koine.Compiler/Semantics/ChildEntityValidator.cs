using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;

namespace Koine.Compiler.Semantics;

/// <summary>
/// The rules of child entities (KOI18xx, ADR 0035): each child is in one list of one entity of its
/// aggregate, is changed only by the entity that holds it, and is given its id by whoever adds it. They
/// hold for every target, since each is either part of what a child entity means or something no emitter
/// could write as the model says it.
/// </summary>
internal static class ChildEntityValidator
{
    /// <summary>Checks how a context's child entities are held, made, exposed and reached from outside.</summary>
    public static void Validate(ContextNode ctx, ModelIndex index, List<Diagnostic> diagnostics)
    {
        IReadOnlyDictionary<string, ChildEntity> children = index.ChildEntitiesOf(ctx.Name);
        if (children.Count == 0)
        {
            return;
        }

        foreach (EntityDecl entity in ctx.AllTypeDecls().OfType<EntityDecl>())
        {
            foreach (Member member in entity.Members)
            {
                ValidateHolder(entity, member, ctx.Name, children, index, diagnostics);
            }

            if (children.TryGetValue(entity.Name, out ChildEntity? child))
            {
                ValidateBehavior(child, diagnostics);
            }
        }

        foreach (PolicyDecl policy in ctx.Policies)
        {
            if (children.TryGetValue(policy.Reaction.TargetType, out ChildEntity? child))
            {
                diagnostics.Add(Diagnostic.Error(DiagnosticCodes.ChildCommandOutsideOwner,
                    $"policy '{policy.Name}' runs '{policy.Reaction.CommandName}' of '{child.Entity.Name}', a child entity; only '{child.Owner.Name}' runs its commands, so react with a command of the root '{child.Root.Name}'",
                    policy.Reaction.Span));
            }
        }

        foreach (AggregateDecl aggregate in ctx.Types.OfType<AggregateDecl>())
        {
            List<EntityDecl> entities = [.. children.Values.Where(c => c.Root.Name == aggregate.RootName).SelectMany(c => new[] { c.Owner, c.Entity }).Distinct()];
            if (!aggregate.IsVersioned && entities.SelectMany(e => e.Commands).SelectMany(c => c.Body).Any(s => s is ChildStmt))
            {
                diagnostics.Add(Diagnostic.Warning(DiagnosticCodes.UnversionedChildren,
                    $"aggregate '{aggregate.Name}' changes child entities and is not versioned: two saves that each change a different one both succeed, which can break a rule they share; write 'aggregate {aggregate.Name} root {aggregate.RootName} versioned'",
                    aggregate.Span));
            }

            foreach (FinderDecl finder in aggregate.Repository?.Finders ?? [])
            {
                foreach (Param parameter in finder.Parameters)
                {
                    IReadOnlyList<ChildFinderField> fields = ChildFinderField.Matching(aggregate, parameter, ctx.Name, index);
                    if (fields.Count > 1)
                    {
                        diagnostics.Add(Diagnostic.Error(DiagnosticCodes.AmbiguousChildFinder,
                            $"parameter '{parameter.Name}' of finder '{finder.Name}' could be {string.Join(" or ", fields.Select(f => $"'{f.Child.Entity.Name}.{f.Member?.Name ?? "id"}'"))}; rename it, or the fields, so that it names one",
                            parameter.Span));
                    }
                }
            }
        }
    }

    /// <summary>An entity's member: a child's one list, or a mention of a child that has another.</summary>
    private static void ValidateHolder(
        EntityDecl entity, Member member, string context, IReadOnlyDictionary<string, ChildEntity> children,
        ModelIndex index, List<Diagnostic> diagnostics)
    {
        foreach (TypeRef mentioned in Mentions(member.Type))
        {
            if (mentioned.Qualifier is not null && mentioned.Qualifier != context)
            {
                continue;
            }

            if (children.TryGetValue(mentioned.Name, out ChildEntity? child)
                && !(child.Owner.Name == entity.Name && child.List.Name == member.Name && ReferenceEquals(mentioned, member.Type.Element)))
            {
                diagnostics.Add(Diagnostic.Error(DiagnosticCodes.ChildHeldTwice,
                    $"'{child.Entity.Name}' is already held by '{child.Owner.Name}.{child.List.Name}'; a child entity is in one list of one entity, so refer to it here by its '{child.Entity.IdentityName}'",
                    member.Span));
            }
            else if (member.Type.Name == ModelIndex.ListTypeName
                && ReferenceEquals(mentioned, member.Type.Element)
                && children.Values.Any(c => entity.Name == c.Entity.Name || entity.Name == c.Root.Name)
                && IsRootOf(mentioned.Name, context, index))
            {
                diagnostics.Add(Diagnostic.Error(DiagnosticCodes.ChildHeldTwice,
                    $"'{mentioned.Name}' is the root of an aggregate, with a repository of its own, so '{entity.Name}.{member.Name}' cannot hold it as a child entity; refer to it by its id",
                    member.Span));
            }
        }

        if (index.ChildIn(context, entity, member.Name) is not { } held)
        {
            return;
        }

        if (member.Type.IsOptional || member.Type.Element!.IsOptional)
        {
            diagnostics.Add(Diagnostic.Error(DiagnosticCodes.ChildListForm,
                $"the list of child entities '{entity.Name}.{member.Name}' cannot be optional, nor hold an absent one; it is empty when there are none",
                member.Span));
        }

        if (member.Initializer is not null)
        {
            diagnostics.Add(Diagnostic.Error(DiagnosticCodes.ChildListAssigned,
                $"the list of child entities '{entity.Name}.{member.Name}' starts empty and cannot be given a value; add a '{held.Entity.Name}' with '{member.Name}.add({held.Entity.Name}.<create>(...))'",
                member.Span));
        }

        IEnumerable<(string Field, SourceSpan Span)> assignments = entity.Commands.SelectMany(c => c.Body)
            .OfType<Transition>().Select(t => (t.Field, t.Span))
            .Concat(entity.Factories.SelectMany(f => f.Body).OfType<Initialization>().Select(i => (i.Field, i.Span)));
        foreach ((string field, SourceSpan span) in assignments.Where(a => a.Field == member.Name))
        {
            diagnostics.Add(Diagnostic.Error(DiagnosticCodes.ChildListAssigned,
                $"the list of child entities '{field}' cannot be assigned; add a '{held.Entity.Name}' with '{field}.add(...)', or change one with '{field}.withId(...)'",
                span));
        }
    }

    /// <summary>A child is given its id when it is made, and has no way in of its own from outside.</summary>
    private static void ValidateBehavior(ChildEntity child, List<Diagnostic> diagnostics)
    {
        EntityDecl entity = child.Entity;
        foreach (FactoryDecl factory in entity.Factories)
        {
            if (!factory.Parameters.Any(p => p.Name == "id" && MemberAnalysis.IsIdentityTypeRef(p.Type, entity.IdentityName)))
            {
                diagnostics.Add(Diagnostic.Error(DiagnosticCodes.ChildFactoryNeedsId,
                    $"'{entity.Name}.{factory.Name}' needs a parameter 'id: {entity.IdentityName}': whoever adds a child entity gives its id, so that a command, an event or an answer can name it",
                    factory.Span));
            }
        }

        IEnumerable<(string Kind, string Name, SourceSpan Span)> exposed = entity.Commands
            .Where(c => c.ApiAnnotations is not null).Select(c => ("command", c.Name, c.Span))
            .Concat(entity.Factories.Where(f => f.ApiAnnotations is not null).Select(f => ("factory", f.Name, f.Span)));
        foreach ((string kind, string name, SourceSpan span) in exposed)
        {
            diagnostics.Add(Diagnostic.Error(DiagnosticCodes.ChildCommandOutsideOwner,
                $"{kind} '{name}' of the child entity '{entity.Name}' has no route of its own; put the annotation on the command of the root '{child.Root.Name}' that runs it",
                span));
        }
    }

    /// <summary>
    /// A statement that changes a child: it names a list of child entities, the child's own <c>create</c> or
    /// command, and gives that each of its parameters once.
    /// </summary>
    public static void ValidateStatement(
        ChildStmt stmt, EntityDecl entity, string? context, ModelIndex index,
        ExpressionChecker checker, TypeScope scope, List<Diagnostic> diagnostics)
    {
        void Error(string code, string message, KoineNode? at = null) =>
            diagnostics.Add(Diagnostic.Error(code, message, (at ?? stmt).Span));

        var expected = stmt is ChildAdd ? BuiltinOps.ChildAddOp : BuiltinOps.ChildLookupOp;
        if (stmt.Operation != expected)
        {
            Error(DiagnosticCodes.UnknownChildOperation,
                stmt is ChildAdd
                    ? $"unknown operation '{stmt.Operation}': a child entity is added with '{stmt.Field}.{expected}(...)'"
                    : $"unknown operation '{stmt.Operation}': a child entity is found with '{stmt.Field}.{expected}(...)'");
            return;
        }

        if (index.ChildIn(context, entity, stmt.Field) is not { } held)
        {
            Error(DiagnosticCodes.NotAChildList, entity.Members.Any(m => m.Name == stmt.Field)
                ? $"'{stmt.Field}' is not a list of child entities: only an entity of an aggregate, held in a List by the root or by a child, is added or changed this way"
                : $"'{entity.Name}' has no list of child entities '{stmt.Field}'");
            return;
        }

        EntityDecl child = held.Entity;
        IReadOnlyList<Param>? parameters;
        string name;
        if (stmt is ChildAdd add)
        {
            name = add.FactoryName;
            parameters = child.Factories.FirstOrDefault(f => f.Name == name)?.Parameters;
            if (add.EntityName != child.Name)
            {
                Error(DiagnosticCodes.UnknownChildMember, $"'{stmt.Field}' holds '{child.Name}', not '{add.EntityName}'");
                return;
            }
        }
        else
        {
            var call = (ChildCall)stmt;
            name = call.CommandName;
            parameters = child.Commands.FirstOrDefault(c => c.Name == name)?.Parameters;
            checker.CheckChildId(call.Id, child, scope);
        }

        if (parameters is null)
        {
            IEnumerable<string> known = stmt is ChildAdd ? child.Factories.Select(f => f.Name) : child.Commands.Select(c => c.Name);
            Error(DiagnosticCodes.UnknownChildMember,
                $"'{child.Name}' has no {(stmt is ChildAdd ? "create" : "command")} '{name}'{Suggestions.For(name, [.. known])}");
            return;
        }

        var operation = $"{child.Name}.{name}";
        var given = new HashSet<string>(StringComparer.Ordinal);
        foreach (EmitArg arg in stmt.Args)
        {
            if (parameters.FirstOrDefault(p => p.Name == arg.Field) is not { } parameter)
            {
                Error(DiagnosticCodes.ChildArgument,
                    $"'{operation}' has no parameter '{arg.Field}'{Suggestions.For(arg.Field, [.. parameters.Select(p => p.Name)])}", arg);
                checker.Check(arg.Value, scope);
                continue;
            }

            if (!given.Add(arg.Field))
            {
                Error(DiagnosticCodes.ChildArgument, $"'{arg.Field}' is given to '{operation}' more than once", arg);
            }

            checker.CheckChildArg(arg.Value, parameter, operation, scope);
        }

        foreach (Param parameter in parameters.Where(p => !given.Contains(p.Name) && !p.Type.IsOptional))
        {
            Error(DiagnosticCodes.ChildArgument, $"'{operation}' is not given its '{parameter.Name}'");
        }
    }

    /// <summary>
    /// The order of a command that changes child entities: what it requires, then its changes, then what it
    /// records and hands back. Generated code runs in that order, so one written otherwise would not do
    /// what it says: a <c>requires</c> after a change would be checked before it.
    /// </summary>
    public static void ValidateOrder(CommandDecl command, List<Diagnostic> diagnostics)
    {
        if (!command.Body.Any(s => s is ChildStmt))
        {
            return;
        }

        var stage = 0;
        foreach (CommandStmt stmt in command.Body)
        {
            (int at, string what) = stmt switch
            {
                RequiresClause => (0, "'requires'"),
                Transition or ChildStmt => (1, "a change"),
                _ => (2, "'emit', 'publish' or 'result'"),
            };
            if (at < stage)
            {
                diagnostics.Add(Diagnostic.Error(DiagnosticCodes.ChildStatementOrder,
                    $"{what} cannot come after {(stage == 2 ? "'emit', 'publish' or 'result'" : "a change")} in '{command.Name}', which changes child entities: write its 'requires' first, then its changes, then 'emit', 'publish' and 'result'",
                    stmt.Span));
                return;
            }

            stage = at;
        }
    }

    private static bool IsRootOf(string entityName, string context, ModelIndex index) =>
        index.Model.Contexts.Where(c => c.Name == context).SelectMany(c => c.Types).OfType<AggregateDecl>()
            .Any(a => a.RootEntity()?.Name == entityName);

    private static IEnumerable<TypeRef> Mentions(TypeRef type)
    {
        yield return type;
        foreach (TypeRef? part in new[] { type.Element, type.Value })
        {
            foreach (TypeRef inner in part is null ? [] : Mentions(part))
            {
                yield return inner;
            }
        }
    }
}
