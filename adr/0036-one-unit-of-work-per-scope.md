---
id: 0036
title: A generated unit of work serves one command, and the generated code keeps to that itself
status: proposed
date: 2026-12-11
tags: [csharp, application, infrastructure, persistence]
---

# A generated unit of work serves one command, and the generated code keeps to that itself

## Context and Problem Statement

The generated C# infrastructure registers the `DbContext`, the repositories and the `UnitOfWork` as
scoped, and the command handlers as transient. Every handler resolved in one dependency-injection
scope therefore shares one `DbContext`. Whatever one command leaves tracked is written by the next
command's `SaveChangesAsync`.

Two things leave work behind:

* **A save that fails.** Fixed separately: the generated `SaveChangesAsync` now discards the tracked
  changes and pending outbox rows before it rethrows.
* **A command that is refused after it assigned.** A generated command assigns its fields and then
  calls `CheckInvariants()`. When that throws, the handler never reaches the save, so nothing is
  discarded. The aggregate stays tracked with the refused values. A later save in the scope stores a
  state the model forbids, and a later command on the same aggregate is refused with the first
  command's error. Reproduced against SQLite.

The generated code never created a scope, so "one command per scope" was an unstated assumption that
rested on the host. It holds for the generated API endpoints (one handler per request). It did not
hold for the generated `IntegrationEventDispatcher`, which delivered every pending event in its own
scope and then saved once: a subscriber that ran a command, had it refused and carried on left the
refused state for the dispatcher's save to write.

## Considered Options

1. **The command restores what it assigned.** A `catch` in each generated command puts the assigned
   fields back. Fixes the cause for every caller, but changes every generated command and stops being
   enough if the language gains changes in place.
2. **Check first, then assign.** The invariants are evaluated against proposed values. Needs the
   invariant check rewritten to read locals, and derived members make that harder.
3. **The handler discards on refusal.** Needs a new required member on `IUnitOfWork` and covers only
   the database.
4. **One unit of work per scope, stated and enforced.** Nothing about a command changes. A refused
   command's leftovers die with its scope, because nothing else can use that scope's unit of work.

## Decision Outcome

Chosen option: **4, one unit of work per scope, stated and enforced**, because it closes every route
by which one command's leftovers reach the database without changing the generated domain classes,
and it turns a silent corruption into an immediate, named error.

We will:

* add `void BeginCommand(string command) { }` to the generated `IUnitOfWork`, with a default body so
  a hand-written implementation keeps compiling and is not restricted;
* have every generated command handler and factory handler call
  `_unitOfWork.BeginCommand(nameof(<Handler>))` as its first statement, in plain and MediatR mode;
* have the generated EF Core `UnitOfWork` refuse a second `BeginCommand` with an
  `InvalidOperationException` that names both handlers and says to create a scope per command;
* have the generated `IntegrationEventDispatcher` take an `IServiceScopeFactory` and deliver each
  event in a scope of its own, resolving `IIntegrationEventHandler` from that scope. The dispatcher's
  own `DbContext` then tracks only outbox rows. It saves each message's processed mark as soon as
  that delivery returns, because the delivery has already committed in its own scope, and it checks
  at the start of a drain that a subscriber is registered.

Options 1 and 2 remain open as a later, deeper fix. They are recorded with the defect.

## Consequences

* Good, because a refused command can no longer have its assignments saved by a later generated
  command handler in the same scope.
* Bad, because one generated route stays open under `--app-mediatr`: the `TransactionBehavior` saves
  after every request, and each context registers it for every request type. A request that is not
  a generated command of the same context (another context's command, a hand-written request) still
  saves what a refused command left tracked in the scope. Closing it needs a way to discard the
  unit of work when a request throws, which belongs with options 1 and 2.
* Bad, because a subscriber no longer shares the dispatcher's `DbContext`, so the dispatcher's save
  no longer commits a subscriber's tracked changes. A hand-written `IIntegrationEventHandler` that
  changes data must commit it itself. This is a breaking change.
* Good, because a host that puts two commands in one scope finds out on the first run, with an error
  that names the cause.
* Bad, because it is a breaking change for a host that batches commands in one scope on purpose, or
  retries a failed command in the same scope. Each command, and each retry, needs a new scope.
* Bad, because a hand-written `IDomainEventDispatcher` or `IIntegrationEventHandler` that runs a
  generated handler must resolve it from a scope of its own. The dispatcher now does this for
  integration events. For domain events dispatched in the handler (`--app-dispatch-events`) the
  host's dispatcher has to.
* Bad, because code that constructs `IntegrationEventDispatcher` by hand must pass an
  `IServiceScopeFactory` where it passed an `IIntegrationEventHandler`.
* Neutral: `IIntegrationEventHandler` must be resolvable from a new scope. A scoped or transient
  registration is; a singleton that captured a scoped dependency was already wrong.
* Neutral: a multi-step use case (several commands committed together) is one unit of work by
  design. When that is built, the use case calls `BeginCommand` once and its steps do not.
* Neutral: query handlers are not commands and do not call `BeginCommand`. They load through the same
  tracked `DbContext`, so a query run in the scope of a refused command returns the refused values,
  which are not in the database.
* Neutral: `BeginCommand` has a default body, so a wrapper around the generated `UnitOfWork` that does
  not forward it switches the check off without a warning. The member's doc comment says so.
* Neutral: hand-written code that holds `IUnitOfWork` can still load, change and save more than
  once. The guard covers generated handlers; the failed-save clean-up covers the save itself.
* Neutral: C# only. The other targets' units of work are unchanged.

## More Information

* Tests: `R18CSharpOneUnitOfWorkPerScopeTests` (emitted shape and behaviour against SQLite).
* Related: the failed-save clean-up in `UnitOfWork.SaveChangesAsync`
  (`R18CSharpInfrastructureFailedSaveTests`).
