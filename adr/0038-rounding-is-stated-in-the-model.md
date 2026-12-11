---
id: 0038
title: A rounding states its places and its mode in the model
status: proposed
date: 2026-12-11
tags: [language, expressions, targets]
links:
  - { type: relates-to, target: 0037 }
  - { type: relates-to, target: 0033 }
---

# A rounding states its places and its mode in the model

## Context and Problem Statement

A price is a chain of roundings. Gross is rounded, each commission is rounded from the rounded
gross, tax is rounded from that, and the order and the treatment of an exact half are part of the
figure: change either and the price moves by a penny. Koine has no rounding, so these formulas are
hand-written beside the model, where nothing checks them.

Runtimes do not agree on what "round to 2 places" means. .NET's `Math.Round(x, 2)` rounds a half to
even. SQL Server's `ROUND` and Excel round a half away from zero. A model that only says "round"
would mean something different on each target and to each reader.

How should a rounding be written so that the model alone says what the figure is?

## Considered Options

* `x.round(places)` with the target's own default mode.
* `x.round(places)` with one fixed mode for every target, and no way to state another.
* `x.round(places [, mode])`, plus named rounding points that state both, used as `x.round(Point)`.
* A free function, `round(x, Point)`.

## Decision Outcome

Chosen option: "`x.round(places [, mode])` plus named rounding points", because a calculation is
audited by its rounding points and each one must say what it does.

* A context declares a point: `rounding Gross { places: 2, mode: halfEven }`. A point states
  `places` (0 to 28) and `mode`, each exactly once. A point has no default mode: leaving it out is
  an error (`KOI0225`), so no figure rounds in a way nobody wrote down.
* `x.round(Gross)` rounds with the point's places and mode. `x.round(2)` rounds half to even.
  `x.round(2, halfAwayFromZero)` states the mode at the use. A point takes no second argument.
* The modes are `halfEven` and `halfAwayFromZero`. Half to even is the default of the plain form
  because it does not drift upward over many roundings.
* The places and the mode are written in the model, never computed. A member or a parameter in
  their place is an error, so a prover or a reader sees a fixed scale at every rounding.
* A point's name is unique in the model and can be named from any context, so two contexts cannot
  give `Gross` two meanings.
* The receiver is a `Decimal`.
* The call is the member form, like the operations of ADR 0037: it is a `CallExpr`, so no
  expression node is added. A free function would need a new node in every visitor and translator.
* C# emits `System.Math.Round(x, places, System.MidpointRounding.ToEven | AwayFromZero)`, always
  with the mode written out. The scenario interpreter calls the same function. Every other target
  refuses a model that uses `round` with `KOI1704`, as ADR 0037 set out for numeric operations.

### Confirmation

`RoundingTests` runs each mode on exact halves, on both the compiled C# and the scenario
interpreter, and checks that the two agree. `TargetCapabilityTests` checks that each of the other
six targets refuses each use and does not refuse a point that nothing uses.

## Consequences

* Good: the rounding of a figure can be read from the model, and it is the same on every target
  that implements it.
* Good: a named point gives a reviewer, a test and a prover one thing to refer to ("rounded at
  Gross").
* Good: fixed places and modes keep a rounding a closed formula for a solver.
* Neutral: `rounding` becomes a soft keyword, like every other declaration keyword. It still names
  a member, a parameter or a lambda parameter, and still refers to a type. It can no longer be the
  declared name of a type, an enum member, a command or an event, because those take a plain
  identifier; a model that used it there no longer parses.
* Neutral: an identifier among a rounding's arguments is never a reference. The cycle checks, the
  binder and every `ExprWalker` skip a `round` call's arguments, so a point named like a member or
  a spec is not mistaken for one. No other call is spelt `round(...)` with arguments: a spec takes
  none.
* Neutral: a default that holds a numeric operation (`i: Decimal = 2.125.round(2)`) is written by
  the C# emitter as the literal it works out to, because C# does not accept a call as a parameter
  default. The emitter computes it with the same `System.Math` calls on `decimal`.
* Neutral: a point's arguments are names, not values. `x.round(Gross)` looks like a call with a
  value argument and is not one; the checker handles it apart from other calls.
* Bad: only two modes. Truncation, and rounding up or down, are not expressible yet.
* Bad: a point is global to the model, so two contexts that want different rules for the same word
  must use different names.
* Bad: the other six targets refuse `round` until each implements it with the same two modes.

Not decided here: rounding an `Int` to tens or hundreds, a mode per currency, and how a prover
encodes each mode.
