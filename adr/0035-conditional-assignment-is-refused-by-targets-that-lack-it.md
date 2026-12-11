---
id: 0035
title: A `when` on a command assignment is a conditional assignment, staged target by target behind a refusal
status: proposed
date: 2026-12-11
tags: [language, emitters, diagnostics, targets]
links:
  - { type: relates-to, target: 0033 }
---

# A `when` on a command assignment is a conditional assignment, staged target by target behind a refusal

## Context and Problem Statement

`when` is part of the expression grammar (`guardExpr`), so a command body may say

```koine
command review(limit: Decimal) {
  flagged -> true when amount > limit
  note -> "large" when amount > limit
}
```

An author reads that as "assign only when the condition holds". No target emitted that. A guard is
a rule form, `!condition || value`, which is right for `invariant total > 0 when status == Placed`
and wrong for an assigned value. The C# emitter produced

```csharp
Flagged = (!(Amount > limit) || true);   // always true
Note = "large";                          // the condition is gone
```

The model compiled with no diagnostic, and the Bool case still looks as if it tests the amount.

The constraints on a fix:

* The wrong code has to stop being emitted now, for every target, before any target is taught the
  right code.
* Seven emitters and two scenario engines (`ScenarioInterpreter`, `ScenarioExecutor`) each handle a
  command's assignments in their own code. Not every target's toolchain is on every machine, so they
  cannot all be changed and proven in one change.
* [ADR 0033](0033-emitters-declare-the-constructs-they-cannot-emit.md) already lets an emitter
  declare a construct it cannot emit, but its `KOI1701` is a *warning* that the construct "is left out
  of the generated code". A conditional assignment cannot be left out: the assignment is still
  emitted, without its condition.
* A guard is legitimate elsewhere and must keep its meaning: on an optional derived member
  (`half: Int? = qty / 2 when qty.isPresent`), in a rule, and below the top of a Bool expression.

## Considered Options

1. **Leave it.** Rejected: it emits plausible-looking wrong code with no diagnostic.
2. **Refuse it for good.** A compile error on any assignment whose value is a top-level guard, with
   the `if … then … else field` spelling as the fix. Small and safe, but it rejects the reading every
   author has of the line, and `if … else field` restates the field and writes it back even when
   nothing changes.
3. **Implement it for every target in one change.** The right end state, but it cannot be verified in
   one place, and until it lands the wrong code keeps being emitted.
4. **Stage it behind a refusal.** Refuse first; then implement target by target, each target lifting
   its own refusal once its output is tested.

## Decision Outcome

Chosen option: "Stage it behind a refusal", because it stops the wrong code at once, never lets a
target emit it again, and lets each target be done and proven on its own.

We will:

* **Stage 1: refuse.** `field -> value when condition` in a command body, and the same guard on a
  factory initialization, is the error `KOI0509`.
* **Stage 2: give it its meaning.** In a command body, `field -> value when condition` assigns the
  field only when the condition holds, and the field keeps its value otherwise. The guard stays in
  `Transition.Value` as the `GuardExpr` the parser built, so no printer or walker needs a second
  shape; `Transition.GetCondition()` and `GetAssigned()` take it apart for what runs or emits it.
  The C# emitter writes `if (condition) { … }` around the assignment *and* its state-machine guard,
  since a transition that does not happen cannot be an illegal one. Both scenario engines skip the
  assignment when the condition fails.
* **Refuse it per target with an error, not `KOI1701`.** A new `EmitConstruct.ConditionalAssignment`
  is declared in `<Target>Emitter.Capabilities.cs` like any other gap, and has a row (T23) in the
  target feature matrix. Its use on a target that declares it is the error `KOI1703`, which no flag
  is needed to enable and which stops the build before anything is emitted.
* **Stage 3: add targets one at a time.** A target's change deletes its declaration line, flips its
  matrix cell, and comes with a test that runs its output with the condition true and false.
  Python is the first, proven by running the emitted package.
* **Keep these rules** in every stage:
  * the condition must be a Bool (`KOI0510`);
  * the assigned value is checked against the field as before, and a conditional transition to an
    unreachable state is still `KOI0703`;
  * a conditional assignment does not narrow an optional field for a later `emit` (#1840), because
    it may not have run;
  * a factory initialization stays refused (`KOI0509`): a new aggregate has no earlier value to keep;
  * the `when` is the outermost part of the value: under a `let` it is the let's body, which would
    assign unconditionally, so it is refused (`KOI0509`);
  * a `when` deeper in the value (an operand, a branch of an `if`, a lambda body) is the rule form,
    and a rule is a plain Bool: after any other value, an optional Bool included, the emitters would
    write the value and drop the condition, so it is refused (`KOI0509`);
  * the refusal is decided from the diagnostics the build is left with: an error the build
    suppresses or lowers elsewhere does not stop the target check;
  * a precondition that names a state restates the legal-transition guard of the first assignment
    to that field only, so a later assignment in the same command keeps its guard;
  * assignments run in order, so a condition reads what the lines above it wrote.

## Consequences

* Good: the line means what it reads as, and the generated code is the `if` an author would write.
* Good: from stage 1 on, no build emits the wrong code. A model that used the form fails to build
  for a target that lacks it, with the fix in the message, instead of misbehaving at run time.
* Good: a target's parity change stays local, as under ADR 0033: one line, one cell, one test.
* Neutral: `field -> if condition then value else field` keeps working everywhere and remains the
  spelling for a model that must build for a target still at ❌, except on a field a `states` block
  governs: that value is not a literal state, so no target checks it against the state machine, and
  the `KOI1703` message does not suggest it there.
* Neutral: the refusal is not an ordinary diagnostic. A `koine:disable` comment or a severity override
  cannot remove or lower `KOI1703`, because without it the target would emit the wrong code.
* Bad: this is a breaking change for any model that already wrote the form. In stage 1 it stops
  compiling; from stage 2 it compiles for C# with a different (the intended) behaviour. In particular
  `note -> x when x.isPresent` on an optional field used to assign `x` regardless and now leaves the
  field alone when `x` is absent.
* Bad: `ConditionalAssignment` is the first construct whose ❌ means "refused" where every other ❌
  means "left out with a warning". The matrix legend and ADR 0033 describe only the second; row T23
  says so in its evidence, and `TargetCapabilityTests` keeps a separate list of refused constructs.
* Bad: an external emitter that declares nothing is trusted to implement it (as in ADR 0033). One
  written before this decision would emit the old, wrong code with no diagnostic.
* Bad: the refusal depends on the chosen target, so only a build for that target reports it. A plain
  validation, and the editor, accept the model.
* Not covered: a guard on an `emit` or `publish` argument or on a `result` still has the rule
  meaning, and a conditional `emit` is not expressible. Those are a separate decision.
