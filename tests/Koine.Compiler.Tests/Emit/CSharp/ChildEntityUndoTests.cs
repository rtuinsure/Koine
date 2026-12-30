using System.Collections.Concurrent;
using Koine.Compiler.Emit;

namespace Koine.Compiler.Tests;

/// <summary>
/// A refused command puts every kind of field back, at every level of an aggregate with child entities, in
/// memory and for the save that follows (ADR 0035). One command changes them all and is then refused by a rule
/// of the root, which is the last thing it checks. Another is refused between its events.
/// </summary>
public class ChildEntityUndoTests
{
    /// <summary>The fields of each level: one of each kind that a command can change.</summary>
    private const string Fields = """
              number: Int = 1
              note: String?
              mode: Mode = On
              other: OwnerId?
              price: Money
              extra: Money?
              prices: List<Price>
              words: List<String>
              modes: Set<Mode>
              marks: Map<String, Int>
        """;

    private const string Parameters =
        "number: Int, note: String?, mode: Mode, other: OwnerId?, price: Money, extra: Money?, prices: List<Price>, words: List<String>, modes: Set<Mode>, marks: Map<String, Int>";

    private const string Arguments =
        "number: number, note: note, mode: mode, other: other, price: price, extra: extra, prices: prices, words: words, modes: modes, marks: marks";

    private const string Changes = """
                number -> number
                note -> note
                mode -> mode
                other -> other
                price -> price
                extra -> extra
                prices -> prices
                words -> words
                modes -> modes
                marks -> marks
        """;

    private const string Start = "price: Money, prices: List<Price>, words: List<String>, modes: Set<Mode>, marks: Map<String, Int>";
    private const string StartArguments = "price: price, prices: prices, words: words, modes: modes, marks: marks";

    private const string Model = $$"""
        context Shop {
          enum Mode { On, Off }
          value Cent { count: Int }
          value Money { amount: Int }
          value Price { amount: Int  cents: List<Cent> }
          entity Owner identified by OwnerId { name: String }

          aggregate Orders root Order versioned {
            event Changed { number: Int }

            entity Part identified by PartId {
        {{Fields}}
              command change({{Parameters}}) {
        {{Changes}}
              }
              create make(id: PartId, {{Start}}) { }
            }

            entity Line identified by LineId {
        {{Fields}}
              parts: List<Part>
              command add(part: PartId, {{Start}}) { parts.add(Part.make(id: part, {{StartArguments}})) }
              command change(part: PartId, new: PartId, {{Parameters}}) {
                parts.add(Part.make(id: new, {{StartArguments}}))
                parts.withId(part).change({{Arguments}})
        {{Changes}}
              }
              create make(id: LineId, {{Start}}) { }
            }

            entity Order identified by OrderId {
        {{Fields}}
              lines: List<Line>
              invariant number < 100 "fewer than 100"
              command add(line: LineId, part: PartId, {{Start}}) {
                lines.add(Line.make(id: line, {{StartArguments}}))
                lines.withId(line).add(part: part, {{StartArguments}})
              }
              command change(line: LineId, part: PartId, newLine: LineId, new: PartId, {{Parameters}}) {
                lines.add(Line.make(id: newLine, {{StartArguments}}))
                lines.withId(line).change(part: part, new: new, {{Arguments}})
        {{Changes}}
                emit Changed(number: number)
              }
              command announce(line: LineId) {
                number -> number + 1
                emit Changed(number: number)
                emit Changed(number: lines.withId(line).number)
              }
              create start({{Start}}) { }
            }
          }
        }
        """;

    private const string Driver = """
        using Shop;

        public static class Driver
        {
            private static readonly LineId Line = LineId.New();
            private static readonly PartId Part = PartId.New();
            private static readonly OwnerId Other = OwnerId.New();

            private static Money M(int amount) => new(amount);
            private static Price P(int amount) => new(amount, [new Cent(amount), new Cent(amount + 1)]);

            private static Order Order()
            {
                var order = Shop.Order.Start(M(1), [P(2), P(3)], ["a", "b"], new HashSet<Mode> { Mode.On }, new Dictionary<string, int> { ["a"] = 1 });
                order.Add(Line, Part, M(4), [P(5), P(6)], ["c", "d"], new HashSet<Mode> { Mode.On }, new Dictionary<string, int> { ["b"] = 2 });
                order.Change(Line, Part, LineId.New(), PartId.New(), 2, "note", Mode.On, OwnerId.New(), M(7), M(8), [P(9)], ["e"],
                    new HashSet<Mode>(), new Dictionary<string, int> { ["c"] = 3 });
                order.ClearDomainEvents();
                return order;
            }

            private static string Change(Order order, int number) => Try(() =>
                order.Change(Line, Part, LineId.New(), PartId.New(), number, null, Mode.Off, Other, M(10), M(11), [P(12), P(13)], ["f", "g"],
                    new HashSet<Mode> { Mode.Off }, new Dictionary<string, int> { ["d"] = 4 }));

            private static string Try(Action act)
            {
                try { act(); return "accepted"; }
                catch (DomainInvariantViolationException e) { return e.Message; }
            }

            /// <summary>Everything the order holds, one line a field. A list is written in an order that loading keeps.</summary>
            private static string State(Order order) => string.Join("\n", Describe("order", order).Order());

            private static IEnumerable<string> Describe(string path, object? value) => value switch
            {
                null => [$"{path}: none"],
                string or int or Mode => [$"{path}: {(value is Mode mode ? mode.Name : value)}"],
                IDomainEvent => [$"{path}: {value.GetType().Name}"],
                IReadOnlyDictionary<string, int> map => [$"{path}: {string.Join(",", map.Select(m => $"{m.Key}={m.Value}"))}"],
                System.Collections.IEnumerable list => list.Cast<object>().OrderBy(Id).SelectMany((item, i) => Describe($"{path}[{i}]", item)).Prepend($"{path}: {list.Cast<object>().Count()}"),
                _ => value.GetType().GetProperties().Where(p => p.GetIndexParameters().Length == 0).SelectMany(p =>
                    p.PropertyType == typeof(Guid) ? [$"{path}: {p.GetValue(value)}"] : Describe($"{path}.{p.Name}", p.GetValue(value))),
            };

            private static string Id(object item) => item switch { Line line => line.Id.Value.ToString(), Part part => part.Id.Value.ToString(), _ => "" };

            /// <summary>The value objects the order holds, which a refused command puts back as the same objects.</summary>
            private static List<object?> Values(Order order) =>
            [
                order.Price, order.Extra, .. order.Prices, .. order.Lines,
                .. order.Lines.SelectMany(l => new object?[] { l.Price, l.Extra }.Concat(l.Prices).Concat(l.Parts)),
                .. order.Lines.SelectMany(l => l.Parts).SelectMany(p => new object?[] { p.Price, p.Extra }.Concat(p.Prices)),
            ];

            public static string InMemory()
            {
                var order = Order();
                var (state, values) = (State(order), Values(order));
                var said = Change(order, 100);
                var after = Values(order);
                return string.Join("\n",
                    said,
                    Same(state, State(order)),
                    after.Count == values.Count && after.Zip(values).All(p => ReferenceEquals(p.First, p.Second)) ? "the same objects" : "other objects",
                    Try(() => order.Announce(LineId.New())),
                    Same(state, State(order)),
                    Change(order, 3),
                    State(order) == state ? "unchanged" : "changed");
            }

            public static string Saved()
            {
                using var store = new Database<ShopDbContext>(Order());
                string Stored() => store.Read(db => State(db.Orders.Single()));
                var before = Stored();
                var written = store.Save(db => Change(db.Orders.Single(), 100));
                var refused = Same(before, Stored());

                // A refusal, and then a change that is accepted, in one context and one save.
                var expected = "";
                store.Save(db =>
                {
                    var order = db.Orders.Single();
                    Change(order, 100);
                    Change(order, 3);
                    order.ClearDomainEvents();
                    expected = State(order).Replace(".Version: 0", ".Version: 1");
                });
                return $"{written} written\n{refused}\n{Same(expected, Stored())}";
            }

            private static string Same(string expected, string actual)
            {
                var (before, after) = (expected.Split('\n'), actual.Split('\n'));
                var differ = before.Except(after).Concat(after.Except(before)).ToList();
                return differ.Count == 0 && before.Length == after.Length ? "as it was" : "differs:\n  " + string.Join("\n  ", differ);
            }
        }
        """;

    private const string UndoneInMemory = "Invariant violated on Order: fewer than 100\nas it was\nthe same objects\nInvariant violated on Line: no Line has that id\nas it was\naccepted\nchanged";
    private const string UndoneWhenSaved = "0 written\nas it was\nas it was";

    private static readonly Lazy<IReadOnlyList<EmittedFile>> Files = new(() => GeneratedProgram.Generate(Model));
    private static readonly Lazy<Func<string, string>> Run = new(() => GeneratedProgram.Compile(Files.Value, Driver));

    [Fact]
    public void Every_kind_of_field_is_put_back_at_every_level() => Run.Value("InMemory").ShouldBe(UndoneInMemory);

    [Fact]
    public void A_save_after_a_refusal_writes_nothing_of_it() => Run.Value("Saved").ShouldBe(UndoneWhenSaved);

    /// <summary>The same changes, each made only on a condition that holds (ADR 0036): what they set is put back too.</summary>
    [Fact]
    public void Every_kind_of_field_set_on_a_condition_is_put_back_at_every_level()
    {
        var conditional = Changes.ReplaceLineEndings("\n").Split('\n').Aggregate(
            Model.ReplaceLineEndings("\n"),
            (model, change) => model.Replace(change + "\n", change + " when number > 0\n", StringComparison.Ordinal));
        (conditional.Split(" when number > 0").Length - 1).ShouldBe(30);

        Func<string, string> run = GeneratedProgram.Compile(GeneratedProgram.Generate(conditional), Driver);

        run("InMemory").ShouldBe(UndoneInMemory);
        run("Saved").ShouldBe(UndoneWhenSaved);
    }

    [Theory]
    [InlineData("true", "Off f 5")]
    [InlineData("false", "On a 1")] // each keeps what it had, and is not emptied
    public void A_child_s_field_is_left_alone_where_the_condition_does_not_hold(string holds, string expected)
    {
        const string model = """
            context Shop {
              enum Mode { On, Off }
              aggregate Orders root Order {
                entity Line identified by LineId {
                  mode: Mode = On
                  words: List<String>
                  note: Int?
                  states mode { On -> Off  Off }
                  command change(words: List<String>, note: Int?, sure: Bool) {
                    mode -> Off when sure
                    words -> words when sure
                    note -> note when sure
                  }
                  create make(id: LineId, words: List<String>, note: Int?) { }
                }
                entity Order identified by OrderId {
                  lines: List<Line>
                  command add(line: LineId, words: List<String>, note: Int?) { lines.add(Line.make(id: line, words: words, note: note)) }
                  command change(line: LineId, words: List<String>, note: Int?, sure: Bool) {
                    lines.withId(line).change(words: words, note: note, sure: sure)
                  }
                  create start() { }
                }
              }
            }
            """;
        var driver = $$"""
            using Shop;

            public static class Driver
            {
                public static string Changed()
                {
                    var (order, id) = (Order.Start(), LineId.New());
                    order.Add(id, ["a"], 1);
                    order.Change(id, ["f"], 5, {{holds}});
                    var line = order.Lines.Single();
                    return $"{line.Mode.Name} {string.Join(",", line.Words)} {line.Note}";
                }
            }
            """;

        GeneratedProgram.Compile(GeneratedProgram.Generate(model), driver)("Changed").ShouldBe(expected);
    }

    /// <summary>Takes out each statement that puts something back, one at a time, and expects the tests above to notice.</summary>
    [Fact]
    public void Each_statement_that_puts_something_back_is_needed()
    {
        var mutants = new List<(string Name, IReadOnlyList<EmittedFile> Files)>();
        foreach (var entity in new[] { "Order", "Line", "Part" })
        {
            EmittedFile file = Files.Value.Single(f => f.RelativePath.EndsWith($"/{entity}.cs", StringComparison.Ordinal));
            var lines = file.Contents.Split('\n');
            var start = Array.FindIndex(lines, l => l.Trim() == "return () =>") + 2;
            var end = Array.FindIndex(lines, start, l => l.Trim() == "};");
            for (var i = start; i < end; i++)
            {
                var without = string.Join("\n", lines.Where((_, n) => n != i));
                mutants.Add(($"{entity}: {lines[i].Trim()}", [.. Files.Value.Where(f => f != file), file with { Contents = without }]));
            }
        }

        // Ten fields at each level, three statements for each list of child entities, and the root's events.
        mutants.Count.ShouldBe(37);
        Run.Value("InMemory").ShouldBe(UndoneInMemory);
        Run.Value("Saved").ShouldBe(UndoneWhenSaved);
        var unnoticed = new ConcurrentBag<string>();
        Parallel.ForEach(mutants, mutant =>
        {
            Func<string, string> run = GeneratedProgram.Compile(mutant.Files, Driver);
            if (run("InMemory") == UndoneInMemory)
            {
                unnoticed.Add(mutant.Name + " (in memory)");
            }

            if (!mutant.Name.Contains("_domainEvents") && run("Saved") == UndoneWhenSaved)
            {
                unnoticed.Add(mutant.Name + " (when saved)");
            }
        });
        unnoticed.ShouldBeEmpty();
    }
}
