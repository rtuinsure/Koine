# Semantics: rules for checks

Loaded when you work in `src/Koine.Compiler/Semantics/`. The general rules are in the root `CLAUDE.md`.

## Put a check where its scope is right

A check that needs the type of a sub-expression belongs in `ExpressionChecker`'s own walk of the
expression. Only that walk knows the names in scope at each point: `let` names, lambda parameters,
and fields narrowed by `isPresent`. A separate walk over a command or a member in
`EntityBehaviorValidator` or `SemanticValidator` types every sub-expression in the command's scope,
so a body that reads a local has no type and the check silently passes.

Example: `KOI0509` for a `when` inside an assigned value was first written as a validator walk and
missed `amount -> lines.sum(l => l.qty when big)`. It now runs in `ExpressionChecker.CheckAssignedValue`.

A check that only needs the shape of the model (names, declarations, cycles) can stay in a validator.

## One source of truth for a type

`TypeResolver` decides what type an expression has. If a check and an emitter disagree about a type
(optional or not, which enum), fix `TypeResolver`, not either side. When you change what
`TypeResolver` returns for a form, search for every caller that branches on that type.

## Variants a check must handle

Before writing a check, list which of these the construct can meet, and test each one it can:

- **Where it is written:** an entity member, a value-object member, a command body, a factory, an
  invariant, a `requires`, a use-case binding, a request validator, a shared-kernel type, an
  integration-event initializer.
- **What it reads:** a field, a parameter, a `let` name, a lambda parameter, a name that shadows a
  member, a field narrowed by `isPresent`.
- **What type it meets:** Bool, optional Bool, a number, an optional number, an enum member that
  several enums declare, a declared value object, a generated identity, a collection.
- **How it is wrapped:** at the top, inside an `if` branch, inside a `let`, inside a lambda, behind a
  `when`, as an operand.

## Report every occurrence

A check reports each place in the model that breaks it, not the first. Tests assert the full list of
positions.
