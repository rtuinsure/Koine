namespace Koine.Compiler.Ast;

/// <summary>
/// A call from an expression to a domain-service operation that has a body:
/// <c>Rates.commission(gross, rate)</c>. The receiver is the bare name of a service declared in the
/// caller's own context, and the result is the operation's body with the arguments in place of its
/// parameters. The checker, the type resolver, the emitters and the scenario interpreter all resolve
/// a call through here, so they cannot disagree about which service and operation it names.
///
/// <para>A name bound in the expression's own scope (a member, a parameter, a <c>let</c> or lambda
/// name) always wins over a service of the same name. Only the caller knows its scope, so each one
/// tests that before it asks.</para>
/// </summary>
internal static class OperationCall
{
    /// <summary>The service and the operation one call names.</summary>
    internal readonly record struct Resolved(ServiceDecl Service, OperationDecl Operation);

    /// <summary>
    /// The service <paramref name="call"/>'s receiver names in <paramref name="context"/>, or
    /// <c>null</c> when the receiver is not a bare name or no service of that context has it. A
    /// <c>null</c> context (a resolver built without one) searches every context.
    /// </summary>
    internal static ServiceDecl? ServiceOf(CallExpr call, ModelIndex index, string? context)
    {
        if (call.Target is not IdentifierExpr receiver)
        {
            return null;
        }

        foreach (ContextNode ctx in index.Model.Contexts)
        {
            if (context is not null && ctx.Name != context)
            {
                continue;
            }

            foreach (ServiceDecl service in ctx.Services)
            {
                if (service.Name == receiver.Name)
                {
                    return service;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// The service and operation <paramref name="call"/> names, or <c>null</c> when it is not a
    /// call the model can make: no such service or operation, an operation without a body, or the
    /// wrong number of arguments (the checker says which).
    /// </summary>
    internal static Resolved? Resolve(CallExpr call, ModelIndex index, string? context)
    {
        if (ServiceOf(call, index, context) is not { } service)
        {
            return null;
        }

        foreach (OperationDecl operation in service.Operations)
        {
            if (operation.Name == call.Method)
            {
                return operation.Body is not null
                       && operation.Parameters.Count == call.Args.Count
                       && HasCallableName(operation)
                       && IsCallable(service)
                    ? new Resolved(service, operation)
                    : null;
            }
        }

        return null;
    }

    /// <summary>
    /// An operation named <c>round</c> cannot be called: <c>x.round(Gross)</c> is the rounding, whose
    /// arguments name a rounding point or a mode, and every walker of an expression reads a call spelt
    /// that way so. The operation may still be declared and called from hand-written code.
    /// </summary>
    internal static bool HasCallableName(OperationDecl operation) => operation.Name != RoundingCall.Op;

    /// <summary>The bounded context that declares <paramref name="service"/>, or <c>null</c> if the model does not hold it.</summary>
    internal static string? ContextOf(ServiceDecl service, ModelIndex index)
    {
        foreach (ContextNode ctx in index.Model.Contexts)
        {
            foreach (ServiceDecl declared in ctx.Services)
            {
                if (ReferenceEquals(declared, service))
                {
                    return ctx.Name;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// A service the model can call has a body for every operation. One with an operation left for
    /// hand-written code has no implementation the model knows of, so none of it can be called.
    /// </summary>
    internal static bool IsCallable(ServiceDecl service) => service.Operations.All(o => o.Body is not null);

    /// <summary>
    /// The operation calls inside <paramref name="expr"/> that the checker resolved, in the order
    /// they are written.
    /// </summary>
    internal static IReadOnlyList<CallExpr> CallsIn(Expr expr, ModelIndex index)
    {
        var finder = new Finder(index);
        finder.Visit(expr);
        return finder.Found;
    }

    private sealed class Finder(ModelIndex index) : ExprWalker
    {
        public List<CallExpr> Found { get; } = [];

        protected override void VisitCall(CallExpr n)
        {
            if (index.TryGetOperationCall(n, out _))
            {
                Found.Add(n);
            }

            base.VisitCall(n);
        }
    }
}
