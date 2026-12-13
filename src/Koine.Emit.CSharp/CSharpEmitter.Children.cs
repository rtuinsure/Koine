using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The child-entity slice of <see cref="CSharpEmitter"/> (ADR 0035): the key that lets only a child's owner
/// run its commands, the statements that add and change a child, and what puts an aggregate back when one
/// of its commands is refused.
/// </summary>
public sealed partial class CSharpEmitter
{
    private const string ChildKeyField = "_childKey";

    /// <summary>The first parameter of everything a child entity does for its owner alone, and the type of its key.</summary>
    private static string ChildKeyParameter(ChildEntity child) => $"{child.Owner.Name}.ChildKey owner__";

    /// <summary>
    /// The members an entity needs because it holds child entities, or is one. An owner gets the key its
    /// children ask for; every one of them gets <c>Remember()</c>, which a refused command is undone with.
    /// </summary>
    private void WriteChildSupport(
        StringBuilder sb, EntityDecl entity, IReadOnlyList<Member> storedMembers, ISet<string> mutated, ModelIndex index, string? context)
    {
        ChildEntity? self = index.ChildEntityNamed(context, entity.Name);
        IReadOnlyList<ChildEntity> children = index.ChildrenOf(context, entity);
        if (RefOnly || (self is null && children.Count == 0))
        {
            return; // a reference surface has no one to keep out, and its methods have no bodies
        }

        if (children.Count > 0)
        {
            sb.Append($$"""

                    private static ChildKey {{ChildKeyField}} = null!;

                    static {{entity.Name}}() => ChildKey.Give();

                    /// <summary>What the child entities ask for before they change. Only <see cref="{{entity.Name}}"/> has one, so nothing else can change them.</summary>
                    internal sealed class ChildKey
                    {
                        private ChildKey() { }

                        internal static void Give() => {{ChildKeyField}} ??= new ChildKey();
                    }

                """.ReplaceLineEndings("\n"));
        }

        var before = new List<string>();
        var after = new List<string>();
        foreach (Member member in storedMembers)
        {
            var property = CSharpNaming.ToPascalCase(member.Name);
            var kept = CSharpNaming.ToCamelCase(member.Name) + "__";
            if (children.Any(c => c.List.Name == member.Name))
            {
                var list = BackingFieldName(member.Name);
                before.Add($"var {kept} = {list}.ConvertAll(child__ => (Child: child__, Undo: child__.Remember({ChildKeyField})));");
                after.Add($"{list}.Clear();");
                after.Add($"{list}.AddRange({kept}.ConvertAll(child__ => child__.Child));");
                after.Add($"{kept}.ForEach(child__ => child__.Undo());");
            }
            else if (mutated.Contains(member.Name))
            {
                var holder = IsValueObjectList(member.Type, index, context) ? BackingFieldName(member.Name) : property;
                before.Add($"var {kept} = {holder};");
                after.Add($"{holder} = {kept};");
            }
        }

        foreach (var events in new[] { EmitsEvents(entity) ? "_domainEvents" : null, PublishesEvents(entity) ? "_integrationEvents" : null }.OfType<string>())
        {
            var kept = events.TrimStart('_') + "__";
            before.Add($"var {kept} = {events}.Count;");
            after.Add($"{events}.RemoveRange({kept}, {events}.Count - {kept});");
        }

        sb.Append('\n');
        sb.Append(Indent).Append("/// <summary>Keeps the state as it is now. Run what it returns to put that back, child entities included.</summary>\n");
        sb.Append(Indent).Append(self is null ? "private" : "internal").Append(" Action Remember(")
          .Append(self is null ? "" : ChildKeyParameter(self)).Append(")\n");
        sb.Append(Indent).Append("{\n");
        if (self is not null)
        {
            WriteLine(sb, 2, "ArgumentNullException.ThrowIfNull(owner__);");
        }

        before.ForEach(line => WriteLine(sb, 2, line));
        WriteLine(sb, 2, "return () =>");
        WriteLine(sb, 2, "{");
        after.ForEach(line => WriteLine(sb, 3, line));
        WriteLine(sb, 2, "};");
        sb.Append(Indent).Append("}\n");
    }

    private static void WriteLine(StringBuilder sb, int indent, string line)
    {
        for (var i = 0; i < indent; i++)
        {
            sb.Append(Indent);
        }

        sb.Append(line).Append('\n');
    }

    /// <summary>
    /// True for an entity that keeps copies of the values and collections it is given: every child entity,
    /// and every aggregate root of a context that has one, as a root without children may be given a value
    /// that a child holds, and both are saved by one <c>DbContext</c>.
    /// </summary>
    private static bool KeepsCopies(EntityDecl entity, ModelIndex index, string? context) =>
        index.ChildEntityNamed(context, entity.Name) is not null
        || (index.ChildEntitiesOf(context).Count > 0 && RootsOf(context, index).Any(r => r.Name == entity.Name));

    private static IEnumerable<EntityDecl> RootsOf(string? context, ModelIndex index) =>
        index.Model.Contexts.Where(c => c.Name == context).SelectMany(c => c.Types).OfType<AggregateDecl>()
            .Select(a => a.RootEntity()).OfType<EntityDecl>();

    private const string ValueCopies = "ValueCopies";

    /// <summary>
    /// What an entity for which <see cref="KeepsCopies"/> is true keeps of a value object, or a list of them,
    /// that it is given: a copy. EF Core stores a value as part of the one entity that holds it, so when two hold the
    /// same object it refuses the save, or takes the value away from the first without a word. Whatever is
    /// equal to what the entity holds already is left as it is, so its row is not written again.
    /// </summary>
    private static string KeptValue(TypeRef type, string held, string given, ModelIndex index, string? context)
    {
        var isList = IsValueObjectList(type, index, context);
        return $"{ValueCopies}.{(isList ? "KeepAll" : "Keep")}({held}, {given}, {ValueCopies}.Copy)";
    }

    /// <summary>True when <see cref="KeptValue"/> is for this type.</summary>
    private static bool IsCopied(TypeRef type, ModelIndex index, string? context) =>
        !RangeOrChild(type, index, context) && OwnsValueObject(type, index, context);

    private static bool RangeOrChild(TypeRef type, ModelIndex index, string? context) =>
        type.Name == ModelIndex.RangeTypeName || index.ChildOf(context, type) is not null;

    /// <summary>
    /// The context's <c>ValueCopies</c>: a copy of each value object that an entity which keeps copies holds,
    /// and of those inside it. Null when there are none.
    /// </summary>
    private EmittedFile? EmitValueCopies(EmitContext emit, ContextNode context, ModelIndex index, CSharpTypeMapper typeMapper)
    {
        var copies = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (EntityDecl entity in index.ChildEntitiesOf(context.Name).Values.Select(c => c.Entity)
            .Concat(RootsOf(context.Name, index)).Where(e => KeepsCopies(e, index, context.Name)))
        {
            Collect(entity.Members);
        }

        if (RefOnly || copies.Count == 0)
        {
            return null;
        }

        var sb = new StringBuilder("""
            /// <summary>
            /// Copies of value objects. Every aggregate root here, and every child entity, keeps its own: a value is
            /// stored as part of the entity that holds it, so no two may hold the same object.
            /// </summary>
            internal static class ValueCopies
            {
                /// <summary>What an entity that holds <paramref name="held"/> keeps when it is given a value: that, if it is the same, or a copy.</summary>
                [return: NotNullIfNotNull(nameof(given))]
                internal static T? Keep<T>(T? held, T? given, Func<T, T> copy) where T : class
                    => given is null ? null : given.Equals(held) ? held : copy(given);

                /// <summary>The list that replaces <paramref name="held"/>: its items as far as the two begin alike, then copies.</summary>
                [return: NotNullIfNotNull(nameof(given))]
                internal static List<T>? KeepAll<T>(List<T>? held, IReadOnlyList<T>? given, Func<T, T> copy) where T : class
                {
                    if (given is null)
                    {
                        return null;
                    }

                    var same = 0;
                    while (same < given.Count && same < held?.Count && given[same].Equals(held[same]))
                    {
                        same++;
                    }

                    var kept = new List<T>(given.Count);
                    for (var i = 0; i < given.Count; i++)
                    {
                        kept.Add(i < same ? held![i] : copy(given[i]));
                    }

                    return kept;
                }

            """.ReplaceLineEndings("\n"));
        foreach (var copy in copies.Values)
        {
            sb.Append('\n').Append(copy);
        }

        sb.Append("}\n");
        return new EmittedFile(
            PathFor(emit, context.Name, KindFolder.ValueObjects, $"{ValueCopies}.cs"),
            Assemble(emit, context.Name, sb.ToString(), usesLinq: false, ["System", "System.Diagnostics.CodeAnalysis"]));

        void Collect(IReadOnlyList<Member> members)
        {
            var names = members.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
            foreach (Member member in members.Where(m => !MemberAnalysis.IsDerived(m, names) && IsCopied(m.Type, index, context.Name)))
            {
                TypeRef value = member.Type.Element ?? member.Type;
                var type = typeMapper.Map(value with { IsOptional = false });
                if (copies.ContainsKey(type) || !index.TryGetDeclIn(context.Name, value.Name, out TypeDecl decl) || decl is not ValueObjectDecl valueObject)
                {
                    continue;
                }

                var inner = valueObject.Members.Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
                IEnumerable<string> arguments = valueObject.Members.Where(m => !MemberAnalysis.IsDerived(m, inner)).Select(m =>
                {
                    var property = "value." + CSharpNaming.ToPascalCase(m.Name);
                    return $"{CSharpNaming.ToCamelCase(m.Name)}: "
                        + (IsCopied(m.Type, index, context.Name) ? KeptValue(m.Type, "null", property, index, context.Name) : property);
                });
                copies[type] = $"{Indent}internal static {type} Copy({type} value)\n{Indent}{Indent}=> new({string.Join(", ", arguments)});\n";
                Collect(valueObject.Members);
            }
        }
    }

    /// <summary>
    /// A transition that replaces a collection of an entity for which <see cref="KeepsCopies"/> is true:
    /// with a copy, as the constructor takes one, so the caller's own list cannot change it afterwards. EF
    /// Core takes the rows of a replaced list of values out of the list itself, so that copy has to be a list
    /// that can change: the backing field's.
    /// </summary>
    private static void WriteCollectionTransition(
        StringBuilder sb, Member member, string value, CSharpTypeMapper typeMapper, ModelIndex index, string? context)
    {
        var given = CSharpNaming.ToCamelCase(member.Name) + "__";
        var copy = new StringBuilder();
        var target = CSharpNaming.ToPascalCase(member.Name);
        if (IsValueObjectList(member.Type, index, context))
        {
            target = BackingFieldName(member.Name);
            copy.Append(KeptValue(member.Type, target, given, index, context));
        }
        else
        {
            AppendCopyExpression(copy, member.Type, given, typeMapper);
        }

        WriteLine(sb, 2, "{");
        WriteLine(sb, 3, $"{typeMapper.Map(member.Type)} {given} = {value};");
        WriteLine(sb, 3, $"{target} = {copy};");
        WriteLine(sb, 2, "}");
    }

    /// <summary>
    /// A statement that changes a child entity, in the place it is written among the command's changes. One
    /// is added unless its id is in the list already, or found by its id, and its own command then run.
    /// </summary>
    private void WriteChildStatement(
        StringBuilder sb, EntityDecl entity, ChildStmt stmt, CSharpExpressionTranslator translator, ModelIndex index)
    {
        EntityDecl child = index.ChildIn(translator.Context, entity, stmt.Field)!.Entity;
        IReadOnlyList<Param> parameters = stmt is ChildAdd add
            ? child.Factories.First(f => f.Name == add.FactoryName).Parameters
            : child.Commands.First(c => c.Name == ((ChildCall)stmt).CommandName).Parameters;
        var list = BackingFieldName(stmt.Field);
        IEnumerable<string> args = parameters.Select(p =>
        {
            var value = stmt.Args.FirstOrDefault(a => a.Field == p.Name)?.Value;
            var expectedEnum = index.Classify(translator.Context, p.Type.Name) == TypeKind.Enum ? p.Type.Name : null;
            return $"{CSharpNaming.ToCamelCase(p.Name)}: "
                + (value is null ? "null" : translator.TranslateTopLevel(value, CSharpExpressionTranslator.NameMode.Property, expectedEnum));
        });
        var rule = (stmt.Message ?? (stmt is ChildAdd ? $"a {child.Name} with that id is there already" : $"no {child.Name} has that id"))
            .Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal);
        var refusal = $"throw new DomainInvariantViolationException(type: nameof({entity.Name}), rule: \"{rule}\")";

        // A scope of its own, so two statements do not share the local's name.
        WriteLine(sb, 2, "{");
        if (stmt is ChildAdd made)
        {
            // Qualified when a property of the owner has the child's name, since C# would read the property.
            var type = entity.Members.Any(m => CSharpNaming.ToPascalCase(m.Name) == child.Name)
                ? "global::" + _options.RemapNamespace(index.NamespaceOfTypeIn(translator.Context!, child.Name) ?? translator.Context!) + "." + child.Name
                : child.Name;
            WriteLine(sb, 3, $"var child__ = {type}.{CSharpNaming.ToPascalCase(made.FactoryName)}({string.Join(", ", args)});");
            WriteLine(sb, 3, $"if ({list}.Exists(held__ => held__.Id == child__.Id))");
            WriteLine(sb, 3, "{");
            WriteLine(sb, 4, refusal + ";");
            WriteLine(sb, 3, "}");
            sb.Append('\n');
            WriteLine(sb, 3, $"{list}.Add(child__);");
        }
        else
        {
            var call = (ChildCall)stmt;
            WriteLine(sb, 3, $"var childId__ = {translator.TranslateTopLevel(call.Id, CSharpExpressionTranslator.NameMode.Property)};");
            WriteLine(sb, 3, $"var child__ = {list}.Find(held__ => held__.Id == childId__)");
            WriteLine(sb, 4, $"?? {refusal};");
            WriteLine(sb, 3, $"child__.{CSharpNaming.ToPascalCase(call.CommandName)}({string.Join(", ", args.Prepend(ChildKeyField))});");
        }

        WriteLine(sb, 2, "}");
    }

    /// <summary>Puts <paramref name="body"/> in a <c>try</c> that leaves the entity as it was when anything in it throws.</summary>
    private static void WriteUndoneWhenRefused(StringBuilder sb, string body)
    {
        WriteLine(sb, 2, "var undo__ = Remember();");
        WriteLine(sb, 2, "try");
        WriteLine(sb, 2, "{");
        foreach (var line in body.Trim('\n').Split('\n'))
        {
            sb.Append(line.Length == 0 ? "" : Indent).Append(line).Append('\n');
        }

        WriteLine(sb, 2, "}");
        WriteLine(sb, 2, "catch");
        WriteLine(sb, 2, "{");
        WriteLine(sb, 3, "undo__();");
        WriteLine(sb, 3, "throw;");
        WriteLine(sb, 2, "}");
    }
}
