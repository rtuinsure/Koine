namespace Koine.Compiler.Ast;

/// <summary>
/// The child entity's field a finder's parameter picks a root by: <c>find byEntry(entry: EntryId)</c> finds
/// the root whose terms hold that entry. The parameter names no field of the root. It is a child's own id
/// when it has the child's identity type, and otherwise a child's stored field of its name and type.
/// </summary>
/// <param name="Child">The child entity that has the field.</param>
/// <param name="Member">The field, or null for the child's own id.</param>
public sealed record ChildFinderField(ChildEntity Child, Member? Member)
{
    /// <summary>
    /// Every child's field that <paramref name="parameter"/> could mean: none when it names a field of the
    /// root, or when no child has one. More than one is ambiguous, and refused (KOI1812).
    /// </summary>
    public static IReadOnlyList<ChildFinderField> Matching(
        AggregateDecl aggregate, Param parameter, string? context, ModelIndex index)
    {
        // Names are compared as the emitters write them: with no regard to the case of the first letter.
        bool Named(string name) => string.Equals(name, parameter.Name, StringComparison.OrdinalIgnoreCase);

        if (aggregate.RootEntity() is not { } root || Named("id") || root.Members.Any(m => Named(m.Name)))
        {
            return [];
        }

        var fields = new List<ChildFinderField>();
        foreach (ChildEntity child in index.ChildEntitiesOf(context).Values.Where(c => c.Root.Name == root.Name))
        {
            if (parameter.Type.Name == child.Entity.IdentityName && parameter.Type.Element is null)
            {
                fields.Add(new ChildFinderField(child, null));
            }

            HashSet<string> names = child.Entity.Members.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
            fields.AddRange(child.Entity.Members
                .Where(m => Named(m.Name)
                    && !MemberAnalysis.IsDerived(m, names)
                    && m.Type.Element is null
                    && m.Type.Name == parameter.Type.Name
                    && index.Classify(context, m.Type.Name) is TypeKind.Primitive or TypeKind.Enum or TypeKind.IdValueObject)
                .Select(m => new ChildFinderField(child, m)));
        }

        return fields;
    }
}
