using Koine.Compiler.Emit;

namespace Koine.Compiler.Tests;

/// <summary>
/// What a child entity's row is told apart by, what it shares with other aggregates, and how it is read, with
/// EF Core and SQLite (ADR 0035).
/// </summary>
public class ChildEntityStoreTests
{
    private static string Run(string model, string driver) => GeneratedProgram.Compile(GeneratedProgram.Generate(model), driver)("Run");

    // Every level has a field called as EF Core would call the key that refers to its owner.
    private const string OwnerIds = """
        context Shop {
          value Tag { lineId: LineId?  text: String }
          value Note { orderId: OrderId?  text: String }
          value Money { lineId: LineId?  amount: Int }

          aggregate Orders root Order versioned {
            entity Part identified by PartId {
              lineId: LineId?
              create make(id: PartId, lineId: LineId?) { }
            }
            entity Line identified by LineId {
              orderId: OrderId?
              price: Money
              tags: List<Tag>
              parts: List<Part>
              command link(order: OrderId?) { orderId -> order }
              command linkPart(part: PartId, line: LineId?) { parts.add(Part.make(id: part, lineId: line)) }
              create make(id: LineId, orderId: OrderId?, price: Money, tags: List<Tag>) { }
            }
            entity Order identified by OrderId {
              lines: List<Line>
              notes: List<Note>
              command add(line: LineId, order: OrderId?, price: Money, tags: List<Tag>) {
                lines.add(Line.make(id: line, orderId: order, price: price, tags: tags))
              }
              command link(line: LineId, order: OrderId?) { lines.withId(line).link(order: order) }
              command linkPart(line: LineId, part: PartId, other: LineId?) { lines.withId(line).linkPart(part: part, line: other) }
              create start(notes: List<Note>) { }
            }
          }
        }
        """;

    private const string OwnerIdsDriver = """
        using Shop;

        public static class Driver
        {
            public static string Run()
            {
                var (line, part) = (LineId.New(), PartId.New());
                var (otherOrder, otherLine) = (Order.Start([]), LineId.New());
                var order = Order.Start([new Note("note", otherOrder.Id)]);
                order.Add(line, otherOrder.Id, new Money(5, otherLine), [new Tag("tag", otherLine)]);
                order.LinkPart(line, part, otherLine);
                using var store = new Database<ShopDbContext>(order, otherOrder);

                string Read() => store.Read(db =>
                {
                    var read = db.Orders.Single(o => o.Id == order.Id);
                    var l = read.Lines.Single();
                    string Is(object? id) => id is null ? "none" : id.Equals(otherOrder.Id) || id.Equals(otherLine) ? "other" : "WRONG";
                    return $"{Is(l.OrderId)} {Is(l.Price.LineId)} {Is(l.Tags.Single().LineId)} {Is(l.Parts.Single().LineId)} {Is(read.Notes.Single().OrderId)}"
                        + $", the other order has {db.Orders.Single(o => o.Id == otherOrder.Id).Lines.Count}";
                });

                var lines = new List<string> { Read() };
                store.Save(db => db.Orders.Single(o => o.Id == order.Id).Link(line, null));
                lines.Add(Read());
                store.Save(db => db.Orders.Single(o => o.Id == order.Id).Link(line, otherOrder.Id));
                lines.Add(Read());
                return string.Join("\n", lines);
            }
        }
        """;

    [Fact]
    public void A_field_named_as_the_owners_id_is_the_models_own_at_every_level() =>
        Run(OwnerIds, OwnerIdsDriver).ShouldBe("""
            other other other other other, the other order has 0
            none other other other other, the other order has 0
            other other other other other, the other order has 0
            """.ReplaceLineEndings("\n"));

    [Fact]
    public void Without_child_entities_only_a_field_that_would_be_taken_is_told_apart()
    {
        const string model = """
            context Shop {
              value Note { orderId: OrderId?  text: String }
              value Other { text: String }
              aggregate Orders root Order {
                entity Order identified by OrderId { notes: List<Note>  others: List<Other>  create start(notes: List<Note>, others: List<Other>) { } }
              }
            }
            """;
        const string driver = """
            using Shop;
            public static class Driver
            {
                public static string Run()
                {
                    var other = OrderId.New();
                    using var store = new Database<ShopDbContext>(Order.Start([new Note("a", other), new Note("b")], []));
                    return store.Read(db => string.Join(" ", db.Orders.Single().Notes.Select(n => n.OrderId == other ? "other" : n.OrderId is null ? "none" : "WRONG")));
                }
            }
            """;
        IReadOnlyList<EmittedFile> files = GeneratedProgram.Generate(model);
        files.Sum(f => f.Contents.Split("WithOwner()").Length - 1).ShouldBe(1);
        GeneratedProgram.Compile(files, driver)("Run").ShouldBe("other none");
    }

    [Theory]
    [InlineData("natural(Int)", "new LineId(1)", true)]
    [InlineData("natural(String)", "new LineId(\"1\")", true)]
    [InlineData("sequence", "new LineId(1)", true)]
    [InlineData("guid", "LineId.New()", false)]
    public void A_child_is_told_apart_by_its_id_and_by_its_owner_when_the_id_was_chosen(string strategy, string newId, bool withOwner)
    {
        var model = $$"""
            context Shop {
              value Tag { text: String }
              aggregate Orders root Order versioned {
                entity Part identified by PartId as natural(Int) {
                  tags: List<Tag>
                  create make(id: PartId, tags: List<Tag>) { }
                }
                entity Line identified by LineId as {{strategy}} {
                  tags: List<Tag>
                  parts: List<Part>
                  command add(part: PartId, tags: List<Tag>) { parts.add(Part.make(id: part, tags: tags)) }
                  create make(id: LineId, tags: List<Tag>) { }
                }
                entity Order identified by OrderId {
                  lines: List<Line>
                  command add(line: LineId, part: PartId, tags: List<Tag>) {
                    lines.add(Line.make(id: line, tags: tags))
                    lines.withId(line).add(part: part, tags: tags)
                  }
                  command addPart(line: LineId, part: PartId, tags: List<Tag>) { lines.withId(line).add(part: part, tags: tags) }
                  create start { }
                }
              }
            }
            """;
        var driver = $$"""
            using Shop;
            public static class Driver
            {
                public static string Run()
                {
                    var (a, b) = (Order.Start(), Order.Start());
                    var line = {{newId}};
                    a.Add(line, new PartId(1), [new Tag("a")]);
                    b.Add({{newId}}, new PartId(1), [new Tag("b")]);
                    using var store = new Database<ShopDbContext>(a, b);
                    store.Save(db => db.Orders.ToList().Single(o => o.Id == a.Id).AddPart(line, new PartId(2), [new Tag("a2")]));
                    return store.Read(db => string.Join("; ", new[] { a, b }.Select(order => db.Orders.Single(o => o.Id == order.Id)).Select(o =>
                            $"v{o.Version} " + string.Join(" ", o.Lines.Select(l => $"{l.Tags.Single().Text}: {string.Join(",", l.Parts.OrderBy(p => p.Id.Value).Select(p => p.Id.Value + p.Tags.Single().Text))}")))))
                        + "\n" + store.Read(db => string.Join(",", db.Model.GetEntityTypes().Single(t => t.ClrType == typeof(Line)).FindPrimaryKey()!.Properties.Select(p => p.Name)));
                }
            }
            """;
        Run(model, driver).ShouldBe("v1 a: 1a,2a2; v0 b: 1b\n" + (withOwner ? "OrderId,Id" : "Id"));
    }

    [Fact]
    public void A_childs_value_can_be_given_to_another_aggregate()
    {
        const string model = """
            context Shop {
              value Money { amount: Int }
              aggregate Orders root Order versioned {
                entity Line identified by LineId { price: Money  create make(id: LineId, price: Money) { } }
                entity Order identified by OrderId {
                  lines: List<Line>
                  command add(line: LineId, price: Money) { lines.add(Line.make(id: line, price: price)) }
                  create start { }
                }
              }
              aggregate Bills root Bill {
                entity Bill identified by BillId {
                  price: Money
                  prices: List<Money>
                  command charge(price: Money, prices: List<Money>) { price -> price  prices -> prices }
                  create draw(price: Money, prices: List<Money>) { }
                }
              }
            }
            """;
        const string driver = """
            using Shop;
            public static class Driver
            {
                public static string Run()
                {
                    var order = Order.Start();
                    order.Add(LineId.New(), new Money(5));
                    using var store = new Database<ShopDbContext>(order, Bill.Draw(new Money(1), []));
                    store.Save(db =>
                    {
                        var price = db.Orders.Single().Lines.Single().Price;
                        db.Bills.Single().Charge(price, [price]);
                        db.Add(Bill.Draw(price, [price, price]));
                    });
                    return store.Read(db => $"{db.Orders.Single().Lines.Single().Price.Amount} "
                        + string.Join(" ", db.Bills.ToList().Select(b => $"{b.Price.Amount}:{string.Join(",", b.Prices.Select(p => p.Amount))}").Order()));
                }
            }
            """;
        Run(model, driver).ShouldBe("5 5:5 5:5,5");
    }
}
