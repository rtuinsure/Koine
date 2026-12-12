using System.Collections.Frozen;

namespace Koine.Compiler.Emit;

/// <summary>
/// A Koine construct, or an opt-in emit option, that a code target may not be able to emit yet
/// (issue #2221, ADR 0033). Each value names a <em>Koine</em> concept (the row of the target feature
/// matrix it stands for is in brackets), never a target-language one, so the set stays target-agnostic.
/// An emitter declares the values it cannot emit through <see cref="IEmitter.UnsupportedConstructs"/>;
/// <see cref="Services.KoineCompiler"/> then warns once per occurrence instead of letting the construct
/// silently vanish from the output.
/// </summary>
public enum EmitConstruct
{
    /// <summary>A <c>versioned</c> aggregate's optimistic concurrency [T12].</summary>
    VersionedAggregate,

    /// <summary>A <c>states</c> block's legal-transition guards [T15].</summary>
    StateMachine,

    /// <summary>A <c>spec</c> declaration [T17].</summary>
    Specification,

    /// <summary>A domain service's operations [T18].</summary>
    DomainService,

    /// <summary>An application-service use case [A02].</summary>
    UseCase,

    /// <summary>A use case's binding to the command or factory it invokes [A10].</summary>
    UseCaseBinding,

    /// <summary>A <c>policy</c> reacting to an event [A05].</summary>
    Policy,

    /// <summary>A <c>subscribe</c> to another context's integration event [A08].</summary>
    Subscriber,

    /// <summary>An anti-corruption-layer translator on a context-map relation [S04].</summary>
    AclTranslator,

    /// <summary>The <c>application</c> value of <c>--layers</c> [A09].</summary>
    ApplicationLayer,

    /// <summary>The <c>infrastructure</c> value of <c>--layers</c> [O01–O03].</summary>
    InfrastructureLayer,

    /// <summary>The <c>api</c> value of <c>--layers</c> [O04].</summary>
    ApiLayer,

    /// <summary>The <c>realtime</c> value of <c>--layers</c> [O05].</summary>
    RealtimeLayer,

    /// <summary>The <c>layerFirst</c> layout and its architecture test [O06].</summary>
    LayerFirstLayout,

    /// <summary>The <c>--reference-only</c> contract surface [O07].</summary>
    ReferenceOnly,

    /// <summary>The <c>--source-maps</c> debug info [O07].</summary>
    SourceMaps,

    /// <summary>
    /// A conditional assignment in a command body: <c>field -&gt; value when condition</c>. Unlike every
    /// other construct, a target that lacks it cannot leave it out: it would assign unconditionally.
    /// So a use of it on such a target is an ERROR (<c>KOI1703</c>), never the <c>KOI1701</c> warning.
    /// </summary>
    ConditionalAssignment,

    /// <summary>
    /// A numeric operation on a single value: <c>x.abs</c>, <c>a.min(b)</c>, <c>a.max(b)</c>,
    /// <c>x.clamp(low, high)</c> [T24]. Unlike the constructs above, an expression cannot be left out
    /// of the generated code, so a use of one on a target that lacks it is an ERROR (<c>KOI1704</c>),
    /// never the <c>KOI1701</c> notice.
    /// </summary>
    NumericOperation,

    /// <summary>
    /// A call of a domain-service operation from an expression (<c>Rates.commission(gross, rate)</c>).
    /// Like <see cref="NumericOperation"/> it is part of an expression, so a use on a target that lacks
    /// it is an ERROR (<c>KOI1705</c>), never the <c>KOI1701</c> notice.
    /// </summary>
    OperationCall,

    /// <summary>
    /// An integer literal outside the 32-bit range (-2147483648 to 2147483647), such as
    /// <c>3000000000</c> [T26]. A target whose <c>Int</c> is 32 bits cannot write it as an <c>Int</c>,
    /// and an expression cannot be left out, so a use of one there is an ERROR (<c>KOI1706</c>).
    /// </summary>
    WideIntegerLiteral,

    /// <summary>
    /// A read of a Guid or sequence key's <c>value</c> other than a comparison with another key's value
    /// of the same kind [T27]. Koine has no Guid or 64-bit integer type yet, so a target that cannot
    /// write the read where it stands refuses it with an ERROR (<c>KOI1707</c>).
    /// </summary>
    UntypedIdentityValue,

    /// <summary>
    /// A read of an optional value where it must be present, covered by a check the old rules did not
    /// follow: the right side of <c>&amp;&amp;</c> or <c>||</c>, or a statement after a <c>requires</c>
    /// [T28]. A target that does not read the value out there refuses the read with an ERROR
    /// (<c>KOI1708</c>); reads the old rules accepted are not refused.
    /// </summary>
    NarrowedRead,
}

/// <summary>Helpers for <see cref="EmitConstruct"/> declarations.</summary>
public static class EmitConstructs
{
    /// <summary>The empty declaration: the emitter supports every construct (the C# reference, doc emitters).</summary>
    public static readonly IReadOnlySet<EmitConstruct> None = FrozenSet<EmitConstruct>.Empty;

    /// <summary>
    /// The option-driven constructs a build asks for through <paramref name="options"/>: each
    /// <c>--layers</c> value beyond <c>domain</c>, the <c>layerFirst</c> layout (or its architecture
    /// test), <c>--reference-only</c> and <c>--source-maps</c>.
    /// </summary>
    public static IEnumerable<EmitConstruct> RequestedBy(EmitterOptions options)
    {
        foreach (var layer in (options.Layers ?? string.Empty)
                     .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            EmitConstruct? construct = layer.ToLowerInvariant() switch
            {
                "application" => EmitConstruct.ApplicationLayer,
                "infrastructure" => EmitConstruct.InfrastructureLayer,
                "api" => EmitConstruct.ApiLayer,
                "realtime" => EmitConstruct.RealtimeLayer,
                _ => null,
            };
            if (construct is { } c)
            {
                yield return c;
            }
        }

        if (options.EmitArchTest || string.Equals(options.Layout, "layerFirst", StringComparison.OrdinalIgnoreCase))
        {
            yield return EmitConstruct.LayerFirstLayout;
        }

        if (options.ReferenceOnly)
        {
            yield return EmitConstruct.ReferenceOnly;
        }

        if (options.EmitSourceMaps)
        {
            yield return EmitConstruct.SourceMaps;
        }
    }
}
