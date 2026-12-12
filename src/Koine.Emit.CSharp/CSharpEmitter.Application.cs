using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The opt-in <b>Application layer</b> slice of <see cref="CSharpEmitter"/> (issue #129): concrete
/// implementations behind the application contracts the core emitter already produces. For each
/// aggregate <b>command</b> and <b>factory</b> it emits a request record, a handler that loads the
/// aggregate via its <c>IUnitOfWork</c> repository property, invokes the behavior and commits via
/// <c>SaveChangesAsync</c>, and a FluentValidation validator derived from invariants; for each query
/// a concrete <c>IQueryHandler</c>; for each service an <c>I&lt;Service&gt;</c> implementation; and an
/// <c>Add&lt;Context&gt;Application</c> DI extension wiring them all.
///
/// <para>Everything here is gated on <see cref="CSharpEmitterOptions.EmitApplication"/>, so the layer
/// is absent (and the rest of the C# output byte-identical) when off. MediatR / FluentValidation /
/// Microsoft.Extensions.DependencyInjection are referenced only from this file — never from
/// <c>Ast/</c>. An <c>I&lt;Service&gt;</c> method delegates to the handler of the behavior its use
/// case is bound to (<c>usecase X(...) = Root[id].command(...)</c>); an unbound use case gets a request
/// and a handler contract of its own, which the model's author implements, and delegates to that.</para>
/// </summary>
public sealed partial class CSharpEmitter
{
    private static readonly string[] FluentValidationUsing = { "FluentValidation" };
    private static readonly string[] DependencyInjectionUsing = { "Microsoft.Extensions.DependencyInjection" };

    /// <summary>One registrable application component, accumulated while emitting a context's layer.</summary>
    private readonly record struct AppRegistration(string Kind, string Service, string Implementation);

    /// <summary>
    /// Emits the whole Application layer for one context (issue #129): command/factory handlers +
    /// request records + validators, query handlers, the <c>I&lt;Service&gt;</c> implementations, and
    /// the DI extension. A no-op for a context with nothing to wire.
    /// </summary>
    private void EmitApplicationLayer(
        EmitContext emit,
        List<EmittedFile> files,
        ContextNode ctx,
        ModelIndex index,
        CSharpTypeMapper typeMapper,
        IReadOnlyDictionary<string, string> enumMemberToType)
    {
        var ns = ctx.Name;
        var registrations = new List<AppRegistration>();

        // Aggregates whose root is an entity expose a repository (the IUnitOfWork property), so only
        // those can be orchestrated. Declaration order keeps emission deterministic.
        var aggregates = ctx.Types.OfType<AggregateDecl>()
            .Where(a => a.RootEntity() is not null)
            .ToList();

        foreach (AggregateDecl agg in aggregates)
        {
            EntityDecl root = agg.RootEntity()!;
            IReadOnlyList<string> repoOps = agg.Repository?.Operations ?? DefaultRepositoryOps;
            var plural = Pluralize(root.Name);

            // Commands need a load (getById); factories need an add. Skip a behavior whose required
            // repository operation is not exposed — it cannot be wired.
            if (repoOps.Contains("getById"))
            {
                foreach (CommandDecl cmd in root.Commands)
                {
                    EmitCommandHandler(emit, files, registrations, ns, root, plural, cmd, index, typeMapper, enumMemberToType, ctx);
                }
            }

            if (repoOps.Contains("add"))
            {
                foreach (FactoryDecl factory in root.Factories)
                {
                    EmitFactoryHandler(emit, files, registrations, ns, root, plural, factory, index, typeMapper, enumMemberToType);
                }
            }
        }

        // Query handlers (one per query object), projecting via the emitted read-model mapper.
        foreach (QueryDecl query in ctx.Types.OfType<QueryDecl>())
        {
            EmitQueryHandler(emit, files, registrations, ns, query, ctx, index);
        }

        // I<Service> implementations (one per service with use cases). An unbound use case gets a
        // request and a handler contract of its own, named after the use case; the names this context
        // has already generated or declared are collected first so that such a name is never reused.
        var applicationFolder = PathFor(emit, ns, KindFolder.Application, "_.cs")[..^"_.cs".Length];
        var takenNames = files
            .Where(f => f.RelativePath.StartsWith(applicationFolder, StringComparison.Ordinal))
            .Select(f => Path.GetFileNameWithoutExtension(f.RelativePath))
            .Concat(DeclaredTypeNames(ctx.Types))
            // The domain layer's own types for services and policies share this namespace.
            .Concat(ctx.Services.SelectMany(s => new[] { s.Name, "I" + s.Name, s.Name + "Application" }))
            .Concat(ctx.Policies.SelectMany(p => new[] { CSharpNaming.ToPascalCase(p.Name) + "Policy", "I" + CSharpNaming.ToPascalCase(p.Name) + "Policy" }))
            .ToHashSet(StringComparer.Ordinal);
        foreach (ServiceDecl svc in ctx.Services.Where(s => s.UseCases.Count > 0))
        {
            EmitApplicationServiceImpl(emit, files, registrations, ns, svc, typeMapper, ctx, index, enumMemberToType, takenNames);
        }

        // The hand-written handlers of this context's unbound use cases, named in one options object the
        // registration method requires (plain mode; MediatR finds its handlers by scanning).
        if (registrations.Any(r => r.Kind is "seam"))
        {
            files.Add(EmitUseCaseHandlerOptions(emit, ns, registrations.Where(r => r.Kind is "seam").ToList()));
        }

        // Whether anything in THIS context actually records domain events. The dispatch machinery —
        // the accumulator field/registration and the behavior's drain loop — must be gated on this,
        // not on the option alone: the runtime contracts are only emitted for a model that has
        // events, so referencing them from a context with none would not compile (#1721).
        var dispatchesEvents = _options.DispatchEvents
            && aggregates.Any(a => EmitsEvents(a.RootEntity()!));

        // MediatR pipeline behaviors (validation + transaction), emitted once per context when the
        // MediatR sub-mode is on and there is at least one request handler to wrap.
        var hasRequestHandlers = registrations.Any(r => r.Kind is "handler");
        if (_options.ApplicationMediatr && hasRequestHandlers)
        {
            files.Add(EmitValidationBehavior(emit, ns));
            files.Add(EmitTransactionBehavior(emit, ns, aggregates.Count > 0, dispatchesEvents));
        }

        if (registrations.Count > 0)
        {
            files.Add(EmitDiExtension(emit, ns, registrations, dispatchesEvents, hasRequestHandlers));
        }
    }

    // ----------------------------------------------------------------------
    // Command / factory handlers + request records
    // ----------------------------------------------------------------------

    private void EmitCommandHandler(
        EmitContext emit,
        List<EmittedFile> files,
        List<AppRegistration> registrations,
        string ns,
        EntityDecl root,
        string plural,
        CommandDecl cmd,
        ModelIndex index,
        CSharpTypeMapper typeMapper,
        IReadOnlyDictionary<string, string> enumMemberToType,
        ContextNode ctx)
    {
        var behavior = root.Name + CSharpNaming.ToPascalCase(cmd.Name);
        var requestType = behavior + "Request";
        var handlerType = behavior + "Handler";
        var method = CSharpNaming.ToPascalCase(cmd.Name);
        // The C# type the command returns in plain mode (null = void/Task). In MediatR mode a void
        // command becomes a Unit-returning request so it always uses the two-arg IRequestHandler<,>.
        // Computed by the helper a bound use case also consults, so the two can never disagree.
        CommandHandlerShape shape = ShapeOfCommandHandler(root, cmd, ctx, typeMapper);
        var plainResult = shape.PlainResult;

        // W1 (make the Application layer adoptable). Two options shape the handler:
        //   --app-handler-result aggregate  → a void command's handler returns the loaded, mutated
        //                                      aggregate root (a caller uses it without re-loading).
        //   --app-not-found nullable        → a missing aggregate yields null (mapped to a 404) instead
        //                                      of throwing; the result type becomes nullable.
        // A command that declares its own return type keeps it. `baseResult` is the non-nullable value
        // the handler produces (null ⇒ void): a void command is promoted to return the aggregate when
        // aggregate-return is requested OR the nullable policy needs a value to return. `effectiveResult`
        // is the declared result type (nullable under the nullable policy). Defaults keep it null for a
        // void command, so the emitted handler stays byte-identical to today.
        var nullableNotFound = _options.NotFound == CSharpNotFound.Nullable && !shape.NullIsAResult;
        var resultNotFound = _options.NotFound == CSharpNotFound.Result;
        // readModel projects the mutated aggregate to a read model (via the emitted To<RM>() mapper),
        // falling back to the aggregate when the root has no read model.
        var readModelName = shape.ReadModelName;
        // A void command is promoted to return a value when aggregate/readModel is requested OR a
        // not-found policy needs a value to return: the read model (readModel with one) else the aggregate.
        var baseResult = shape.BaseResult;
        var returnsValue = plainResult is null && baseResult is not null;
        var effectiveResult = shape.EffectiveResult;

        // The success value a promoted void command returns: a To<RM>() projection under readModel, else
        // the aggregate itself.
        var successExpr = readModelName is not null ? $"aggregate.To{readModelName}()" : "aggregate";

        // Under the `result` policy the handler wraps its success value in Result<T>.Ok(...) and yields
        // Result<T>.NotFound() on a miss (no nullable reference, no exception).
        string Ok(string expr) => resultNotFound ? $"Result<{baseResult}>.Ok({expr})" : expr;

        // Request: the aggregate identity to load, then the command's parameters. CommandIdProperty
        // (#1748) picks a non-colliding name when a command parameter is itself named `id`, and the
        // api layer's route-token binding calls the same helper so the two can never disagree.
        var idProp = CSharpNaming.CommandIdProperty(cmd);

        var fields = new List<(string Type, string Prop)> { (root.IdentityName, idProp) };
        fields.AddRange(cmd.Parameters.Select(p => (typeMapper.Map(p.Type), CSharpNaming.ToPascalCase(p.Name))));
        var args = string.Join(", ", cmd.Parameters.Select(p => "request." + CSharpNaming.ToPascalCase(p.Name)));

        files.Add(EmitRequestRecord(emit, ns, requestType, fields, effectiveResult));

        var dispatches = DispatchesInHandler(root);
        // R19 — the root records published integration events; this handler is what hands them to the
        // unit of work's outbox seam. Gated on the ROOT publishing (not merely on the context doing so),
        // because only a publishing root has the IntegrationEvents/ClearIntegrationEvents members.
        var relaysPublished = PublishesEvents(root);

        var sb = new StringBuilder();
        WriteHandlerHeader(sb, handlerType, requestType, effectiveResult,
            cmd.Doc ?? $"Handles {requestType} by invoking {root.Name}.{method}{CommitClause()}",
            dispatches);

        sb.Append(Indent).Append(HandlerSignature(requestType, effectiveResult)).Append('\n');
        sb.Append(Indent).Append("{\n");
        WriteBeginCommand(sb, handlerType);
        sb.Append(Indent).Append(Indent).Append("var aggregate = await _unitOfWork.").Append(plural)
          .Append(".GetByIdAsync(request.").Append(idProp).Append(", ").Append(CtArg()).Append(")");
        if (nullableNotFound || resultNotFound)
        {
            // Missing aggregate ⇒ return the miss (null, or Result<T>.NotFound()) — the caller maps it to
            // a 404 — instead of throwing.
            var miss = resultNotFound ? $"Result<{baseResult}>.NotFound()" : "null";
            sb.Append(";\n");
            sb.Append(Indent).Append(Indent).Append("if (aggregate is null)\n");
            sb.Append(Indent).Append(Indent).Append("{\n");
            sb.Append(Indent).Append(Indent).Append(Indent).Append("return ").Append(miss).Append(";\n");
            sb.Append(Indent).Append(Indent).Append("}\n\n");
        }
        else
        {
            sb.Append("\n");
            sb.Append(Indent).Append(Indent).Append(Indent)
              .Append("?? ").Append(ThrowNotFound(index, ContextOf(ns), root, $"request.{idProp}")).Append(";\n");
        }

        if (plainResult is not null)
        {
            sb.Append(Indent).Append(Indent).Append("var result = aggregate.").Append(method).Append('(').Append(args).Append(");\n");
            WritePublishRelay(sb, relaysPublished);
            WriteCommit(sb);
            WriteDispatchEvents(sb, dispatches);
            sb.Append(Indent).Append(Indent).Append("return ").Append(Ok("result")).Append(";\n");
        }
        else if (returnsValue)
        {
            sb.Append(Indent).Append(Indent).Append("aggregate.").Append(method).Append('(').Append(args).Append(");\n");
            WritePublishRelay(sb, relaysPublished);
            WriteCommit(sb);
            WriteDispatchEvents(sb, dispatches);
            sb.Append(Indent).Append(Indent).Append("return ").Append(Ok(successExpr)).Append(";\n");
        }
        else
        {
            sb.Append(Indent).Append(Indent).Append("aggregate.").Append(method).Append('(').Append(args).Append(");\n");
            WritePublishRelay(sb, relaysPublished);
            WriteCommit(sb);
            WriteDispatchEvents(sb, dispatches);
            WriteVoidReturn(sb);
        }

        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");

        files.Add(new EmittedFile(PathFor(emit, ns, KindFolder.Application, $"{handlerType}.cs"),
            Assemble(emit, LayerNs(ns, KindFolder.Application), sb.ToString(), usesLinq: false)));

        registrations.Add(new AppRegistration("handler", MediatrHandlerService(requestType, effectiveResult), handlerType));
        EmitValidator(emit, files, registrations, ns, requestType, cmd.Parameters, cmd.Body, index, enumMemberToType);
    }

    private void EmitFactoryHandler(
        EmitContext emit,
        List<EmittedFile> files,
        List<AppRegistration> registrations,
        string ns,
        EntityDecl root,
        string plural,
        FactoryDecl factory,
        ModelIndex index,
        CSharpTypeMapper typeMapper,
        IReadOnlyDictionary<string, string> enumMemberToType)
    {
        var behavior = root.Name + CSharpNaming.ToPascalCase(factory.Name);
        var requestType = behavior + "Request";
        var handlerType = behavior + "Handler";
        var method = CSharpNaming.ToPascalCase(factory.Name);

        var fields = factory.Parameters.Select(p => (typeMapper.Map(p.Type), CSharpNaming.ToPascalCase(p.Name))).ToList();
        var args = string.Join(", ", factory.Parameters.Select(p => "request." + CSharpNaming.ToPascalCase(p.Name)));

        files.Add(EmitRequestRecord(emit, ns, requestType, fields, root.Name));

        var dispatches = DispatchesInHandler(root);

        var sb = new StringBuilder();
        WriteHandlerHeader(sb, handlerType, requestType, root.Name,
            factory.Doc ?? $"Handles {requestType} by creating a {root.Name} via {root.Name}.{method}{CommitClause()}",
            dispatches);

        sb.Append(Indent).Append(HandlerSignature(requestType, root.Name)).Append('\n');
        sb.Append(Indent).Append("{\n");
        WriteBeginCommand(sb, handlerType);
        sb.Append(Indent).Append(Indent).Append("var aggregate = ").Append(root.Name).Append('.').Append(method)
          .Append('(').Append(args).Append(");\n");
        sb.Append(Indent).Append(Indent).Append("await _unitOfWork.").Append(plural)
          .Append(".AddAsync(aggregate, ").Append(CtArg()).Append(");\n");
        WriteCommit(sb);
        WriteDispatchEvents(sb, dispatches);
        sb.Append(Indent).Append(Indent).Append("return aggregate;\n");
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");

        files.Add(new EmittedFile(PathFor(emit, ns, KindFolder.Application, $"{handlerType}.cs"),
            Assemble(emit, LayerNs(ns, KindFolder.Application), sb.ToString(), usesLinq: false)));

        registrations.Add(new AppRegistration("handler", MediatrHandlerService(requestType, root.Name), handlerType));
        EmitValidator(emit, files, registrations, ns, requestType, factory.Parameters, factory.Body, index, enumMemberToType);
    }

    /// <summary>
    /// The result types of a command's generated handler: the command's own declared result
    /// (<see cref="PlainResult"/>, null = void), the read model a promoted void command projects to, the
    /// non-nullable value the handler produces (<see cref="BaseResult"/>, null = nothing), and the type
    /// its signature declares once the not-found policy is applied (<see cref="EffectiveResult"/>).
    /// <see cref="NullIsAResult"/> is set under the nullable policy for a command whose own result is
    /// optional: null is then a value the command returns, so it cannot also mean "not found", and the
    /// handler throws on a miss as it does under the default policy.
    /// </summary>
    private readonly record struct CommandHandlerShape(
        string? PlainResult, string? ReadModelName, string? BaseResult, string? EffectiveResult, bool NullIsAResult);

    /// <summary>
    /// Works out <see cref="CommandHandlerShape"/> for one command under the current options. The single
    /// place this is decided: <see cref="EmitCommandHandler"/> emits the handler from it and
    /// <see cref="EmitApplicationServiceImpl"/> calls that handler from it.
    /// </summary>
    private CommandHandlerShape ShapeOfCommandHandler(EntityDecl root, CommandDecl cmd, ContextNode ctx, CSharpTypeMapper typeMapper)
    {
        var plainResult = cmd.ReturnType is { } rt ? typeMapper.Map(rt) : null;
        var wantsReadModel = _options.HandlerResult == CSharpHandlerResult.ReadModel;
        var wantsValue = _options.HandlerResult == CSharpHandlerResult.Aggregate || wantsReadModel;
        var nullableNotFound = _options.NotFound == CSharpNotFound.Nullable;
        var resultNotFound = _options.NotFound == CSharpNotFound.Result;
        var readModelName = wantsReadModel ? ReadModelForRoot(ctx, root) : null;
        var baseResult = plainResult ?? ((wantsValue || nullableNotFound || resultNotFound) ? (readModelName ?? root.Name) : null);
        // `T??` is not a type: a result that is already optional stays as it is.
        var nullIsAResult = nullableNotFound && cmd.ReturnType is { IsOptional: true };
        var effectiveResult = baseResult is null ? null
            : nullIsAResult ? baseResult
            : nullableNotFound ? baseResult + "?"
            : resultNotFound ? $"Result<{baseResult}>"
            : baseResult;
        return new CommandHandlerShape(plainResult, readModelName, baseResult, effectiveResult, nullIsAResult);
    }

    /// <summary>
    /// The name of the first read model whose source is <paramref name="root"/>, or <c>null</c> when the
    /// root has none — the projection a <c>--app-handler-result readModel</c> command handler returns
    /// (via the emitted <c>To&lt;RM&gt;()</c> mapper). Declaration order keeps the choice deterministic.
    /// </summary>
    private static string? ReadModelForRoot(ContextNode ctx, EntityDecl root) =>
        ctx.Types.OfType<ReadModelDecl>().FirstOrDefault(r => r.SourceType == root.Name)?.Name;

    /// <summary>
    /// Emits a request <c>record</c> file. In MediatR mode it is a <c>MediatR.IRequest&lt;TResponse&gt;</c>
    /// (a void behavior uses <c>MediatR.Unit</c> so every handler is the two-arg shape, version-robust).
    /// </summary>
    private EmittedFile EmitRequestRecord(EmitContext emit, string ns, string requestType, IReadOnlyList<(string Type, string Prop)> fields, string? plainResult)
    {
        var paramList = string.Join(", ", fields.Select(f => $"{f.Type} {f.Prop}"));
        var name = requestType.EndsWith("Request", StringComparison.Ordinal) ? requestType[..^"Request".Length] : requestType;
        var sb = new StringBuilder();
        WriteXmlDoc(sb, $"Application request for {name}.", "");
        sb.Append("public sealed record ").Append(requestType).Append('(').Append(paramList).Append(')');
        if (_options.ApplicationMediatr)
        {
            sb.Append(" : MediatR.IRequest<").Append(MediatrResponse(plainResult)).Append('>');
        }

        sb.Append(";\n");
        return new EmittedFile(PathFor(emit, ns, KindFolder.Application, $"{requestType}.cs"),
            Assemble(emit, LayerNs(ns, KindFolder.Application), sb.ToString(), usesLinq: false));
    }

    /// <summary>Writes the handler class declaration line + the injected unit of work + constructor.</summary>
    private void WriteHandlerHeader(StringBuilder sb, string handlerType, string requestType, string? plainResult, string doc, bool dispatchEvents = false)
    {
        WriteXmlDoc(sb, doc, "");
        sb.Append("public sealed class ").Append(handlerType);
        if (_options.ApplicationMediatr)
        {
            sb.Append(" : MediatR.IRequestHandler<").Append(requestType).Append(", ").Append(MediatrResponse(plainResult)).Append('>');
        }

        sb.Append("\n{\n");
        sb.Append(Indent).Append("private readonly IUnitOfWork _unitOfWork;\n");

        // Under --app-dispatch-events the handler takes one extra dependency, and which one depends
        // on where the commit happens: a plain handler commits itself and so dispatches inline, while
        // a MediatR handler defers the commit to TransactionBehavior and merely parks its events.
        var (extraType, extraName) = _options.ApplicationMediatr
            ? ("IDomainEventAccumulator", "accumulator")
            : ("IDomainEventDispatcher", "dispatcher");
        if (dispatchEvents)
        {
            sb.Append(Indent).Append("private readonly ").Append(extraType).Append(" _").Append(extraName).Append(";\n");
        }

        sb.Append('\n');
        if (dispatchEvents)
        {
            // Two dependencies outgrow the expression-bodied constructor the single-dependency shape uses.
            sb.Append(Indent).Append("public ").Append(handlerType)
              .Append("(IUnitOfWork unitOfWork, ").Append(extraType).Append(' ').Append(extraName).Append(")\n");
            sb.Append(Indent).Append("{\n");
            sb.Append(Indent).Append(Indent).Append("_unitOfWork = unitOfWork;\n");
            sb.Append(Indent).Append(Indent).Append('_').Append(extraName).Append(" = ").Append(extraName).Append(";\n");
            sb.Append(Indent).Append("}\n\n");
        }
        else
        {
            sb.Append(Indent).Append("public ").Append(handlerType).Append("(IUnitOfWork unitOfWork)\n");
            sb.Append(Indent).Append(Indent).Append("=> _unitOfWork = unitOfWork;\n\n");
        }
    }

    /// <summary>
    /// True when this handler takes on the domain-event hand-off (W1, issue #1721). Requires the
    /// option and a root that actually records events — otherwise the aggregate has no
    /// <c>DomainEvents</c> member and the emitted code would not compile. What the handler then does
    /// depends on the mode: a plain handler dispatches inline after its own commit; a MediatR handler
    /// parks the events in the accumulator for <c>TransactionBehavior</c> to drain post-commit.
    /// </summary>
    private bool DispatchesInHandler(EntityDecl root) =>
        _options.DispatchEvents && EmitsEvents(root);

    /// <summary>
    /// Writes the handler's domain-event hand-off, or nothing when this handler does not dispatch —
    /// self-guarding like <see cref="WriteCommit"/>, so the call sites stay one line. In plain mode
    /// this is the post-commit dispatch loop: events go out in recording order and the list is
    /// cleared only after the loop completes, so a mid-dispatch throw leaves them visible for a retry
    /// rather than silently dropping them. In MediatR mode the commit has not happened yet, so the
    /// handler instead hands the events to the scoped accumulator (which now owns them) before
    /// clearing the aggregate.
    /// </summary>
    private void WriteDispatchEvents(StringBuilder sb, bool dispatches)
    {
        if (!dispatches)
        {
            return;
        }

        if (_options.ApplicationMediatr)
        {
            sb.Append(Indent).Append(Indent).Append("_accumulator.AddRange(aggregate.DomainEvents);\n");
        }
        else
        {
            sb.Append(Indent).Append(Indent).Append("foreach (var domainEvent in aggregate.DomainEvents)\n");
            sb.Append(Indent).Append(Indent).Append("{\n");
            sb.Append(Indent).Append(Indent).Append(Indent).Append("await _dispatcher.DispatchAsync(domainEvent, ").Append(CtArg()).Append(");\n");
            sb.Append(Indent).Append(Indent).Append("}\n\n");
        }

        sb.Append(Indent).Append(Indent).Append("aggregate.ClearDomainEvents();\n");
    }

    /// <summary>
    /// Writes the handler's integration-event relay, or nothing when the root never publishes —
    /// self-guarding like <see cref="WriteCommit"/>, so the call sites stay one line. This is the
    /// closing half of R19's outbox path: what the root recorded via <c>publish</c> is handed to the
    /// unit of work's enqueue seam BEFORE the commit, so <c>SaveChangesAsync</c> writes the outbox
    /// rows in the SAME transaction as the aggregate change and an event can never be lost on commit.
    /// Deliberately distinct from <see cref="WriteDispatchEvents"/>: a domain event is dispatched
    /// in-process AFTER the commit, an integration event is persisted transactionally BEFORE it.
    /// </summary>
    private static void WritePublishRelay(StringBuilder sb, bool relaysPublished)
    {
        if (!relaysPublished)
        {
            return;
        }

        sb.Append(Indent).Append(Indent).Append("foreach (var integrationEvent in aggregate.IntegrationEvents)\n");
        sb.Append(Indent).Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("_unitOfWork.Enqueue(integrationEvent);\n");
        sb.Append(Indent).Append(Indent).Append("}\n\n");
        sb.Append(Indent).Append(Indent).Append("aggregate.ClearIntegrationEvents();\n");
    }

    /// <summary>The handler method signature: plain <c>HandleAsync</c> or MediatR <c>Handle</c>.</summary>
    private string HandlerSignature(string requestType, string? plainResult)
    {
        var name = _options.ApplicationMediatr ? "Handle" : "HandleAsync";
        var ret = _options.ApplicationMediatr
            ? $"Task<{MediatrResponse(plainResult)}>"
            : plainResult is null ? "Task" : $"Task<{plainResult}>";
        var ctParam = _options.ApplicationMediatr ? "CancellationToken cancellationToken" : "CancellationToken ct = default";
        return $"public async {ret} {name}({requestType} request, {ctParam})";
    }

    /// <summary>
    /// Writes the handler's first statement: it announces itself to the unit of work (ADR 0036). The
    /// generated EF Core unit of work refuses a second command in the same scope, because its
    /// DbContext would let that command save what the first one left tracked.
    /// </summary>
    private static void WriteBeginCommand(StringBuilder sb, string handlerType) =>
        sb.Append(Indent).Append(Indent).Append("_unitOfWork.BeginCommand(nameof(").Append(handlerType).Append("));\n");

    /// <summary>How a handler's summary ends: who commits, which <see cref="WriteCommit"/> decides.</summary>
    private string CommitClause() => _options.ApplicationMediatr
        ? "; the transaction behavior commits the unit of work."
        : " and committing the unit of work.";

    /// <summary>Plain handlers commit the unit of work; MediatR handlers defer the commit to the transaction behavior.</summary>
    private void WriteCommit(StringBuilder sb)
    {
        if (!_options.ApplicationMediatr)
        {
            sb.Append(Indent).Append(Indent).Append("await _unitOfWork.SaveChangesAsync(ct);\n");
        }
    }

    /// <summary>A void behavior returns nothing in plain mode and <c>MediatR.Unit.Value</c> in MediatR mode.</summary>
    private void WriteVoidReturn(StringBuilder sb)
    {
        if (_options.ApplicationMediatr)
        {
            sb.Append(Indent).Append(Indent).Append("return MediatR.Unit.Value;\n");
        }
    }

    private string CtArg() => _options.ApplicationMediatr ? "cancellationToken" : "ct";

    /// <summary>The MediatR response type for a behavior: its plain result, or <c>MediatR.Unit</c> for a void one.</summary>
    private static string MediatrResponse(string? plainResult) => plainResult ?? "MediatR.Unit";

    private string MediatrHandlerService(string requestType, string? plainResult) =>
        // Plain handlers register as the concrete type (Service slot unused); MediatR handlers register
        // against their two-arg IRequestHandler<TRequest, TResponse> interface.
        _options.ApplicationMediatr ? $"MediatR.IRequestHandler<{requestType}, {MediatrResponse(plainResult)}>" : string.Empty;


    // ----------------------------------------------------------------------
    // FluentValidation validators derived from invariants (issue #129)
    // ----------------------------------------------------------------------

    /// <summary>
    /// Emits a FluentValidation <c>AbstractValidator&lt;TRequest&gt;</c> whose rules are derived, via
    /// <see cref="CSharpExpressionTranslator"/>, from (a) the invariants of each value-object parameter
    /// and (b) the behavior's <c>requires</c> preconditions that reference only its parameters. Rules
    /// the translator cannot render statically are skipped; the aggregate's own guards remain the
    /// backstop. A validator with no derivable rules is still emitted (and registered) for uniformity.
    /// </summary>
    private void EmitValidator(
        EmitContext emit,
        List<EmittedFile> files,
        List<AppRegistration> registrations,
        string ns,
        string requestType,
        IReadOnlyList<Param> parameters,
        IReadOnlyList<CommandStmt> body,
        ModelIndex index,
        IReadOnlyDictionary<string, string> enumMemberToType)
    {
        var validatorType = requestType + "Validator";
        // The application layer emits into the base context namespace, so it is the bounded context.
        var context = ns;
        var rules = new StringBuilder();
        // A rule can call a LINQ operator (`all`, `any`, `sum`, …), directly or through an inlined derived member.
        var usesLinq = false;

        // (a) Re-encode each value-object parameter's invariants as RuleFor(x => x.Param).Must(p => ...).
        foreach (Param p in parameters)
        {
            if (p.Type.IsOptional || !TryGetValueObject(context, p.Type.Name, index, out ValueObjectDecl vo) || vo.Invariants.Count == 0)
            {
                continue;
            }

            var translator = new CSharpExpressionTranslator(index, vo.Members, enumMemberToType, memberReceiver: "p", context: context, options: _options);
            foreach (Invariant inv in vo.Invariants)
            {
                if (TryTranslate(translator, inv.Condition, out var predicate))
                {
                    var message = inv.Message ?? SynthesizeMessage(inv.Condition);
                    rules.Append(Indent).Append(Indent).Append("RuleFor(x => x.").Append(CSharpNaming.ToPascalCase(p.Name))
                         .Append(").Must(p => ").Append(predicate).Append(").WithMessage(\"")
                         .Append(EscapeCSharpString(message)).Append("\");\n");
                    usesLinq |= UsesLinq(vo.Members, [inv]);
                }
            }
        }

        // (b) Parameter-only `requires` preconditions become a whole-request rule.
        var paramNames = new HashSet<string>(parameters.Select(p => p.Name), StringComparer.Ordinal);
        var paramMembers = parameters.Select(p => new Member(p.Name, p.Type, null)).ToList();
        var reqTranslator = new CSharpExpressionTranslator(index, paramMembers, enumMemberToType, memberReceiver: "x", context: context, options: _options);

        // FluentValidation runs every rule. A rule that reads a parameter an earlier `requires` checked
        // with `isPresent` (P29) would throw when it is absent, so it runs only when an earlier rule of
        // this validator proves it present; the earlier rule reports the failure. When no earlier rule
        // here proves it (the proving `requires` also reads the aggregate, so it is not a validator
        // rule), the rule is left out: the aggregate's own `requires` still enforces it.
        // Each entry's guard is what must hold for the rule to have run and passed.
        var earlier = new List<(string Guard, IReadOnlyList<string> Proves)>();
        foreach (RequiresClause req in body.OfType<RequiresClause>())
        {
            if (!ReferencesOnly(req.Condition, paramNames, index, context) || !TryTranslate(reqTranslator, req.Condition, out var predicate))
            {
                continue;
            }

            var needed = Koine.Compiler.Semantics.ExpressionChecker.CheckedNamesProvedElsewhere(req.Condition, index);
            if (needed.Any(n => !earlier.Any(e => e.Proves.Contains(n))))
            {
                continue;
            }

            var conditions = earlier.Where(e => e.Proves.Any(needed.Contains)).Select(e => e.Guard).Distinct().ToList();
            var message = req.Message ?? SynthesizeMessage(req.Condition);
            rules.Append(Indent).Append(Indent).Append("RuleFor(x => x).Must(x => ").Append(predicate)
                 .Append(").WithMessage(\"").Append(EscapeCSharpString(message)).Append("\")");
            if (conditions.Count > 0)
            {
                rules.Append("\n").Append(Indent).Append(Indent).Append(Indent).Append(".When(x => ")
                     .Append(string.Join(" && ", conditions.Select(c => $"({c})"))).Append(')');
            }

            rules.Append(";\n");
            var guard = conditions.Count == 0
                ? predicate
                : string.Join(" && ", conditions.Append(predicate).Select(c => $"({c})"));
            earlier.Add((guard, Koine.Compiler.Semantics.ExpressionChecker.ProvedPresent(req.Condition)));
            usesLinq |= ExprUsesLinq(req.Condition);
        }

        var sb = new StringBuilder();
        WriteXmlDoc(sb, $"Validates {requestType}, with rules derived from the model's invariants.", "");
        sb.Append("public sealed class ").Append(validatorType).Append(" : FluentValidation.AbstractValidator<")
          .Append(requestType).Append(">\n{\n");
        sb.Append(Indent).Append("public ").Append(validatorType).Append("()\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(rules);
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");

        files.Add(new EmittedFile(PathFor(emit, ns, KindFolder.Application, $"{validatorType}.cs"),
            Assemble(emit, LayerNs(ns, KindFolder.Application), sb.ToString(), usesLinq, FluentValidationUsing)));

        registrations.Add(new AppRegistration("validator", $"FluentValidation.IValidator<{requestType}>", validatorType));
    }

    /// <summary>Attempts a translation, returning false (and skipping the rule) if the translator throws.</summary>
    private static bool TryTranslate(CSharpExpressionTranslator translator, Expr condition, out string rendered)
    {
        try
        {
            const CSharpExpressionTranslator.NameMode mode = CSharpExpressionTranslator.NameMode.Property;

            // `rule when cond` holds when `!cond || rule`. The translator renders a bare GuardExpr as its
            // body alone, which would make the validator demand the rule even where the guard is false.
            rendered = condition is GuardExpr guard
                ? "!(" + translator.TranslateTopLevel(guard.Condition, mode) + ") || ("
                    + translator.TranslateTopLevel(guard.Body, mode) + ")"
                : translator.TranslateTopLevel(condition, mode);
            return true;
        }
        catch
        {
            rendered = string.Empty;
            return false;
        }
    }

    private static bool TryGetValueObject(string context, string typeName, ModelIndex index, out ValueObjectDecl vo)
    {
        if ((index.TryGetDeclIn(context, typeName, out TypeDecl decl) || index.TryGetDecl(typeName, out decl))
            && decl is ValueObjectDecl found)
        {
            vo = found;
            return true;
        }

        vo = null!;
        return false;
    }

    /// <summary>
    /// True when every free identifier in <paramref name="expr"/> is one of <paramref name="allowed"/>
    /// (and there is at least one). Reuses the shared target-agnostic free-identifier walker so the
    /// scoping rules (lambda/let bindings) and node coverage stay in step with the grammar.
    /// </summary>
    private static bool ReferencesOnly(Expr expr, ISet<string> allowed, ModelIndex index, string context)
    {
        var free = MemberAnalysis.ReferencedIdentifiers(expr).ToHashSet(StringComparer.Ordinal);

        // The receiver of an operation call (`Rates.ok(p)`) names a service, not a value: it is no
        // reference to the aggregate's state, so it does not keep the rule out of the validator.
        foreach (CallExpr call in OperationCall.CallsIn(expr, index))
        {
            if (call.Target is IdentifierExpr receiver && !allowed.Contains(receiver.Name)
                && (index.TryGetOperationCall(call, out _) || OperationCall.Resolve(call, index, context) is not null))
            {
                free.Remove(receiver.Name);
            }
        }

        return free.Count > 0 && free.All(allowed.Contains);
    }

    // ----------------------------------------------------------------------
    // Query handlers
    // ----------------------------------------------------------------------

    /// <summary>
    /// Resolves a query to its by-identity load, or <c>null</c> when it is not one: a single-result
    /// query over a read model whose source aggregate root's identity is exactly one criterion. Returns
    /// the repository property (plural), the id-criterion property, and the root name. Shared by the
    /// Application-layer query handler and the Api-layer endpoint so the two never disagree on which
    /// queries wrap their result per the not-found policy (nullable/result).
    /// </summary>
    private static (string Plural, string Criterion, EntityDecl Root)? ResolveByIdentityQuery(QueryDecl query, ContextNode ctx)
    {
        if (query.ResultType.Name == ModelIndex.ListTypeName)
        {
            return null;
        }

        ReadModelDecl? readModel = ctx.Types.OfType<ReadModelDecl>().FirstOrDefault(r => r.Name == query.ResultType.Name);
        if (readModel is null)
        {
            return null;
        }

        EntityDecl? root = ctx.Types.OfType<AggregateDecl>()
            .Select(a => a.RootEntity())
            .FirstOrDefault(r => r is not null && r.Name == readModel.SourceType);
        if (root is null)
        {
            return null;
        }

        Param? idCriterion = query.Criteria.FirstOrDefault(c => c.Type.Name == root.IdentityName);
        return idCriterion is null
            ? null
            : (Pluralize(root.Name), CSharpNaming.ToPascalCase(idCriterion.Name), root);
    }

    /// <summary>
    /// Emits a concrete <c>IQueryHandler&lt;TQuery,TResult&gt;</c>. A single-result query keyed by the
    /// source aggregate root's identity loads via the repository and projects with the emitted
    /// <c>To&lt;ReadModel&gt;</c> mapper; any other shape (list results, non-identity criteria) is a
    /// store-specific query the model does not express, so the handler throws with a clear message.
    /// </summary>
    private void EmitQueryHandler(
        EmitContext emit,
        List<EmittedFile> files,
        List<AppRegistration> registrations,
        string ns,
        QueryDecl query,
        ContextNode ctx,
        ModelIndex index)
    {
        var isList = query.ResultType.Name == ModelIndex.ListTypeName;
        var resultName = isList ? query.ResultType.Element!.Name : query.ResultType.Name;
        var resultType = isList ? $"IReadOnlyList<{resultName}>" : resultName;
        var handlerType = query.Name + "Handler";

        // Resolve the by-identity load: a single result over a read model whose source is an aggregate
        // root, with exactly one criterion typed as that root's identity.
        (string Plural, string Criterion, EntityDecl Root)? byId = ResolveByIdentityQuery(query, ctx);

        // The by-identity load honors the not-found policy (W1): nullable ⇒ this handler returns its
        // read model nullably and yields null on a miss; result ⇒ it returns a Result<RM> and yields
        // NotFound() on a miss; both instead of throwing. Only the by-identity path has a not-found
        // concept; a list/non-identity query is unaffected.
        var nullableQuery = byId is not null && _options.NotFound == CSharpNotFound.Nullable;
        var resultQuery = byId is not null && _options.NotFound == CSharpNotFound.Result;
        var queryResultType = nullableQuery ? resultType + "?" : resultQuery ? $"Result<{resultType}>" : resultType;
        var service = $"Koine.Runtime.IQueryHandler<{query.Name}, {queryResultType}>";

        var sb = new StringBuilder();
        WriteXmlDoc(sb, query.Doc ?? $"Handles the {query.Name} query.", "");
        sb.Append("public sealed class ").Append(handlerType).Append(" : ").Append(service).Append("\n{\n");

        if (byId is { } b)
        {
            sb.Append(Indent).Append("private readonly IUnitOfWork _unitOfWork;\n\n");
            sb.Append(Indent).Append("public ").Append(handlerType).Append("(IUnitOfWork unitOfWork)\n");
            sb.Append(Indent).Append(Indent).Append("=> _unitOfWork = unitOfWork;\n\n");
            sb.Append(Indent).Append("public async Task<").Append(queryResultType).Append("> HandleAsync(")
              .Append(query.Name).Append(" query, CancellationToken ct = default)\n");
            sb.Append(Indent).Append("{\n");
            sb.Append(Indent).Append(Indent).Append("var aggregate = await _unitOfWork.").Append(b.Plural)
              .Append(".GetByIdAsync(query.").Append(b.Criterion).Append(", ct)");
            if (nullableQuery || resultQuery)
            {
                var miss = resultQuery ? $"Result<{resultType}>.NotFound()" : "null";
                sb.Append(";\n");
                sb.Append(Indent).Append(Indent).Append("if (aggregate is null)\n");
                sb.Append(Indent).Append(Indent).Append("{\n");
                sb.Append(Indent).Append(Indent).Append(Indent).Append("return ").Append(miss).Append(";\n");
                sb.Append(Indent).Append(Indent).Append("}\n\n");
            }
            else
            {
                sb.Append("\n");
                sb.Append(Indent).Append(Indent).Append(Indent)
                  .Append("?? ").Append(ThrowNotFound(index, ContextOf(ns), b.Root, $"query.{b.Criterion}")).Append(";\n");
            }
            var projected = $"aggregate.To{resultName}()";
            sb.Append(Indent).Append(Indent).Append("return ")
              .Append(resultQuery ? $"Result<{resultType}>.Ok({projected})" : projected).Append(";\n");
            sb.Append(Indent).Append("}\n");
        }
        else
        {
            sb.Append(Indent).Append("public Task<").Append(resultType).Append("> HandleAsync(")
              .Append(query.Name).Append(" query, CancellationToken ct = default)\n");
            sb.Append(Indent).Append(Indent)
              .Append("=> throw new System.NotImplementedException(\"")
              .Append(query.Name)
              .Append(" requires a read-store query the Koine model does not express; implement it against your projection store.\");\n");
        }

        sb.Append("}\n");
        files.Add(new EmittedFile(PathFor(emit, ns, KindFolder.Application, $"{handlerType}.cs"),
            Assemble(emit, LayerNs(ns, KindFolder.Application), sb.ToString(), usesLinq: false)));

        registrations.Add(new AppRegistration("query", service, handlerType));
    }

    // ----------------------------------------------------------------------
    // I<Service> implementation (delegate to a name-matching handler, else throw)
    // ----------------------------------------------------------------------

    /// <summary>
    /// A use case's binding resolved against this context: the aggregate root and the command or factory
    /// (exactly one is set) whose generated handler implements it.
    /// </summary>
    private sealed record BoundUseCase(BehaviorCall Binding, EntityDecl Root, CommandDecl? Command, FactoryDecl? Factory)
    {
        /// <summary>The generated handler's type name, <c>&lt;Root&gt;&lt;Behavior&gt;Handler</c>.</summary>
        public string Behavior => Root.Name + CSharpNaming.ToPascalCase(Command?.Name ?? Factory!.Name);
    }

    /// <summary>
    /// Resolves a use case's binding to the handler <see cref="EmitApplicationLayer"/> generates for it,
    /// or <c>null</c> for an unbound use case. Mirrors <c>SemanticValidator.ValidateUseCaseBinding</c> —
    /// this context's aggregates, by aggregate or root-entity name — and repeats the repository-operation
    /// gate the handler loop applies, so a binding is only ever wired to a handler that exists.
    /// </summary>
    private static BoundUseCase? ResolveBinding(UseCaseDecl uc, ContextNode ctx)
    {
        if (uc.Binding is not { } binding)
        {
            return null;
        }

        AggregateDecl? aggregate = ctx.Types.OfType<AggregateDecl>().FirstOrDefault(a =>
            string.Equals(a.Name, binding.TargetType, StringComparison.Ordinal)
            || string.Equals(a.RootEntity()?.Name, binding.TargetType, StringComparison.Ordinal));
        if (aggregate?.RootEntity() is not { } root)
        {
            return null;
        }

        IReadOnlyList<string> repoOps = aggregate.Repository?.Operations ?? DefaultRepositoryOps;
        CommandDecl? cmd = root.Commands.FirstOrDefault(c => string.Equals(c.Name, binding.BehaviorName, StringComparison.OrdinalIgnoreCase));
        if (cmd is not null)
        {
            return repoOps.Contains("getById") && binding.Instance is not null
                ? new BoundUseCase(binding, root, cmd, null)
                : null;
        }

        FactoryDecl? factory = root.Factories.FirstOrDefault(f => string.Equals(f.Name, binding.BehaviorName, StringComparison.OrdinalIgnoreCase));
        return factory is not null && repoOps.Contains("add")
            ? new BoundUseCase(binding, root, null, factory)
            : null;
    }

    /// <summary>Every type name a context declares, at any depth, so a generated name can avoid them.</summary>
    private static IEnumerable<string> DeclaredTypeNames(IEnumerable<TypeDecl> types)
    {
        foreach (TypeDecl type in types)
        {
            yield return type.Name;
            if (type is AggregateDecl aggregate)
            {
                foreach (var nested in DeclaredTypeNames(aggregate.Types))
                {
                    yield return nested;
                }
            }
        }
    }

    /// <summary>
    /// The hand-written side of an unbound use case: the request the service builds and, in plain mode,
    /// the handler contract it sends it to. Both are named after the use case, <c>&lt;UseCase&gt;Request</c>
    /// and <c>I&lt;UseCase&gt;Handler</c>, or after the service and the use case when that name is taken.
    /// </summary>
    private sealed record UseCaseSeam(string Name)
    {
        public string Request => Name + "Request";

        public string Handler => "I" + Name + "Handler";

        public string Field => CSharpNaming.ToCamelCase(Name) + "Handler";
    }

    private static UseCaseSeam SeamFor(ServiceDecl svc, UseCaseDecl uc, HashSet<string> takenNames)
    {
        // "<Name>Handler" is checked as well: it is the class a bound behaviour's handler has, and the
        // service's field for a seam is named the same way as its field for such a handler.
        bool Taken(string name) =>
            takenNames.Contains(name + "Request") || takenNames.Contains("I" + name + "Handler") || takenNames.Contains(name + "Handler");

        var name = CSharpNaming.ToPascalCase(uc.Name);
        if (Taken(name))
        {
            // Qualified by the service; and numbered when another use case already has that name too.
            var qualified = svc.Name + name;
            name = qualified;
            for (var n = 2; Taken(name); n++)
            {
                name = qualified + n.ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
        }

        var seam = new UseCaseSeam(name);
        takenNames.Add(seam.Request);
        takenNames.Add(seam.Handler);
        takenNames.Add(name + "Handler");
        return seam;
    }

    /// <summary>
    /// Emits the request of an unbound use case and, in plain mode, the handler contract the model's
    /// author implements. In MediatR mode the request is an <c>IRequest</c>, so the contract is MediatR's
    /// own <c>IRequestHandler</c> and nothing more is emitted.
    /// </summary>
    private void EmitUseCaseSeam(
        EmitContext emit, List<EmittedFile> files, string ns, ServiceDecl svc, UseCaseDecl uc, UseCaseSeam seam, string implType, CSharpTypeMapper typeMapper)
    {
        var result = uc.ReturnType is null ? null : typeMapper.Map(uc.ReturnType);
        var fields = uc.Parameters.Select(p => (typeMapper.Map(p.Type), CSharpNaming.ToPascalCase(p.Name))).ToList();
        files.Add(EmitRequestRecord(emit, ns, seam.Request, fields, result));

        if (_options.ApplicationMediatr)
        {
            return;
        }

        var useCase = $"{svc.Name}.{CSharpNaming.ToPascalCase(uc.Name)}";
        var sb = new StringBuilder();
        WriteXmlDoc(sb,
            $"Carries out the {useCase} use case, which the model does not bind to an aggregate behavior. " +
            $"Koine generates no implementation: write one and name it in the {UseCaseHandlerOptionsType(ns)} given to Add{ns}Application, and {implType} delegates to it. " +
            "Like a generated handler, it commits its own work through IUnitOfWork.SaveChangesAsync.", "");
        sb.Append("public interface ").Append(seam.Handler).Append("\n{\n");
        sb.Append(Indent).Append(result is null ? "Task" : $"Task<{result}>").Append(" HandleAsync(")
          .Append(seam.Request).Append(" request, CancellationToken ct = default);\n");
        sb.Append("}\n");
        files.Add(new EmittedFile(PathFor(emit, ns, KindFolder.Application, $"{seam.Handler}.cs"),
            Assemble(emit, LayerNs(ns, KindFolder.Application), sb.ToString(), usesLinq: false)));
    }

    /// <summary>The options type naming a context's hand-written use-case handlers, <c>&lt;Context&gt;UseCaseHandlers</c>.</summary>
    private static string UseCaseHandlerOptionsType(string ns) => ns + "UseCaseHandlers";

    /// <summary>
    /// Emits <c>&lt;Context&gt;UseCaseHandlers</c>: one <c>required</c> property per unbound use case, typed
    /// by that use case's handler contract. The registration method takes it, so a handler that was never
    /// written, or a class that does not implement the contract, stops the host from compiling.
    /// </summary>
    private EmittedFile EmitUseCaseHandlerOptions(EmitContext emit, string ns, IReadOnlyList<AppRegistration> seams)
    {
        var type = UseCaseHandlerOptionsType(ns);
        var sb = new StringBuilder();
        WriteXmlDoc(sb,
            $"The hand-written handlers of the use cases the {ns} model does not bind to an aggregate behavior. " +
            $"Add{ns}Application takes one and registers each handler against its contract. Every property is " +
            "required, and each accepts only a class that implements its contract: " +
            "set it with UseCaseHandler.Of<YourHandler>().", "");
        sb.Append("public sealed class ").Append(type).Append("\n{\n");
        var first = true;
        foreach (AppRegistration seam in seams)
        {
            if (!first)
            {
                sb.Append('\n');
            }

            first = false;
            WriteXmlDoc(sb, $"The class that implements {seam.Service}.", Indent);
            sb.Append(Indent).Append("public required IUseCaseHandlerChoice<").Append(seam.Service).Append("> ")
              .Append(seam.Implementation).Append(" { get; init; }\n");
        }

        sb.Append("}\n");
        return new EmittedFile(PathFor(emit, ns, KindFolder.Application, $"{type}.cs"),
            Assemble(emit, LayerNs(ns, KindFolder.Application), sb.ToString(), usesLinq: false));
    }

    private void EmitApplicationServiceImpl(
        EmitContext emit,
        List<EmittedFile> files,
        List<AppRegistration> registrations,
        string ns,
        ServiceDecl svc,
        CSharpTypeMapper typeMapper,
        ContextNode ctx,
        ModelIndex index,
        IReadOnlyDictionary<string, string> enumMemberToType,
        HashSet<string> takenNames)
    {
        var iface = "I" + svc.Name;
        var implType = svc.Name + "Application";

        // Keyed by reference: a record compares by value, and two use cases may be textually identical.
        var bound = svc.UseCases.Distinct<UseCaseDecl>(ReferenceEqualityComparer.Instance)
            .ToDictionary<UseCaseDecl, UseCaseDecl, BoundUseCase?>(uc => uc, uc => ResolveBinding(uc, ctx), ReferenceEqualityComparer.Instance);
        var seams = new Dictionary<UseCaseDecl, UseCaseSeam>(ReferenceEqualityComparer.Instance);
        foreach (UseCaseDecl uc in svc.UseCases)
        {
            if (bound[uc] is null && !seams.ContainsKey(uc))
            {
                var seam = SeamFor(svc, uc, takenNames);
                seams[uc] = seam;
                EmitUseCaseSeam(emit, files, ns, svc, uc, seam, implType, typeMapper);
                if (!_options.ApplicationMediatr)
                {
                    // Service: the contract. Implementation: the options property that names its class.
                    registrations.Add(new AppRegistration("seam", seam.Handler, seam.Name));
                }
            }
        }

        var handWritten = _options.ApplicationMediatr
            ? "a MediatR.IRequestHandler for its request, which the model's author writes and registers"
            : "the handler contract generated for it, which the model's author implements and registers";
        var sb = new StringBuilder();
        WriteXmlDoc(sb,
            $"Application-service implementation of {iface}. A use case the model binds to a command or " +
            $"factory delegates to the generated handler for it; an unbound use case delegates to {handWritten}.", "");
        sb.Append("public sealed class ").Append(implType).Append(" : ").Append(iface).Append("\n{\n");

        WriteUseCaseDependencies(sb, implType, bound.Values.OfType<BoundUseCase>(), seams.Values);

        var first = true;
        foreach (UseCaseDecl uc in svc.UseCases)
        {
            if (!first)
            {
                sb.Append('\n');
            }

            first = false;
            var ret = uc.ReturnType is null ? "Task" : $"Task<{typeMapper.Map(uc.ReturnType)}>";
            IEnumerable<string> args = uc.Parameters
                .Select(p => $"{typeMapper.Map(p.Type)} {CSharpNaming.ToCamelCase(p.Name)}")
                .Append("CancellationToken ct = default");
            if (bound[uc] is { } b)
            {
                sb.Append(Indent).Append("public async ").Append(ret).Append(' ').Append(CSharpNaming.ToPascalCase(uc.Name))
                  .Append('(').Append(string.Join(", ", args)).Append(")\n");
                sb.Append(Indent).Append("{\n");
                foreach (var line in BoundUseCaseStatements(uc, b, ns, ctx, index, typeMapper, enumMemberToType))
                {
                    sb.Append(Indent).Append(Indent).Append(line).Append('\n');
                }

                sb.Append(Indent).Append("}\n");
                continue;
            }

            // Unbound: the same shape as a bound use case, sent to a handler Koine does not generate.
            UseCaseSeam seam = seams[uc];
            var request = $"new {seam.Request}({string.Join(", ", uc.Parameters.Select(p => $"{CSharpNaming.ToPascalCase(p.Name)}: {CSharpNaming.ToCamelCase(p.Name)}"))})";
            var call = _options.ApplicationMediatr
                ? $"await _mediator.Send({request}, ct)"
                : $"await _{seam.Field}.HandleAsync({request}, ct)";
            sb.Append(Indent).Append("public async ").Append(ret).Append(' ').Append(CSharpNaming.ToPascalCase(uc.Name))
              .Append('(').Append(string.Join(", ", args)).Append(")\n");
            sb.Append(Indent).Append("{\n");
            sb.Append(Indent).Append(Indent).Append(uc.ReturnType is null ? string.Empty : "return ").Append(call).Append(";\n");
            sb.Append(Indent).Append("}\n");
        }

        sb.Append("}\n");
        var usesLinq = svc.UseCases
            .Where(uc => uc.Binding is not null)
            .SelectMany(uc => uc.Binding!.Args.Select(a => a.Value).Concat(uc.Binding.Instance is { } i ? [i] : []))
            .Any(ExprUsesLinq);
        files.Add(new EmittedFile(PathFor(emit, ns, KindFolder.Application, $"{implType}.cs"),
            Assemble(emit, LayerNs(ns, KindFolder.Application), sb.ToString(), usesLinq)));

        registrations.Add(new AppRegistration("service", iface, implType));
    }

    /// <summary>
    /// Writes the fields and constructor a service needs: in plain mode one injected handler per distinct
    /// bound behaviour (the DI extension registers each concretely) and one handler contract per unbound
    /// use case (which the model's author registers); in MediatR mode the mediator alone, so every use
    /// case runs through the same validation and transaction pipeline as any other request.
    /// </summary>
    private void WriteUseCaseDependencies(StringBuilder sb, string implType, IEnumerable<BoundUseCase> bound, IEnumerable<UseCaseSeam> seams)
    {
        List<(string Type, string Name)> deps = _options.ApplicationMediatr
            ? [("MediatR.IMediator", "mediator")]
            : bound.Select(b => b.Behavior).Distinct(StringComparer.Ordinal)
                .Select(behavior => (behavior + "Handler", CSharpNaming.ToCamelCase(behavior) + "Handler"))
                .Concat(seams.Select(s => (s.Handler, s.Field)))
                .ToList();

        foreach ((string type, string name) in deps)
        {
            sb.Append(Indent).Append("private readonly ").Append(type).Append(" _").Append(name).Append(";\n");
        }

        sb.Append('\n');
        sb.Append(Indent).Append("public ").Append(implType).Append('(')
          .Append(string.Join(", ", deps.Select(d => $"{d.Type} {d.Name}"))).Append(")\n");
        sb.Append(Indent).Append("{\n");
        foreach ((_, string name) in deps)
        {
            sb.Append(Indent).Append(Indent).Append('_').Append(name).Append(" = ").Append(name).Append(";\n");
        }

        sb.Append(Indent).Append("}\n\n");
    }

    /// <summary>
    /// The statements implementing a bound use case: build the behaviour's request from the use
    /// case's parameters, send it to the generated handler, and map what the handler returns onto the use
    /// case's declared result. A use case's signature cannot report a miss, so under a non-throwing
    /// not-found policy the miss becomes the same <c>AggregateNotFoundException</c>, carrying the same
    /// identity, that the handler itself throws under the default policy: a caller sees one failure
    /// for a missing aggregate whatever the policy.
    /// </summary>
    private IReadOnlyList<string> BoundUseCaseStatements(
        UseCaseDecl uc,
        BoundUseCase bound,
        string ns,
        ContextNode ctx,
        ModelIndex index,
        CSharpTypeMapper typeMapper,
        IReadOnlyDictionary<string, string> enumMemberToType)
    {
        // The application layer emits into the base context namespace, so it is the bounded context.
        var context = ns;
        var parameters = uc.Parameters.Select(p => new Member(p.Name, p.Type, null)).ToList();
        var translator = new CSharpExpressionTranslator(index, parameters, enumMemberToType, context: context, options: _options);
        var resolver = new TypeResolver(index, context).WithCheckedReads();
        TypeScope scope = TypeScope.FromParams(uc.Parameters, index);
        string Render(Expr value, TypeRef? target = null)
        {
            var rendered = translator.TranslateTopLevel(
                value,
                CSharpExpressionTranslator.NameMode.Parameter,
                target is not null && index.Classify(context, target.Name) == TypeKind.Enum ? target.Name : null);

            // The validator accepted this value for a target that is always present, so a value whose
            // declared type is optional was narrowed by a guard in the same expression
            // (`if d.isPresent then d else 0`). C# still types it `T?`; unwrap it for the request.
            return target is { IsOptional: false } && resolver.Infer(value, scope) is { IsOptional: true }
                ? $"({rendered} ?? throw new System.InvalidOperationException(\"narrowed by isPresent\"))"
                : rendered;
        }

        // Named arguments, in the request record's own order: the identity to load (a command only),
        // then the behaviour's parameters as declared. The model's argument order is irrelevant.
        IReadOnlyList<Param> targetParams = bound.Command is not null ? bound.Command.Parameters : bound.Factory!.Parameters;
        var supplied = bound.Binding.Args
            .GroupBy(a => a.Parameter, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First().Value, StringComparer.Ordinal);
        var requestArgs = new List<string>();
        if (bound.Command is not null)
        {
            requestArgs.Add($"{CSharpNaming.CommandIdProperty(bound.Command)}: {Render(bound.Binding.Instance!, new TypeRef(bound.Root.IdentityName))}");
        }

        foreach (Param p in targetParams)
        {
            if (supplied.TryGetValue(p.Name, out Expr? value))
            {
                requestArgs.Add($"{CSharpNaming.ToPascalCase(p.Name)}: {Render(value, p.Type)}");
            }
        }

        var request = $"new {bound.Behavior}Request({string.Join(", ", requestArgs)})";
        var call = _options.ApplicationMediatr
            ? $"await _mediator.Send({request}, ct)"
            : $"await _{CSharpNaming.ToCamelCase(bound.Behavior)}Handler.HandleAsync({request}, ct)";
        var returns = uc.ReturnType is not null;

        // A factory's handler always returns the new aggregate; the use case hands back its identity.
        if (bound.Command is null)
        {
            return new[] { returns ? $"return ({call}).Id;" : $"{call};" };
        }

        CommandHandlerShape shape = ShapeOfCommandHandler(bound.Root, bound.Command, ctx, typeMapper);
        var miss = ThrowNotFound(index, ContextOf(ns), bound.Root, Render(bound.Binding.Instance!));
        switch (_options.NotFound)
        {
            case CSharpNotFound.Result:
            {
                // The handler returns Result<T>. Its Value would throw on a miss too, but as a bare
                // InvalidOperationException that names neither the aggregate nor the identity.
                var local = "result";
                while (uc.Parameters.Any(p => CSharpNaming.ToCamelCase(p.Name) == local))
                {
                    local += "_";
                }

                var lines = new List<string>
                {
                    $"var {local} = {call};",
                    $"if ({local}.IsNotFound)",
                    "{",
                    $"{Indent}{miss};",
                    "}",
                };
                if (returns)
                {
                    lines.Add(string.Empty);
                    lines.Add($"return {local}.Value;");
                }

                return lines;
            }

            // The handler returns T? and null on a miss (unless null is one of the command's own results,
            // in which case the handler throws on a miss itself and the default below applies).
            case CSharpNotFound.Nullable when !shape.NullIsAResult:
                return new[] { returns ? $"return {call} ?? {miss};" : $"_ = {call} ?? {miss};" };

            // The handler throws on a miss and returns the command's own result, if it has one.
            default:
                return new[] { returns && shape.PlainResult is not null ? $"return {call};" : $"{call};" };
        }
    }

    // ----------------------------------------------------------------------
    // MediatR pipeline behaviors (opt-in)
    // ----------------------------------------------------------------------

    private EmittedFile EmitValidationBehavior(EmitContext emit, string ns)
    {
        var sb = new StringBuilder();
        sb.Append("/// <summary>MediatR pipeline behavior: runs every registered validator before the handler.</summary>\n");
        sb.Append("public sealed class ValidationBehavior<TRequest, TResponse> : MediatR.IPipelineBehavior<TRequest, TResponse>\n");
        sb.Append(Indent).Append("where TRequest : notnull\n{\n");
        sb.Append(Indent).Append("private readonly IEnumerable<FluentValidation.IValidator<TRequest>> _validators;\n\n");
        sb.Append(Indent).Append("public ValidationBehavior(IEnumerable<FluentValidation.IValidator<TRequest>> validators)\n");
        sb.Append(Indent).Append(Indent).Append("=> _validators = validators;\n\n");
        sb.Append(Indent).Append("public async Task<TResponse> Handle(TRequest request, MediatR.RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("foreach (var validator in _validators)\n");
        sb.Append(Indent).Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("var result = await validator.ValidateAsync(request, cancellationToken);\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("if (!result.IsValid)\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append(Indent).Append("throw new FluentValidation.ValidationException(result.Errors);\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("}\n");
        sb.Append(Indent).Append(Indent).Append("}\n\n");
        sb.Append(Indent).Append(Indent).Append("return await next();\n");
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");
        return new EmittedFile(PathFor(emit, ns, KindFolder.Application, "ValidationBehavior.cs"),
            Assemble(emit, LayerNs(ns, KindFolder.Application), sb.ToString(), usesLinq: false));
    }

    private EmittedFile EmitTransactionBehavior(EmitContext emit, string ns, bool hasUnitOfWork, bool dispatchesEvents)
    {
        // Under --app-dispatch-events (W1, #1721) this behavior is also where the domain events the
        // handlers parked get dispatched — after the commit, never before, so an event can never
        // announce a transaction that then rolled back. Needs a unit of work to commit through.
        var dispatches = dispatchesEvents && hasUnitOfWork;

        var sb = new StringBuilder();
        sb.Append(dispatches
            ? "/// <summary>MediatR pipeline behavior: commits the unit of work after a successful handler, then dispatches the domain events the handlers recorded.</summary>\n"
            : "/// <summary>MediatR pipeline behavior: commits the unit of work after a successful handler.</summary>\n");
        sb.Append("public sealed class TransactionBehavior<TRequest, TResponse> : MediatR.IPipelineBehavior<TRequest, TResponse>\n");
        sb.Append(Indent).Append("where TRequest : notnull\n{\n");
        if (hasUnitOfWork)
        {
            sb.Append(Indent).Append("private readonly IUnitOfWork _unitOfWork;\n");
            if (dispatches)
            {
                sb.Append(Indent).Append("private readonly IDomainEventAccumulator _accumulator;\n");
                sb.Append(Indent).Append("private readonly IDomainEventDispatcher _dispatcher;\n");
            }

            sb.Append('\n');
            if (dispatches)
            {
                sb.Append(Indent).Append("public TransactionBehavior(IUnitOfWork unitOfWork, IDomainEventAccumulator accumulator, IDomainEventDispatcher dispatcher)\n");
                sb.Append(Indent).Append("{\n");
                sb.Append(Indent).Append(Indent).Append("_unitOfWork = unitOfWork;\n");
                sb.Append(Indent).Append(Indent).Append("_accumulator = accumulator;\n");
                sb.Append(Indent).Append(Indent).Append("_dispatcher = dispatcher;\n");
                sb.Append(Indent).Append("}\n\n");
            }
            else
            {
                sb.Append(Indent).Append("public TransactionBehavior(IUnitOfWork unitOfWork)\n");
                sb.Append(Indent).Append(Indent).Append("=> _unitOfWork = unitOfWork;\n\n");
            }

            sb.Append(Indent).Append("public async Task<TResponse> Handle(TRequest request, MediatR.RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)\n");
            sb.Append(Indent).Append("{\n");
            sb.Append(Indent).Append(Indent).Append("var response = await next();\n");
            if (dispatches)
            {
                // The accumulator is SCOPED, so events left parked by a commit that failed would be
                // drained — and dispatched — by the next request in the same scope, after ITS commit,
                // announcing a change that was never saved. Drop them before rethrowing.
                sb.Append(Indent).Append(Indent).Append("try\n");
                sb.Append(Indent).Append(Indent).Append("{\n");
                sb.Append(Indent).Append(Indent).Append(Indent).Append("await _unitOfWork.SaveChangesAsync(cancellationToken);\n");
                sb.Append(Indent).Append(Indent).Append("}\n");
                sb.Append(Indent).Append(Indent).Append("catch\n");
                sb.Append(Indent).Append(Indent).Append("{\n");
                sb.Append(Indent).Append(Indent).Append(Indent).Append("// The commit failed: its recorded events must never be dispatched, not even by a later request in this scope.\n");
                sb.Append(Indent).Append(Indent).Append(Indent).Append("_accumulator.Drain();\n");
                sb.Append(Indent).Append(Indent).Append(Indent).Append("throw;\n");
                sb.Append(Indent).Append(Indent).Append("}\n\n");
                sb.Append(Indent).Append(Indent).Append("foreach (var domainEvent in _accumulator.Drain())\n");
                sb.Append(Indent).Append(Indent).Append("{\n");
                sb.Append(Indent).Append(Indent).Append(Indent).Append("await _dispatcher.DispatchAsync(domainEvent, cancellationToken);\n");
                sb.Append(Indent).Append(Indent).Append("}\n\n");
            }
            else
            {
                sb.Append(Indent).Append(Indent).Append("await _unitOfWork.SaveChangesAsync(cancellationToken);\n");
            }

            sb.Append(Indent).Append(Indent).Append("return response;\n");
            sb.Append(Indent).Append("}\n");
        }
        else
        {
            sb.Append(Indent).Append("public Task<TResponse> Handle(TRequest request, MediatR.RequestHandlerDelegate<TResponse> next, CancellationToken cancellationToken)\n");
            sb.Append(Indent).Append(Indent).Append("=> next();\n");
        }

        sb.Append("}\n");
        return new EmittedFile(PathFor(emit, ns, KindFolder.Application, "TransactionBehavior.cs"),
            Assemble(emit, LayerNs(ns, KindFolder.Application), sb.ToString(), usesLinq: false));
    }

    // ----------------------------------------------------------------------
    // DI registration
    // ----------------------------------------------------------------------

    private EmittedFile EmitDiExtension(
        EmitContext emit, string ns, IReadOnlyList<AppRegistration> registrations, bool dispatchesEvents, bool hasRequestHandlers)
    {
        var method = "Add" + ns + "Application";
        var sb = new StringBuilder();
        var doc = $"Registers the {ns} application handlers, validators and query handlers.";
        if (dispatchesEvents)
        {
            // Say it in the generated code, not just the docs: the one dependency this extension does
            // NOT register is the one the consumer must supply.
            doc += " Supply your own IDomainEventDispatcher registration — Koine emits that contract but no implementation.";
        }

        // A context with unbound use cases cannot be registered without their hand-written handlers.
        var takesHandlers = registrations.Any(r => r.Kind is "seam");
        if (takesHandlers)
        {
            doc += $" Takes the hand-written handlers of the unbound use cases, as a {UseCaseHandlerOptionsType(ns)}, and registers each against its contract.";
        }

        WriteXmlDoc(sb, doc, "");
        sb.Append("public static class ").Append(ns).Append("ApplicationServiceCollectionExtensions\n{\n");
        sb.Append(Indent).Append("public static Microsoft.Extensions.DependencyInjection.IServiceCollection ")
          .Append(method).Append("(this Microsoft.Extensions.DependencyInjection.IServiceCollection services")
          .Append(takesHandlers ? $", {UseCaseHandlerOptionsType(ns)} handlers" : string.Empty).Append(")\n");
        sb.Append(Indent).Append("{\n");
        if (takesHandlers)
        {
            sb.Append(Indent).Append(Indent).Append("System.ArgumentNullException.ThrowIfNull(handlers);\n");
        }

        foreach (AppRegistration r in registrations)
        {
            switch (r.Kind)
            {
                case "seam":
                    sb.Append(Indent).Append(Indent).Append("services.AddTransient(typeof(").Append(r.Service)
                      .Append("), handlers.").Append(r.Implementation).Append(".Implementation);\n");
                    break;
                case "handler" when _options.ApplicationMediatr:
                    sb.Append(Indent).Append(Indent).Append("services.AddTransient<").Append(r.Service).Append(", ").Append(r.Implementation).Append(">();\n");
                    break;
                case "handler":
                    sb.Append(Indent).Append(Indent).Append("services.AddTransient<").Append(r.Implementation).Append(">();\n");
                    break;
                case "query":
                    // WriteQueryEndpoint (api layer) always injects the CONCRETE handler type — never
                    // behind IQueryHandler<,>, unlike command/factory handlers' MediatR-mode branch — so
                    // it must be self-registered too, or ASP.NET Core's endpoint-metadata inference can't
                    // recognize it as a service and falls back to an illegal inferred-body GET parameter
                    // (issue #1649). The interface mapping is kept alongside for callers that resolve via
                    // the generic IQueryHandler<TQuery,TResult> contract directly.
                    sb.Append(Indent).Append(Indent).Append("services.AddTransient<").Append(r.Implementation).Append(">();\n");
                    sb.Append(Indent).Append(Indent).Append("services.AddTransient<").Append(r.Service).Append(", ").Append(r.Implementation).Append(">();\n");
                    break;
                default:
                    sb.Append(Indent).Append(Indent).Append("services.AddTransient<").Append(r.Service).Append(", ").Append(r.Implementation).Append(">();\n");
                    break;
            }
        }

        // The two behaviours are emitted only for a context with a command or factory handler to wrap.
        if (_options.ApplicationMediatr && hasRequestHandlers)
        {
            sb.Append(Indent).Append(Indent).Append("services.AddTransient(typeof(MediatR.IPipelineBehavior<,>), typeof(ValidationBehavior<,>));\n");
            sb.Append(Indent).Append(Indent).Append("services.AddTransient(typeof(MediatR.IPipelineBehavior<,>), typeof(TransactionBehavior<,>));\n");

            // Scoped so one accumulator spans a single request: the handlers fill it and
            // TransactionBehavior drains it, and a concurrent request cannot see those events.
            // IDomainEventDispatcher is deliberately NOT registered — Koine emits that contract but
            // never an implementation, so the consumer supplies (and registers) its own.
            if (dispatchesEvents)
            {
                sb.Append(Indent).Append(Indent).Append("services.AddScoped<IDomainEventAccumulator, DomainEventAccumulator>();\n");
            }
        }

        sb.Append(Indent).Append(Indent).Append("return services;\n");
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");
        return new EmittedFile(PathFor(emit, ns, KindFolder.Application, $"{ns}ApplicationServiceCollectionExtensions.cs"),
            Assemble(emit, LayerNs(ns, KindFolder.Application), sb.ToString(), usesLinq: false, DependencyInjectionUsing));
    }
}
