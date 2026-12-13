using System.Reflection;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;
using Shouldly;
using Xunit;

namespace Koine.Compiler.Tests;

/// <summary>
/// Child entities in the EF Core Infrastructure layer (ADR 0035), run against SQLite: every level is saved
/// and loaded with its root, only the rows that changed are written, and any of them moves the root's version.
/// </summary>
public class ChildEntityEfTests
{
    private const string Model = """
        context Learning {
          enum LessonStatus { Planned, Given, Cancelled }
          enum Topic { Grammar, Writing, Speech }

          value Remark { text: String  minutes: Int }
          value Extra { label: String  remarks: List<Remark> }
          value Fee { amount: Decimal  currency: String }

          entity Person identified by PersonId { name: String }

          aggregate Courses root Course versioned {
            repository {
              operations: add, getById, update, remove
              find byLesson(lesson: LessonId): Course
              find byRoom(room: String): List<Course>
              find byPlannedRoom(title: String, room: String, status: LessonStatus): List<Course>
            }

            entity Lesson identified by LessonId {
              room: String
              status: LessonStatus = Planned
              fee: Fee
              discount: Fee?
              teacher: PersonId
              helper: PersonId?
              cancelledFor: String?
              remarks: List<Remark>
              extras: List<Extra>
              tags: List<String>
              topics: List<Topic>
              helpers: List<PersonId>
              kept: List<String>
              keptTopics: Set<Topic>
              marks: Map<String, Int>

              command give(remarks: List<Remark>, tags: List<String>, topics: List<Topic>, helpers: List<PersonId>) {
                requires status == Planned "only a planned lesson is given"
                remarks -> remarks
                tags -> tags
                topics -> topics
                helpers -> helpers
                status -> Given
              }
              command cancel(reason: String?) {
                cancelledFor -> reason
                status -> Cancelled
              }
              command charge(fee: Fee, discount: Fee?) {
                fee -> fee
                discount -> discount
              }
              create plan(
                id: LessonId, room: String, fee: Fee, teacher: PersonId, remarks: List<Remark>, extras: List<Extra>,
                tags: List<String>, topics: List<Topic>, helpers: List<PersonId>,
                kept: List<String>, keptTopics: Set<Topic>, marks: Map<String, Int>
              ) { }
            }

            entity Module identified by ModuleId {
              title: String
              remarks: List<Remark>
              lessons: List<Lesson>

              command plan(
                lesson: LessonId, room: String, fee: Fee, teacher: PersonId, remarks: List<Remark>, extras: List<Extra>,
                tags: List<String>, topics: List<Topic>, helpers: List<PersonId>,
                kept: List<String>, keptTopics: Set<Topic>, marks: Map<String, Int>
              ) {
                lessons.add(Lesson.plan(
                  id: lesson, room: room, fee: fee, teacher: teacher, remarks: remarks, extras: extras,
                  tags: tags, topics: topics, helpers: helpers, kept: kept, keptTopics: keptTopics, marks: marks
                )) "that lesson is planned already"
              }
              command give(lesson: LessonId, remarks: List<Remark>, tags: List<String>, topics: List<Topic>, helpers: List<PersonId>) {
                lessons.withId(lesson).give(remarks: remarks, tags: tags, topics: topics, helpers: helpers) "no such lesson"
              }
              command cancel(lesson: LessonId, reason: String?) {
                lessons.withId(lesson).cancel(reason: reason) "no such lesson"
              }
              command charge(lesson: LessonId, fee: Fee, discount: Fee?) {
                lessons.withId(lesson).charge(fee: fee, discount: discount) "no such lesson"
              }
              create open(id: ModuleId, title: String, remarks: List<Remark>) { }
            }

            entity Course identified by CourseId {
              name: String
              modules: List<Module>

              command rename(name: String) { name -> name }
              command open(module: ModuleId, title: String, remarks: List<Remark>) {
                modules.add(Module.open(id: module, title: title, remarks: remarks)) "that module is there already"
              }
              command plan(
                module: ModuleId, lesson: LessonId, room: String, fee: Fee, teacher: PersonId, remarks: List<Remark>, extras: List<Extra>,
                tags: List<String>, topics: List<Topic>, helpers: List<PersonId>,
                kept: List<String>, keptTopics: Set<Topic>, marks: Map<String, Int>
              ) {
                modules.withId(module).plan(
                  lesson: lesson, room: room, fee: fee, teacher: teacher, remarks: remarks, extras: extras,
                  tags: tags, topics: topics, helpers: helpers, kept: kept, keptTopics: keptTopics, marks: marks
                ) "no such module"
              }
              command give(module: ModuleId, lesson: LessonId, remarks: List<Remark>, tags: List<String>, topics: List<Topic>, helpers: List<PersonId>) {
                modules.withId(module).give(lesson: lesson, remarks: remarks, tags: tags, topics: topics, helpers: helpers) "no such module"
              }
              command cancel(module: ModuleId, lesson: LessonId, reason: String?) {
                modules.withId(module).cancel(lesson: lesson, reason: reason) "no such module"
              }
              command charge(module: ModuleId, lesson: LessonId, fee: Fee, discount: Fee?) {
                modules.withId(module).charge(lesson: lesson, fee: fee, discount: discount) "no such module"
              }
              create start(name: String) { }
            }
          }
        }
        """;

    // Compiled with the generated files, so it reads as the code a user of them writes.
    private const string Driver = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading.Tasks;
        using Koine.Runtime;
        using Learning;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;

        public sealed class Store : IDisposable
        {
            private readonly SqliteConnection _connection = new("DataSource=:memory:");
            public List<string> Written { get; } = new();
            public CourseId Course { get; }
            public ModuleId Module { get; } = ModuleId.New();
            public ModuleId Other { get; } = ModuleId.New();
            public LessonId Lesson { get; } = LessonId.New();
            public LessonId Second { get; } = LessonId.New();
            public PersonId Teacher { get; } = PersonId.New();

            public Store()
            {
                _connection.Open();
                var course = Learning.Course.Start("Spanish");
                Course = course.Id;
                course.Open(Module, "Basics", [new Remark("module", 1)]);
                course.Open(Other, "More", []);
                Plan(course, Module, Lesson, "R1");
                Plan(course, Other, Second, "R2");
                using var db = New();
                db.Database.EnsureCreated();
                db.Add(course);
                db.SaveChanges();
                Written.Clear();
            }

            public void Plan(Course course, ModuleId module, LessonId lesson, string room) => course.Plan(
                module, lesson, room, new Fee(12.5m, "EUR"), Teacher,
                [new Remark("first", 1), new Remark("second", 2)], [new Extra("x", [new Remark("deep", 3)])],
                ["a", "b"], [Topic.Grammar, Topic.Speech], [PersonId.New()],
                ["k"], new HashSet<Topic> { Topic.Writing }, new Dictionary<string, int> { ["m"] = 1 });

            public LearningDbContext New() => new(new DbContextOptionsBuilder<LearningDbContext>().UseSqlite(_connection)
                .LogTo(Log, Microsoft.Extensions.Logging.LogLevel.Information).Options);

            private void Log(string text) => Written.AddRange(text.Split('\n').Select(l => l.Trim())
                .Where(l => l.StartsWith("INSERT") || l.StartsWith("UPDATE") || l.StartsWith("DELETE"))
                .Select(l => string.Join(' ', l.Split(' ').Take(l.StartsWith("UPDATE") ? 2 : 3))));

            /// <summary>Changes the course as a handler does, and gives the rows that were written.</summary>
            public string Change(Action<Course> change)
            {
                Written.Clear();
                using var db = New();
                var courses = new CourseRepository(db);
                var work = new UnitOfWork(db, courses);
                var course = courses.GetByIdAsync(Course).Result!;
                change(course);
                courses.UpdateAsync(course).Wait();
                work.SaveChangesAsync().Wait();
                return Written.Count == 0 ? "none" : string.Join("; ", Written);
            }

            public T Read<T>(Func<Course, T> read)
            {
                using var db = New();
                return read(db.Courses.AsNoTracking().Single());
            }

            public T ReadLesson<T>(Func<Lesson, T> read) =>
                Read(c => read(c.Modules.Single(m => m.Id == Module).Lessons.Single(l => l.Id == Lesson)));

            public void Dispose() => _connection.Dispose();
        }

        public static class Driver
        {
            public static string LoadsEveryLevel()
            {
                using var store = new Store();
                return store.Read(c => $"{c.Name} v{c.Version}: " + string.Join(", ", c.Modules.OrderBy(m => m.Title).Select(m =>
                        $"{m.Title} [{string.Join(",", m.Remarks.Select(r => r.Text))}] {string.Join(",", m.Lessons.Select(l => l.Room))}")))
                    + "\n" + store.ReadLesson(l =>
                        $"{l.Status.Name} {l.Fee.Amount} {l.Fee.Currency} {l.Discount is null} {l.Helper is null} {l.Teacher == store.Teacher}\n"
                        + string.Join(",", l.Remarks.Select(r => $"{r.Text}{r.Minutes}")) + " " + string.Join(",", l.Extras.Select(e => $"{e.Label}:{e.Remarks.Single().Text}")))
                    + "\n" + store.ReadLesson(l =>
                        $"{string.Join(",", l.Tags)} {string.Join(",", l.Topics.Select(t => t.Name))} {l.Helpers.Count} {string.Join(",", l.Kept)} "
                        + $"{string.Join(",", l.KeptTopics.Select(t => t.Name))} {string.Join(",", l.Marks.Select(m => $"{m.Key}={m.Value}"))}");
            }

            public static string WritesChangedRowsOnly()
            {
                using var store = new Store();
                var lines = new List<string>
                {
                    "root: " + store.Change(c => c.Rename("French")),
                    "nothing: " + store.Change(_ => { }),
                    "grandchild: " + store.Change(c => c.Cancel(store.Module, store.Lesson, "ill")),
                    "child added: " + store.Change(c => c.Open(ModuleId.New(), "New", [])),
                    "grandchild added: " + store.Change(c => store.Plan(c, store.Other, LessonId.New(), "R3")),
                };
                lines.Add("version " + store.Read(c => c.Version));
                return string.Join("\n", lines);
            }

            public static string ReplacesValues()
            {
                using var store = new Store();
                var written = store.Change(c => c.Give(store.Module, store.Lesson, [new Remark("new", 9)], ["c"], [Topic.Writing], []));
                store.Change(c => c.Charge(store.Module, store.Lesson, new Fee(1, "GBP"), new Fee(2, "GBP")));
                return written + "\n" + store.ReadLesson(l =>
                    $"{l.Status.Name} {string.Join(",", l.Remarks.Select(r => r.Text))} {string.Join(",", l.Tags)} {string.Join(",", l.Topics.Select(t => t.Name))} {l.Helpers.Count} {l.Fee.Amount} {l.Discount?.Amount}")
                    + " v" + store.Read(c => c.Version);
            }

            /// <summary>One object given as the value of two fields, then of two children's lists: what is written, and what is stored.</summary>
            public static string SharesOneValue()
            {
                using var store = new Store();
                string Give(Action<Course, Module> change) =>
                    store.Change(c => change(c, c.Modules.Single(m => m.Id == store.Module))) + "\n"
                    + store.Read(c => string.Join("; ", c.Modules.OrderBy(m => m.Title).Select(m =>
                        $"{m.Remarks.Count}: " + string.Join(" ", m.Lessons.Select(l => $"{l.Fee.Amount} {l.Discount?.Amount} {string.Join(",", l.Remarks.Select(r => r.Text))}")))));

                return Give((c, module) => c.Charge(store.Module, store.Lesson, module.Lessons[0].Fee, module.Lessons[0].Fee)) + "\n"
                    + Give((c, module) => c.Give(store.Other, store.Second, module.Remarks, [], [], []));
            }

            /// <summary>A list that begins as the stored one does: only what follows is written, and the order is kept.</summary>
            public static string KeepsTheRowsThatAreTheSame()
            {
                using var store = new Store();
                string Give(ModuleId module, LessonId lesson, params Remark[] remarks) =>
                    store.Change(c => c.Give(module, lesson, remarks, ["a", "b"], [Topic.Grammar, Topic.Speech], [])) + "\n"
                    + store.Read(c => string.Join(",", c.Modules.Single(m => m.Id == module).Lessons.Single().Remarks.Select(r => r.Text)));

                return Give(store.Module, store.Lesson, new("first", 1), new("second", 2), new("third", 3)) + "\n"
                    + Give(store.Other, store.Second, new("second", 2), new("first", 1));
            }

            public static string RefusesASecondSave()
            {
                using var store = new Store();
                using var a = store.New();
                using var b = store.New();
                var first = a.Courses.Single();
                var second = b.Courses.Single();
                first.Cancel(store.Module, store.Lesson, "one");
                second.Cancel(store.Other, store.Second, "two");
                a.SaveChanges();
                try
                {
                    new UnitOfWork(b, new CourseRepository(b)).SaveChangesAsync().GetAwaiter().GetResult();
                    return "saved";
                }
                catch (ConcurrencyConflictException conflict)
                {
                    return conflict.Message;
                }
            }

            public static string RemovesChildrenWithTheirRoot()
            {
                using var store = new Store();
                using (var db = store.New())
                {
                    var courses = new CourseRepository(db);
                    courses.RemoveAsync(courses.GetByIdAsync(store.Course).Result!).Wait();
                    db.SaveChanges();
                }

                using var after = store.New();
                return string.Join(",", after.Model.GetEntityTypes().Select(t => t.GetTableName()!).Distinct().Order().Select(table =>
                    table + "=" + after.Database.SqlQueryRaw<int>($"SELECT COUNT(*) AS Value FROM \"{table}\"").Single()));
            }

            public static string Finds()
            {
                using var store = new Store();
                using var db = store.New();
                var courses = new CourseRepository(db);
                return string.Join(" ",
                    courses.ByLessonAsync(store.Second).Result?.Name ?? "none",
                    courses.ByLessonAsync(LessonId.New()).Result?.Name ?? "none",
                    courses.ByRoomAsync("R2").Result.Count,
                    courses.ByRoomAsync("R9").Result.Count,
                    courses.ByPlannedRoomAsync("Basics", "R1", LessonStatus.Planned).Result.Count,
                    courses.ByPlannedRoomAsync("Basics", "R2", LessonStatus.Planned).Result.Count,
                    courses.ByPlannedRoomAsync("Basics", "R1", LessonStatus.Given).Result.Count);
            }

            public static string SqlServerSchema() =>
                new LearningDbContext(new DbContextOptionsBuilder<LearningDbContext>().UseSqlServer("Server=none").Options)
                    .Database.GenerateCreateScript();
        }
        """;

    private static readonly Lazy<Type> Compiled = new(() =>
    {
        var options = new CSharpEmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal),
            Layers: new HashSet<CSharpLayer> { CSharpLayer.Domain, CSharpLayer.Application, CSharpLayer.Infrastructure });
        var result = new KoineCompiler().Compile(Model, new CSharpEmitter(options));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        (Assembly? assembly, IReadOnlyList<string> errors) = TestSupport.Compile([.. result.Files, new EmittedFile("Driver.cs", Driver)]);
        assembly.ShouldNotBeNull(string.Join("\n", errors));
        return assembly.GetType("Driver")!;
    });

    private static string Run(string method)
    {
        try
        {
            return (string)Compiled.Value.GetMethod(method)!.Invoke(null, null)!;
        }
        catch (TargetInvocationException e)
        {
            throw new InvalidOperationException(e.InnerException!.ToString());
        }
    }

    [Fact]
    public void Every_level_and_every_value_is_loaded_with_the_root() =>
        Run("LoadsEveryLevel").ShouldBe("""
            Spanish v0: Basics [module] R1, More [] R2
            Planned 12.5 EUR True True True
            first1,second2 x:deep
            a,b Grammar,Speech 1 k Writing m=1
            """.ReplaceLineEndings("\n"));

    [Fact]
    public void Only_changed_rows_are_written_and_any_of_them_moves_the_version() =>
        Run("WritesChangedRowsOnly").ShouldBe("""
            root: UPDATE "Courses"
            nothing: none
            grandchild: UPDATE "Courses"; UPDATE "Lesson"
            child added: UPDATE "Courses"; INSERT INTO "Module"
            grandchild added: UPDATE "Courses"; INSERT INTO "Lesson"; INSERT INTO "Extra"; INSERT INTO "Lesson_Remarks"; INSERT INTO "Lesson_Remarks"; INSERT INTO "Extra_Remarks"
            version 4
            """.ReplaceLineEndings("\n"));

    [Fact]
    public void Values_and_lists_of_values_in_a_child_are_replaced() =>
        Run("ReplacesValues").ShouldBe("""
            UPDATE "Courses"; UPDATE "Lesson"; DELETE FROM "Lesson_Remarks"; DELETE FROM "Lesson_Remarks"; INSERT INTO "Lesson_Remarks"
            Given new c Writing 0 1.0 2.0 v2
            """.ReplaceLineEndings("\n"));

    [Fact]
    public void A_value_taken_from_one_child_is_kept_by_both() =>
        Run("SharesOneValue").ShouldBe("""
            UPDATE "Courses"; UPDATE "Lesson"
            1: 12.5 12.5 first,second; 0: 12.5  first,second
            UPDATE "Courses"; UPDATE "Lesson"; DELETE FROM "Lesson_Remarks"; DELETE FROM "Lesson_Remarks"; INSERT INTO "Lesson_Remarks"
            1: 12.5 12.5 first,second; 0: 12.5  module
            """.ReplaceLineEndings("\n"));

    [Fact]
    public void A_list_is_written_from_its_first_difference_on() =>
        Run("KeepsTheRowsThatAreTheSame").ShouldBe("""
            UPDATE "Courses"; UPDATE "Lesson"; INSERT INTO "Lesson_Remarks"
            first,second,third
            UPDATE "Courses"; UPDATE "Lesson"; DELETE FROM "Lesson_Remarks"; DELETE FROM "Lesson_Remarks"; INSERT INTO "Lesson_Remarks"; INSERT INTO "Lesson_Remarks"
            second,first
            """.ReplaceLineEndings("\n"));

    [Fact]
    public void A_save_of_another_child_from_an_old_read_is_refused() =>
        Run("RefusesASecondSave").ShouldBe("Concurrency conflict on Course: expected version 0, found 1.");

    [Fact]
    public void Children_are_removed_with_their_root() =>
        Run("RemovesChildrenWithTheirRoot").ShouldBe(
            "Courses=0,Extra=0,Extra_Remarks=0,Lesson=0,Lesson_Remarks=0,Module=0,Module_Remarks=0");

    [Fact]
    public void A_root_is_found_by_a_field_of_a_child() =>
        Run("Finds").ShouldBe("Spanish none 1 0 1 0 0");

    [Fact]
    public void The_model_builds_for_sql_server()
    {
        var schema = Run("SqlServerSchema");
        schema.ShouldContain("CONSTRAINT [PK_Lesson] PRIMARY KEY ([Id])");
        schema.ShouldContain("FOREIGN KEY ([ModuleId]) REFERENCES [Module] ([Id]) ON DELETE CASCADE");
        schema.ShouldContain("FOREIGN KEY ([CourseId]) REFERENCES [Courses] ([Id]) ON DELETE CASCADE");
        schema.ShouldContain("[Topics] nvarchar(max) NOT NULL");
    }
}
