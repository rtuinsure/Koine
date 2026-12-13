---
id: 0035
title: Child entities change only through their owner, and a refused command is undone whole
status: proposed
date: 2026-12-13
tags: [language, emit-csharp, ef-core, targets]
links:
  - { type: relates-to, target: 0019 }
  - { type: relates-to, target: 0033 }
---

# Child entities change only through their owner, and a refused command is undone whole

## Context and Problem Statement

An aggregate could nest entities, and a root could hold `List<Child>`, but nothing could change one: a
command assigns whole fields, collections cannot be added to, and a child's own commands were `public`, so
any code could run one past the root. A model whose parts have ids, states and rules of their own had to
make each part an aggregate, and lose the rules that span them, or a value object, and lose its behaviour.

How does a command change a child, at any depth, so that the root stays the only way in, and so that the C#
does not do something other than what the model says?

## Considered Options

* Two statements, `list.add(Child.create(…))` and `list.withId(id).command(…)`, that call what the child
  declares.
* Expressions over whole lists (`list.append(…)`, `list.updateWhere(…)`, `x with field = …`), assigned with
  `->`, with the children as value objects.
* Child commands that stay `public`, with the rule left to review.

For keeping the owner the only caller in C#:

* `internal` alone.
* Children as `private` nested classes of their owner.
* `internal`, with a first parameter of a type that only the owner can make.

For a command that is refused half way:

* Check everything first, then change.
* Work on a copy of the aggregate and swap it in.
* Remember the state before, and put it back when anything throws.

## Decision Outcome

Chosen option: "two statements that call what the child declares", because each child keeps its own rules,
states and invariants, and the root's command reads as what happens. The expressions move a child's rules
into its owner, and say nothing about which child changed.

We will:

* read both as statements of a command. `add` and `withId` stay ordinary names, so no model breaks;
* call an entity a child when an entity of its aggregate holds it in a `List`, from the root down. It is held
  in one place only. The semantic model works this out (`ModelIndex.ChildEntitiesOf`), with nothing to declare;
* refuse with a code of its own (KOI1801 to KOI1812) everything the C# could not do, or would do differently
  from the model. A child neither emits nor publishes, since only a root's events are read;
* give every child's `create` its id. The root has to name the child later, and the rest of the model with it;
* run a command's statements in the order they are written, with `requires` first and `emit`, `publish` and
  `result` last;
* make a child's commands `internal` with a first parameter `Owner.ChildKey`. Its constructor is private and
  the owner's only key is in a private field, so other code of the same assembly, which `internal` lets in,
  has nothing to pass; `null` is refused. Nested classes would hide the children from the code that reads
  them. Reflection still gets past it, as it gets past `private`;
* wrap each command of such a root in `try`/`catch`, and put back what `Remember()` kept: fields, lists,
  children at every depth, and the number of recorded events. Checking first would repeat each child's rules
  in the root, and a copy would give a different object from the one a persistence layer tracks;
* map children in EF Core as owned types keyed by their ids, and move a `versioned` root's `Version` in the
  `DbContext` when any row of its aggregate changes. A child has no version, so nothing else would notice two
  saves that each change a different one;
* have each such entity keep copies of the value objects it is given, as EF Core stores an object for one
  owner only;
* refuse the model in every other code target (KOI1702, an error where ADR 0033 warns). A command without one
  of its statements is not a lesser version of it: it is wrong.

## Consequences

* Good: a root's rules can read every child, in memory, after every change.
* Good: after a refusal the aggregate can still be used, or saved, as it was.
* Good: a model that nests entities and uses neither statement compiles for every target, as before.
* Bad: a whole aggregate is loaded to change one child. One with very many children wants another shape.
* Bad: the C# of such aggregates differs from the others': a key, `Remember()`, `try`/`catch` and copies.
  Aggregates without children are generated as they were.
* Bad: a child's command cannot be unit tested alone from another assembly. It is tested through the root.
* Neutral: a child's `create` stays public, as it makes a child that belongs to nothing, and cannot be added
  from outside.
* Neutral: the database does not keep the order of children.
* Neutral: five targets and TypeScript each get a declared gap, to be closed one at a time.
