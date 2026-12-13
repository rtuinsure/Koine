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

    /// <summary>
    /// EF Core starts over with a value object's mapping when it meets another use of it, so what it makes of one
    /// depends on the others and on their order. Each context below is one such shape: the fields of the root, and
    /// of its children, are a different choice of those that hold a `Cent`, in either order.
    /// </summary>
    [Fact]
    public void Every_shape_of_value_objects_gives_a_mapping_with_keys_of_its_own()
    {
        string[] pool = ["coins: List<Cent>", "price: Money", "note: Note", "notes: List<Note>", "more: List<Note>"];
        var contexts = new List<string>();
        foreach (var clashes in new[] { false, true })
        {
            // Every choice of three, then all of them, in either order.
            IEnumerable<string[]> shapes = Enumerable.Range(1, (1 << pool.Length) - 1).Select(chosen => pool.Where((_, n) => (chosen & (1 << n)) != 0).ToArray())
                .Where(fields => fields.Length == 3).Append(pool).Append([.. pool.Reverse()]);
            foreach (var fields in shapes)
            {
                Add(fields, "guid", clashes, withChildren: false);
                Add(fields, "guid", clashes, withChildren: true);
            }

            foreach (var id in new[] { "natural(Int)", "natural(String)", "sequence" })
            {
                Add(pool, id, clashes, withChildren: true);
            }
        }

        const string driver = """
            public static class Driver
            {
                public static string Run()
                {
                    var faults = new List<string>();
                    var built = 0;
                    foreach (var type in typeof(Driver).Assembly.GetTypes().Where(t => t.IsSubclassOf(typeof(DbContext))))
                    {
                        var builder = (DbContextOptionsBuilder)Activator.CreateInstance(typeof(DbContextOptionsBuilder<>).MakeGenericType(type))!;
                        using var db = (DbContext)Activator.CreateInstance(type, builder.UseSqlite("DataSource=:memory:").Options)!;
                        try
                        {
                            db.Database.GenerateCreateScript();
                            faults.AddRange(db.Model.GetEntityTypes().Where(t => t.IsOwned())
                                .SelectMany(t => t.FindOwnership()!.Properties.Where(p => !p.IsShadowProperty()).Select(p => $"{type.Name}: {t.DisplayName()}.{p.Name} is the model's")));
                            built++;
                        }
                        catch (Exception e) { faults.Add($"{type.Name}: {e.Message}"); }
                    }

                    return string.Join("\n", faults.Prepend($"{built} built"));
                }
            }
            """;
        Run(string.Join("\n", contexts), driver).ShouldBe($"{contexts.Count} built");

        void Add(IReadOnlyList<string> fields, string id, bool clashes, bool withChildren)
        {
            var own = clashes ? "noteId: Int  orderId: OrderId?  lineId: LineId?  noteOrderId: OrderId?  moneyLineId: LineId?" : "";
            var parameters = string.Join(", ", fields);
            var arguments = string.Join(", ", fields.Select(f => f.Split(':')[0]).Select(name => $"{name}: {name}"));
            var held = string.Join("\n", fields);
            string Child(string name, string more) => $$"""
                entity {{name}} identified by {{name}}Id as {{id}} {
                  {{held}}
                  {{more}}
                  create make(id: {{name}}Id, {{parameters}}) { }
                }
                """;
            contexts.Add($$"""
                context S{{contexts.Count}} {
                  value Cent { count: Int {{own}} }
                  value Money { one: Cent }
                  value Note { text: String  cents: List<Cent>  cent: Cent }
                  {{(withChildren ? "" : $"entity Line identified by LineId as {id} {{ count: Int }}")}}
                  aggregate Orders root Order versioned {
                    {{(withChildren ? Child("Part", "") + "\n" + Child("Line", $"parts: List<Part>  command add(part: PartId) {{ parts.add(Part.make(id: part, {arguments})) }}") : "")}}
                    entity Order identified by OrderId as {{id}} {
                      {{held}}
                      {{(withChildren ? $"lines: List<Line>  command add(line: LineId) {{ lines.add(Line.make(id: line, {arguments})) }}" : "")}}
                    }
                  }
                }
                """);
        }
    }

    private const string ManyLists = """
        context Shop {
          value Note { text: String }
          value Address { street: String  notes: List<Note> }
          aggregate Orders root Order versioned {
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

    /// <summary>
    /// A root and all its children are read by one statement, whatever finds it. With a query for each list, a save
    /// between two of them gives a root that never was: a finder of one root can even take its lists from another.
    /// </summary>
    [Fact]
    public void An_aggregate_is_read_whole_by_one_query()
    {
        const string driver = """
            using Shop;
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
                        var read = find(new OrderRepository(db)).Result!;
                        lines.Add($"{store.Commands.Count}: {read.Lines.Count} {read.Address.Notes.Count}");
                    }

                    return string.Join("\n", lines);
                }
            }
            """;
        Run(ManyLists, driver).ShouldBe("1: 3 3\n1: 3 3\n1: 3 3");
    }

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
        Run(ManyLists, driver).ShouldBe("1 True");
    }
}
