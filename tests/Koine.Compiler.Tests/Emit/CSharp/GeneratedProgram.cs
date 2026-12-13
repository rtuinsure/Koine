using System.Reflection;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// The C# generated from a model, with the EF Core layer, compiled together with a driver: the code that a
/// user of the generated files would write. A driver is a static class <c>Driver</c> of methods that give text.
/// </summary>
internal static class GeneratedProgram
{
    private const string Usings = """
        global using System;
        global using System.Collections.Generic;
        global using System.Linq;
        global using System.Threading;
        global using System.Threading.Tasks;
        global using Koine.Runtime;
        global using Microsoft.Data.Sqlite;
        global using Microsoft.EntityFrameworkCore;

        /// <summary>A SQLite database in memory, with the statements that were run on it.</summary>
        public sealed class Database<T> : IDisposable where T : DbContext
        {
            private readonly SqliteConnection _connection = new("DataSource=:memory:");
            public List<string> Commands { get; } = new();

            public Database(params object[] roots)
            {
                _connection.Open();
                using var db = New();
                db.Database.EnsureCreated();
                Save(d => d.AddRange(roots));
            }

            public T New(params Microsoft.EntityFrameworkCore.Diagnostics.IInterceptor[] interceptors) =>
                (T)Activator.CreateInstance(typeof(T), new DbContextOptionsBuilder<T>().UseSqlite(_connection)
                    .AddInterceptors(interceptors).LogTo(Log, Microsoft.Extensions.Logging.LogLevel.Information).Options)!;

            /// <summary>Saves a change made in a context of its own, and gives how many rows that wrote.</summary>
            public int Save(Action<T> change)
            {
                using var db = New();
                change(db);
                Commands.Clear();
                db.SaveChanges();
                return Commands.Count(c => !c.StartsWith("SELECT"));
            }

            public TResult Read<TResult>(Func<T, TResult> read)
            {
                using var db = New();
                return read(db);
            }

            private void Log(string text) => Commands.AddRange(text.Split('\n')
                .Where(l => new[] { "SELECT", "INSERT", "UPDATE", "DELETE" }.Any(verb => l.StartsWith("      " + verb))) // further in is a subquery
                .Select(l => l.Trim()));

            public void Dispose() => _connection.Dispose();
        }
        """;

    public static IReadOnlyList<EmittedFile> Generate(string model)
    {
        var options = new CSharpEmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal),
            Layers: new HashSet<CSharpLayer> { CSharpLayer.Domain, CSharpLayer.Application, CSharpLayer.Infrastructure });
        CompileResult result = new KoineCompiler().Compile(model, new CSharpEmitter(options));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        return result.Files;
    }

    /// <summary>Compiles the files with the driver, and gives what runs one of its methods.</summary>
    public static Func<string, string> Compile(IReadOnlyList<EmittedFile> files, string driver)
    {
        (Assembly? assembly, IReadOnlyList<string> errors) = TestSupport.Compile(
            [.. files, new EmittedFile("Usings.cs", Usings), new EmittedFile("Driver.cs", driver)]);
        assembly.ShouldNotBeNull(string.Join("\n", errors));
        return method =>
        {
            try
            {
                return ((string)assembly.GetType("Driver")!.GetMethod(method)!.Invoke(null, null)!).ReplaceLineEndings("\n");
            }
            catch (TargetInvocationException e)
            {
                throw new InvalidOperationException(e.InnerException!.ToString());
            }
        };
    }
}
