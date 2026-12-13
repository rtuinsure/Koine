using Koine.Compiler.Emit;

namespace Koine.Compiler.Tests;

/// <summary>
/// What a child entity's row is told apart by, what it shares with other aggregates, and how it is read, with
/// EF Core and SQLite (ADR 0035).
/// </summary>
public class ChildEntityStoreTests
{
    private static string Run(string model, string driver) => GeneratedProgram.Compile(GeneratedProgram.Generate(model), driver)("Run");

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
