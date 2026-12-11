using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The runtime-support slice of <see cref="CSharpEmitter"/>: the once-emitted base
/// types every generated model shares (DomainInvariantViolationException, ValueObject,
/// IAggregateRoot, the event markers, ConcurrencyConflictException, Range&lt;T&gt;).
/// Split out as a partial to keep the orchestrating emitter focused; these files live
/// in the Koine.Runtime namespace and never reference user types.
/// </summary>
public sealed partial class CSharpEmitter
{
    // ----------------------------------------------------------------------
    // Runtime support
    // ----------------------------------------------------------------------

    private const string RuntimeNamespace = "Koine.Runtime";

    private EmittedFile EmitRuntimeException(EmitContext emit)
    {
        var sb = new StringBuilder();
        sb.Append("/// <summary>Thrown when a domain invariant or illegal state transition is violated.</summary>\n");
        sb.Append("public sealed class DomainInvariantViolationException : Exception\n");
        sb.Append("{\n");
        sb.Append(Indent).Append("public string TypeName { get; }\n");
        sb.Append(Indent).Append("public string Rule { get; }\n\n");
        sb.Append(Indent).Append("public DomainInvariantViolationException(string type, string rule)\n");
        sb.Append(Indent).Append(Indent)
          .Append(": base($\"Invariant violated on {type}: {rule}\") { TypeName = type; Rule = rule; }\n");
        sb.Append("}\n");

        return new EmittedFile($"{FolderFor(RuntimeNamespace)}/DomainInvariantViolationException.cs",
            Assemble(emit, RuntimeNamespace, sb.ToString(), usesLinq: false));
    }

    private EmittedFile EmitAggregateRootInterface(EmitContext emit)
    {
        var sb = new StringBuilder();
        sb.Append("/// <summary>Marks an entity as the consistency boundary (root) of an aggregate.</summary>\n");
        sb.Append("public interface IAggregateRoot { }\n");
        return new EmittedFile($"{FolderFor(RuntimeNamespace)}/IAggregateRoot.cs",
            Assemble(emit, RuntimeNamespace, sb.ToString(), usesLinq: false));
    }

    private EmittedFile EmitDomainEventInterface(EmitContext emit)
    {
        var sb = new StringBuilder();
        sb.Append("/// <summary>A fact that happened in the domain, recorded by an aggregate.</summary>\n");
        sb.Append("public interface IDomainEvent\n");
        sb.Append("{\n");
        sb.Append(Indent).Append("DateTimeOffset OccurredOn { get; }\n");
        sb.Append("}\n");
        return new EmittedFile($"{FolderFor(RuntimeNamespace)}/IDomainEvent.cs",
            Assemble(emit, RuntimeNamespace, sb.ToString(), usesLinq: false));
    }

    /// <summary>
    /// Emits the generated <c>Result&lt;T&gt;</c> once into Koine.Runtime, a sibling of
    /// <see cref="EmitDomainEventInterface"/>. Emitted only under the <c>--app-not-found result</c>
    /// policy (W1, #1041): a handler yields <c>Result&lt;T&gt;.NotFound()</c> on a missing aggregate and
    /// <c>Result&lt;T&gt;.Ok(value)</c> on a hit, so a caller distinguishes a miss from a value without a
    /// nullable reference or a caught exception. A lightweight <c>readonly struct</c> — no allocation, no
    /// third-party dependency.
    /// </summary>
    /// <summary>
    /// Emits the <c>IDomainEventDispatcher</c> contract the Application layer's handlers inject under
    /// <c>--app-dispatch-events</c> (W1, issue #1721). Koine emits the <i>contract</i> only — the
    /// consumer supplies the implementation (an in-process mediator, an outbox relay, a SignalR
    /// broadcaster), exactly as it does for <c>IUnitOfWork</c>. This is the seam a SignalR broadcast
    /// rides (issue #1039).
    /// </summary>
    private EmittedFile EmitDomainEventDispatcherInterface(EmitContext emit)
    {
        var sb = new StringBuilder();
        sb.Append("/// <summary>\n");
        sb.Append("/// Dispatches a domain event an aggregate recorded, after the transaction commits.\n");
        sb.Append("/// An implementation that reacts by running a generated command handler resolves it from a NEW\n");
        sb.Append("/// scope: the calling request's unit of work has served its command and refuses another, and that\n");
        sb.Append("/// error would reach the caller after the commit.\n");
        sb.Append("/// </summary>\n");
        sb.Append("public interface IDomainEventDispatcher\n");
        sb.Append("{\n");
        sb.Append(Indent).Append("Task DispatchAsync(IDomainEvent domainEvent, CancellationToken ct = default);\n");
        sb.Append("}\n");
        return new EmittedFile($"{FolderFor(RuntimeNamespace)}/IDomainEventDispatcher.cs",
            Assemble(emit, RuntimeNamespace, sb.ToString(), usesLinq: false));
    }

    /// <summary>
    /// Emits the <c>IDomainEventAccumulator</c> contract used only in MediatR mode under
    /// <c>--app-dispatch-events</c> (W1, issue #1721). There the commit is deferred out of the
    /// handler into <c>TransactionBehavior</c>, which is generic over <c>TRequest</c>/<c>TResponse</c>
    /// and so never sees an aggregate — the handler hands its recorded events to this scoped
    /// accumulator before returning, and the behavior drains it after the commit. It collects
    /// <i>events</i> rather than aggregates because <c>IAggregateRoot</c> is a bare marker, so
    /// collecting aggregates would mean forcing a new base interface onto every emitted entity.
    /// </summary>
    private EmittedFile EmitDomainEventAccumulatorInterface(EmitContext emit)
    {
        var sb = new StringBuilder();
        sb.Append("/// <summary>Holds the domain events recorded during a request until the transaction commits.</summary>\n");
        sb.Append("public interface IDomainEventAccumulator\n");
        sb.Append("{\n");
        sb.Append(Indent).Append("void AddRange(IReadOnlyList<IDomainEvent> domainEvents);\n\n");
        sb.Append(Indent).Append("IReadOnlyList<IDomainEvent> Drain();\n");
        sb.Append("}\n");
        return new EmittedFile($"{FolderFor(RuntimeNamespace)}/IDomainEventAccumulator.cs",
            Assemble(emit, RuntimeNamespace, sb.ToString(), usesLinq: false));
    }

    /// <summary>
    /// Emits the default <c>IDomainEventAccumulator</c> implementation — registered scoped, so one
    /// instance spans a single request and its events cannot leak into another's.
    /// </summary>
    private EmittedFile EmitDomainEventAccumulator(EmitContext emit)
    {
        var sb = new StringBuilder();
        sb.Append("/// <summary>The default accumulator: one instance per scope (request).</summary>\n");
        sb.Append("public sealed class DomainEventAccumulator : IDomainEventAccumulator\n");
        sb.Append("{\n");
        sb.Append(Indent).Append("private readonly List<IDomainEvent> _domainEvents = new();\n\n");
        sb.Append(Indent).Append("public void AddRange(IReadOnlyList<IDomainEvent> domainEvents)\n");
        sb.Append(Indent).Append(Indent).Append("=> _domainEvents.AddRange(domainEvents);\n\n");
        sb.Append(Indent).Append("public IReadOnlyList<IDomainEvent> Drain()\n");
        sb.Append(Indent).Append("{\n");
        // Snapshot before clearing so a dispatch that itself records new events cannot mutate the
        // list being iterated.
        sb.Append(Indent).Append(Indent).Append("var drained = _domainEvents.ToArray();\n");
        sb.Append(Indent).Append(Indent).Append("_domainEvents.Clear();\n");
        sb.Append(Indent).Append(Indent).Append("return drained;\n");
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");
        return new EmittedFile($"{FolderFor(RuntimeNamespace)}/DomainEventAccumulator.cs",
            Assemble(emit, RuntimeNamespace, sb.ToString(), usesLinq: false));
    }

    private EmittedFile EmitResult(EmitContext emit)
    {
        var sb = new StringBuilder();
        sb.Append("/// <summary>The outcome of an operation that may not find its target: a value, or a not-found miss.</summary>\n");
        sb.Append("public readonly struct Result<T>\n");
        sb.Append("{\n");
        sb.Append(Indent).Append("private readonly T? _value;\n\n");
        sb.Append(Indent).Append("private Result(bool isSuccess, T? value)\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("IsSuccess = isSuccess;\n");
        sb.Append(Indent).Append(Indent).Append("_value = value;\n");
        sb.Append(Indent).Append("}\n\n");
        sb.Append(Indent).Append("/// <summary>True when the operation produced a value; false when the target was not found.</summary>\n");
        sb.Append(Indent).Append("public bool IsSuccess { get; }\n\n");
        sb.Append(Indent).Append("/// <summary>True when the target aggregate was not found.</summary>\n");
        sb.Append(Indent).Append("public bool IsNotFound => !IsSuccess;\n\n");
        sb.Append(Indent).Append("/// <summary>The produced value; throws when this result is a not-found miss.</summary>\n");
        sb.Append(Indent).Append("public T Value => IsSuccess\n");
        sb.Append(Indent).Append(Indent).Append("? _value!\n");
        sb.Append(Indent).Append(Indent).Append(": throw new InvalidOperationException(\"Result has no value; it is a not-found miss.\");\n\n");
        sb.Append(Indent).Append("/// <summary>A successful result carrying <paramref name=\"value\"/>.</summary>\n");
        sb.Append(Indent).Append("public static Result<T> Ok(T value) => new(true, value);\n\n");
        sb.Append(Indent).Append("/// <summary>A not-found result: the target aggregate was absent.</summary>\n");
        sb.Append(Indent).Append("public static Result<T> NotFound() => new(false, default);\n");
        sb.Append("}\n");

        return new EmittedFile($"{FolderFor(RuntimeNamespace)}/Result.cs",
            Assemble(emit, RuntimeNamespace, sb.ToString(), usesLinq: false));
    }

    /// <summary>Emits the <c>IIntegrationEvent</c> published-language marker once into Koine.Runtime (R14.3).</summary>
    private EmittedFile EmitIntegrationEventInterface(EmitContext emit)
    {
        var sb = new StringBuilder();
        sb.Append("/// <summary>A stable, cross-boundary published-language contract between bounded contexts.</summary>\n");
        sb.Append("public interface IIntegrationEvent\n");
        sb.Append("{\n");
        sb.Append(Indent).Append("DateTimeOffset OccurredOn { get; }\n");
        sb.Append("}\n");
        return new EmittedFile($"{FolderFor(RuntimeNamespace)}/IIntegrationEvent.cs",
            Assemble(emit, RuntimeNamespace, sb.ToString(), usesLinq: false));
    }

    /// <summary>The runtime type a context's use-case handler options are made of.</summary>
    private const string HandlerChoice = "IUseCaseHandlerChoice";

    /// <summary>
    /// Emits the two runtime types behind <c>UseCaseHandler.Of&lt;T&gt;()</c>. The choice is covariant in
    /// its contract, so a choice of a class converts to a choice for any contract that class implements
    /// and to no other: naming a class that does not implement the contract is a compile error, with no
    /// reflection and no check left for run time.
    /// </summary>
    private IEnumerable<EmittedFile> EmitUseCaseHandlerChoice(EmitContext emit)
    {
        var contract = new StringBuilder();
        contract.Append("/// <summary>The class chosen to implement the use-case handler contract <typeparamref name=\"TContract\"/>. Make one with <c>UseCaseHandler.Of&lt;T&gt;()</c>.</summary>\n");
        contract.Append("public interface ").Append(HandlerChoice).Append("<out TContract>\n");
        contract.Append(Indent).Append("where TContract : class\n");
        contract.Append("{\n");
        contract.Append(Indent).Append("System.Type Implementation { get; }\n");
        contract.Append("}\n");
        yield return new EmittedFile($"{FolderFor(RuntimeNamespace)}/{HandlerChoice}.cs",
            Assemble(emit, RuntimeNamespace, contract.ToString(), usesLinq: false));

        var factory = new StringBuilder();
        factory.Append("/// <summary>Names the hand-written class that handles a use case the model does not bind, for the generated registration to register.</summary>\n");
        factory.Append("public static class UseCaseHandler\n");
        factory.Append("{\n");
        factory.Append(Indent).Append("/// <summary>Chooses <typeparamref name=\"TImplementation\"/>. The result is accepted wherever a contract that class implements is asked for.</summary>\n");
        factory.Append(Indent).Append("public static ").Append(HandlerChoice).Append("<TImplementation> Of<TImplementation>()\n");
        factory.Append(Indent).Append(Indent).Append("where TImplementation : class\n");
        factory.Append(Indent).Append(Indent).Append("=> new Choice<TImplementation>();\n\n");
        factory.Append(Indent).Append("private sealed class Choice<TImplementation> : ").Append(HandlerChoice).Append("<TImplementation>\n");
        factory.Append(Indent).Append(Indent).Append("where TImplementation : class\n");
        factory.Append(Indent).Append("{\n");
        factory.Append(Indent).Append(Indent).Append("public System.Type Implementation => typeof(TImplementation);\n");
        factory.Append(Indent).Append("}\n");
        factory.Append("}\n");
        yield return new EmittedFile($"{FolderFor(RuntimeNamespace)}/UseCaseHandler.cs",
            Assemble(emit, RuntimeNamespace, factory.ToString(), usesLinq: false));
    }

    /// <summary>The runtime type a generated handler, or a bound use case, throws for a missing aggregate.</summary>
    private const string NotFoundException = "AggregateNotFoundException";

    /// <summary>
    /// Emits the not-found exception once into Koine.Runtime. It derives from
    /// <c>InvalidOperationException</c>, which the handlers threw before it existed, so a caller that
    /// catches that type still does; one that wants to tell a miss from any other failure (to answer
    /// 404, say) catches this type and reads <c>TypeName</c> and <c>Id</c>.
    /// </summary>
    private EmittedFile EmitAggregateNotFoundException(EmitContext emit)
    {
        var sb = new StringBuilder();
        sb.Append("/// <summary>Thrown when the aggregate a request addresses by identity does not exist.</summary>\n");
        sb.Append("public sealed class ").Append(NotFoundException).Append(" : InvalidOperationException\n");
        sb.Append("{\n");
        sb.Append(Indent).Append("public string TypeName { get; }\n");
        sb.Append(Indent).Append("public object Id { get; }\n\n");
        sb.Append(Indent).Append("public ").Append(NotFoundException).Append("(string type, object id)\n");
        sb.Append(Indent).Append(Indent)
          .Append(": base($\"{type} '{id}' was not found.\") { TypeName = type; Id = id; }\n");
        sb.Append("}\n");

        return new EmittedFile($"{FolderFor(RuntimeNamespace)}/{NotFoundException}.cs",
            Assemble(emit, RuntimeNamespace, sb.ToString(), usesLinq: false));
    }

    /// <summary>
    /// The <c>throw</c> expression for a missing aggregate. <paramref name="identity"/> is a C#
    /// expression of the root's identity type. For an identity type Koine generates, its wrapped
    /// <c>Value</c> is what the message shows, because that type has no <c>ToString</c> of its own and
    /// would print as its type name. An identity the model declares as a value object has no
    /// <c>Value</c>, so it is passed as it is.
    /// </summary>
    private static string ThrowNotFound(ModelIndex index, string context, EntityDecl root, string identity)
    {
        if (DeclaredIdentityValueObject.IsDeclaredIn(index, context, root.IdentityName))
        {
            return $"throw new {NotFoundException}(\"{root.Name}\", {identity})";
        }

        var simple = identity.All(c => char.IsLetterOrDigit(c) || c is '_' or '.');
        return $"throw new {NotFoundException}(\"{root.Name}\", {(simple ? identity : $"({identity})")}.Value)";
    }

    /// <summary>
    /// Emits the optimistic-concurrency exception (R11.4) once into Koine.Runtime,
    /// mirroring <see cref="EmitRuntimeException"/>. A repository's update/remove
    /// contract throws it when a versioned aggregate is saved against a stale version.
    /// </summary>
    private EmittedFile EmitConcurrencyConflictException(EmitContext emit)
    {
        var sb = new StringBuilder();
        sb.Append("/// <summary>Thrown when a versioned aggregate is saved against a stale expected version.</summary>\n");
        sb.Append("public sealed class ConcurrencyConflictException : Exception\n");
        sb.Append("{\n");
        sb.Append(Indent).Append("public string TypeName { get; }\n");
        sb.Append(Indent).Append("public int ExpectedVersion { get; }\n");
        sb.Append(Indent).Append("public int ActualVersion { get; }\n\n");
        sb.Append(Indent).Append("public ConcurrencyConflictException(string type, int expected, int actual)\n");
        sb.Append(Indent).Append(Indent)
          .Append(": base($\"Concurrency conflict on {type}: expected version {expected}, found {actual}.\")\n");
        sb.Append(Indent).Append("{ TypeName = type; ExpectedVersion = expected; ActualVersion = actual; }\n");
        sb.Append("}\n");

        return new EmittedFile($"{FolderFor(RuntimeNamespace)}/ConcurrencyConflictException.cs",
            Assemble(emit, RuntimeNamespace, sb.ToString(), usesLinq: false));
    }

    /// <summary>
    /// Emits the generic <c>Range&lt;T&gt;</c> value object once into Koine.Runtime: a
    /// closed interval over an orderable <c>T</c> with a <c>start &lt;= end</c> construction
    /// invariant, <c>Contains</c>/<c>Overlaps</c>, and structural equality.
    /// </summary>
    private EmittedFile EmitRange(EmitContext emit)
    {
        var sb = new StringBuilder();
        sb.Append("/// <summary>A closed interval [Start, End] over an orderable type, with containment and overlap.</summary>\n");
        sb.Append("public sealed class Range<T> : IEquatable<Range<T>> where T : IComparable<T>\n");
        sb.Append("{\n");
        sb.Append(Indent).Append("public T Start { get; }\n");
        sb.Append(Indent).Append("public T End { get; }\n\n");
        sb.Append(Indent).Append("public Range(T start, T end)\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("if (!(start.CompareTo(end) <= 0))\n");
        sb.Append(Indent).Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("throw new DomainInvariantViolationException(\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append(Indent).Append("type: \"Range\",\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append(Indent).Append("rule: \"start must be less than or equal to end\");\n");
        sb.Append(Indent).Append(Indent).Append("}\n");
        sb.Append(Indent).Append(Indent).Append("Start = start;\n");
        sb.Append(Indent).Append(Indent).Append("End = end;\n");
        sb.Append(Indent).Append("}\n\n");
        sb.Append(Indent).Append("/// <summary>True when value lies within [Start, End] inclusive.</summary>\n");
        sb.Append(Indent).Append("public bool Contains(T value)\n");
        sb.Append(Indent).Append(Indent).Append("=> value.CompareTo(Start) >= 0 && value.CompareTo(End) <= 0;\n\n");
        sb.Append(Indent).Append("/// <summary>True when this range shares at least one point with other.</summary>\n");
        sb.Append(Indent).Append("public bool Overlaps(Range<T> other)\n");
        sb.Append(Indent).Append(Indent).Append("=> Start.CompareTo(other.End) <= 0 && other.Start.CompareTo(End) <= 0;\n\n");
        sb.Append(Indent).Append("public bool Equals(Range<T>? other)\n");
        sb.Append(Indent).Append(Indent).Append("=> other is not null\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("&& EqualityComparer<T>.Default.Equals(Start, other.Start)\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("&& EqualityComparer<T>.Default.Equals(End, other.End);\n");
        sb.Append(Indent).Append("public override bool Equals(object? obj)\n");
        sb.Append(Indent).Append(Indent).Append("=> Equals(obj as Range<T>);\n");
        sb.Append(Indent).Append("public override int GetHashCode()\n");
        sb.Append(Indent).Append(Indent).Append("=> HashCode.Combine(Start, End);\n");
        sb.Append(Indent).Append("public static bool operator ==(Range<T>? left, Range<T>? right)\n");
        sb.Append(Indent).Append(Indent).Append("=> left is null ? right is null : left.Equals(right);\n");
        sb.Append(Indent).Append("public static bool operator !=(Range<T>? left, Range<T>? right)\n");
        sb.Append(Indent).Append(Indent).Append("=> !(left == right);\n");
        sb.Append("}\n");

        return new EmittedFile($"{FolderFor(RuntimeNamespace)}/Range.cs",
            Assemble(emit, RuntimeNamespace, sb.ToString(), usesLinq: false));
    }

    /// <summary>
    /// Emits the canonical DDD <c>ValueObject</c> base class: structural equality
    /// driven by each derived type's <c>GetEqualityComponents()</c>. Value objects
    /// are immutable classes (not records) so every instance is funneled through a
    /// guarded constructor and can never exist in an invalid state.
    /// </summary>
    private EmittedFile EmitValueObjectBase(EmitContext emit)
    {
        var sb = new StringBuilder();
        sb.Append("/// <summary>Base class for value objects: equality by component value, not reference.</summary>\n");
        sb.Append("public abstract class ValueObject\n");
        sb.Append("{\n");
        sb.Append(Indent).Append("/// <summary>The values that define this value object's identity, in order.</summary>\n");
        sb.Append(Indent).Append("protected abstract IEnumerable<object?> GetEqualityComponents();\n\n");
        sb.Append(Indent).Append("public override bool Equals(object? obj)\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("if (obj is null || obj.GetType() != GetType())\n");
        sb.Append(Indent).Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("return false;\n");
        sb.Append(Indent).Append(Indent).Append("}\n");
        sb.Append(Indent).Append(Indent).Append("return GetEqualityComponents().SequenceEqual(((ValueObject)obj).GetEqualityComponents());\n");
        sb.Append(Indent).Append("}\n\n");
        sb.Append(Indent).Append("public override int GetHashCode()\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("var hash = new HashCode();\n");
        sb.Append(Indent).Append(Indent).Append("foreach (var component in GetEqualityComponents())\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("hash.Add(component);\n");
        sb.Append(Indent).Append(Indent).Append("return hash.ToHashCode();\n");
        sb.Append(Indent).Append("}\n\n");
        sb.Append(Indent).Append("public static bool operator ==(ValueObject? left, ValueObject? right)\n");
        sb.Append(Indent).Append(Indent).Append("=> left is null ? right is null : left.Equals(right);\n\n");
        sb.Append(Indent).Append("public static bool operator !=(ValueObject? left, ValueObject? right)\n");
        sb.Append(Indent).Append(Indent).Append("=> !(left == right);\n\n");
        // Collection-typed fields must contribute by their CONTENT, not the wrapper
        // reference. Lists compare order-sensitively; sets and maps order-insensitively.
        sb.Append(Indent).Append("/// <summary>Wraps an ordered collection (list) as a by-element equality component.</summary>\n");
        sb.Append(Indent).Append("protected static object? Ordered(System.Collections.IEnumerable? items)\n");
        sb.Append(Indent).Append(Indent).Append("=> items is null ? null : new SequenceComponent(items, ordered: true);\n\n");
        sb.Append(Indent).Append("/// <summary>Wraps an unordered collection (set/map) as a by-element equality component.</summary>\n");
        sb.Append(Indent).Append("protected static object? Unordered(System.Collections.IEnumerable? items)\n");
        sb.Append(Indent).Append(Indent).Append("=> items is null ? null : new SequenceComponent(items, ordered: false);\n\n");
        sb.Append(Indent).Append("private sealed class SequenceComponent\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("private readonly List<object?> _items = new();\n");
        sb.Append(Indent).Append(Indent).Append("private readonly bool _ordered;\n\n");
        sb.Append(Indent).Append(Indent).Append("public SequenceComponent(System.Collections.IEnumerable items, bool ordered)\n");
        sb.Append(Indent).Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("_ordered = ordered;\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("foreach (var item in items) _items.Add(item);\n");
        sb.Append(Indent).Append(Indent).Append("}\n\n");
        sb.Append(Indent).Append(Indent).Append("public override bool Equals(object? obj)\n");
        sb.Append(Indent).Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("if (obj is not SequenceComponent other || _items.Count != other._items.Count)\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append(Indent).Append("return false;\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("}\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("return _ordered\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append(Indent).Append("? _items.SequenceEqual(other._items)\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append(Indent).Append(": _items.All(x => _items.Count(i => Equals(i, x)) == other._items.Count(i => Equals(i, x)));\n");
        sb.Append(Indent).Append(Indent).Append("}\n\n");
        sb.Append(Indent).Append(Indent).Append("public override int GetHashCode()\n");
        sb.Append(Indent).Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("if (_ordered)\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append(Indent).Append("var hash = new HashCode();\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append(Indent).Append("foreach (var item in _items) hash.Add(item);\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append(Indent).Append("return hash.ToHashCode();\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("}\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("var acc = 0;\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("foreach (var item in _items) acc ^= item?.GetHashCode() ?? 0;\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("return acc;\n");
        sb.Append(Indent).Append(Indent).Append("}\n");
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");

        return new EmittedFile($"{FolderFor(RuntimeNamespace)}/ValueObject.cs",
            Assemble(emit, RuntimeNamespace, sb.ToString(), usesLinq: true));
    }
}
