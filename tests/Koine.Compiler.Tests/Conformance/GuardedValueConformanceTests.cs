using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// A value guarded by <c>when</c> (<c>plain: Int? = qty when on</c>) is absent when its condition is false.
/// The type resolver types every one optional, but these targets wrote its body alone: Java returned a bare
/// <c>long</c> where it declared an <c>Optional</c>, which does not compile, and Kotlin, PHP and Python gave
/// the value whatever the condition said. Each test asserts the emitted text, and runs it where the
/// toolchain is there. The Rust one is in <see cref="RustConformanceTests"/>, the C# one in
/// <see cref="NestedWhenGuardTests"/>.
/// </summary>
public class GuardedValueConformanceTests
{
    private const string Model = """
        context Shop {
          value Line {
            qty:    Int
            on:     Bool
            same:   Int? = plain when qty > 5
            plain:  Int? = qty when on
            wide:   Decimal? = qty when on
            filled: Int = (qty when on) ?? 0
            nested: Int? = if on then (qty when qty > 5) else plain
          }
        }
        """;

    private static (IReadOnlyList<EmittedFile> Files, string Line) Emit(IEmitter emitter, string file)
    {
        var result = new KoineCompiler().Compile(Model, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return (result.Files, result.Files.Single(f => f.RelativePath.EndsWith(file, StringComparison.Ordinal)).Contents);
    }

    [Fact]
    public void Java_writes_an_empty_optional_when_the_condition_is_false()
    {
        var (files, line) = Emit(new JavaEmitter(), "Line.java");
        line.ShouldContain("return (this.on() ? java.util.Optional.of(this.qty()) : java.util.Optional.<Long>empty());");
        line.ShouldContain("return (this.qty() > 5L ? this.plain() : java.util.Optional.<Long>empty());");

        const string driver = """
            import koine.generated.shop.*;
            import java.math.BigDecimal;
            import java.util.Optional;

            public class Driver {
                static void same(Object actual, Object expected, String what) {
                    if (!actual.equals(expected)) throw new IllegalStateException(what + ": " + actual + ", not " + expected);
                }
                public static void main(String[] args) {
                    Line on = new Line(6, true);
                    same(on.plain(), Optional.of(6L), "plain");
                    same(on.wide(), Optional.of(BigDecimal.valueOf(6)), "wide");
                    same(on.same(), Optional.of(6L), "same");
                    same(on.filled(), 6L, "filled");
                    same(on.nested(), Optional.of(6L), "nested");

                    Line off = new Line(6, false);
                    same(off.plain(), Optional.empty(), "plain off");
                    same(off.wide(), Optional.empty(), "wide off");
                    same(off.same(), Optional.empty(), "same off");
                    same(off.filled(), 0L, "filled off");
                    same(new Line(1, true).nested(), Optional.empty(), "nested off");
                }
            }
            """;
        var run = TestSupport.RunJava(files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, "No JDK 17+ available; run not performed. Set KOINE_JAVAC — CI runs this for real.");
        run.Ok.ShouldBeTrue(string.Join("\n", run.Errors));
    }

    [Fact]
    public void Kotlin_writes_null_when_the_condition_is_false()
    {
        var (files, line) = Emit(new KotlinEmitter(), "Line.kt");
        line.ShouldContain("val plain: Long? get() = (if (this.on) this.qty else null)");

        const string driver = """
            import koine.generated.shop.Line

            fun main() {
                val on = Line(6, true)
                check(on.plain == 6L && on.same == 6L && on.filled == 6L && on.nested == 6L) { "on: $on" }
                val off = Line(6, false)
                check(off.plain == null && off.wide == null && off.same == null && off.filled == 0L) { "off: $off" }
                check(Line(1, true).nested == null) { "nested" }
            }
            """;
        var run = TestSupport.RunKotlin(files.Append(new EmittedFile("Driver.kt", driver)).ToList(), "DriverKt");
        TestSupport.RequireOrSkip(run.ToolchainAvailable, "No kotlinc available; run not performed. Set KOINE_KOTLINC — CI runs this for real.");
        run.Ok.ShouldBeTrue(string.Join("\n", run.Errors));
    }

    [Fact]
    public void Php_writes_null_when_the_condition_is_false()
    {
        var (files, line) = Emit(new PhpEmitter(), "Line.php");
        line.ShouldContain("return ($this->on ? $this->qty : null);");

        const string driver = """
            <?php
            declare(strict_types=1);
            require __DIR__ . '/src/Shop/ValueObjects/Line.php';

            $on = new Koine\Shop\ValueObjects\Line(6, true);
            $off = new Koine\Shop\ValueObjects\Line(6, false);
            $small = new Koine\Shop\ValueObjects\Line(1, true);
            $actual = [$on->plain(), $on->same(), $on->filled(), $on->nested(), $off->plain(), $off->wide(), $off->same(), $off->filled(), $small->nested()];
            if ($actual !== [6, 6, 6, 6, null, null, null, 0, null]) {
                fwrite(STDERR, var_export($actual, true) . "\n");
                exit(1);
            }
            """;
        var run = TestSupport.RunPhp(files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, "No php available; run not performed. Set KOINE_PHP — CI runs this for real.");
        run.Ok.ShouldBeTrue(string.Join("\n", run.Errors));
    }

    [Fact]
    public void Python_gives_none_when_the_condition_is_false()
    {
        var (files, line) = Emit(new PythonEmitter(), "line.py");
        line.ShouldContain("return (self.qty if self.on else None)");

        const string driver = """
            from decimal import Decimal

            from shop.value_objects.line import Line

            on = Line(qty=6, on=True)
            assert (on.plain, on.wide, on.same, on.filled, on.nested) == (6, Decimal(6), 6, 6, 6), on
            off = Line(qty=6, on=False)
            assert (off.plain, off.wide, off.same, off.filled, off.nested) == (None, None, None, 0, None), off
            assert Line(qty=1, on=True).nested is None
            """;
        var run = TestSupport.RunPython(files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, "No Python interpreter available; run not performed. CI runs this for real.");
        run.Ok.ShouldBeTrue(string.Join("\n", run.Errors));
    }
}
