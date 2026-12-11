# Tests: what a test of a language change must prove

Loaded when you work in `tests/Koine.Compiler.Tests/`. The general rules are in the root `CLAUDE.md`.

## Compile and run, not just compare

- **Every emitter change compiles the generated C#** (`TestSupport.Compile`). A snapshot or a string
  check alone does not prove the code is usable: a `.Value` on a type that has none matched its
  snapshot and failed to compile.
- **Behaviour is run.** Where the change affects what happens at run time (a condition, an absent
  value, a transition), load the compiled assembly and assert the outcome for each branch, including
  the absent and false cases.
- **The interpreter agrees.** Where the scenario interpreter or the executed scenario runner covers
  the construct, run the same model through it and the compiled C#, and assert they agree.
- **MediatR mode is tested by behaviour too**, not only by checking that a line appears in a handler.

## Cover the variants

Use the variant lists in `src/Koine.Compiler/Semantics/CLAUDE.md` and
`src/Koine.Emit.CSharp/CLAUDE.md`. A `[Theory]` over the variants is better than one hand-picked
model. When a review finds a missed variant, add the whole family to the theory, not the one case.

## Refusals

Follow `src/Koine.Compiler/Services/CLAUDE.md`: each target, a suppressed error elsewhere, the
construct inside something the target leaves out, and the declaration with no use.

## Before calling a change done

- Run every class except Rust (`-class- "*Rust*"`) and the Rust classes that need no toolchain
  (`-class "*Rust*" -class- "*Conformance*"`). Six tests fail on the unmodified base; know which
  before reading a result.
- Read each `.received.txt`; accept only a difference this change explains.
- Read the build output for new warnings.
