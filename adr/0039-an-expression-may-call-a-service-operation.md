---
id: 0039
title: An expression may call a domain-service operation that has a body
status: proposed
date: 2026-12-11
tags: [language, expressions, targets]
links:
  - { type: relates-to, target: 0037 }
  - { type: relates-to, target: 0038 }
  - { type: relates-to, target: 0033 }
---

# An expression may call a domain-service operation that has a body

## Context and Problem Statement

A formula is often used in more than one place. The commission on a premium is the same
calculation for new business, a mid-term adjustment and a renewal. Koine has two homes for a
formula: a derived member, which belongs to one type, and a domain-service operation with a body,
`operation commission(gross: Decimal, rate: Decimal): Decimal = gross * rate`, which belongs to
none. The operation already parses and already generates a method, but nothing in the model can
call it: `Rates.commission(gross, rate)` is rejected as an unknown field and an unknown operation.
So a shared formula is either copied into each command or left to hand-written code.

How should a model call a formula it has already declared?

## Considered Options

* A new `fn` declaration with its own call syntax, `commission(gross, rate)`.
* Make an operation with a body callable as `Service.operation(args)`.
* Inline a `let`-like macro at each use, with no call in the generated code.

## Decision Outcome

Chosen option: "make an operation with a body callable as `Service.operation(args)`", because the
declaration and its generated method already exist, and the call already parses as the existing
call node, so nothing is added to the grammar.

* **The receiver is a service, not a value.** In `Rates.commission(gross, rate)` the name before
  the dot is a service of the caller's own context. A name bound in the expression's scope (a
  member, a parameter, a `let` or lambda name) always wins, so no model that was valid changes its
  meaning: the form was an error before.
* **Every operation of the service has a body.** A service with an operation left for hand-written
  code has no implementation the model knows of, so none of its operations can be called
  (`KOI0226`). Formulas go in a service of their own.
* **Arguments are checked like any assignment.** The count must match, each argument must be
  assignable to its parameter (an Int for a Decimal is), and an optional value for a required
  parameter must be narrowed first (`KOI0402`).
* **An operation must not call itself.** A call cycle, direct or through other operations and
  across services, is an error (`KOI0227`). A call is then replaceable by the operation's body
  with the arguments in place of the parameters, which is how the scenario interpreter evaluates
  it and how a prover can read it. The check follows calls between operations only: an operation
  that reaches itself through a derived member or a spec of a value it is given (a tree's total
  that sums its children's totals) is accepted, because that recursion follows the data and
  ends with it. Such an operation is not replaceable by a closed formula, and a prover has to
  treat it as a recursive definition.
* **An operation named `round` cannot be called** (`KOI0226`): `x.round(Gross)` is the rounding
  of [ADR 0038](0038-rounding-is-stated-in-the-model.md), whose arguments name a point or a
  mode, not values.
* **A field with a state machine cannot take its value from an operation** (`KOI0226`): the
  state machine checks a transition by the state's name.
* **A stored default cannot call an operation** (`KOI0226`): a default is written out as a
  constant. A derived member may.
* **Other targets refuse it.** Like a numeric operation (ADR 0037), a call is part of an
  expression and cannot be left out, so a target without it reports the error `KOI1705` for each
  call and emits nothing. Only C# implements it for now.

In C# the call is `new Rates().Commission(gross, rate)`. The generated service class has no state
and, because every operation has a body, is concrete; its shape is unchanged. Where the expression
is emitted outside the service's own context (a shared-kernel type, or another context's request
validator restating an imported value's invariant) the class is named in full,
`new global::Pricing.Rates()`, so that it resolves there and is never that context's own service.

A call guarded by `when` (`half: Decimal? = Rates.gross(qty) when qty.isPresent`) is absent when
its condition is false. A call takes its argument present, so, unlike guarded arithmetic, it cannot
be left to yield absent by itself: the guarded value is typed optional, and the C# is
`(Qty is not null ? (decimal?)(new Rates().Gross(Qty.Value)) : null)`. The same holds for a guarded
numeric operation or rounding (ADR 0037, ADR 0038). A member that must be present cannot take such
a value (`KOI0401`).

### Confirmation

`OperationCallTests` compiles the emitted C# for each argument shape, checks every refusal, and runs
a command that computes through three operations on both the compiled C# and the scenario
interpreter. `TargetCapabilityTests.An_operation_call_is_emitted_or_refused_never_left_out` covers
the seven targets.

## Consequences

* Good, because a formula is declared once and used by any member, invariant, guard, command or
  other operation of its context.
* Good, because nothing that was valid changes, and no generated shape changes for a model that
  makes no call.
* Good, because a call is transparent: no recursion, no state, and a body that reads only its
  parameters.
* Bad, because a service that mixes formulas with hand-written operations cannot be called; it has
  to be split.
* Bad, because the C# allocates a service object for each call. The class is empty, and the
  generated methods stay instance methods so that existing code calling them does not break.
* Neutral, because a service of another context is not in reach; a shared formula across contexts
  would need a shared kernel or an import, which this decision does not add.
* Neutral, because an operation body may still read `now`. A call does not change that.
