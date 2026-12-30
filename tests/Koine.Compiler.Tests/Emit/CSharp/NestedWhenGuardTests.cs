using System.Reflection;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// A <c>when</c> guard at the top of an invariant or a <c>requires</c> is written by the guard emitter as
/// <c>if (cond &amp;&amp; !(rule))</c>. A guard below the top (inside a lambda, on one side of <c>&amp;&amp;</c>,
/// in a spec body) reached the expression translator, which wrote its body alone, so the generated code
/// demanded the rule even where the condition was false. A Bool-bodied guard there is now
/// <c>!(cond) || rule</c>, as the scenario interpreter reads it, and a guarded value is
/// <c>cond ? value : null</c>: optional, so it is refused where a value is required. These tests compile the
/// emitted C# and run it.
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

          value Bill {
            total:    Int
            member:   Bool
            note:     String
            status:   Status
            discount: Int?    = total / 10 when total > 100
            shown:    String? = note when member
            state:    Status? = Paid when total == 0
            off:      Int     = (total / 10 when member) ?? 0
            size:     Int?    = let half = total / 2 in half when member
            settled:  Bool    = Cleared when member
          }

          spec Cleared on Bill = total == 0

          event Billed {
            total:  Int
            member: Bool
          }

          policy Reprice when Billed then Orders.adjust(amount: total when member)

          aggregate Orders root Order {
            entity Order identified by OrderId {
              prices: List<Int>
              command reprice(newPrices: List<Int>, strict: Bool) {
                requires newPrices.all(n => n > 0 when strict) "strict prices are positive"
                prices -> newPrices
              }
              command adjust(amount: Int?) {
                requires amount.isNone "nothing to do"
              }
            }
          }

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
    public void A_guarded_value_keeps_its_condition_wherever_it_is()
    {
        // Not a rule: an optional value that is absent when the condition is false.
        Source("Stock.cs").ShouldContain(" ? (int?)(Qty / 2) : null)");
        Source("RepricePolicy.cs").ShouldContain("Orders.adjust(amount: (e.Member ? (int?)e.Total : null))");
    }

    [Theory]
    [InlineData(200, true, 20, "seen", null, 20, 100, false)]
    [InlineData(200, false, 20, null, null, 0, null, true)]
    [InlineData(50, true, null, "seen", null, 5, 25, false)]
    [InlineData(0, true, null, "seen", "Paid", 0, 0, true)]
    public void A_guarded_value_is_there_only_when_its_condition_holds(
        int total, bool member, int? discount, string? shown, string? state, int off, int? size, bool settled)
    {
        Assembly asm = Compile();
        Type type = asm.GetType("Shop.Bill")!;
        var bill = Activator.CreateInstance(type, total, member, "seen", TestSupport.EnumValue(asm.GetType("Shop.Status")!, "Open"))!;
        object? Read(string name) => type.GetProperty(name)!.GetValue(bill);

        Read("Discount").ShouldBe(discount);
        Read("Shown").ShouldBe(shown);
        Read("State")?.ToString().ShouldBe(state);
        Read("Off").ShouldBe(off);
        Read("Size").ShouldBe(size);
        Read("Settled").ShouldBe(settled);
    }

    /// <summary>
    /// The check a <c>states</c> rule puts before a transition is written without the command's parameters in
    /// scope. They come back with their types, which what follows the transition is written from.
    /// </summary>
    private const string AfterATransition = """
        context Work {
          enum Stage { Open, Done }

          value Cost {
            amount: Int
          }

          spec Free on Cost = amount == 0

          aggregate Jobs root Job {
            entity Job identified by JobId {
              stage:  Stage = Open
              open:   Bool
              ready:  Bool = false
              sure:   Bool?
              total:  Cost
              free:   Bool = false
              anyFree: Bool = false
              twice:  Int = 0
              states stage { Open -> Done  Done }

              command go(p: Bool, costs: List<Cost>, cost: Cost, n: Int) {
                stage   -> Done
                ready   -> (p when open) && n > 0
                sure    -> (p when open) && n > 0
                total   -> costs.sum(c => c)
                free    -> cost.Free()
                anyFree -> costs.any(c => c.Free())
                twice   -> (let m = n in m + m)
              }
            }
          }
        }
        """;

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, false, true)] // the rule does not apply
    public void A_parameter_keeps_its_type_after_a_transition_that_states_guard(bool open, bool p, bool expected)
    {
        var result = new KoineCompiler().Compile([new SourceFile("work.koi", AfterATransition)], new CSharpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        var (asm, errors) = TestSupport.Compile(result.Files);
        (asm is not null).ShouldBeTrue("generated C# failed to compile:\n" + string.Join("\n", errors));

        Type jobType = asm!.GetType("Work.Job")!;
        Type costType = asm.GetType("Work.Cost")!;
        object Cost(int amount) => Activator.CreateInstance(costType, amount)!;
        ConstructorInfo create = jobType.GetConstructors().Single();
        var job = create.Invoke([.. create.GetParameters().Select(a => a.Name switch
        {
            "id" => Activator.CreateInstance(asm.GetType("Work.JobId")!, Guid.NewGuid()),
            "open" => open,
            "total" => Cost(1),
            _ => Type.Missing,
        })]);
        var costs = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(costType))!;
        costs.Add(Cost(0));
        costs.Add(Cost(7));

        jobType.GetMethod("Go")!.Invoke(job, [p, costs, Cost(0), 4]);

        object? Read(string name) => jobType.GetProperty(name)!.GetValue(job);
        Read("Stage")!.ToString().ShouldBe("Done");
        Read("Ready").ShouldBe(expected);
        Read("Sure").ShouldBe(expected);
        Read("Total").ShouldBe(Cost(7));
        Read("Free").ShouldBe(true);
        Read("AnyFree").ShouldBe(true);
        Read("Twice").ShouldBe(8);
    }

    /// <summary>A value that may be absent is refused where one is required, rather than losing its condition.</summary>
    [Theory]
    [InlineData("value V { a: Int  ok: Bool  b: Int = a when ok }")]
    [InlineData("value V { a: Int  ok: Bool  b: Int = 1 + (a when ok) }")]
    [InlineData("value V { a: Int  ok: Bool  b: Bool = (a when ok) > 1 }")]
    [InlineData("value V { a: Int  ok: Bool  c: List<Int>  b: Bool = c.contains(a when ok) }")]
    [InlineData("value V { a: String  ok: Bool  b: Bool = (a when ok) matches /x/ }")]
    [InlineData("value V { a: String  ok: Bool  b: Bool = a.startsWith(a when ok) }")]
    [InlineData("value L { a: Int  ok: Bool }  value V { c: List<L>  b: Int = c.sum(l => l.a when l.ok) }")]
    [InlineData("entity E identified by EId { a: Int  command set(x: Int, ok: Bool) { a -> 1 + (x when ok) } }")]
    [InlineData("entity E identified by EId { a: Int  command set(x: Int) { a -> x } }  event Said { x: Int  ok: Bool }  policy P when Said then E.set(x: x when ok)")]
    public void A_guarded_value_is_refused_where_a_value_is_required(string body)
    {
        static bool Compiles(string text) =>
            new KoineCompiler().Compile([new SourceFile("shop.koi", "context Shop { " + text + " }")], new CSharpEmitter()).Success;

        Compiles(body).ShouldBeFalse();
        // The guard alone is what is refused.
        Compiles(body.Replace(" when ok", "").Replace(" when l.ok", "")).ShouldBeTrue();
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
