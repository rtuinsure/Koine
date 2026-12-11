---
id: 0037
title: Numeric operations on a single value are member operations, and a percent literal is a Decimal
status: proposed
date: 2026-12-11
tags: [language, expressions, targets]
links:
  - { type: relates-to, target: 0033 }
---

# Numeric operations on a single value are member operations, and a percent literal is a Decimal

## Context and Problem Statement

A Koine expression has `+ - * /`, comparisons, `if … then … else` and `let … in …`, but no way to
take an absolute value, the smaller or larger of two numbers, or a value held between two bounds;
`min` and `max` exist only as collection aggregates with a lambda (`xs.min(l => l.amount)`). A rate
has to be written `0.175`, not `17.5%`. Pricing and tax formulas therefore stay in hand-written
code beside the model.

Two questions: what should these operations look like in the language, and what does a target that
has not implemented them do with a model that uses them?

## Considered Options

* Member operations on the existing expression nodes: `x.abs`, `a.min(b)`, `a.max(b)`,
  `x.clamp(low, high)`.
* Free functions: `abs(x)`, `min(a, b)`, `max(a, b)`, `clamp(x, low, high)`.
* New binary operators.

For the percent literal: a new literal kind carried to every target, or a spelling of a Decimal
literal resolved while the model is built.

## Decision Outcome

Chosen option: "member operations on the existing expression nodes", because it adds no expression
node. `x.abs` is a `MemberAccessExpr` and `a.min(b)` a `CallExpr`, the nodes `raw.trim` and
`code.startsWith("x")` already use, so the grammar, the syntax tree, the bound tree, the formatter
and every tool that walks expressions are untouched. A free-function form needs a new node, which
every `ExprVisitor`, all seven expression translators and any external tool reading the model would
have to learn at once. It can be added later as a second spelling of the same operations.

We will:

* add `abs` as a no-argument member operation, and `min`, `max` and `clamp` as call operations, on
  an `Int` or a `Decimal` receiver. Arguments are `Int` or `Decimal`; the result is `Decimal` when
  the receiver or any argument is, else `Int`, the same promotion as arithmetic. Optional operands
  must be guarded first;
* keep the collection aggregates `min`/`max` as they are. The two are told apart by the receiver's
  type and by the argument: a lambda there, a value here;
* define `x.clamp(low, high)` as `low.max(x.min(high))`. It is total: when `low > high` the result
  is `low`. C# emits `System.Math.Max(low, System.Math.Min(x, high))`, not `System.Math.Clamp`,
  which throws on crossed bounds;
* let a declared member shadow an operation of the same name, as for every other member operation,
  and let a declared `spec` of that name on the receiver's type do the same. An operation applies
  only where the receiver is known to be an `Int` or a `Decimal`; a receiver of unknown type is
  handled as it was before the operations existed;
* leave `abs` of the smallest `Int` an overflow: the emitted `System.Math.Abs` throws
  `System.OverflowException`, and the scenario interpreter reports an arithmetic overflow, so the
  two agree that there is no value;
* add a percent literal, `20%` or `17.5%`, with the `%` touching the number. The model builder turns
  it into the Decimal literal one hundredth the size (`0.20`, `0.175`), by moving the point in the
  digits, and keeps the written form for the formatter. No later stage, target or tool sees a new
  kind of literal;
* report a non-numeric receiver or argument as `KOI0223`;
* add `EmitConstruct.NumericOperation` (matrix row T24). An expression cannot be left out of the
  output, so a use of one of these operations on a target that declares the construct unsupported
  is the **error** `KOI1704`, never the `KOI1701` "left out" warning of ADR 0033. The expression
  checker, which alone knows whether `x.abs` is the operation or a declared member, records each
  resolved use; the target capability check reads that record. `KOI1704` bypasses the diagnostic
  filter: a severity override or a `koine:disable` comment cannot lower it, because the emitter it
  would let the model through to has no lowering for the operation.

Only the C# emitter and the scenario interpreter implement the operations in this change. The other
six targets declare `NumericOperation` unsupported.

## Consequences

* Good: the operations cost no new syntax-tree shape, so tools that read a Koine model keep working
  and need only learn four operation names.
* Good: a target without them stops the build at the use, with the source position, instead of
  throwing from inside its translator or emitting something else.
* Good: a percent literal needs nothing from any target.
* Neutral: `total.min(cap)` reads less like the mathematics than `min(total, cap)`.
* Neutral: `abs` takes no parentheses and `min` does, following the split Koine already has between
  member and call operations; `x.abs()` gets its own message.
* Bad: TypeScript, Python and Java no longer cover every matrix row until they implement T24.
* Bad: no remainder operator is added; `%` now means percent only, which a later modulo would have
  to spell differently.

Not decided here: user-defined functions, and iteration (`range`, `fold`). Rounding is decided in
ADR 0038.
