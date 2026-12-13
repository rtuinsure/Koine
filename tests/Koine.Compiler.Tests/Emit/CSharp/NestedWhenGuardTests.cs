using System.Reflection;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// A <c>when</c> guard at the top of an invariant or a <c>requires</c> is written by the guard emitter as
/// <c>if (cond &amp;&amp; !(rule))</c>. A guard below the top (inside a lambda, on one side of <c>&amp;&amp;</c>,
/// in a spec body) reached the expression translator, which wrote its body alone, so the generated code
/// demanded the rule even where the condition was false. A Bool-bodied guard there is now
/// <c>!(cond) || rule</c>, as the scenario interpreter reads it. These tests compile the emitted C# and run it.
/// </summary>
public class NestedWhenGuardTests
{
    private const string Fixture = """
        context Shop {
          enum Status { Open, Paid }

          value Line {
            price:    Int
            included: Bool
          }

          value Basket {
            lines:    List<Line>
            total:    Int
            discount: Int
            invariant lines.all(l => l.price > 0 when l.included) "an included line has a price"
            invariant total >= 0 && (discount == 0 when total == 0) "no discount on an empty basket"
          }

          value Payment {
            status: Status
            total:  Int
            paid:   Int
            invariant Settled "a paid payment is paid in full"
          }

          value Stock {
            qty:  Int?
            half: Int? = qty / 2 when qty.isPresent
          }

          aggregate Orders root Order {
            entity Order identified by OrderId {
              prices: List<Int>
              command reprice(newPrices: List<Int>, strict: Bool) {
                requires newPrices.all(n => n > 0 when strict) "strict prices are positive"
                prices -> newPrices
              }
            }
          }

          value Refund {
            total:   Int
            paid:    Int
            closed:  Bool
            invariant paid >= 0 && (InFull when closed) "a closed refund is paid in full"
            invariant paid >= 0 && (!InFull when !closed) "an open refund is not paid in full"
          }

          spec InFull on Refund = paid == total
          spec Settled on Payment = paid == total when status == Paid
        }
        """;

    private static IReadOnlyList<EmittedFile> Emit()
    {
        var result = new KoineCompiler().Compile(
            new[] { new SourceFile("shop.koi", Fixture) },
            new CSharpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static Assembly Compile()
    {
        var (asm, errors) = TestSupport.Compile(Emit());
        (asm is not null).ShouldBeTrue("generated C# failed to compile:\n" + string.Join("\n", errors));
        return asm!;
    }

    private static string Source(string name) =>
        Emit().Single(f => f.RelativePath.EndsWith("/" + name, StringComparison.Ordinal)).Contents;

    private static bool Accepts(Func<object?> act)
    {
        try
        {
            act();
            return true;
        }
        catch (TargetInvocationException e) when (e.InnerException?.GetType().Name == "DomainInvariantViolationException")
        {
            return false;
        }
    }

    [Fact]
    public void Emitted_code_keeps_each_nested_condition()
    {
        Source("Basket.cs").ShouldContain("lines.All(l => (!(l.Included) || l.Price > 0))");
        Source("Basket.cs").ShouldContain("total >= 0 && (!(total == 0) || discount == 0)");
        Source("ShopSpecifications.cs").ShouldContain("(!(x.Status == Status.Paid) || x.Paid == x.Total)");
        Source("Order.cs").ShouldContain("newPrices.All(n => (!strict || n > 0))");
    }

    [Fact]
    public void A_value_guard_is_absent_when_its_condition_is_false()
    {
        // Not a rule: an optional value that is absent when the condition is false. The body is not
        // evaluated then, whatever it is (ValueGuardTests covers the other bodies).
        Source("Stock.cs").ShouldContain("=> (Qty is not null ? (int?)(((Qty ?? throw new InvalidOperationException(\"checked by isPresent\")) / 2)) : null);");

        Type stock = Compile().GetType("Shop.Stock")!;
        PropertyInfo half = stock.GetProperty("Half")!;
        half.GetValue(Activator.CreateInstance(stock, [null])).ShouldBeNull();
        half.GetValue(Activator.CreateInstance(stock, [(int?)7])).ShouldBe(3);
    }

    [Theory]
    [InlineData(10, 0, false, true)]   // open, so it need not be paid in full
    [InlineData(10, 0, true, false)]
    [InlineData(10, 10, true, true)]
    [InlineData(10, 10, false, false)] // the negated spec, under its own condition
    public void Guard_on_a_spec_named_alone_is_a_rule_and_applies_only_where_its_condition_holds(int total, int paid, bool closed, bool accepted)
    {
        // A spec's name is not a member, so its type was not known and the guard was written as a value:
        // `(closed ? ((paid == total)) : null)`, which does not compile (CS0173).
        Source("Refund.cs").ShouldContain("(!closed || ((paid == total)))");

        Assembly asm = Compile();
        Accepts(() => Activator.CreateInstance(asm.GetType("Shop.Refund")!, total, paid, closed)).ShouldBe(accepted);
    }

    [Theory]
    [InlineData(0, false, true)]  // the line is not included, so its price is not checked
    [InlineData(0, true, false)]
    [InlineData(5, true, true)]
    public void Guard_inside_a_lambda_applies_only_where_its_condition_holds(int price, bool included, bool accepted)
    {
        Assembly asm = Compile();
        var line = Activator.CreateInstance(asm.GetType("Shop.Line")!, price, included)!;
        Type list = typeof(List<>).MakeGenericType(line.GetType());
        var lines = (System.Collections.IList)Activator.CreateInstance(list)!;
        lines.Add(line);

        Accepts(() => Activator.CreateInstance(asm.GetType("Shop.Basket")!, lines, 10, 0)).ShouldBe(accepted);
    }

    [Theory]
    [InlineData(10, 3, true)]   // total is not 0, so the discount is free
    [InlineData(0, 3, false)]
    [InlineData(0, 0, true)]
    [InlineData(-1, 0, false)]  // the other side of the && still holds
    public void Guard_on_one_side_of_and_applies_only_where_its_condition_holds(int total, int discount, bool accepted)
    {
        Assembly asm = Compile();
        Type lineType = asm.GetType("Shop.Line")!;
        var lines = Activator.CreateInstance(typeof(List<>).MakeGenericType(lineType))!;

        Accepts(() => Activator.CreateInstance(asm.GetType("Shop.Basket")!, lines, total, discount)).ShouldBe(accepted);
    }

    [Theory]
    [InlineData("Open", 10, 0, true)]   // an open payment need not be paid in full
    [InlineData("Paid", 10, 0, false)]
    [InlineData("Paid", 10, 10, true)]
    public void Guard_in_a_spec_body_applies_only_where_its_condition_holds(string status, int total, int paid, bool accepted)
    {
        Assembly asm = Compile();
        var state = TestSupport.EnumValue(asm.GetType("Shop.Status")!, status);

        Accepts(() => Activator.CreateInstance(asm.GetType("Shop.Payment")!, state, total, paid)).ShouldBe(accepted);
    }
}
