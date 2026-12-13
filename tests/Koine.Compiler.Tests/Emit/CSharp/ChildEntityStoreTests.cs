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

    private const string ManyLists = """
        context Shop {
          value Note { text: String }
          value Address { street: String  notes: List<Note> }
          aggregate Orders root Order VERSIONED {
            repository {
              operations: add, getById, update
              find byName(name: String): Order
              find byLine(line: LineId): List<Order>
            }
            entity Line identified by LineId {
              count: Int
              command set(count: Int) { count -> count }
              create make(id: LineId) { count -> 0 }
            }
            entity Order identified by OrderId {
              name: String
              address: Address
              lines: List<Line>
              command add(line: LineId) { lines.add(Line.make(id: line)) }
              command set(line: LineId, count: Int) { lines.withId(line).set(count: count) }
              create start(name: String, address: Address) { }
            }
          }
        }
        """;

    [Fact]
    public void Lists_side_by_side_are_read_by_a_query_each_and_a_save_in_between_is_noticed()
    {
        const string driver = """
            using System.Data.Common;
            using Microsoft.EntityFrameworkCore.Diagnostics;
            using Shop;

            /// <summary>Before the second query, runs what another save would.</summary>
            public sealed class Between(string save) : DbCommandInterceptor
            {
                private int _queries;

                public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
                    DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
                {
                    if (++_queries == 2)
                    {
                        using var other = command.Connection!.CreateCommand();
                        other.CommandText = save;
                        other.ExecuteNonQuery();
                    }

                    return new(result);
                }
            }

            public static class Driver
            {
                public static string Run()
                {
                    var order = Order.Start("one", new Address("street", [new Note("a"), new Note("b"), new Note("c")]));
                    var ids = Enumerable.Range(0, 3).Select(_ => LineId.New()).ToList();
                    ids.ForEach(order.Add);
                    using var store = new Database<ShopDbContext>(order);
                    var lines = new List<string>();
                    foreach (var find in new Func<OrderRepository, Task<Order?>>[]
                    {
                        r => r.GetByIdAsync(order.Id),
                        r => r.ByNameAsync("one"),
                        async r => (await r.ByLineAsync(ids[1])).Single(),
                    })
                    {
                        using var db = store.New();
                        store.Commands.Clear();
                        var repository = new OrderRepository(db);
                        var read = find(repository).Result!;
                        lines.Add($"{store.Commands.Count} queries: {read.Lines.Count} {read.Address.Notes.Count}, again {ReferenceEquals(read, repository.GetByIdAsync(order.Id).Result)} {store.Commands.Count}");
                    }

                    using var late = store.New(new Between("UPDATE Line SET Count = 7; UPDATE Orders SET Version = 1"));
                    var orders = new OrderRepository(late);
                    var mixed = orders.GetByIdAsync(order.Id).Result!;
                    lines.Add($"read version {mixed.Version} with {mixed.Lines.Single(l => l.Id == ids[0]).Count}");
                    mixed.Set(ids[1], 1);
                    try { new UnitOfWork(late, orders).SaveChangesAsync().GetAwaiter().GetResult(); lines.Add("saved"); }
                    catch (ConcurrencyConflictException e) { lines.Add(e.Message); }
                    return string.Join("\n", lines);
                }
            }
            """;
        Run(ManyLists.Replace("VERSIONED", "versioned", StringComparison.Ordinal), driver).ShouldBe("""
            3 queries: 3 3, again True 3
            3 queries: 3 3, again True 3
            3 queries: 3 3, again True 3
            read version 0 with 7
            Concurrency conflict on Order: expected version 0, found 1.
            """.ReplaceLineEndings("\n"));
    }

    [Fact]
    public void Without_a_version_to_notice_it_by_the_lists_are_read_by_one_query() =>
        GeneratedProgram.Generate(ManyLists.Replace("VERSIONED", "", StringComparison.Ordinal))
            .ShouldAllBe(f => !f.Contents.Contains("AsSplitQuery"));

    /// <summary>The time taken grows with the number of rows, not with its square.</summary>
    [Fact]
    public void The_version_moves_once_for_many_changed_rows()
    {
        const string driver = """
            using Shop;
            public static class Driver
            {
                public static string Run()
                {
                    var order = Order.Start("one", new Address("street", Enumerable.Range(0, 10000).Select(n => new Note($"{n}")).ToList()));
                    using var store = new Database<ShopDbContext>(order, Order.Start("two", new Address("street", [])));
                    using var db = store.New();
                    var read = db.Orders.Single(o => o.Name == "one");
                    read.Add(LineId.New());
                    foreach (var note in db.ChangeTracker.Entries<Note>().ToList())
                    {
                        note.Property(n => n.Text).CurrentValue += "!";
                    }

                    var time = System.Diagnostics.Stopwatch.StartNew();
                    typeof(ShopDbContext).GetMethod("MoveVersions", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.Invoke(db, null);
                    return $"{read.Version} {time.Elapsed.TotalSeconds < 10}";
                }
            }
            """;
        Run(ManyLists.Replace("VERSIONED", "versioned", StringComparison.Ordinal), driver).ShouldBe("1 True");
    }
}
