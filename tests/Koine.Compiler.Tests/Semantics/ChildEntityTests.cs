using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Formatting;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Child entities (ADR 0035): how the statements that add and change one are read, and everything about them
/// that is refused, each with its own code (KOI18xx).
/// </summary>
public class ChildEntityTests
{
    /// <summary>A course that holds modules, which hold lessons. Each test changes a piece of it.</summary>
    private const string Model = """
        context Learning {
          enum LessonStatus { Planned, Given }
          value Remark { text: String }

          aggregate Courses root Course {
            repository { operations: add, getById, update }
            event LessonGiven { lesson: LessonId }

            entity Lesson identified by LessonId {
              room: String
              seats: Int = 10
              status: LessonStatus = Planned
              remarks: List<Remark>

              command give { requires status == Planned "only a planned lesson is given"  status -> Given }
              command move(room: String, seats: Int?) { room -> room }
              create plan(id: LessonId, room: String, remarks: List<Remark>) { }
            }

            entity Module identified by ModuleId {
              title: String
              lessons: List<Lesson>

              command plan(lesson: LessonId, room: String, remarks: List<Remark>) {
                lessons.add(Lesson.plan(id: lesson, room: room, remarks: remarks)) "that lesson is planned already"
              }
              command give(lesson: LessonId) {
                requires title != "" "a module has a title"
                lessons.withId(lesson).give() "no such lesson"
              }
              create open(id: ModuleId, title: String) { }
            }

            entity Course identified by CourseId {
              name: String
              count: Int = 0
              backup: ModuleId?
              modules: List<Module>

              command open(module: ModuleId, title: String) {
                requires count < 5 "a course has at most five modules"
                modules.add(Module.open(id: module, title: title)) "that module is there already"
                count -> count + 1
              }
              command give(module: ModuleId, lesson: LessonId) {
                modules.withId(module).give(lesson: lesson) "no such module"
                emit LessonGiven(lesson: lesson)
              }
              create start(name: String) { }
            }
          }
        }
        """;

    private static readonly string Valid = Model.ReplaceLineEndings("\n");

    private static CompileResult Compile(string source) =>
        new KoineCompiler().Compile(source, new CSharpEmitter());

    private static string With(string old, string changed)
    {
        Valid.ShouldContain(old);
        return Valid.Replace(old, changed, StringComparison.Ordinal);
    }

    private static Diagnostic Refused(string source, string code)
    {
        CompileResult result = Compile(source);
        result.Success.ShouldBeFalse();
        result.Files.ShouldBeEmpty();
        Diagnostic error = result.Diagnostics.FirstOrDefault(d => d.Code == code)
            ?? throw new ShouldAssertException($"expected {code}, got:\n" + string.Join("\n", result.Diagnostics));
        error.Severity.ShouldBe(DiagnosticSeverity.Error);
        error.Line.ShouldBeGreaterThan(0);
        return error;
    }

    [Fact]
    public void Children_to_any_depth_compile()
    {
        CompileResult result = Compile(Valid);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        TestSupport.Compile(result.Files).Errors.ShouldBeEmpty();
    }

    [Fact]
    public void The_statements_are_read_with_their_arguments_and_message()
    {
        (KoineModel? model, _) = new KoineCompiler().Parse(Valid);
        EntityDecl module = model!.Contexts[0].AllTypeDecls().OfType<EntityDecl>().Single(e => e.Name == "Module");

        ChildAdd add = module.Commands.Single(c => c.Name == "plan").Body.OfType<ChildAdd>().ShouldHaveSingleItem();
        (add.Field, add.EntityName, add.FactoryName, add.Message).ShouldBe(("lessons", "Lesson", "plan", "that lesson is planned already"));
        add.Args.Select(a => a.Field).ShouldBe(["id", "room", "remarks"]);

        ChildCall call = module.Commands.Single(c => c.Name == "give").Body.OfType<ChildCall>().ShouldHaveSingleItem();
        (call.Field, call.CommandName, call.Message).ShouldBe(("lessons", "give", "no such lesson"));
        call.Id.ShouldBeOfType<IdentifierExpr>().Name.ShouldBe("lesson");
    }

    [Fact]
    public void Each_child_knows_its_owner_and_its_root()
    {
        (KoineModel? model, _) = new KoineCompiler().Parse(Valid);
        var index = new ModelIndex(model!);

        ChildEntity lesson = index.ChildEntityNamed("Learning", "Lesson").ShouldNotBeNull();
        (lesson.Owner.Name, lesson.List.Name, lesson.Root.Name).ShouldBe(("Module", "lessons", "Course"));
        index.ChildEntityNamed("Learning", "Course").ShouldBeNull();
        index.ChildEntitiesOf("Learning").Count.ShouldBe(2);
    }

    [Fact]
    public void Add_and_withId_are_still_names_elsewhere()
    {
        const string source = """
            context C {
              value Sum { add: Int  withId: Int  with: Int  total: Int = add + withId + with }
            }
            """;
        Compile(source).Success.ShouldBeTrue();
    }

    [Fact]
    public void The_formatter_keeps_the_statements_and_is_stable()
    {
        static string Format(string source) => new KoineFormatter().Format(source).Text;

        var once = Format(Valid);
        once.ShouldContain("lessons.add(Lesson.plan(id: lesson, room: room, remarks: remarks)) \"that lesson is planned already\"");
        once.ShouldContain("modules.withId(module).give(lesson: lesson) \"no such module\"");
        Format(once).ShouldBe(once);
        Compile(once).Success.ShouldBeTrue();
    }

    [Theory]
    // an operation, a list, a type, a create or a command that is not there
    [InlineData("lessons.add(Lesson", "lessons.put(Lesson", DiagnosticCodes.UnknownChildOperation)]
    [InlineData("lessons.withId(lesson).give()", "lessons.find(lesson).give()", DiagnosticCodes.UnknownChildOperation)]
    [InlineData("lessons.withId(lesson).give()", "title.withId(lesson).give()", DiagnosticCodes.NotAChildList)]
    [InlineData("lessons.withId(lesson).give()", "lesons.withId(lesson).give()", DiagnosticCodes.NotAChildList)]
    [InlineData("modules.add(Module.open(id: module, title: title))", "modules.add(Lesson.plan(id: module))", DiagnosticCodes.UnknownChildMember)]
    [InlineData("modules.add(Module.open(id: module", "modules.add(Module.opne(id: module", DiagnosticCodes.UnknownChildMember)]
    [InlineData("lessons.withId(lesson).give()", "lessons.withId(lesson).gave()", DiagnosticCodes.UnknownChildMember)]
    // arguments
    [InlineData("Module.open(id: module, title: title)", "Module.open(id: module)", DiagnosticCodes.ChildArgument)]
    [InlineData("Module.open(id: module, title: title)", "Module.open(id: module, title: title, titel: title)", DiagnosticCodes.ChildArgument)]
    [InlineData("Module.open(id: module, title: title)", "Module.open(id: module, title: title, title: title)", DiagnosticCodes.ChildArgument)]
    [InlineData("Module.open(id: module, title: title)", "Module.open(id: module, title: count)", DiagnosticCodes.ChildArgument)]
    [InlineData("Module.open(id: module, title: title)", "Module.open(id: id, title: title)", DiagnosticCodes.ChildArgument)]
    [InlineData("Module.open(id: module, title: title)", "Module.open(id: backup, title: title)", DiagnosticCodes.ChildArgument)]
    // the id a child is found by
    [InlineData("modules.withId(module).give", "modules.withId(lesson).give", DiagnosticCodes.ChildLookup)]
    [InlineData("modules.withId(module).give", "modules.withId(backup).give", DiagnosticCodes.ChildLookup)]
    [InlineData("count -> count + 1", "name -> modules.withId(id).title", DiagnosticCodes.ChildLookup)]
    [InlineData("count -> count + 1", "name -> name.withId(module).title", DiagnosticCodes.ChildLookup)]
    [InlineData("count -> count + 1", "name -> modules.withId().title", DiagnosticCodes.ChildLookup)]
    [InlineData("count -> count + 1", "name -> modules.withId(m => true).title", DiagnosticCodes.ChildLookup)]
    // a list that is assigned, or is not there to add to
    [InlineData("count -> count + 1", "modules -> modules", DiagnosticCodes.ChildListAssigned)]
    [InlineData("create start(name: String) { }", "create start(name: String) { modules -> name }", DiagnosticCodes.ChildListAssigned)]
    [InlineData("modules: List<Module>", "modules: List<Module>?", DiagnosticCodes.ChildListForm)]
    // ids
    [InlineData("create open(id: ModuleId, title: String)", "create open(title: String)", DiagnosticCodes.ChildFactoryNeedsId)]
    [InlineData("create open(id: ModuleId, title: String)", "create open(key: ModuleId, title: String)", DiagnosticCodes.ChildFactoryNeedsId)]
    [InlineData("create start(name: String)", "create start(id: CourseId, name: String)", DiagnosticCodes.ReservedFactoryParameter)]
    // order
    [InlineData("count -> count + 1", "requires count < 4 \"too late\"", DiagnosticCodes.ChildStatementOrder)]
    [InlineData("emit LessonGiven(lesson: lesson)", "emit LessonGiven(lesson: lesson)  count -> 1", DiagnosticCodes.ChildStatementOrder)]
    // a child that tells the world itself
    [InlineData("requires status == Planned \"only a planned lesson is given\"  status -> Given", "status -> Given  emit LessonGiven(lesson: id)", DiagnosticCodes.EmitOutsideRoot)]
    [InlineData("create open(id: ModuleId, title: String) { }", "create open(id: ModuleId, title: String) { emit LessonGiven(lesson: LessonId.new) }", DiagnosticCodes.EmitOutsideRoot)]
    [InlineData("command move(room", "@post @route(\"/lessons/move\") command move(room", DiagnosticCodes.ChildCommandOutsideOwner)]
    // a child in two places, in itself, or with a repository of its own
    [InlineData("modules: List<Module>", "modules: List<Module>  others: List<Module>", DiagnosticCodes.ChildHeldTwice)]
    [InlineData("modules: List<Module>", "modules: List<Module>  first: Module?", DiagnosticCodes.ChildHeldTwice)]
    [InlineData("modules: List<Module>", "modules: List<Module>  loose: List<Lesson>", DiagnosticCodes.ChildHeldTwice)]
    [InlineData("seats: Int = 10", "seats: Int = 10  module: Module?", DiagnosticCodes.ChildHeldTwice)]
    [InlineData("seats: Int = 10", "seats: Int = 10  parts: List<Lesson>", DiagnosticCodes.ChildHeldTwice)]
    [InlineData("seats: Int = 10", "seats: Int = 10  courses: List<Course>", DiagnosticCodes.ChildHeldTwice)]
    // names the generated class has
    [InlineData("count: Int = 0", "count: Int = 0  remember: Bool = false", DiagnosticCodes.ReservedGeneratedMember)]
    public void Is_refused(string old, string changed, string code) => Refused(With(old, changed), code);

    [Fact]
    public void A_child_held_by_two_roots_is_refused()
    {
        var source = Valid.TrimEnd()[..^1] + """
              aggregate Archives root Archive {
                entity Archive identified by ArchiveId { kept: List<Module> }
              }
            }
            """;
        CompileResult result = Compile(source);
        result.Success.ShouldBeFalse();
        result.Diagnostics.ShouldContain(d => d.Code == DiagnosticCodes.ChildHeldTwice);
    }

    [Fact]
    public void A_policy_cannot_run_a_childs_command()
    {
        var source = Valid.TrimEnd()[..^1] + "  policy GiveOn when LessonGiven then Lesson.give()\n}\n";
        Refused(source, DiagnosticCodes.ChildCommandOutsideOwner).Message.ShouldContain("root 'Course'");
    }

    [Fact]
    public void A_finder_parameter_that_could_mean_two_children_is_refused()
    {
        var source = With("operations: add, getById, update", "operations: add, getById, update\n      find byTitle(label: String): Course")
            .Replace("title: String\n      lessons", "title: String\n      label: String = \"\"\n      lessons", StringComparison.Ordinal)
            .Replace("room: String\n      seats", "room: String\n      label: String = \"\"\n      seats", StringComparison.Ordinal);
        Refused(source, DiagnosticCodes.AmbiguousChildFinder).Message.ShouldContain("'Module.label' or 'Lesson.label'");
    }

    [Fact]
    public void An_omitted_optional_argument_is_absent()
    {
        var source = With("lessons.withId(lesson).give() \"no such lesson\"", "lessons.withId(lesson).move(room: \"A\") \"no such lesson\"");
        CompileResult result = Compile(source);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        result.Files.Single(f => f.RelativePath.EndsWith("Module.cs", StringComparison.Ordinal)).Contents
            .ShouldContain("child__.Move(_childKey, room: \"A\", seats: null);");
    }

    [Theory]
    [InlineData("typescript")]
    [InlineData("python")]
    [InlineData("php")]
    [InlineData("rust")]
    [InlineData("java")]
    [InlineData("kotlin")]
    public void Every_other_code_target_refuses_the_model(string target)
    {
        new EmitterRegistry(BuiltInEmitterProviders.All).TryCreate(target, EmitterOptions.Empty, out IEmitter? emitter).ShouldBeTrue();
        CompileResult result = new KoineCompiler().Compile(Valid, emitter!);

        result.Success.ShouldBeFalse();
        result.Files.ShouldBeEmpty();
        List<Diagnostic> refusals = result.Diagnostics.Where(d => d.Code == DiagnosticCodes.ChildEntitiesUnsupportedByTarget).ToList();
        refusals.Count.ShouldBe(4); // each statement, where it is written
        refusals.ShouldAllBe(d => d.Severity == DiagnosticSeverity.Error && d.Message.Contains(target));
    }

    /// <summary>Lists of entities were accepted before there were child entities, and mean what they did until one is used.</summary>
    [Theory]
    [InlineData("a 'create' without an id", "aggregate As root R { entity T identified by TId { n: Int create make(n: Int) { } } entity R identified by RId { ts: List<T> } }")]
    [InlineData("an optional list", "aggregate As root R { entity T identified by TId { n: Int } entity R identified by RId { ts: List<T>? } }")]
    [InlineData("two holders", "entity T identified by TId { n: Int } aggregate As root R { entity R identified by RId { ts: List<T> } } aggregate Bs root Q { entity Q identified by QId { ts: List<T> } }")]
    [InlineData("a list of roots", "aggregate As root R { entity R identified by RId { n: Int parts: List<R> } }")]
    [InlineData("a policy", "event E { t: TId } entity T identified by TId { n: Int command go { n -> 1 } } aggregate As root R { entity R identified by RId { ts: List<T> } } policy P when E then T.go()")]
    public void A_list_of_entities_that_is_only_held_is_no_list_of_child_entities(string what, string declarations)
    {
        CompileResult result = new KoineCompiler().Compile($"context A {{ {declarations} }}", new CSharpEmitter());

        result.Diagnostics.ShouldBeEmpty(what);
        result.Files.ShouldAllBe(f => !f.Contents.Contains("ChildKey") && !f.Contents.Contains("ValueCopies"));
        TestSupport.Compile(result.Files).Errors.ShouldBeEmpty();
    }

    [Fact]
    public void Another_aggregate_that_uses_child_entities_puts_no_rules_on_one_that_does_not()
    {
        const string held = "aggregate Bs root Q { entity U identified by UId { n: Int create make(n: Int) { } } entity Q identified by QId { us: List<U>? parts: List<Q> } }";
        new KoineCompiler().Diagnose(Model.Insert(Model.LastIndexOf('}'), held)).ShouldAllBe(d => d.Code == DiagnosticCodes.UnversionedChildren);
    }

    [Theory]
    [InlineData("", true)]
    [InlineData(" versioned", false)]
    public void An_aggregate_that_changes_its_children_is_to_be_versioned(string versioned, bool warned)
    {
        IReadOnlyList<Diagnostic> found = new KoineCompiler().Diagnose(Model.Replace("root Course {", $"root Course{versioned} {{", StringComparison.Ordinal));
        if (!warned)
        {
            found.ShouldBeEmpty();
            return;
        }

        Diagnostic warning = found.ShouldHaveSingleItem();
        (warning.Code, warning.Severity).ShouldBe((DiagnosticCodes.UnversionedChildren, DiagnosticSeverity.Warning));
        warning.Message.ShouldContain("'aggregate Courses root Course versioned'");
    }

    [Fact]
    public void The_living_docs_show_the_effects_in_the_order_they_are_written()
    {
        new EmitterRegistry(BuiltInEmitterProviders.All).TryCreate("docs", EmitterOptions.Empty, out IEmitter? emitter).ShouldBeTrue();
        CompileResult result = new KoineCompiler().Compile(Valid, emitter!);
        result.Success.ShouldBeTrue();
        string.Join("\n", result.Files.Select(f => f.Contents)).ShouldContain(
            "- `modules.add(Module.open(id: module, title: title))`\n- `count -> count + 1`");
    }
}
