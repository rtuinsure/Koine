using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The repository + unit-of-work slice of the EF Core Infrastructure layer (issue #128): concrete
/// realizations of the <c>I&lt;Root&gt;Repository</c> and per-context <c>IUnitOfWork</c> contracts the
/// Domain layer already emits, backed by the generated <c>&lt;Context&gt;DbContext</c>. Declarative
/// finders become convention-based EF Core queries (equality on each parameter that matches a root
/// property); a versioned aggregate's save maps EF's optimistic-concurrency failure to the
/// already-emitted <c>ConcurrencyConflictException</c>.
/// </summary>
public sealed partial class CSharpEmitter
{
    /// <summary>The EF Core namespace the finder queries (<c>ToListAsync</c>/<c>FirstOrDefaultAsync</c>) need.</summary>
    private static readonly string[] RepositoryQueryUsings = { "Microsoft.EntityFrameworkCore" };

    /// <summary>The EF Core + runtime namespaces the concurrency-aware unit of work needs.</summary>
    private static readonly string[] VersionedUnitOfWorkUsings = { "Microsoft.EntityFrameworkCore", RuntimeNamespace };

    // ----------------------------------------------------------------------
    // Repository
    // ----------------------------------------------------------------------

    /// <summary>
    /// Emits <c>&lt;Root&gt;Repository : I&lt;Root&gt;Repository</c> over the context's
    /// <c>DbContext</c>: <c>GetByIdAsync</c> via <c>FindAsync</c>, the configured add/update/remove
    /// (<c>RepositoryDecl.Operations</c>, default add/update/remove), and each <c>FinderDecl</c> as a
    /// convention-based query. The <c>Update</c>/<c>Remove</c> of a versioned root flow EF's row
    /// version through, so a stale save surfaces as a concurrency conflict at <c>SaveChangesAsync</c>.
    /// </summary>
    private EmittedFile EmitRepositoryImpl(EmitContext emit, string context, AggregateDecl agg, CSharpTypeMapper typeMapper)
    {
        EntityDecl root = agg.RootEntity()!;
        var rootName = root.Name;
        var idType = root.IdentityName;
        var iface = $"I{rootName}Repository";
        var className = $"{rootName}Repository";
        var dbContext = context + "DbContext";
        var set = Pluralize(rootName);
        IReadOnlyList<string> ops = agg.Repository?.Operations ?? DefaultRepositoryOps;
        IReadOnlyList<FinderDecl> finders = agg.Repository?.Finders ?? Array.Empty<FinderDecl>();

        var rootProps = new HashSet<string>(
            root.Members.Select(m => CSharpNaming.ToPascalCase(m.Name)), StringComparer.Ordinal) { "Id" };

        var sb = new StringBuilder();
        WriteXmlDoc(sb, $"EF Core repository for the {rootName} aggregate root.", "");
        sb.Append("public sealed class ").Append(className).Append(" : ").Append(iface).Append("\n{\n");
        sb.Append(Indent).Append("private readonly ").Append(dbContext).Append(" _context;\n\n");
        sb.Append(Indent).Append("public ").Append(className).Append('(').Append(dbContext).Append(" context)\n");
        sb.Append(Indent).Append(Indent).Append("=> _context = context;\n");

        if (ops.Contains("getById"))
        {
            sb.Append('\n');
            sb.Append(Indent).Append("public async Task<").Append(rootName).Append("?> GetByIdAsync(")
              .Append(idType).Append(" id, CancellationToken ct = default)\n");
            sb.Append(Indent).Append(Indent).Append("=> await _context.").Append(set).Append(".FindAsync(new object?[] { id }, ct);\n");
        }

        if (ops.Contains("add"))
        {
            sb.Append('\n');
            sb.Append(Indent).Append("public async Task AddAsync(").Append(rootName).Append(" aggregate, CancellationToken ct = default)\n");
            sb.Append(Indent).Append(Indent).Append("=> await _context.").Append(set).Append(".AddAsync(aggregate, ct);\n");
        }

        if (ops.Contains("update"))
        {
            WriteSyncMutation(sb, set, "UpdateAsync", "Update", rootName);
        }

        if (ops.Contains("remove"))
        {
            WriteSyncMutation(sb, set, "RemoveAsync", "Remove", rootName);
        }

        foreach (FinderDecl finder in finders)
        {
            WriteFinderImpl(sb, set, rootName, finder, rootProps, typeMapper);
        }

        sb.Append("}\n");

        var body = sb.ToString();
        // Finder queries pull in EF's async LINQ operators; CRUD-only repositories need no EF using
        // (Find/Add/Update/Remove are DbSet instance methods). System.Linq follows the `.Where(` scan.
        var requiredUsings = finders.Count > 0 ? RepositoryQueryUsings : Array.Empty<string>();
        return new EmittedFile(
            PathFor(emit, context, KindFolder.Infrastructure, $"{className}.cs"),
            Assemble(emit, LayerNs(context, KindFolder.Infrastructure), body, usesLinq: body.Contains(".Where(", StringComparison.Ordinal), requiredUsings));
    }

    /// <summary>Writes a synchronous mutating op (<c>Update</c>/<c>Remove</c>) returning a completed task.</summary>
    private static void WriteSyncMutation(StringBuilder sb, string set, string method, string dbSetCall, string rootName)
    {
        sb.Append('\n');
        sb.Append(Indent).Append("public Task ").Append(method).Append('(').Append(rootName).Append(" aggregate, CancellationToken ct = default)\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("_context.").Append(set).Append('.').Append(dbSetCall).Append("(aggregate);\n");
        sb.Append(Indent).Append(Indent).Append("return Task.CompletedTask;\n");
        sb.Append(Indent).Append("}\n");
    }

    /// <summary>
    /// Writes a declarative finder as a convention-based EF Core query: each parameter that matches a
    /// root property (by PascalCase name) becomes an equality filter; a list finder returns
    /// <c>ToListAsync</c>, a single finder <c>FirstOrDefaultAsync</c>. A parameter with no matching
    /// property is left in the signature for the developer to wire up (the generated query ignores it).
    /// </summary>
    private void WriteFinderImpl(StringBuilder sb, string set, string rootName, FinderDecl finder, ISet<string> rootProps, CSharpTypeMapper typeMapper)
    {
        var isList = finder.ResultType.Name == ModelIndex.ListTypeName;
        var method = CSharpNaming.ToPascalCase(finder.Name) + "Async";
        var paramList = string.Join(", ", finder.Parameters.Select(p =>
            $"{typeMapper.Map(p.Type)} {CSharpNaming.ToCamelCase(p.Name)}"));
        if (paramList.Length > 0)
        {
            paramList += ", ";
        }

        var predicate = string.Join(" && ", finder.Parameters
            .Where(p => rootProps.Contains(CSharpNaming.ToPascalCase(p.Name)))
            .Select(p => $"x.{CSharpNaming.ToPascalCase(p.Name)} == {CSharpNaming.ToCamelCase(p.Name)}"));

        sb.Append('\n');
        if (isList)
        {
            sb.Append(Indent).Append("public async Task<IReadOnlyList<").Append(rootName).Append(">> ")
              .Append(method).Append('(').Append(paramList).Append("CancellationToken ct = default)\n");
            sb.Append(Indent).Append(Indent).Append("=> await _context.").Append(set);
            if (predicate.Length > 0)
            {
                sb.Append(".Where(x => ").Append(predicate).Append(')');
            }

            sb.Append(".ToListAsync(ct);\n");
        }
        else
        {
            sb.Append(Indent).Append("public Task<").Append(rootName).Append("?> ")
              .Append(method).Append('(').Append(paramList).Append("CancellationToken ct = default)\n");
            sb.Append(Indent).Append(Indent).Append("=> _context.").Append(set).Append(".FirstOrDefaultAsync(");
            if (predicate.Length > 0)
            {
                sb.Append("x => ").Append(predicate).Append(", ");
            }

            sb.Append("ct);\n");
        }
    }

    // ----------------------------------------------------------------------
    // Unit of work
    // ----------------------------------------------------------------------

    /// <summary>
    /// Emits <c>UnitOfWork : IUnitOfWork</c> over the context's <c>DbContext</c>: one repository
    /// property per aggregate (declaration order, pluralized like the contract) plus
    /// <c>SaveChangesAsync</c>. When the context has a versioned aggregate, a stale write is caught and
    /// rethrown as the runtime <c>ConcurrencyConflictException</c>. A save that throws for any reason
    /// discards the context's tracked changes first (see <see cref="WriteUnitOfWorkSave"/>).
    /// </summary>
    private EmittedFile EmitUnitOfWorkImpl(EmitContext emit, string context, IReadOnlyList<AggregateDecl> aggregates, bool publishesEvents)
    {
        var dbContext = context + "DbContext";
        var hasVersioned = aggregates.Any(a => a.IsVersioned);

        var sb = new StringBuilder();
        WriteXmlDoc(sb, $"EF Core unit of work over the {dbContext}.", "");
        sb.Append("public sealed class UnitOfWork : IUnitOfWork\n{\n");
        sb.Append(Indent).Append("private readonly ").Append(dbContext).Append(" _context;\n");
        if (publishesEvents)
        {
            // Integration events enqueued before the save are written to the outbox in the SAME
            // SaveChangesAsync as the aggregate change, so an event is never lost on commit.
            sb.Append(Indent).Append("private readonly List<IIntegrationEvent> _outbox = new();\n");
        }

        // The command this unit of work is serving, once one has begun (ADR 0036).
        sb.Append(Indent).Append("private string? _command;\n");

        sb.Append('\n');

        // Constructor: the DbContext plus a repository per aggregate (injected, so a test can swap them).
        sb.Append(Indent).Append("public UnitOfWork(").Append(dbContext).Append(" context");
        foreach (AggregateDecl agg in aggregates)
        {
            var prop = Pluralize(agg.RootName);
            sb.Append(", I").Append(agg.RootName).Append("Repository ").Append(CSharpNaming.ToCamelCase(prop));
        }

        sb.Append(")\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("_context = context;\n");
        foreach (AggregateDecl agg in aggregates)
        {
            var prop = Pluralize(agg.RootName);
            sb.Append(Indent).Append(Indent).Append(prop).Append(" = ").Append(CSharpNaming.ToCamelCase(prop)).Append(";\n");
        }

        sb.Append(Indent).Append("}\n\n");

        foreach (AggregateDecl agg in aggregates)
        {
            sb.Append(Indent).Append("public I").Append(agg.RootName).Append("Repository ")
              .Append(Pluralize(agg.RootName)).Append(" { get; }\n");
        }

        sb.Append('\n');

        // Outbox enqueue seam: integration events queued here are flushed inside SaveChangesAsync.
        if (publishesEvents)
        {
            sb.Append(Indent).Append("public void Enqueue(IIntegrationEvent integrationEvent)\n");
            sb.Append(Indent).Append(Indent).Append("=> _outbox.Add(integrationEvent);\n\n");
        }

        // One unit of work per scope (ADR 0036): the DbContext behind this class is shared by every
        // command in the scope, so whatever one command left tracked (a change it was refused after
        // making, say) would be written by the next command's save. Refuse the second command instead.
        sb.Append(Indent).Append("public void BeginCommand(string command)\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("if (_command is not null)\n");
        sb.Append(Indent).Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("throw new System.InvalidOperationException(\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append(Indent)
          .Append("$\"This unit of work already served '{_command}', so it cannot serve '{command}'. \" +\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append(Indent)
          .Append("\"A unit of work serves one command: create a new scope for each command.\");\n");
        sb.Append(Indent).Append(Indent).Append("}\n\n");
        sb.Append(Indent).Append(Indent).Append("_command = command;\n");
        sb.Append(Indent).Append("}\n\n");

        WriteUnitOfWorkSave(sb, hasVersioned, publishesEvents);

        sb.Append("}\n");

        var requiredUsings = (hasVersioned, publishesEvents) switch
        {
            (true, _) => VersionedUnitOfWorkUsings, // EF Core + Koine.Runtime (ConcurrencyConflictException)
            // A publishing-but-unversioned UoW references IIntegrationEvent — a runtime marker the
            // using-collector already maps to Koine.Runtime — so no explicit using is needed.
            _ => Array.Empty<string>(),
        };
        return new EmittedFile(
            PathFor(emit, context, KindFolder.Infrastructure, "UnitOfWork.cs"),
            Assemble(emit, LayerNs(context, KindFolder.Infrastructure), sb.ToString(), usesLinq: false,
                requiredUsings.Concat(ModuleRepositoryUsings(emit, context, aggregates))));
    }

    /// <summary>
    /// Writes <c>SaveChangesAsync</c> across two independent axes: a publishing context first flushes
    /// its pending integration events to the outbox (so they persist in the same transaction), and a
    /// versioned context maps EF Core's <c>DbUpdateConcurrencyException</c> to the runtime
    /// <c>ConcurrencyConflictException</c>.
    /// <para>Every shape wraps that in one catch-all that discards the context's tracked changes and
    /// rethrows. A failed EF Core save leaves its entities tracked (and its outbox rows added), so
    /// without the discard a LATER save in the same scope — an unrelated command sharing the scoped
    /// <c>DbContext</c> — would write the failed command's aggregate change and outbox rows even though
    /// that command's caller was told it failed. The catch is bare so cancellation is covered too. The
    /// price is that a failed save cannot be retried by saving again (there is nothing left to write):
    /// the command has to be run again.</para>
    /// <para>The concurrency mapping sits INSIDE the catch-all, so it reads the conflicting entry
    /// (and its database values) before the change tracker is cleared, and the
    /// <c>ConcurrencyConflictException</c> it throws — or a failure of its own database read — still
    /// passes through the discard.</para>
    /// </summary>
    private static void WriteUnitOfWorkSave(StringBuilder sb, bool hasVersioned, bool publishesEvents)
    {
        var body = Indent + Indent + Indent;

        sb.Append(Indent).Append("public async Task<int> SaveChangesAsync(CancellationToken ct = default)\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("try\n");
        sb.Append(Indent).Append(Indent).Append("{\n");

        if (publishesEvents)
        {
            // Inside the try: serializing an event can throw part-way through the loop, and the rows
            // already added must then be discarded with everything else.
            sb.Append(body).Append("foreach (var integrationEvent in _outbox)\n");
            sb.Append(body).Append("{\n");
            sb.Append(body).Append(Indent).Append("_context.Set<OutboxMessage>().Add(OutboxMessage.From(integrationEvent));\n");
            sb.Append(body).Append("}\n\n");
            sb.Append(body).Append("_outbox.Clear();\n\n");
        }

        if (hasVersioned)
        {
            sb.Append(body).Append("try\n");
            sb.Append(body).Append("{\n");
            sb.Append(body).Append(Indent).Append("return await _context.SaveChangesAsync(ct);\n");
            sb.Append(body).Append("}\n");
            sb.Append(body).Append("catch (DbUpdateConcurrencyException ex)\n");
            sb.Append(body).Append("{\n");
            sb.Append(body).Append(Indent).Append("var entry = ex.Entries[0];\n");
            sb.Append(body).Append(Indent).Append("var expected = (int)(entry.Property(\"Version\").CurrentValue ?? 0);\n");
            sb.Append(body).Append(Indent).Append("var databaseValues = await entry.GetDatabaseValuesAsync(ct);\n");
            sb.Append(body).Append(Indent).Append("var actual = databaseValues is null ? 0 : (int)(databaseValues[\"Version\"] ?? 0);\n");
            sb.Append(body).Append(Indent).Append("throw new ConcurrencyConflictException(entry.Metadata.DisplayName(), expected, actual);\n");
            sb.Append(body).Append("}\n");
        }
        else
        {
            sb.Append(body).Append("return await _context.SaveChangesAsync(ct);\n");
        }

        sb.Append(Indent).Append(Indent).Append("}\n");
        sb.Append(Indent).Append(Indent).Append("catch\n");
        sb.Append(Indent).Append(Indent).Append("{\n");
        sb.Append(body).Append("// A failed or cancelled save must not leave this unit of work's changes tracked: a later\n");
        sb.Append(body).Append("// save in the same scope would write them. Run the command again, in a new scope, to retry.\n");
        if (publishesEvents)
        {
            sb.Append(body).Append("_outbox.Clear();\n");
        }

        sb.Append(body).Append("_context.ChangeTracker.Clear();\n");
        sb.Append(body).Append("throw;\n");
        sb.Append(Indent).Append(Indent).Append("}\n");
        sb.Append(Indent).Append("}\n");
    }
}
