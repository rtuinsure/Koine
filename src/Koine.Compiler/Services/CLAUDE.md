# Services: rules for target refusals

Loaded when you work in `src/Koine.Compiler/Services/`. The general rules are in the root `CLAUDE.md`.

A construct a target cannot emit is refused in `TargetCapabilityCheck` (ADR 0033): a `KOI1701`
notice for a construct the target can leave out, an error (`KOI1703`, `KOI1704`, `KOI1705`) for one
it would otherwise emit wrongly. Three rules, each from a bug found here:

1. **Judge refusals on the diagnostics the build is left with.** Run the target check unless
   validation still fails after `DiagnosticFilterOptions` is applied. An error suppressed or lowered
   elsewhere in the model must not switch a refusal off.
2. **Refuse only what the target will actually emit.** A construct inside something the target
   leaves out (a use-case binding on a target without bindings, a layer the build did not request)
   is not a reason to refuse. Walk only the parts of the model the requested layers emit.
3. **An error refusal cannot be suppressed.** A refusal that stops wrong code (`KOI1703` and later)
   bypasses `koine:disable` and `koine.config` severities; only a `KOI1701` notice may be filtered.

Every new refusal gets tests for: each target, a suppressed error elsewhere in the same model, the
construct inside something the target leaves out, and a model with the declaration but no use (which
must build everywhere). Add the row to `website/src/content/docs/reference/target-feature-matrix.md`
and recount its totals.
