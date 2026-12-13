using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// What child entities add to the EF Core Infrastructure layer (ADR 0035): the root's version moves when
/// any row of its aggregate changes, and a finder may pick a root by a field of one of its children.
/// </summary>
public sealed partial class CSharpEmitter
{
    /// <summary>The EF Core namespaces a <c>DbContext</c> that moves versions needs.</summary>
    private static readonly string[] VersioningDbContextUsings =
        ["System.Linq", "System.Threading", "System.Threading.Tasks", "Microsoft.EntityFrameworkCore.ChangeTracking", "Microsoft.EntityFrameworkCore.Metadata"];

    /// <summary>The roots of the aggregates that are versioned and have child entities.</summary>
    private static IReadOnlyList<EntityDecl> VersionedRootsWithChildren(string context, IEnumerable<AggregateDecl> aggregates, ModelIndex index) =>
        [.. aggregates.Where(a => a.IsVersioned).Select(a => a.RootEntity()!).Where(r => index.ChildrenOf(context, r).Count > 0)];

    /// <summary>
    /// Writes the <c>DbContext</c> members that move a root's version on with every save that changes a row
    /// of its aggregate. A child entity has no version of its own, so without this two saves that each
    /// change a child would both succeed, and the second would never have seen the first.
    /// </summary>
    private static void WriteVersionMoves(StringBuilder sb, IReadOnlyList<EntityDecl> roots)
    {
        var isVersioned = string.Join(" or ", roots.Select(r => r.Name));
        sb.Append($$"""

                /// <inheritdoc />
                public override int SaveChanges(bool acceptAllChangesOnSuccess)
                {
                    MoveVersions();
                    return base.SaveChanges(acceptAllChangesOnSuccess);
                }

                /// <inheritdoc />
                public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
                {
                    MoveVersions();
                    return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
                }

                /// <summary>A change to a child entity, or to a value it holds, is a change to its root: the root's version moves with it.</summary>
                private void MoveVersions()
                {
                    var entries = ChangeTracker.Entries().ToList();
                    var changedRows = entries.Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted).ToList();
                    if (changedRows.Count == 0)
                    {
                        return;
                    }

                    var byKey = ByKey(entries);
                    var changed = changedRows
                        .Select(entry => RootOf(entry, byKey))
                        .Where(root => root.Entity is {{isVersioned}} && root.State is EntityState.Unchanged or EntityState.Modified)
                        .DistinctBy(root => root.Entity, ReferenceEqualityComparer.Instance)
                        .ToList();
                    foreach (var root in changed)
                    {
                        var version = root.Property("Version");
                        version.CurrentValue = (int)version.OriginalValue! + 1;
                    }
                }

                /// <summary>The aggregate root that a tracked row belongs to: itself, unless another row owns it.</summary>
                internal EntityEntry RootOf(EntityEntry entry) => RootOf(entry, ByKey(ChangeTracker.Entries()));

                private static EntityEntry RootOf(EntityEntry entry, Dictionary<(IEntityType Type, object Key), EntityEntry> byKey)
                {
                    while (entry.Metadata.FindOwnership() is { } ownership
                        && byKey.TryGetValue((ownership.PrincipalEntityType, KeyOf(entry, ownership.Properties)), out var owner))
                    {
                        entry = owner;
                    }

                    return entry;
                }

                private static Dictionary<(IEntityType Type, object Key), EntityEntry> ByKey(IEnumerable<EntityEntry> entries)
                {
                    var byKey = new Dictionary<(IEntityType Type, object Key), EntityEntry>();
                    foreach (var entry in entries)
                    {
                        byKey.TryAdd((entry.Metadata, KeyOf(entry, entry.Metadata.FindPrimaryKey()!.Properties)), entry);
                    }

                    return byKey;
                }

                /// <summary>The values of a key, as pairs of pairs: equal when each value is.</summary>
                private static object KeyOf(EntityEntry entry, IReadOnlyList<IProperty> properties)
                    => properties
                        .Select(property => entry.Property(property.Name))
                        .Select(property => entry.State == EntityState.Deleted ? property.OriginalValue : property.CurrentValue)
                        .Aggregate((object)"", (key, value) => (key, value));

            """.ReplaceLineEndings("\n"));
    }

    /// <summary>
    /// What owns a row that is being mapped: its type, the names of its key's properties, the model's type of
    /// that key (the last part of it), and whether its aggregate has child entities.
    /// </summary>
    private sealed record OwnerRow(string Type, IReadOnlyList<string> Key, string KeyType, bool WithChildren);

    /// <summary>
    /// Names the key by which an owned row refers to its owner, and returns the names. EF Core looks for a
    /// property called <c>&lt;Owner&gt;Id</c> when it is told of none, whatever its case, and takes the
    /// model's own for it: an <c>orderId</c> of a line that an order holds would be overwritten with that
    /// order's id, and changing it would move the line. So the name is one that no field has. Without child
    /// entities it is written only where EF Core would take such a field, as it finds a name itself otherwise.
    /// </summary>
    private static IReadOnlyList<string> WriteForeignKey(
        StringBuilder sb, string ownedVar, int indentLevel, OwnerRow owner, IReadOnlyList<Member> members)
    {
        var taken = members.Select(m => CSharpNaming.ToPascalCase(m.Name)).Append("Id").Append("OwnedId").ToHashSet(StringComparer.OrdinalIgnoreCase);
        var wouldBeTaken = false;
        var names = new List<string>();
        foreach (var part in owner.Key)
        {
            var name = part.StartsWith(owner.Type, StringComparison.Ordinal) ? part : owner.Type + part;
            wouldBeTaken |= members.Any(m => string.Equals(m.Name, name, StringComparison.OrdinalIgnoreCase) && m.Type.Name == owner.KeyType);
            while (!taken.Add(name))
            {
                name = "Owner" + name;
            }

            names.Add(name);
        }

        if (owner.WithChildren || wouldBeTaken)
        {
            AppendIndent(sb, indentLevel).Append(ownedVar).Append(".WithOwner().HasForeignKey(").Append(Quoted(names)).Append(");\n");
        }

        return names;
    }

    /// <summary>
    /// What a query for roots of <paramref name="aggregate"/> adds to be several: one for each list. A single
    /// one joins the lists of a level, and so reads a row for each combination of their items. Several can
    /// see a save that came between them. The root is always read first, with its version, so a change made
    /// to such a mixture is refused when it is saved; that is why it is for versioned aggregates only.
    /// </summary>
    private static string SplitQuery(string context, AggregateDecl aggregate, ModelIndex index)
    {
        EntityDecl root = aggregate.RootEntity()!;
        return aggregate.IsVersioned && index.ChildrenOf(context, root).Count > 0 && HasSiblingLists(root.Members)
            ? ".AsSplitQuery()"
            : "";

        bool HasSiblingLists(IReadOnlyList<Member> members)
        {
            List<Member> lists = [.. Lists(members)];
            return lists.Count > 1 || lists.Any(list => HasSiblingLists(MembersOf(list.Type.Element!.Name)));
        }

        // The lists of one row, which has the value objects it holds in it.
        IEnumerable<Member> Lists(IReadOnlyList<Member> members)
        {
            var names = new HashSet<string>(members.Select(m => m.Name), StringComparer.Ordinal);
            return members.Where(m => !MemberAnalysis.IsDerived(m, names)).SelectMany(m => ClassifyMember(m.Type, index, context) switch
            {
                OwnedKind.ValueObjectCollection => [m],
                OwnedKind.ScalarValueObject => Lists(MembersOf(m.Type.Name)),
                _ => Enumerable.Empty<Member>(),
            });
        }

        IReadOnlyList<Member> MembersOf(string type) =>
            !index.TryGetDeclIn(context, type, out TypeDecl decl) ? []
            : decl is EntityDecl entity ? entity.Members
            : decl is ValueObjectDecl value ? value.Members : [];
    }

    private static string Quoted(IEnumerable<string> names) => string.Join(", ", names.Select(n => $"\"{n}\""));

    private static string CollectionColumnsClass(string context) => context + "CollectionColumns";

    /// <summary>
    /// Maps a list, set or map of primitives, enums or ids, anywhere in an aggregate with child entities, to
    /// one JSON column. EF Core's convention would leave a get-only one out without a word, and cannot map
    /// enums, ids or maps at all. A collection of anything else is named as a plain property, which EF Core
    /// refuses to build the model for: that is an error on first use, not a value that is never saved.
    /// </summary>
    private static void WriteCollectionColumn(StringBuilder sb, string context, string builderVar, Member m, ModelIndex index, int indentLevel)
    {
        var selector = CSharpNaming.ToPascalCase(m.Name) + (m.Type.IsOptional ? "!" : "");
        IEnumerable<TypeRef?> parts = CSharpTypeMapper.IsMap(m.Type) ? [m.Type.Element, m.Type.Value] : [m.Type.Element];
        List<string?> conversions = [.. parts.Select(Conversion)];
        AppendIndent(sb, indentLevel).Append(builderVar).Append(".Property(x => x.").Append(selector).Append(')')
            .Append(conversions.Contains(null) ? "" : $".KeptAsJson({string.Join(", ", conversions)})").Append(";\n");

        string? Conversion(TypeRef? part) => part is null || part.IsOptional || part.Name == ModelIndex.RangeTypeName ? null
            : ClassifyMember(part, index, context) switch
            {
                OwnedKind.SmartEnum => $"v => v.Name, v => {part.Name}.FromName(v)",
                OwnedKind.ForeignId => $"v => v.Value, v => new {part.Name}(v)",
                OwnedKind.Primitive => "v => v, v => v",
                _ => null,
            };
    }

    /// <summary>The <c>KeptAsJson</c> that <see cref="WriteCollectionColumn"/> calls: one for lists, one for sets, one for maps.</summary>
    private EmittedFile EmitCollectionColumns(EmitContext emit, string context)
    {
        var className = CollectionColumnsClass(context);
        var body = $$"""
            /// <summary>Keeps a collection of primitives, enums or ids in one JSON column, each item as the value a column of its own would hold.</summary>
            internal static class {{className}}
            {
                public static void KeptAsJson<T, TStored>(
                    this PropertyBuilder<IReadOnlyList<T>> property, Func<T, TStored> store, Func<TStored, T> load)
                    => property.HasConversion(
                        new ValueConverter<IReadOnlyList<T>, string>(
                            items => Json(items.Select(store).ToList()),
                            json => Read<List<TStored>>(json).Select(load).ToList().AsReadOnly()),
                        new ValueComparer<IReadOnlyList<T>>(
                            (a, b) => ReferenceEquals(a, b) || (a != null && b != null && a.SequenceEqual(b)),
                            items => items.Count,
                            items => items.ToList()));

                public static void KeptAsJson<T, TStored>(
                    this PropertyBuilder<IReadOnlySet<T>> property, Func<T, TStored> store, Func<TStored, T> load)
                    => property.HasConversion(
                        new ValueConverter<IReadOnlySet<T>, string>(
                            items => Json(items.Select(store).ToList()),
                            json => new ReadOnlySet<T>(Read<List<TStored>>(json).Select(load).ToHashSet())),
                        new ValueComparer<IReadOnlySet<T>>(
                            (a, b) => ReferenceEquals(a, b) || (a != null && b != null && a.SetEquals(b)),
                            items => items.Count,
                            items => items.ToHashSet()));

                public static void KeptAsJson<TKey, TStoredKey, T, TStored>(
                    this PropertyBuilder<IReadOnlyDictionary<TKey, T>> property,
                    Func<TKey, TStoredKey> storeKey, Func<TStoredKey, TKey> loadKey, Func<T, TStored> store, Func<TStored, T> load)
                    where TKey : notnull
                    where TStoredKey : notnull
                    => property.HasConversion(
                        new ValueConverter<IReadOnlyDictionary<TKey, T>, string>(
                            items => Json(items.ToDictionary(item => storeKey(item.Key), item => store(item.Value))),
                            json => new ReadOnlyDictionary<TKey, T>(
                                Read<Dictionary<TStoredKey, TStored>>(json).ToDictionary(item => loadKey(item.Key), item => load(item.Value)))),
                        new ValueComparer<IReadOnlyDictionary<TKey, T>>(
                            (a, b) => ReferenceEquals(a, b) || (a != null && b != null && SameItems(a, b)),
                            items => items.Count,
                            items => items.ToDictionary(item => item.Key, item => item.Value)));

                private static string Json<T>(T items) => JsonSerializer.Serialize(items);

                private static T Read<T>(string json) => JsonSerializer.Deserialize<T>(json)!;

                private static bool SameItems<TKey, T>(IReadOnlyDictionary<TKey, T> a, IReadOnlyDictionary<TKey, T> b)
                    => a.Count == b.Count
                        && a.All(item => b.TryGetValue(item.Key, out var other) && EqualityComparer<T>.Default.Equals(item.Value, other));
            }

            """.ReplaceLineEndings("\n");
        return new EmittedFile(
            PathFor(emit, context, KindFolder.Infrastructure, $"{className}.cs"),
            Assemble(emit, LayerNs(context, KindFolder.Infrastructure), body, usesLinq: true,
                ["System", "System.Text.Json", "Microsoft.EntityFrameworkCore.ChangeTracking",
                    "Microsoft.EntityFrameworkCore.Metadata.Builders", "Microsoft.EntityFrameworkCore.Storage.ValueConversion"]));
    }

    /// <summary>
    /// The finder's parameters that name a child's field, as conditions on the root: one <c>Any</c> a level,
    /// so two parameters of one child ask for a child that has both. A parameter that could name more than
    /// one is refused before this (KOI1812), and one that names none is left to the developer, as before.
    /// </summary>
    private static IEnumerable<string> ChildFinderConditions(
        string context, AggregateDecl agg, IEnumerable<Param> parameters, ModelIndex index)
    {
        var fields = parameters
            .Select(p => (Parameter: p, Matches: ChildFinderField.Matching(agg, p, context, index)))
            .Where(f => f.Matches.Count == 1)
            .ToLookup(f => f.Matches[0].Child.Entity.Name, f => (f.Parameter, f.Matches[0].Member));
        return fields.Count == 0 ? [] : ConditionsOn(agg.RootEntity()!, "x", depth: 1);

        IEnumerable<string> ConditionsOn(EntityDecl owner, string variable, int depth)
        {
            foreach (ChildEntity child in index.ChildrenOf(context, owner))
            {
                var held = "child" + depth;
                List<string> conditions =
                [
                    .. fields[child.Entity.Name].Select(f =>
                        $"{held}.{(f.Member is null ? "Id" : CSharpNaming.ToPascalCase(f.Member.Name))} == {CSharpNaming.ToCamelCase(f.Parameter.Name)}"),
                    .. ConditionsOn(child.Entity, held, depth + 1),
                ];
                if (conditions.Count > 0)
                {
                    yield return $"{variable}.{CSharpNaming.ToPascalCase(child.List.Name)}.Any({held} => {string.Join(" && ", conditions)})";
                }
            }
        }
    }
}
