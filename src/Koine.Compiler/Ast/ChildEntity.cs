using System.Collections.Concurrent;

namespace Koine.Compiler.Ast;

/// <summary>
/// A child entity: one that another entity of the same aggregate holds in a <c>List&lt;Child&gt;</c>
/// member. It has its own id, states and commands, but is loaded, saved and versioned with the
/// aggregate's root only, and its commands run only through the entity that holds it.
/// </summary>
/// <param name="Entity">The child.</param>
/// <param name="Owner">The entity that holds it: the aggregate's root, or a child in its turn.</param>
/// <param name="List">The owner's member that holds it.</param>
/// <param name="Root">The root of the aggregate it belongs to.</param>
public sealed record ChildEntity(EntityDecl Entity, EntityDecl Owner, Member List, EntityDecl Root);

public sealed partial class ModelIndex
{
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, ChildEntity>> _childrenByContext = new(StringComparer.Ordinal);

    /// <summary>
    /// The child entities of a context, by name, each reached from an aggregate's root by lists of
    /// entities. An entity held twice keeps the first holder found; the validator refuses the model
    /// (KOI1806), so nothing is emitted from it. A root is never a child.
    /// <para>
    /// An aggregate has child entities only once an entity of it adds one, finds one by its id or changes
    /// one. Until then its lists of entities are what they were before there were child entities, with none
    /// of their rules, so a model that uses none of this means what it did.
    /// </para>
    /// </summary>
    public IReadOnlyDictionary<string, ChildEntity> ChildEntitiesOf(string? context)
    {
        if (context is null || !_declsByContext.TryGetValue(context, out Dictionary<string, TypeDecl>? local))
        {
            return NoChildren;
        }

        if (_childrenByContext.TryGetValue(context, out IReadOnlyDictionary<string, ChildEntity>? known))
        {
            return known;
        }

        var children = new Dictionary<string, ChildEntity>(StringComparer.Ordinal);
        // Declaration order, so which holder counts as the first does not depend on a hash.
        var roots = Model.Contexts.Where(c => c.Name == context)
            .SelectMany(c => c.Types).OfType<AggregateDecl>()
            .Select(a => a.RootEntity()).OfType<EntityDecl>().ToList();
        var rootNames = roots.Select(r => r.Name).ToHashSet(StringComparer.Ordinal);
        foreach (EntityDecl root in roots)
        {
            var found = new Dictionary<string, ChildEntity>(StringComparer.Ordinal);
            var owners = new Queue<EntityDecl>([root]);
            while (owners.TryDequeue(out EntityDecl? owner))
            {
                foreach (Member member in owner.Members)
                {
                    if (member.Type is { Name: ListTypeName, Element: { } element }
                        && (element.Qualifier is null || element.Qualifier == context)
                        && local.TryGetValue(element.Name, out TypeDecl? decl) && decl is EntityDecl child
                        && !rootNames.Contains(child.Name) && !children.ContainsKey(child.Name)
                        && found.TryAdd(child.Name, new ChildEntity(child, owner, member, root)))
                    {
                        owners.Enqueue(child);
                    }
                }
            }

            if (found.Values.Select(c => c.Entity).Prepend(root).Any(UsesChildren))
            {
                foreach ((string name, ChildEntity child) in found)
                {
                    children.Add(name, child);
                }
            }
        }

        _childrenByContext[context] = children;
        return children;
    }

    /// <summary>True when <paramref name="node"/> adds a child entity, finds one by its id, or changes one.</summary>
    private static bool UsesChildren(KoineNode node) =>
        node is ChildStmt or CallExpr { Method: BuiltinOps.ChildLookupOp }
        || ChildNodes.Of(node).Any(UsesChildren);

    private static readonly IReadOnlyDictionary<string, ChildEntity> NoChildren =
        new Dictionary<string, ChildEntity>(StringComparer.Ordinal);

    /// <summary>The child entity named <paramref name="entityName"/>, or null when the entity is not one.</summary>
    public ChildEntity? ChildEntityNamed(string? context, string entityName) =>
        ChildEntitiesOf(context).GetValueOrDefault(entityName);

    /// <summary>The child entities <paramref name="owner"/> holds itself, in the order it declares their lists.</summary>
    public IReadOnlyList<ChildEntity> ChildrenOf(string? context, EntityDecl owner)
    {
        IReadOnlyDictionary<string, ChildEntity> all = ChildEntitiesOf(context);
        return all.Count == 0
            ? []
            : [.. owner.Members.Select(m => ChildIn(context, owner, m.Name)).OfType<ChildEntity>()];
    }

    /// <summary>The child entity that <paramref name="owner"/>'s member <paramref name="field"/> is a list of, or null.</summary>
    public ChildEntity? ChildIn(string? context, EntityDecl owner, string field) =>
        ChildEntitiesOf(context).Values.FirstOrDefault(c => c.Owner.Name == owner.Name && c.List.Name == field);

    /// <summary>
    /// The child entity a list type holds, wherever the list was read from (a lambda's parameter may be the
    /// owner), or null. Each child is in one list only, so its type names the list.
    /// </summary>
    public ChildEntity? ChildOf(string? context, TypeRef? type) =>
        type is { Name: ListTypeName, Element: { } element } && (element.Qualifier is null || element.Qualifier == context)
            ? ChildEntityNamed(context, element.Name)
            : null;
}
