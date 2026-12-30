# rt/all-fixes

This branch is upstream `main` (the code released as 0.252.0) with five bug fixes merged in, each
also on its own branch in this fork, so a Koine with every fix can be built and installed before
the fixes reach a release.

| Branch | Fix |
|---|---|
| `fix/validator-linq-using` | A FluentValidation validator whose rules call LINQ (`all`, `any`, `sum`, ...) gets `using System.Linq`, so it compiles (CS1061). |
| `fix/entity-missing-name-crash` | An entity, aggregate or policy with no name is reported as a syntax error instead of crashing the parser. |
| `fix/derived-before-when-guard` | A derived member that can overflow is worked out behind its invariant's `when` guard, not before it. |
| `fix/nested-when-guard` | The condition of a `when` below the top of a rule (in a spec, a lambda or an `\|\|`) is kept in the generated C#. |
| `fix/constant-division-by-zero` | A constant divided by a constant zero is refused anywhere, not only in an initializer. |

The branch `feat/child-entities` is built on it, and is not in any package yet:

| Commit or part | What it adds |
|---|---|
| `fix: keep the condition of every when, or refuse the model` | The rest of `fix/nested-when-guard`: the generated C# keeps the condition wherever a `when` is written, and one that has nothing to say when its condition is false is refused (KOI0223). |
| Child entities ([ADR 0035](adr/0035-child-entities-change-only-through-their-owner.md)) | `list.add(Child.create(...))` and `list.withId(id).command(...)`: a root owns entities with commands and states of their own, to any depth. C# and EF Core only. |
| `fix(emit-ef): a field named as the owner's id is the model's own` | A field `<owner>Id` of a value object that an entity holds was taken by EF Core for the key to the owner, and overwritten. Its table gets a column more, `Owner<Owner>Id`. Applies without child entities too. |
| `fix(emit-cs): check a transition again after what it reads has changed` | A state machine's check was left out when a `requires` said the same, even if an earlier statement of the command changed what both read. Applies without child entities too. |

### Models that the branch newly refuses

A model that uses neither `add` nor `withId` on a list of entities keeps compiling, to the same C# but for the two
fixes above that say otherwise. The exceptions, whose C# was wrong or did not compile:

- a `when` with nothing to say when its condition is false (KOI0223), or in a read model's field that is not
  optional (KOI1204);
- an event given a field that was set to a value and then, in the same command, to one that may be absent (KOI0602).

Once an aggregate uses one of the two statements, all its lists of entities are lists of child entities. These shapes
were accepted before and are refused in such an aggregate:

| Code | Refused | Instead |
|---|---|---|
| KOI1805 | A policy that runs a nested entity's command, or an `@route` on one. | Run a command of the root. |
| KOI1806 | An entity held, or referred to, in more than one place. | Refer to it by its id. |
| KOI1807 | A list of entities that is optional. | Leave out the `?`. It starts empty. |
| KOI1808 | A list of entities given a value by a default, a `create` or a `->`. | `list.add(...)` |
| KOI1809 | A nested entity's `create` without the parameter `id`. | `create open(id: LineId, ...)` |

## Installing it

The packages all take their version from `Directory.Build.props`, so one `-p:Version` sets them
together, and the inter-package dependencies follow it. Use a prerelease version above 0.252.0.

```bash
git clone --branch rt/all-fixes https://github.com/rtuinsure/Koine.git koine-all-fixes
cd koine-all-fixes
V=0.252.1-fixes.1
OUT="$PWD/../koine-packages"
for p in Koine.Compiler Koine.Emit.Common Koine.Emit.CSharp Koine.Cli; do
  dotnet pack src/$p/$p.csproj -c Release -o "$OUT" -p:Version=$V -p:InformationalVersion=$V
done
```

Then, in the project that uses Koine:

```bash
# The local source, once per machine, for the user (no path lands in a project's files).
dotnet nuget add source "<full path to koine-packages>" --name koine-local

# The library packages, pinned exactly ([...]), so no other version is ever taken in their place.
dotnet add <project> package Koine.Compiler --version "[0.252.1-fixes.1]"
dotnet add <project> package Koine.Emit.CSharp --version "[0.252.1-fixes.1]"

# The `koine` command, as a local tool (`install` instead of `update` if the tool manifest
# does not list koine.cli yet).
dotnet tool update koine.cli --local --version 0.252.1-fixes.1 --add-source "<full path to koine-packages>"
koine --version
```

Pack again with a new version (`0.252.1-fixes.2`, ...) after the branch changes: NuGet caches a
package by its id and version, and does not read a rebuilt package with a version it has seen.

## The version scheme

`0.252.1-fixes.<n>`: the upstream release the branch is built on, its patch number plus one, and
`-fixes.<n>`, where `<n>` goes up by one each time the branch is packed after a change. A fork
build never carries an upstream version number: a different 0.252.0, from another machine's
folder, the package cache or a later nuget.org release (nuget.org has none yet), would be taken
in its place without the fixes, and nothing would say so. A version only this branch makes,
pinned exactly, fails to restore instead.

| Version | Packed from | Notes |
|---|---|---|
| `0.252.1-fixes.1` | `09cafbae` | The five fixes above. Pinned by domain-validation (`dotnet-tools.json` and its project files), whose test suite runs on it. |
| `0.252.1-children.1` | `833dfd55`, on `feat/child-entities` | `0.252.1-fixes.1` with child entities (ADR 0035). It does not hold what `rt/all-fixes` gained on 2026-12-11 and 2026-12-12, so it has a name of its own, whose number goes up by itself. |
| `0.252.1-children.2` | `436cc36e`, on `feat/conditional-assignment` | `0.252.1-children.1` with conditional assignment (ADR 0036): `field -> value when condition` in a command leaves the field alone where the condition does not hold. |

When a release holds every fix, the projects that use this go back to the plain release version.
