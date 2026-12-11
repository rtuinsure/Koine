# C# emitter: rules for emitted shapes

Loaded when you work in `src/Koine.Emit.CSharp/`. The general rules are in the root `CLAUDE.md`.

## Enumerate the variants before changing a shape

Before changing how something is emitted, list the variants it can meet and cover each in a test
that compiles the generated C#:

- **Identity:** a generated id type (has `.Value`), an identity the model declares as a value object
  (has no `.Value`).
- **Optionality:** a present value, an optional reference type (`?? throw`), an optional value type
  (`.Value`), a value narrowed by `isPresent`, a value guarded by `when` (absent when the condition
  is false).
- **Enums:** a member one enum declares, a member several enums declare (the expected type decides).
- **Place:** the type's own namespace, a shared-kernel namespace, another context's request
  validator, a command, a handler, a use-case service, an API endpoint. A type or service emitted
  outside its own namespace is named in full (`global::Ns.Type`).
- **Names:** a field, a parameter, a `let` or lambda name, and a local that has a member's name. A
  local is typed by the translator's locals, not by the member.
- **Modes:** plain and MediatR application layers; each `--app-not-found` policy.

## Keep the translator's state balanced

Anything the translator sets for one sub-expression (expected enum, pushed locals, name mode) is
restored in a `finally`. The application emitter reuses one translator across translations that
catch exceptions.

## A shape change is a documentation change

When an emitted shape changes, update the reference page that shows it, the decision record that
describes it, and the feature catalogue, in the same change.
