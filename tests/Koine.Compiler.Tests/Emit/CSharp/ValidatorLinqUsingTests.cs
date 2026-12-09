using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// The Application layer's FluentValidation validator re-encodes a value-object parameter's invariants and a
/// command's parameter-only <c>requires</c>. When one of those calls a collection operator (<c>all</c>,
/// <c>any</c>, …) the rule is a LINQ call, so the validator file needs <c>using System.Linq</c>; without it
/// the generated code does not compile. These tests compile the emitted C# and run the validators.
/// </summary>
public class ValidatorLinqUsingTests
{
    private const string Fixture = """
        context Shop {
          value Basket {
            quantities: List<Int>
            invariant quantities.all(q => q > 0) "every quantity is positive"
          }

          aggregate Orders root Order {
            repository { operations: getById, add, update }
            entity Order identified by OrderId {
              basket: Basket
              tags:   List<String>

              command retag(newTags: List<String>) {
                requires newTags.any(t => t == "gift") "a retag keeps the gift tag"
                tags -> newTags
              }

              command rebasket(newBasket: Basket) {
                basket -> newBasket
              }
            }
          }
        }
        """;

    private static IReadOnlyList<EmittedFile> Emit()
    {
        var result = new KoineCompiler().Compile(
            new[] { new SourceFile("shop.koi", Fixture) },
            new CSharpEmitter(R18CSharpApplicationTests.AppOn));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    [Theory]
    [InlineData("OrderRetagRequestValidator.cs", ".Any(")]
    [InlineData("OrderRebasketRequestValidator.cs", ".All(")]
    public void A_validator_that_calls_linq_has_the_using(string file, string call)
    {
        var validator = Emit().Single(f => f.RelativePath.EndsWith(file, StringComparison.Ordinal)).Contents;

        validator.ShouldContain(call);
        validator.ShouldContain("using System.Linq;");
    }

    [Fact]
    public void A_validator_without_linq_does_not_get_the_using()
    {
        const string plain = """
            context Shop {
              aggregate Orders root Order {
                repository { operations: getById, add, update }
                entity Order identified by OrderId {
                  quantity: Int
                  command resize(newQuantity: Int) {
                    requires newQuantity > 0 "a quantity is positive"
                    quantity -> newQuantity
                  }
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(
            new[] { new SourceFile("shop.koi", plain) },
            new CSharpEmitter(R18CSharpApplicationTests.AppOn));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var validator = result.Files.Single(f => f.RelativePath.EndsWith("OrderResizeRequestValidator.cs", StringComparison.Ordinal)).Contents;
        validator.ShouldNotContain("using System.Linq;");
    }

    [Theory]
    [InlineData(new[] { "gift", "red" }, true)]
    [InlineData(new[] { "red" }, false)]
    public void Generated_validators_compile_and_run(string[] tags, bool valid)
    {
        var (asm, errors) = TestSupport.Compile(Emit());
        (asm is not null).ShouldBeTrue("generated C# failed to compile:\n" + string.Join("\n", errors));

        // The id plays no part in the rule.
        var request = Activator.CreateInstance(asm!.GetType("Shop.OrderRetagRequest")!, null, tags.ToList())!;
        var validator = (FluentValidation.IValidator)Activator.CreateInstance(asm.GetType("Shop.OrderRetagRequestValidator")!)!;

        validator.Validate(new FluentValidation.ValidationContext<object>(request)).IsValid.ShouldBe(valid);
    }
}
