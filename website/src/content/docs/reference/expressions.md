---
title: "Expressions"
description: "The pure expression sublanguage used in derived fields, invariants and bodies."
---

## 9.1 General

Koine has one small, pure expression language. It is the same language everywhere a value or
condition is expected: in [derived fields](/Koine/reference/value-objects/) (§5), [invariants](/Koine/reference/invariants/) (§10),
command and factory bodies, [specs and service operations](/Koine/reference/specs-services-policies/) (§13),
and [read-model projections](/Koine/reference/application-cqrs/) (§15).

"Pure" is the whole point: no statements, no assignments, no loops, no I/O, no `null` literal. An expression
is a value computed from a field, a parameter, a literal, and a fixed set of operators and built-in operations.
Everything below translates to idiomatic C# — a derived field becomes a get-only computed property, an
invariant becomes a constructor guard.

### 9.1.1 Where expressions are allowed

| Position | Form | Example |
|----------|------|---------|
| Derived field | `name: Type = expr` | `total: Money = lines.sum(l => l.payable)` |
| Invariant | `invariant expr "message"` | `invariant amount >= 0 "a price cannot be negative"` |
| Guarded invariant | `invariant body when cond` | `invariant status == Draft when lines.isEmpty` |
| Command precondition | `requires expr "message"` | `requires !lines.isEmpty "cannot submit an empty order"` |
| Spec body | `spec S on T = expr` | `spec IsVip on Customer = tier == Gold` |
| Operation body | `operation o(...): T = expr` | `operation discountRate(tier: LoyaltyTier): Decimal = ...` |
| Read-model field | `name: Type = expr` | `lineCount: Int = lines.count` |
| Factory init / command transition | `field -> expr` | `total -> lines.sum(l => l.price)` |

## 9.2 Syntax

```ebnf
expression   : let_expr ;

let_expr     : 'let' let_binding ( ',' let_binding )* 'in' let_expr   // let x = e, y = e in body
             | guard_expr ;
let_binding  : Identifier '=' expression ;

guard_expr   : cond_expr ( 'when' cond_expr )? ;                      // expr when cond

cond_expr    : 'if' cond_expr 'then' cond_expr 'else' cond_expr       // if c then a else b
             | coalesce_expr ;

coalesce_expr      : or_expr ( '??' or_expr )* ;
or_expr            : and_expr ( '||' and_expr )* ;
and_expr           : equality_expr ( '&&' equality_expr )* ;
equality_expr      : relational_expr ( ( '==' | '!=' ) relational_expr )* ;
relational_expr    : match_expr ( ( '<' | '<=' | '>' | '>=' ) match_expr )* ;
match_expr         : additive_expr ( 'matches' Regex )? ;             // raw matches /.../
additive_expr      : multiplicative_expr ( ( '+' | '-' ) multiplicative_expr )* ;
multiplicative_expr: unary_expr ( ( '*' | '/' ) unary_expr )* ;
unary_expr         : ( '!' | '-' ) unary_expr | postfix_expr ;
postfix_expr       : primary ( '.' Identifier ( '(' arg_list? ')' )? )* ;

arg_list   : argument ( ',' argument )* ;
argument   : lambda | expression ;
lambda     : Identifier '=>' expression ;                            // l => l.quantity > 0

primary    : literal | Identifier | '(' expression ')' ;
literal    : DecimalLiteral | IntLiteral | StringLiteral | BoolLiteral ;
```

The `let … in` form binds intermediate names within an expression and nests anywhere a value is
expected:

```koine
total: Money = let net = lines.sum(l => l.payable) in net * taxRate
```

Operators bind from **lowest** precedence (top) to **highest** (bottom):

| Precedence | Form | Operators | Associativity |
| --- | --- | --- | --- |
| 1 (lowest) | binding | `let … in …` | — |
| 2 | guard | `expr when cond` | non-associative |
| 3 | conditional | `if … then … else …` | right (nests in `else`) |
| 4 | coalesce | `??` | left |
| 5 | logical or | `\|\|` | left |
| 6 | logical and | `&&` | left |
| 7 | equality | `==` `!=` | left |
| 8 | relational | `<` `<=` `>` `>=` | left |
| 9 | match | `matches /…/` | non-associative (infix) |
| 10 | additive | `+` `-` | left |
| 11 | multiplicative | `*` `/` | left |
| 12 | unary | prefix `!` `-` | right |
| 13 | postfix | `.member`, `.op(args)` | left |
| 14 (highest) | primary | literal, name, `( … )` | — |

### 9.2.1 Literals and identifiers

The atoms of every expression:

- **Numbers** — `10`, `0.9`, `0.0` (a decimal literal carries no suffix in `.koi`; the emitter adds `m` for `Decimal`).
  C# writes `Int` as a 32-bit `int`, so the C# target refuses an integer literal outside -2147483648 to
  2147483647 (`KOI1706`). A `Decimal` value can be written as a decimal literal, `3000000000.0`; an `Int`
  this large cannot be generated for C# until Koine has a 64-bit integer type. Java, Kotlin and Rust write
  `Int` as 64 bits and keep it (see [T26](/Koine/reference/target-feature-matrix/#ev-t26)).
  The C# compiler also computes an expression made only of integer literals when it compiles, with `int`
  rules (division truncates, and each step must fit 32 bits), so the C# target refuses such a constant
  when any step does not fit: `65536 * 65536`, `2147483647 + 1`, `-(-2147483648)` and `7 / 2 * 1000000000`
  are refused, `5 / 2 * 1000000000` (2000000000) is not. Only the largest part made only of literals is
  one constant: `q + 2147483647 + 1` reads as `(q + 2147483647) + 1` and is not refused, while
  `q + (2147483647 + 1)` is. A `Decimal` constant that does not fit C#'s `decimal` (about ±7.9e28) at some
  step is refused the same way (`KOI1706`).
- **Strings** — `"X"`, `", "` (double-quoted).
- **Booleans** — `true`, `false`.
- **Identifiers** — a field name, a factory/command parameter, or a bare enum member (resolved against the
  field's enum type, so two enums may share a member name).

```koine
isAvailable: Bool = availability == InStock
```

Here `availability` is a field and `InStock` is a bare member of its enum — both are identifiers.

## 9.3 Logical operators

Boolean logic uses `&&` (and), `||` (or), and prefix `!` (not).

```koine
spec IsLargeOrder on Order = lines.count > 10 || total.amount > 1000
```

```koine
requires !lines.isEmpty   "cannot submit an empty order"
```

## 9.4 Arithmetic

Arithmetic `+ - * /` works as you expect. Arithmetic over a value object uses that object's generated
operators (so `unitPrice * quantity` multiplies `Money` by a scalar).

```koine
value OrderLine {
  product:   ProductId
  quantity:  Int
  unitPrice: Money
  lineTotal: Money = unitPrice * quantity
  invariant quantity >= 1   "an order line needs at least one unit"
}
```

:::note
`+` is overloaded: between numbers it adds, between strings it concatenates. `street + ", " + city`
produces a `String`; `amount + tax` over two `Money` value objects uses Money's `+` operator.
:::

### 9.4.1 Numeric operations on a single value

Four operations apply to a single `Int` or `Decimal` value.

| Koine | Meaning | Emitted C# |
|-------|---------|------------|
| `x.abs` | the magnitude of `x` | `System.Math.Abs(x)` |
| `a.min(b)` | the smaller of `a` and `b` | `System.Math.Min(a, b)` |
| `a.max(b)` | the larger of `a` and `b` | `System.Math.Max(a, b)` |
| `x.clamp(low, high)` | `x` held between `low` and `high` | `System.Math.Max(low, System.Math.Min(x, high))` |

```koine
entity Quote identified by QuoteId {
  net:     Decimal
  gross:   Decimal
  iptRate: Decimal = 12%
  taxable: Decimal = if gross.abs >= net.abs then gross else net
  ipt:     Decimal = taxable * iptRate
  capped:  Decimal = gross.clamp(0, 5000)
}
```

- The receiver and every argument must be an `Int` or a `Decimal` (`KOI0223` otherwise). The result
  is a `Decimal` when any of them is, else an `Int`.
- An optional value must be guarded first: `net.max(limit ?? 0)`.
- `abs` takes no parentheses, like `raw.trim`.
- `x.clamp(low, high)` is defined as `low.max(x.min(high))`. It never fails: when `low` is greater
  than `high`, the result is `low`.
- `min` and `max` are also [collection operations](#99-collection-operations). A collection receiver
  with a lambda (`lines.min(l => l.amount)`) is the aggregate; a number with a value argument is the
  operation here.
- A member you declare with one of these names shadows the operation on that type, and so does a
  `spec` of that name: with `spec clamp on Order`, `order.clamp()` is the spec call.
- `abs` of the smallest `Int` (-2147483648) has no `Int` result. The generated C# throws
  `System.OverflowException` there, and a scenario reports an arithmetic overflow.

### 9.4.2 Rounding

`x.round(…)` rounds a `Decimal`. Where it rounds, to how many places and how a half is treated are
all written in the model: nothing is left to a default of the target language.

| Koine | Meaning | Emitted C# |
|-------|---------|------------|
| `x.round(Gross)` | round at the rounding point `Gross`, with its places and its mode | `System.Math.Round(x, 2, System.MidpointRounding.ToEven)` |
| `x.round(2)` | round to 2 decimal places, half to even | `System.Math.Round(x, 2, System.MidpointRounding.ToEven)` |
| `x.round(2, halfAwayFromZero)` | round to 2 decimal places, half away from zero | `System.Math.Round(x, 2, System.MidpointRounding.AwayFromZero)` |

A **rounding point** is declared in a context and states both settings:

```koine
context Pricing {
  rounding Gross           { places: 2, mode: halfEven }
  rounding PartyCommission { places: 2, mode: halfAwayFromZero }
  rounding Share           { places: 8, mode: halfEven }

  entity PremiumRow identified by RowId {
    targetGross: Decimal
    rate:        Decimal
    gross:       Decimal = targetGross.round(Gross)
    commission:  Decimal = (gross * rate).round(PartyCommission)
  }
}
```

- The two modes are `halfEven` (2.125 → 2.12, 2.135 → 2.14) and `halfAwayFromZero` (2.125 → 2.13,
  -2.125 → -2.13). They differ only when the value is exactly half way.
- A rounding point states `places` (0 to 28) and `mode`, each once, and nothing else (`KOI0225`
  otherwise). A point has no default mode. Only the plain form `x.round(2)` defaults, to half to even.
- A point's name is declared once in a model, and a point declared in one context can be named from
  another. Naming an undeclared point is `KOI0224`.
- The places and the mode are fixed in the model. A member, a parameter or a computed value in their
  place is an error, so the rounding of a figure can be read from the model alone.
- At a point the point's name is the only argument: `x.round(Gross, halfEven)` is an error
  (`KOI0208`), because the point already states its mode.
- The receiver must be a `Decimal` (`KOI0223` otherwise); an `Int` has nothing to round.
- `rounding` is a soft keyword: it can still name a member or a parameter, and refer to a type. It
  cannot be the declared name of a type, an enum member, a command or an event.
- An identifier inside `round(...)` names a rounding point or a mode, never a member: a point may
  share its name with a member or a spec without the two being confused.
- The generated documentation lists each context's rounding points with their places and modes.

These operations, rounding included, are implemented for the C# target. The other targets refuse a model that uses one
with the error `KOI1704`; see the [target feature matrix](/Koine/reference/target-feature-matrix/)
(row T24). `KOI1704` is a refusal, not a notice: a `diagnostics.KOI1704` override or a
`koine:disable` comment does not lower it, because the target has nothing to emit for the operation.

A call whose receiver is a domain service, `Rates.commission(gross, rate)`, runs an operation of that
service; see [Calling an operation from an expression](/Koine/reference/specs-services-policies/#calling-an-operation-from-an-expression).

## 9.5 Comparison

Comparison operators `== != < <= > >=` are type-checked. Relational operators (`< <= > >=`) require
**orderable** operands — exactly `Int`, `Decimal`, and `Instant`. `String` is not orderable; compare
strings with `==`/`!=` only.

`Instant` fields (emitted as `DateTimeOffset`) compare with the full relational set `< <= > >= == !=`.
Comparing an `Instant` against a non-`Instant` is a type error.

```koine
value DateRange {
  startsAt: Instant
  endsAt:   Instant
  invariant startsAt <= endsAt   "start must precede end"
}
```

The built-in `now` is recognized in command bodies (e.g. `submittedAt -> now`) but is **rejected as a stored
default** (`field: Instant = now`) so generated models stay deterministic.

A bare enum member that several enums declare (`Active` in both `Status` and `Phase`) is read as the
**other operand's** enum, wherever it sits in the operand: bare, inside a `let`, an `if` or a value guard.
With `st: Status`, `(let y = Active in y) == st` and `(if u then Active else Active) == st` compare two
`Status` values, whichever enum is declared last. A `contains` argument is read the same way, as the
collection's element enum: `ss.contains(let y = Active in y)` with `ss: List<Status>`. When neither
operand names an enum, as in `(let y = Active in y) == Active`, the member is ambiguous: `KOI0213`, for
a `let` and an `if` alike; qualify it (`Status.Active`). A member only the other enum declares,
`(let y = Done in y) == st`, is still `KOI0210`. A member bound by a `let` outside the comparison,
`let x = Active in x == st`, is still typed by declaration order, since the binding is typed before
its use is seen (known defect D24 in the fork's specs).

## 9.6 Conditionals

`if cond then a else b` is an expression (a ternary), not a statement — it always yields a value, so both
branches are required and must have compatible types.

```koine
payable: Money = if quantity >= 10 then lineTotal * 0.9 else lineTotal
```

It emits a parenthesized C# ternary:

```csharp
public Money Payable => ((Quantity >= 10) ? (LineTotal * 0.9m) : LineTotal);
```

A bare enum member that several enums declare is read as the **other branch's** enum, wherever it sits
in the branch: bare, inside a `let`, a value guard, a nested `if` or a `??`. With `Active` in both
`Status` and `Phase`, `if u then (let y = Active in y) else Draft` is a `Status`, whichever enum is
declared last. When the other branch names no enum either, the expected type decides
(`a: Status = if u then (let y = Active in y) else Active`); with no expected type, a bare member in
either branch is ambiguous (`KOI0213`), as in a comparison.

Conditionals nest in the `else` branch for multi-way logic:

```koine
operation discountRate(tier: LoyaltyTier): Decimal =
  if tier == Gold then 0.10 else if tier == Silver then 0.05 else 0.0
```

## 9.7 Guards

A boolean expression may be qualified with a `when` guard, written `body when condition`. The guard is
how a conditional invariant reads: the `body` is only required to hold *when* the `condition` is true.

```koine
invariant status == Draft when lines.isEmpty   "an empty order must stay in Draft"
```

`when` sits just above the conditional expression in precedence ([§9.2](#92-syntax)) and is
non-associative — a single optional guard per expression.

## 9.8 Pattern matching

For shape constraints beyond equality, use the regex form `field matches /pattern/` in an invariant.
`matches` is a non-associative postfix operator at precedence 9 ([§9.2](#92-syntax)), applied to any
`String` expression.

```koine
value Iban {
  code: String
  invariant code matches /^[A-Z]{2}[0-9]{2}[A-Z0-9]+$/   "must look like an IBAN"
}
```

See [Invariants (§10)](/Koine/reference/invariants/) for the full `matches` and `when` guard coverage.

## 9.9 Collection operations

Collection operations apply to a `List<T>` field. The element type `T` is in scope inside a lambda written
`param => expr`, with the element's members resolvable (`l => l.quantity`).

| Koine | Meaning | Emitted C# (sketch) |
|-------|---------|---------------------|
| `xs.count` | element count | `Xs.Count` |
| `xs.isEmpty` | is empty | `Xs.Count == 0` |
| `xs.isNotEmpty` | is non-empty | `Xs.Count != 0` |
| `xs.all(l => p)` | every element satisfies `p` | `Xs.All(l => p)` |
| `xs.any(l => p)` | some element satisfies `p` | `Xs.Any(l => p)` |
| `xs.sum(l => e)` | fold `e` over elements | numeric: `Xs.Sum(l => e)`; value object: `Xs.Select(l => e).Aggregate((a, b) => a + b)` |
| `xs.distinctBy(l => k)` | no two elements share key `k` | `Xs.Select(l => k).Distinct().Count() == Xs.Count` |

```koine
entity Order identified by OrderId {
  lines: List<OrderLine>
  total:     Money = lines.sum(l => l.payable)
  lineCount: Int   = lines.count
  invariant lines.all(l => l.quantity >= 1)    "every line needs a positive quantity"
  invariant lines.distinctBy(l => l.product)   "no duplicate products in an order"
}
```

`lines.sum(l => l.payable)` over a value-object selector folds with the element's `+` operator rather than
numeric `.Sum(...)`:

```csharp
public Money Total => Lines.Select(l => l.Payable).Aggregate((a, b) => a + b);
public int LineCount => Lines.Count;
```

:::note
`distinctBy` is a **uniqueness predicate**, not a transformation — used as an invariant it asserts there are
no duplicate keys, emitting a count comparison rather than returning a deduplicated list.
:::

### 9.9.1 String operations

String operations are written as member access on a `String` receiver. They chain left to right.

| Koine | Meaning | Emitted C# |
|-------|---------|------------|
| `s.length` | character count | `s.Length` |
| `s.trim` | strip surrounding whitespace | `s.Trim()` |
| `s.upper` | upper-case | `s.ToUpperInvariant()` |
| `s.lower` | lower-case | `s.ToLowerInvariant()` |

```koine
value Sku {
  code:       String
  normalized: String = code.trim.upper
  invariant code.trim.length > 0   "a SKU cannot be blank"
}
```

`code.trim.upper` chains, emitting `Code.Trim().ToUpperInvariant()`; the invariant
`code.trim.length > 0` becomes a constructor guard `if (!(code.Trim().Length > 0)) throw …`.

## 9.10 Optionality

Mark a field optional with a trailing `?` (`String?`, `Instant?`). Optional fields default to absent and are
excluded from non-null construction guards. Three expression forms work with optionals:

| Koine | Meaning | Emitted C# |
|-------|---------|------------|
| `a ?? b` | coalesce — `a` if present, else `b` | `(a ?? b)`, or `(a)` when `a` is never absent |
| `field.isPresent` | true when set | `field is not null` |
| `field.isNone` | true when absent | `field is null` |

```koine
entity Customer identified by CustomerId {
  name:        String
  nickname:    String?
  phone:       String?
  displayName: String = nickname ?? name
  hasPhone:    Bool   = phone.isPresent
}
```

```csharp
public string DisplayName => (Nickname ?? Name);
public bool HasPhone => Phone is not null;
```

:::caution
There is no `null` literal in Koine — you never write `null`. Absence is expressed by leaving an optional
field unset; you reach for it with `??`, `.isPresent`, and `.isNone`.
:::

### The two sides of `??`

The fallback after `??` must fit the type of the value before it, without its `?`: the same type (the
same declaration, so another context's `Money` is not this context's `Money`, while a type two contexts
share in a shared kernel is one type), or two numbers, either way round (`maybe ?? 1.5` with
`maybe: Int?` is a `Decimal`). An optional fallback fits too, and makes the result optional
(`nickname ?? name` with both optional is a `String?`). Anything else is `CoalesceFallbackMismatch`
(KOI0230), on every target:

```koine
o: Money?
n: Int
c: Money = o ?? n    // KOI0230: the fallback after '??' is 'Int', which does not fit 'Money' before it
```

The position the `??` stands in (a member's default, an assignment, an `emit` argument, a comparison)
does not report the same value again, and neither does anything built on it (`-(o ?? n)`,
`(o ?? n) ?? 3`, `(o ?? n).amount`): a refused `??` hides the position's own check until the fallback
is fixed, so a second error there may appear only then. The fallback is read as the left side's type, so a bare enum
member that several enums declare resolves against the left side's enum: with `s: Status?`,
`s ?? Active` is `Status.Active`, and so is `s ?? (let y = Active in y)`; `s ?? Done`, with `Done` only
in `Phase`, is `KOI0230`.

A value before `??` that is never absent (`total ?? 0` with `total: Decimal`) is valid, and the result
is not optional. The fallback can never be used, so the C# writes only the left side, `(Total)`, as the
Java, PHP and Rust targets do; an `Int` before a `Decimal` fallback is written `((decimal)(N))`, the
`Decimal` the coalesce has. "Never absent" is judged as the checked-read rules below judge it, except
that the value before `??` is never itself a checked read: `amt ?? 0` keeps its `??` inside
`if amt.isPresent`, while `(if amt.isPresent then amt else 0) ?? 5` and, inside a check,
`let z = amt * 2 in z ?? 0` are written without it.

### Reading an optional value once it is checked

Where a condition proves an optional value present, a read of it by its bare name is accepted where a
present value is needed:

| Check | Where the value counts as present |
|-------|-----------------------------------|
| `if amt.isPresent then … else …` | the `then` branch (the `else` branch for `amt.isNone`) |
| `… when amt.isPresent` | the guarded value |
| `amt.isPresent && …` | the right operand |
| `amt.isNone \|\| …` | the right operand |
| `requires amt.isPresent "…"` | every statement the `requires` covers |

A `requires` is judged in the order the generated code runs: every `requires` before any assignment, and
every `emit`, `publish` and `result` after every assignment. So its check holds for an assignment unless an
earlier assignment gave the field a value that may be absent, and for an `emit`, `publish` or `result`
unless any assignment does. A `requires … when g` proves nothing. A `let` binding or a lambda parameter that
reuses the checked name ends the check inside it.

```koine
x: Decimal = if amt.isPresent then amt * 2 else 0
big: Bool  = amt.isPresent && amt > 100

command add() {
  requires amt.isPresent "amt is needed"
  total -> total + amt
}
```

The C# reads the value out where the model reads it:
`Total = Total + (Amt ?? throw new InvalidOperationException("checked by isPresent"));`. The throw cannot
happen, because the read is checked. A member path checked by an `if`, `if tg.d.isPresent then tg.d else 0`,
is read out too; `&&` and `||` check bare names only. Only the C# target accepts the reads the older rules
refused: after `&&`, `||` or a `requires`, and a value built from a checked read anywhere, such as
`if amt.isPresent then amt * 2 else 0`. The other targets refuse those reads with
`NarrowedReadUnsupportedByTarget` (KOI1708).

### An optional Bool is never a condition

A condition is a `requires`, an `invariant`, a `states` guard, a `spec`, the condition of an `if` or a
`when`, an operand of `&&`, `||` or `!`, or the body of an `all`, `any` or `none` predicate. Each must be
a plain `Bool`. A `Bool?` may be absent, and only the model knows what absent means, so it must say:

| Koine | Absent counts as | Emitted C# |
|-------|------------------|------------|
| `approved == true` | false: only a real yes passes | `Approved == true` |
| `approved != false` | true: anything but a real no passes | `Approved != false` |
| `approved ?? false` | whatever the right-hand side says | `(Approved ?? false)` |

Using a `Bool?` directly, as in `requires approved "…"` or `ready: Bool = !approved`, is `ConditionNotBool`
(KOI0228), and so is any non-`Bool` condition such as `requires count "…"`. This holds after an
`isPresent` test too: `approved.isPresent && approved` is refused. The test lets a checked `approved` be
read as a value (`if approved.isPresent then approved else false`), but never as a condition. A `Bool?` field may still hold or pass on an optional value,
`flag: Bool? = approved`.

### Coalescing operands of different numeric types

`??` may join an `Int`-typed operand with a `Decimal`-typed one (`total: Decimal? = hint ?? fallback`
where `hint: Int?`) — the semantic model widens the pair the same way it widens the two branches of an
`if … then … else`. Because most targets require both sides of their coalesce construct to agree in
type, each emitter **reconciles the narrower operand against the wider one when it renders the
coalesce**, rather than emitting the two disagreeing types verbatim:

| Target | `best: Decimal? = hint ?? fallback` where `hint: Int?`, `fallback: Decimal?` |
|--------|------------------------------------------------------------------------------|
| C# | `(Hint ?? Fallback)` — an implicit `int`→`decimal` conversion covers it |
| TypeScript | `(((__v: number \| undefined) => (__v === undefined ? undefined : Decimal.fromInt(__v)))(this.hint) ?? this.fallback)` |
| Python | `(Decimal(__koine_v) if (__koine_v := self.hint) is not None else self.fallback)` |
| PHP | `((fn($__v) => $__v === null ? null : new \Koine\Runtime\Decimal($__v))($this->hint) ?? $this->fallback)` |
| Kotlin | `this.hint?.let { java.math.BigDecimal.valueOf(it) } ?: this.fallback` |
| Java | `this.hint.map(java.math.BigDecimal::valueOf).or(() -> this.fallback)` |

Each operand is reconciled against the **other** operand's type independently, so the widening lands on
whichever side is narrower — swap the two above and the widen moves to the right-hand side. A coalesce
whose operands already agree emits the plain construct with no wrapping.

## 9.11 Translation to C#

Every expression form has a direct C# rendering shown inline in the sections above. In summary:

- **Derived fields** (`name: Type = expr`) → get-only computed properties (`public T Name => …;`).
- **Invariants** (`invariant expr "msg"`) → constructor guards (`if (!(…)) throw new ArgumentException("msg")`).
- **Guarded invariants** (`invariant body when cond`) → guards wrapped with the condition (`if (cond && !(body)) throw …`).
- **`let … in`** bindings → local variables or inlined expressions in the emitted property body.
- **`if … then … else …`** → parenthesized C# ternary (`(cond ? a : b)`).
- **`??`** → C# null-coalescing operator (`(a ?? b)`); only the left side (`(a)`) when it is never absent.
- **`.isPresent` / `.isNone`** → `field is not null` / `field is null`.
- **Collection ops** → LINQ (`All`, `Any`, `Sum`, `Select`, `Aggregate`, `Count`, `Distinct`).
- **String ops** → `Trim()`, `ToUpperInvariant()`, `ToLowerInvariant()`, `Length`.
- **Atomic token note** — `->` and `<->` are single, indivisible tokens; see [§3.7](/Koine/reference/lexical-structure/#37-operators-and-punctuators) for the atomic-token rule.

## See also

- [Value objects (§5)](/Koine/reference/value-objects/) — derived fields use expressions.
- [Invariants (§10)](/Koine/reference/invariants/) — boolean expressions plus `matches` and `when` guards.
- [Commands, events & state machines (§11)](/Koine/reference/commands-events-state/) and [Factories (§12)](/Koine/reference/factories/) — bodies use `requires`, `->`, and `emit`.
- [Specifications, services & policies (§13)](/Koine/reference/specs-services-policies/) — named expression bodies.
- [Application layer & CQRS (§15)](/Koine/reference/application-cqrs/) — read-model projections use expressions.
