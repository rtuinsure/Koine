using System.Reflection;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Child entities in the generated C# (ADR 0035), compiled and run: who can change a child, in what order a
/// command's statements run, and that a refused command leaves the whole aggregate as it was.
/// </summary>
public class ChildEntityCommandTests
{
    private const string Model = """
        context Learning {
          enum LessonStatus { Planned, Given }
          enum ModuleStatus { Draft, Running }

          aggregate Courses root Course {
            repository { operations: add, getById, update }
            event Opened { module: ModuleId }

            entity Lesson identified by LessonId {
              status: LessonStatus = Planned
              seats: Int = 10
              tags: List<String>
              invariant seats > 0 "a lesson has a seat"
              states status { Planned -> Given  Given }

              command give { status -> Given }
              command move(seats: Int, tags: List<String>) {
                seats -> seats
                tags -> tags
              }
              create plan(id: LessonId, tags: List<String>) { }
            }

            entity Module identified by ModuleId {
              status: ModuleStatus = Draft
              given: Int = 0
              lessons: List<Lesson>
              invariant given <= 2 "a module gives at most two lessons"

              command plan(lesson: LessonId, tags: List<String>) {
                lessons.add(Lesson.plan(id: lesson, tags: tags)) "that lesson is planned already"
              }
              command give(lesson: LessonId) {
                given -> given + 1
                status -> Running
                lessons.withId(lesson).give() "no such lesson"
              }
              command move(lesson: LessonId, seats: Int, tags: List<String>) {
                lessons.withId(lesson).move(seats: seats, tags: tags) "no such lesson"
              }
              create open(id: ModuleId) { }
            }

            entity Course identified by CourseId {
              lesson: LessonId?
              module: ModuleId?
              before: Int = 0
              after: Int = 0
              modules: List<Module>
              lessonCount: Int = modules.sum(m => m.lessons.count)
              invariant modules.all(m => m.lessons.all(l => l.seats < 100)) "a lesson has fewer than 100 seats"

              command open(module: ModuleId) {
                modules.add(Module.open(id: module)) "that module is there already"
                emit Opened(module: module)
              }
              command plan(module: ModuleId, lesson: LessonId, tags: List<String>) {
                modules.withId(module).plan(lesson: lesson, tags: tags) "no such module"
              }
              /// Each transition reads the module as the statements before it left it.
              command give(module: ModuleId, lesson: LessonId) {
                before -> modules.withId(module).given
                modules.withId(module).give(lesson: lesson) "no such module"
                after -> modules.withId(module).given
              }
              command giveBoth(module: ModuleId, spare: ModuleId, first: LessonId, second: LessonId, tags: List<String>) {
                before -> 99
                modules.add(Module.open(id: spare))
                modules.withId(module).move(lesson: first, seats: 5, tags: tags)
                modules.withId(module).give(lesson: first)
                modules.withId(module).give(lesson: second)
                emit Opened(module: module)
              }
              command move(module: ModuleId, lesson: LessonId, seats: Int, tags: List<String>) {
                before -> 99
                modules.withId(module).move(lesson: lesson, seats: seats, tags: tags)
              }
              command read(module: ModuleId): Int {
                result modules.withId(module).given
              }
              create start { }
            }
          }
        }
        """;

    private const string Driver = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Reflection;
        using Koine.Runtime;
        using Learning;
        using Module = Learning.Module;

        public static class Driver
        {
            static readonly ModuleId Module = ModuleId.New();
            static readonly LessonId First = LessonId.New(), Second = LessonId.New();

            static Course Course()
            {
                var course = Learning.Course.Start();
                course.Open(Module);
                course.Plan(Module, First, ["a"]);
                course.Plan(Module, Second, []);
                return course;
            }

            static string State(Course c) => $"{c.Before}/{c.After} events {c.DomainEvents.Count}: " + string.Join(" | ", c.Modules.Select(m =>
                $"{m.Status.Name} {m.Given} [{string.Join(", ", m.Lessons.Select(l => $"{l.Status.Name} {l.Seats}"))}]"));

            static string Refused(Action act)
            {
                try { act(); return "accepted"; }
                catch (DomainInvariantViolationException e) { return e.Message; }
            }

            public static string Orders()
            {
                var course = Course();
                course.Give(Module, First);
                course.Give(Module, Second);
                return State(course) + $" read {course.Read(Module)}";
            }

            /// <summary>The state before and after a refusal, with what it said, for each way a command can be refused late.</summary>
            public static string Refusals()
            {
                var course = Course();
                var before = State(course);
                var lessons = course.Modules[0].Lessons.ToList();
                var lines = new List<string>();
                foreach (var (name, act) in new (string, Action)[]
                {
                    ("a grandchild is not there", () => course.GiveBoth(Module, ModuleId.New(), First,LessonId.New(), [])),
                    ("a grandchild's state machine", () => course.GiveBoth(Module, ModuleId.New(), First,First, [])),
                    ("a grandchild's rule", () => course.Move(Module, First, 0, [])),
                    ("the root's rule on a grandchild", () => course.Move(Module, First, 100, [])),
                    ("a child is not there", () => course.Move(ModuleId.New(), First, 1, [])),
                    ("a child is there already", () => course.Open(Module)),
                    ("a grandchild is there already", () => course.Plan(Module, First, [])),
                    ("a child is read that is not there", () => course.Read(ModuleId.New())),
                })
                {
                    var said = Refused(act);
                    var same = State(course) == before && course.Modules[0].Lessons.SequenceEqual(lessons)
                        && course.Modules[0].Lessons.Zip(lessons).All(p => ReferenceEquals(p.First, p.Second));
                    lines.Add($"{name}: {said}: {(same ? "as it was" : State(course))}");
                }

                course.GiveBoth(Module, ModuleId.New(), First,Second, []);
                lines.Add("then: " + State(course));
                return string.Join("\n", lines);
            }

            /// <summary>What code in the same assembly can still reach.</summary>
            public static string Access()
            {
                var course = Course();
                var module = course.Modules[0];
                var lines = new List<string>();
                try { module.Give(null!, First); lines.Add("ran"); }
                catch (ArgumentNullException e) { lines.Add("needs " + e.ParamName); }
                try { module.Remember(null!); lines.Add("ran"); }
                catch (ArgumentNullException e) { lines.Add("needs " + e.ParamName); }
                foreach (var list in new object[] { course.Modules, module.Lessons })
                {
                    lines.Add($"{list is List<Module> or List<Lesson>} {((System.Collections.IList)list).IsReadOnly}");
                }

                lines.Add("public: " + string.Join(",", typeof(Module).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                    .Where(m => !m.IsSpecialName && m.Name is not ("Equals" or "GetHashCode")).Select(m => m.Name)));
                return string.Join("\n", lines);
            }
        }
        """;

    private static readonly Lazy<IReadOnlyList<EmittedFile>> Files = new(() =>
    {
        CompileResult result = new KoineCompiler().Compile(Model, new CSharpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        return result.Files;
    });

    private static string Run(string method)
    {
        (Assembly? assembly, IReadOnlyList<string> errors) = TestSupport.Compile([.. Files.Value, new EmittedFile("Driver.cs", Driver)]);
        assembly.ShouldNotBeNull(string.Join("\n", errors));
        return ((string)assembly.GetType("Driver")!.GetMethod(method)!.Invoke(null, null)!).ReplaceLineEndings("\n");
    }

    [Fact]
    public void Statements_run_in_the_order_they_are_written() =>
        Run("Orders").ShouldBe("1/2 events 1: Running 2 [Given 10, Given 10] read 2");

    [Fact]
    public void A_refused_command_leaves_the_root_its_children_and_its_events_as_they_were() =>
        Run("Refusals").ShouldBe("""
            a grandchild is not there: Invariant violated on Module: no such lesson: as it was
            a grandchild's state machine: Invariant violated on Lesson: illegal transition of status to Given: as it was
            a grandchild's rule: Invariant violated on Lesson: a lesson has a seat: as it was
            the root's rule on a grandchild: Invariant violated on Course: a lesson has fewer than 100 seats: as it was
            a child is not there: Invariant violated on Course: no Module has that id: as it was
            a child is there already: Invariant violated on Course: that module is there already: as it was
            a grandchild is there already: Invariant violated on Module: that lesson is planned already: as it was
            a child is read that is not there: Invariant violated on Module: no Module has that id: as it was
            then: 99/0 events 2: Running 2 [Given 5, Given 10] | Draft 0 []
            """.ReplaceLineEndings("\n"));

    /// <summary>
    /// A `requires` that says what the state machine does stands in for its check, but only while nothing that
    /// the check reads has changed since.
    /// </summary>
    [Theory]
    [InlineData("status == Draft && lines.all(l => l.ok)", "lines.withId(line).spoil()", "status -> Live", "refused Draft True", true)]
    [InlineData("status == Draft && ready", "lines.withId(line).spoil()", "status -> Live", "refused Draft True", true)]
    [InlineData("status == Draft && lines.all(l => l.ok)", "lines.add(Line.make(id: new, ok: false))", "status -> Live", "refused Draft True", true)]
    [InlineData("status == Draft && lines.all(l => l.ok)", "name -> \"other\"", "status -> Live", "Live True", false)]
    [InlineData("status == Draft && lines.all(l => l.ok)", "notes.withId(note).change()", "status -> Live", "Live True", false)]
    [InlineData("status == Live", "status -> Closed", "status -> Closed", "refused Live True", true)]
    public void A_transition_is_checked_again_when_what_it_reads_may_have_changed(
        string requires, string first, string second, string expected, bool isChecked)
    {
        var guard = requires.Contains("ready", StringComparison.Ordinal) ? "ready" : "lines.all(l => l.ok)";
        var start = requires.Contains("Live", StringComparison.Ordinal) ? "Live" : "Draft";
        var model = $$"""
            context Shop {
              enum Status { Draft, Live, Closed }
              aggregate Orders root Order versioned {
                entity Line identified by LineId {
                  ok: Bool
                  command spoil { ok -> false }
                  create make(id: LineId, ok: Bool) { }
                }
                entity Note identified by NoteId {
                  text: String = ""
                  command change { text -> "changed" }
                  create make(id: NoteId) { }
                }
                entity Order identified by OrderId {
                  name: String = ""
                  lines: List<Line>
                  notes: List<Note>
                  status: Status = {{start}}
                  ready: Bool = lines.all(l => l.ok)
                  states status { Draft -> Live when {{guard}}  Live -> Closed  Closed }
                  command add(line: LineId, note: NoteId) { lines.add(Line.make(id: line, ok: true)) notes.add(Note.make(id: note)) }
                  command go(line: LineId, new: LineId, note: NoteId) {
                    requires {{requires}} "not ready"
                    {{first}}
                    {{second}}
                  }
                  create start { }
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
                    var (order, line, note) = (Order.Start(), LineId.New(), NoteId.New());
                    order.Add(line, note);
                    var said = "";
                    try { order.Go(line, LineId.New(), note); }
                    catch (DomainInvariantViolationException) { said = "refused "; }
                    return $"{said}{order.Status.Name} {order.Lines.All(l => l.Ok)}";
                }
            }
            """;
        IReadOnlyList<EmittedFile> files = GeneratedProgram.Generate(model);
        GeneratedProgram.Compile(files, driver)("Run").ShouldBe(expected);
        files.Single(f => f.RelativePath.EndsWith("/Order.cs", StringComparison.Ordinal)).Contents
            .Contains("illegal transition", StringComparison.Ordinal).ShouldBe(isChecked);
    }

    [Fact]
    public void Only_the_owner_can_change_a_child() =>
        Run("Access").ShouldBe("needs owner__\nneeds owner__\nFalse True\nFalse True\npublic: ");

    [Fact]
    public void A_childs_commands_do_not_compile_without_the_owners_key()
    {
        const string outsider = """
            using Learning;
            public static class Outsider
            {
                public static void Give(Module module, LessonId lesson) => module.Give(new Course.ChildKey(), lesson);
            }
            """;
        TestSupport.Compile([.. Files.Value, new EmittedFile("Outsider.cs", outsider)]).Errors
            .ShouldContain(e => e.Contains("CS0122"));
    }

    [Fact]
    public void A_reference_surface_leaves_a_childs_commands_out()
    {
        var options = new CSharpEmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), ReferenceOnly: true);
        CompileResult result = new KoineCompiler().Compile(Model, new CSharpEmitter(options));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        result.Files.Single(f => f.RelativePath.EndsWith("Module.cs", StringComparison.Ordinal)).Contents.ShouldNotContain("Give(");
        TestSupport.Compile(result.Files).Errors.ShouldBeEmpty();
    }

    [Fact]
    public void Every_layer_compiles()
    {
        var options = new CSharpEmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), Layers: Enum.GetValues<CSharpLayer>().ToHashSet());
        CompileResult result = new KoineCompiler().Compile(Model, new CSharpEmitter(options));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        TestSupport.Compile(result.Files).Errors.ShouldBeEmpty();
    }

    [Fact]
    public void The_generated_owner_and_child() =>
        Snapshot.Match(TestSupport.Render(Files.Value.Where(f =>
            f.RelativePath.EndsWith("Course.cs", StringComparison.Ordinal) || f.RelativePath.EndsWith("Module.cs", StringComparison.Ordinal))));
}
