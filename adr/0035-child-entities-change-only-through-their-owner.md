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
  in one place only. The semantic model works this out (`ModelIndex.ChildEntitiesOf`), with nothing to declare.
  It does so only for an aggregate in which some entity uses `add` or `withId`: without them, a list of entities
  is what it was before, so no model that worked is held to the rules below;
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
* map children in EF Core as owned types. A child with a Guid id is keyed by it, and one whose id somebody chose by
  its owner and its id, since two orders may each have a line 1. The key to the owner always gets a name that no
  field has: left to itself, EF Core takes a field called `<Owner>Id` for it, overwrites that, and moves or deletes
  the row when the model changes it. Move a `versioned` root's `Version` in the
  `DbContext` when any row of its aggregate changes. A child has no version, so nothing else would notice two
  saves that each change a different one. Warn (KOI1813) when the root is not `versioned`: not an error, since a
  layer on top may add a version of its own;
* read an aggregate with one query, though it multiplies lists that are side by side. A query for each list is
  cheaper, but lets a save in between. The version finds out some of those mixtures, not all: a finder of one root
  can take the lists of another, with a version that is current. Correct and slower is better;
* drop a transition's check that a `requires` states already only while no statement in between can have changed
  what it reads;
* have each such entity, and every other root of its context, keep copies of the value objects it is given, as EF
  Core stores an object for one owner only;
* refuse the model in every other code target (KOI1702, an error where ADR 0033 warns). A command without one
  of its statements is not a lesser version of it: it is wrong.

## Consequences

* Good: a root's rules can read every child, in memory, after every change.
* Good: after a refusal the aggregate can still be used, or saved, as it was.
* Good: a model that nests entities and uses neither statement is accepted, and generated, for every target as
  before.
* Bad: the first `add` or `withId` in an aggregate puts all its lists of entities under the rules. A `create`
  without an `id`, an optional or assigned list, an entity held twice or a policy that runs a nested entity's command, each
  accepted until then, is refused (KOI1805, KOI1806, KOI1807, KOI1808, KOI1809).
* Bad: a whole aggregate is loaded to change one child. One with very many children wants another shape.
* Bad: the C# of such aggregates differs from the others': a key, `Remember()`, `try`/`catch` and copies.
  Aggregates without children are generated as they were, but for the copies.
* Bad: a child's command cannot be unit tested alone from another assembly. It is tested through the root.
* Neutral: a child's `create` stays public, as it makes a child that belongs to nothing, and cannot be added
  from outside.
* Bad: a root that another `DbContext` loaded cannot be updated when it holds a list of value objects, as EF Core
  does not know the keys of their rows. That was so before, and is documented.
* Neutral: the database does not keep the order of children.
* Neutral: five targets and TypeScript each get a declared gap, to be closed one at a time.
