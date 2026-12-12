using System.Collections;
using System.Reflection;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Proposal P26, defect D3: a factory that leaves a collection unset used to pass <c>default!</c>,
/// so the generated constructor threw <see cref="ArgumentNullException"/> the first time the factory
/// ran. A list, set or map the factory leaves unset now starts empty. <c>KOI0806</c> still warns,
/// because the model still leaves the field unset.
/// </summary>
public class FactoryUnsetCollectionTests
{
    private static string Model(string fields, string factoryBody = "") => string.Join("\n",
        "context Ordering {",
        "  aggregate Orders root Order {",
        "    value Line {",
        "      sku: String",
        "      qty: Int",
        "    }",
        "",
        "    entity Order identified by OrderId {",
        "      customer: String",
        fields,
        "",
        "      create open(customer: String) {",
        factoryBody,
        "      }",
        "    }",
        "  }",
        "}",
        "");

    private static CompileResult Compile(string source) =>
        new KoineCompiler().Compile([new SourceFile("ordering.koi", source)], new CSharpEmitter());

    /// <summary>Compiles the generated C#, runs <c>Order.Open("ann")</c>, and returns the new order.</summary>
    private static object Open(CompileResult result)
    {
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        var (assembly, errors) = TestSupport.Compile(result.Files);
        errors.ShouldBeEmpty();
        Type order = assembly!.GetTypes().Single(t => t.Name == "Order");
        MethodInfo open = order.GetMethod("Open", BindingFlags.Public | BindingFlags.Static)!;
        return open.Invoke(null, ["ann"])!;
    }

    private static IEnumerable Property(object instance, string name) =>
        (IEnumerable)instance.GetType().GetProperty(name)!.GetValue(instance)!;

    [Fact]
    public void A_list_of_child_entities_the_factory_leaves_unset_starts_empty()
    {
        string source = string.Join("\n",
            "context Ordering {",
            "  aggregate Orders root Order {",
            "    entity Item identified by ItemId {",
            "      sku: String",
            "    }",
            "",
            "    entity Order identified by OrderId {",
            "      customer: String",
            "      items: List<Item>",
            "",
            "      create open(customer: String) {",
            "      }",
            "    }",
            "  }",
            "}",
            "");

        object order = Open(Compile(source));

        Property(order, "Items").Cast<object>().ShouldBeEmpty();
    }

    [Theory]
    [InlineData("      lines: List<Line>", "Lines")]
    [InlineData("      counts: List<Int>", "Counts")]
    [InlineData("      tags: Set<String>", "Tags")]
    [InlineData("      notes: Map<String, String>", "Notes")]
    public void A_collection_the_factory_leaves_unset_starts_empty(string field, string property)
    {
        object order = Open(Compile(Model(field)));

        Property(order, property).Cast<object>().ShouldBeEmpty();
    }

    [Fact]
    public void Several_unset_collections_all_start_empty()
    {
        object order = Open(Compile(Model(string.Join("\n",
            "      lines: List<Line>",
            "      tags: Set<String>",
            "      notes: Map<String, String>"))));

        Property(order, "Lines").Cast<object>().ShouldBeEmpty();
        Property(order, "Tags").Cast<object>().ShouldBeEmpty();
        Property(order, "Notes").Cast<object>().ShouldBeEmpty();
    }

    [Fact]
    public void The_factory_no_longer_passes_default_for_a_collection()
    {
        CompileResult result = Compile(Model("      lines: List<Line>\n      tags: Set<String>\n      notes: Map<String, String>"));

        string order = result.Files.Single(f => f.RelativePath.EndsWith("Order.cs", StringComparison.Ordinal)).Contents;
        order.ShouldNotContain("default!");
    }

    [Fact]
    public void The_warning_still_says_the_model_leaves_the_field_unset()
    {
        CompileResult result = Compile(Model("      lines: List<Line>"));

        result.Diagnostics.ShouldContain(d => d.Code == DiagnosticCodes.UninitializedFactoryField && d.Message.Contains("'lines'"));
    }

    [Fact]
    public void A_collection_the_factory_takes_as_a_parameter_is_unchanged()
    {
        var source = Model("      tags: Set<String>").Replace("create open(customer: String)", "create open(customer: String, tags: Set<String>)");
        CompileResult result = Compile(source);

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        string order = result.Files.Single(f => f.RelativePath.EndsWith("Order.cs", StringComparison.Ordinal)).Contents;
        order.ShouldContain("tags: tags");
        TestSupport.Compile(result.Files).Errors.ShouldBeEmpty();
    }

    [Fact]
    public void An_optional_collection_left_unset_stays_absent()
    {
        object order = Open(Compile(Model("      tags: Set<String>?")));

        order.GetType().GetProperty("Tags")!.GetValue(order).ShouldBeNull();
    }

    [Fact]
    public void A_required_scalar_left_unset_still_gets_its_default()
    {
        // Only collections changed: a required Int the factory leaves unset is still 0, as before.
        object order = Open(Compile(Model("      count: Int")));

        order.GetType().GetProperty("Count")!.GetValue(order).ShouldBe(0);
    }
}
