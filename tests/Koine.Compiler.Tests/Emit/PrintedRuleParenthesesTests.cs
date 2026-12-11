using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// A rule with no message is printed from the model: into the emitted exception's rule text and
/// into the generated docs. The model does not store the parentheses a formula was written with,
/// so both printers put back the ones its meaning depends on, and add none it does not need.
/// </summary>
public class PrintedRuleParenthesesTests
{
    private static string Model(string rule) => $$"""
        context Pricing {
          aggregate Bands root Band {
            entity Band identified by BandId {
              low: Int
              high: Int
              label: String?
              open: Bool

              invariant {{rule}}
            }
          }
        }
        """;

    private static string Emitted(string rule, IEmitter emitter, string file)
    {
        var result = new KoineCompiler().Compile(Model(rule), emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files.Single(f => f.RelativePath.EndsWith(file, StringComparison.Ordinal)).Contents;
    }

    // Written, then how it must print: identical, or without parentheses the grammar makes redundant.
    public static TheoryData<string, string> Rules => new()
    {
        // An operand that binds more loosely than its operator keeps its parentheses.
        { "(high - low) * 2 >= 0", "(high - low) * 2 >= 0" },
        { "high * (low + 1) / 2 >= 0", "high * (low + 1) / 2 >= 0" },
        { "(if open then high else low) + 1 > 0", "(if open then high else low) + 1 > 0" },
        { "open && (high > low || low == 0)", "open && (high > low || low == 0)" },
        { "-(high - low) <= 0", "-(high - low) <= 0" },

        // The operators are left-associative, so only a right operand of the same level needs them.
        { "high - (low - 1) >= 0", "high - (low - 1) >= 0" },
        { "(high - low) - 1 >= -1", "high - low - 1 >= -1" },
        { "high / (low / 2) >= 0", "high / (low / 2) >= 0" },

        // Parentheses that change nothing are not printed.
        { "high + (low * 2) >= low", "high + low * 2 >= low" },
        { "(high + low) >= (low)", "high + low >= low" },

        // A receiver, as before.
        { "(high - low).abs >= 0", "(high - low).abs >= 0" },
    };

    [Theory]
    [MemberData(nameof(Rules))]
    public void The_emitted_rule_text_keeps_the_parentheses_the_formula_needs(string written, string printed)
    {
        Emitted(written, new CSharpEmitter(), "/Band.cs").ShouldContain($"rule: \"{printed}\"");
    }

    [Theory]
    [MemberData(nameof(Rules))]
    public void The_docs_keep_the_parentheses_the_formula_needs(string written, string printed)
    {
        var escaped = printed.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
        Emitted(written, new DocsEmitter(), "Pricing.md").ShouldContain($"- {escaped}\n");
    }

    [Fact]
    public void A_negation_keeps_the_parentheses_of_what_it_negates()
    {
        // The two printers spell the operator differently; both must keep the grouping.
        const string Rule = "!(open && high > low) || high >= low";
        Emitted(Rule, new CSharpEmitter(), "/Band.cs").ShouldContain("rule: \"not (open && high > low) || high >= low\"");
        Emitted(Rule, new DocsEmitter(), "Pricing.md").ShouldContain("- !(open &amp;&amp; high &gt; low) || high &gt;= low\n");
    }

    [Fact]
    public void A_coalesce_inside_a_comparison_keeps_its_parentheses()
    {
        Emitted("(label ?? \"none\") != \"\"", new CSharpEmitter(), "/Band.cs")
            .ShouldContain("rule: \"(label ?? \\\"none\\\") != \\\"\\\"\"");
    }
}
