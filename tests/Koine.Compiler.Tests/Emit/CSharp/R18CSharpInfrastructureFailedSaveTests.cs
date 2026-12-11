using System.Collections.Concurrent;
using System.Reflection;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// The generated EF Core <c>UnitOfWork.SaveChangesAsync</c> must not leave a failed save's work behind.
/// A scoped <c>DbContext</c> keeps tracking whatever a command changed, so when the save throws — a
/// timeout, a failing SQL command, a cancellation, a concurrency conflict — and the caller is told the
/// command failed, a LATER, unrelated save in the same scope used to write the first command's
/// aggregate change and its outbox row anyway.
/// <para>These tests run the emitted Domain + Application + Infrastructure layers against a real
/// (SQLite in-memory) database through the emitted DI extensions, exactly as a consumer would: in
/// one scope a command's save is made to fail, more work is then saved through the same unit of work,
/// and the database is read back from a fresh scope. Every save shape the emitter writes is covered —
/// the plain one, the outbox-flushing one, and the two concurrency-mapping ones.
/// <para>The later work goes through <c>IUnitOfWork</c> directly, as hand-written code would: a second
/// generated handler in the same scope is refused (one unit of work per scope, ADR 0036, covered by
/// <see cref="R18CSharpOneUnitOfWorkPerScopeTests"/>), which makes this clean-up the second line of
/// defence rather than the only one.</para></para>
/// </summary>
public class R18CSharpInfrastructureFailedSaveTests
{
    /// <summary>
    /// One aggregate with a factory (<c>open</c>) and a command (<c>place</c>). The two flags select the
    /// save shape under test: <paramref name="versioned"/> adds the concurrency mapping, and
    /// <paramref name="publishes"/> adds the outbox flush (the command then publishes an event).
    /// </summary>
    private static string Fixture(bool versioned, bool publishes) => $$"""
        context Sales {
          enum OrderStatus { Draft, Placed }

          aggregate Orders root Order{{(versioned ? " versioned" : "")}} {
            entity Order identified by OrderId {
              total: Decimal
              status: OrderStatus = Draft

              command place() {
                requires status == Draft "only a draft can be placed"
                status -> Placed
                {{(publishes ? "publish OrderPlaced(orderId: id, total: total)" : "")}}
              }

              create open(total: Decimal) {
                total -> total
              }
            }
          }

          {{(publishes ? "publishes OrderPlaced" : "")}}
          {{(publishes ? "integration event OrderPlaced { orderId: OrderId  total: Decimal }" : "")}}
        }
        """;

    /// <summary>
    /// The hand-written consumer, compiled alongside the emitted files (it needs source-level access to
    /// the per-model generated types). <c>__OUTBOX_ROWS__</c> is replaced per shape, because only a
    /// publishing context has an <c>OutboxMessage</c> table to count.
    /// </summary>
    private const string DriverSource = """
        using System;
        using System.Data.Common;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        using Microsoft.EntityFrameworkCore.Diagnostics;
        using Microsoft.Extensions.DependencyInjection;

        namespace Sales;

        public static class FailedSaveDriver
        {
            /// <summary>
            /// Opens order A in its own scope. Then, in ONE scope: command 1 places A and its save fails in
            /// the given <paramref name="mode"/>; afterwards either an unrelated order B is added and saved
            /// through the unit of work (<paramref name="saveAgain"/> false), or A is loaded again and the
            /// unit of work is simply saved a second time (<paramref name="saveAgain"/> true). The
            /// database is then read back through a fresh scope.
            /// </summary>
            public static async Task<(string Failure, string StatusOfA, int Orders, int OutboxRows, string ReloadedStatusOfA, int SecondSaveWrites)> RunAsync(
                string mode, bool saveAgain)
            {
                using var connection = new SqliteConnection("DataSource=:memory:");
                connection.Open();
                var sabotage = new Sabotage(connection);

                var services = new ServiceCollection();
                services.AddSalesInfrastructure(o => o.UseSqlite(connection).AddInterceptors(sabotage));
                services.AddSalesApplication();
                using var provider = services.BuildServiceProvider();

                OrderId orderA;
                using (var setup = provider.CreateScope())
                {
                    setup.ServiceProvider.GetRequiredService<SalesDbContext>().Database.EnsureCreated();
                    orderA = (await setup.ServiceProvider.GetRequiredService<OrderOpenHandler>()
                        .HandleAsync(new OrderOpenRequest(Total: 10m))).Id;
                }

                var failure = "command 1 did not fail";
                var reloadedStatusOfA = "";
                var secondSaveWrites = -1;
                using (var scope = provider.CreateScope())
                using (var cancellation = new CancellationTokenSource())
                {
                    // Command 1: place order A. Its save fails, and the caller is told so.
                    sabotage.Arm(mode, cancellation);
                    try
                    {
                        await scope.ServiceProvider.GetRequiredService<OrderPlaceHandler>()
                            .HandleAsync(new OrderPlaceRequest(Id: orderA), cancellation.Token);
                    }
                    catch (Exception ex)
                    {
                        failure = ex.GetType().Name + ": " + ex.Message;
                    }

                    var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                    if (saveAgain)
                    {
                        // The same scope looks at A again, then saves again without re-running the command.
                        reloadedStatusOfA = (await unitOfWork.Orders.GetByIdAsync(orderA))!.Status.Name;
                        secondSaveWrites = await unitOfWork.SaveChangesAsync();
                    }
                    else
                    {
                        // More work in the same scope: an unrelated order B is added and saved through
                        // the unit of work itself. A second generated HANDLER would be refused here
                        // (one unit of work per scope, ADR 0036), but hand-written code that holds the
                        // unit of work can still save again, and that save must write only its own work.
                        await unitOfWork.Orders.AddAsync(Order.Open(20m));
                        await unitOfWork.SaveChangesAsync();
                    }
                }

                using var check = provider.CreateScope();
                var db = check.ServiceProvider.GetRequiredService<SalesDbContext>();
                var a = await db.Set<Order>().SingleAsync(o => o.Id == orderA);
                var orders = await db.Set<Order>().CountAsync();
                var outboxRows = __OUTBOX_ROWS__;
                return (failure, a.Status.Name, orders, outboxRows, reloadedStatusOfA, secondSaveWrites);
            }
        }

        /// <summary>Makes the NEXT save fail, once, in one of four ways; every other save is untouched.</summary>
        public sealed class Sabotage : ISaveChangesInterceptor, IDbCommandInterceptor
        {
            private readonly SqliteConnection _connection;
            private string? _mode;
            private CancellationTokenSource? _cancellation;
            private bool _failNextCommand;

            public Sabotage(SqliteConnection connection) => _connection = connection;

            public void Arm(string mode, CancellationTokenSource cancellation)
            {
                _mode = mode;
                _cancellation = cancellation;
            }

            public ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                var mode = _mode;
                _mode = null;
                switch (mode)
                {
                    case "throw":
                        // The save fails before EF Core sends anything.
                        throw new TimeoutException("simulated database timeout");
                    case "command":
                        // The save's first SQL command fails; EF Core wraps that in a DbUpdateException.
                        _failNextCommand = true;
                        break;
                    case "cancel":
                        // The caller's token is cancelled as the save starts; EF Core itself then throws.
                        _cancellation!.Cancel();
                        break;
                    case "conflict":
                        // Another writer got there first: the row's concurrency token has moved on.
                        using (var bump = _connection.CreateCommand())
                        {
                            bump.CommandText = "UPDATE \"Orders\" SET \"Version\" = 5";
                            bump.ExecuteNonQuery();
                        }

                        break;
                }

                return new ValueTask<InterceptionResult<int>>(result);
            }

            public ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
                DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
            {
                if (_failNextCommand)
                {
                    _failNextCommand = false;
                    throw new InvalidOperationException("simulated failing SQL command");
                }

                return new ValueTask<InterceptionResult<DbDataReader>>(result);
            }
        }
        """;

    /// <summary>What <c>FailedSaveDriver.RunAsync</c> observed.</summary>
    private sealed record Outcome(
        string Failure, string StatusOfA, int Orders, int OutboxRows, string ReloadedStatusOfA, int SecondSaveWrites);

    /// <summary>One compile per save shape; each theory row then only runs the driver.</summary>
    private static readonly ConcurrentDictionary<(bool Versioned, bool Publishes), Lazy<MethodInfo>> Drivers = new();

    private static MethodInfo Driver(bool versioned, bool publishes) =>
        Drivers.GetOrAdd((versioned, publishes), key => new Lazy<MethodInfo>(() =>
        {
            var options = new CSharpEmitterOptions(
                new Dictionary<string, string>(StringComparer.Ordinal),
                Layers: new HashSet<CSharpLayer> { CSharpLayer.Domain, CSharpLayer.Application, CSharpLayer.Infrastructure });
            var result = new KoineCompiler().Compile(Fixture(key.Versioned, key.Publishes), new CSharpEmitter(options));
            result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

            var driver = DriverSource.Replace(
                "__OUTBOX_ROWS__",
                key.Publishes ? "await db.Set<OutboxMessage>().CountAsync()" : "0",
                StringComparison.Ordinal);
            var (assembly, errors) = TestSupport.Compile(
                result.Files.Append(new EmittedFile("__FailedSaveDriver.cs", driver)));
            assembly.ShouldNotBeNull("the generated layers and the driver did not compile:\n" + string.Join("\n", errors));

            return assembly.GetTypes().Single(t => t.Name == "FailedSaveDriver")
                .GetMethod("RunAsync", BindingFlags.Public | BindingFlags.Static)!;
        })).Value;

    private static async Task<Outcome> RunAsync(bool versioned, bool publishes, string mode, bool saveAgain = false)
    {
        var task = (Task<(string, string, int, int, string, int)>)
            Driver(versioned, publishes).Invoke(null, new object[] { mode, saveAgain })!;
        var (failure, statusOfA, orders, outboxRows, reloadedStatusOfA, secondSaveWrites) = await task;
        return new Outcome(failure, statusOfA, orders, outboxRows, reloadedStatusOfA, secondSaveWrites);
    }

    // ----------------------------------------------------------------------
    // The emitted shape: every save discards the tracked changes when it throws
    // ----------------------------------------------------------------------

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void Every_save_shape_discards_the_tracked_changes_when_the_save_throws(bool versioned, bool publishes)
    {
        var options = new CSharpEmitterOptions(
            new Dictionary<string, string>(StringComparer.Ordinal),
            Layers: new HashSet<CSharpLayer> { CSharpLayer.Domain, CSharpLayer.Infrastructure });
        var result = new KoineCompiler().Compile(Fixture(versioned, publishes), new CSharpEmitter(options));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        var uow = result.Files.Single(f => f.RelativePath == "Sales/Infrastructure/UnitOfWork.cs").Contents;

        // A bare catch, so cancellation is covered too; the clear comes before the rethrow.
        var catchAll = uow.IndexOf("        catch\n", StringComparison.Ordinal);
        var clear = uow.IndexOf("_context.ChangeTracker.Clear();", StringComparison.Ordinal);
        var rethrow = uow.IndexOf("            throw;\n", StringComparison.Ordinal);
        catchAll.ShouldBeGreaterThan(-1, uow);
        clear.ShouldBeGreaterThan(catchAll, uow);
        rethrow.ShouldBeGreaterThan(clear, uow);

        if (versioned)
        {
            // The conflict is read off the entry BEFORE the outer catch clears the change tracker.
            var conflict = uow.IndexOf("throw new ConcurrencyConflictException(", StringComparison.Ordinal);
            conflict.ShouldBeGreaterThan(-1, uow);
            conflict.ShouldBeLessThan(clear, uow);
        }
    }

    // ----------------------------------------------------------------------
    // A failed save followed by a successful one, against a real database
    // ----------------------------------------------------------------------

    [Theory]
    // The plain (unversioned, non-publishing) save.
    [InlineData(false, false, "throw", "TimeoutException: simulated database timeout")]
    [InlineData(false, false, "command", "DbUpdateException: ")]
    [InlineData(false, false, "cancel", "CanceledException: ")]
    // The outbox-flushing save.
    [InlineData(false, true, "throw", "TimeoutException: simulated database timeout")]
    [InlineData(false, true, "command", "DbUpdateException: ")]
    [InlineData(false, true, "cancel", "CanceledException: ")]
    // The concurrency-mapping save.
    [InlineData(true, false, "throw", "TimeoutException: simulated database timeout")]
    [InlineData(true, false, "command", "DbUpdateException: ")]
    [InlineData(true, false, "cancel", "CanceledException: ")]
    [InlineData(true, false, "conflict", "ConcurrencyConflictException: Concurrency conflict on Order: expected version 0, found 5.")]
    // Both at once.
    [InlineData(true, true, "throw", "TimeoutException: simulated database timeout")]
    [InlineData(true, true, "command", "DbUpdateException: ")]
    [InlineData(true, true, "cancel", "CanceledException: ")]
    [InlineData(true, true, "conflict", "ConcurrencyConflictException: Concurrency conflict on Order: expected version 0, found 5.")]
    public async Task A_failed_save_leaves_nothing_for_a_later_save_in_the_same_scope_to_write(
        bool versioned, bool publishes, string mode, string expectedFailure)
    {
        var outcome = await RunAsync(versioned, publishes, mode);

        // Command 1 really did fail, the way this row arranged.
        outcome.Failure.ShouldContain(expectedFailure);

        // The later save wrote its own work…
        outcome.Orders.ShouldBe(2);

        // …and none of command 1's: order A was never placed, and no event was put in the outbox.
        outcome.StatusOfA.ShouldBe("Draft");
        outcome.OutboxRows.ShouldBe(0);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task After_a_failed_save_the_scope_reloads_the_stored_aggregate_and_saving_again_writes_nothing(
        bool versioned, bool publishes)
    {
        // The stated trade-off: the failed command's changes are gone, so saving again is not a retry —
        // the command has to be run again.
        var outcome = await RunAsync(versioned, publishes, "throw", saveAgain: true);

        outcome.Failure.ShouldContain("TimeoutException: simulated database timeout");

        // The same scope no longer hands back the half-applied instance the failed command mutated.
        outcome.ReloadedStatusOfA.ShouldBe("Draft");

        outcome.SecondSaveWrites.ShouldBe(0);
        outcome.StatusOfA.ShouldBe("Draft");
        outcome.Orders.ShouldBe(1);
        outcome.OutboxRows.ShouldBe(0);
    }

    // ----------------------------------------------------------------------
    // MediatR mode: a failed commit's parked domain events are never dispatched
    // ----------------------------------------------------------------------

    /// <summary>The same aggregate, with <c>place</c> recording a DOMAIN event instead of publishing.</summary>
    private const string DomainEventFixture = """
        context Sales {
          enum OrderStatus { Draft, Placed }

          aggregate Orders root Order {
            event OrderPlaced { orderId: OrderId }

            entity Order identified by OrderId {
              total: Decimal
              status: OrderStatus = Draft

              command place() {
                requires status == Draft "only a draft can be placed"
                status -> Placed
                emit OrderPlaced(orderId: id)
              }

              create open(total: Decimal) {
                total -> total
              }
            }
          }
        }
        """;

    /// <summary>
    /// Runs each request through the emitted <c>TransactionBehavior</c> around its emitted handler — the
    /// pipeline MediatR builds — with both resolved from the emitted DI registrations.
    /// </summary>
    private const string MediatrDriverSource = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        using Microsoft.EntityFrameworkCore.Diagnostics;
        using Microsoft.Extensions.DependencyInjection;

        namespace Sales;

        public sealed class RecordingDispatcher : Koine.Runtime.IDomainEventDispatcher
        {
            public readonly List<Koine.Runtime.IDomainEvent> Dispatched = new();

            public Task DispatchAsync(Koine.Runtime.IDomainEvent domainEvent, CancellationToken ct = default)
            {
                Dispatched.Add(domainEvent);
                return Task.CompletedTask;
            }
        }

        public sealed class FailNextSave : SaveChangesInterceptor
        {
            public bool Armed;

            public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
                DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
            {
                if (Armed)
                {
                    Armed = false;
                    throw new TimeoutException("simulated database timeout");
                }

                return base.SavingChangesAsync(eventData, result, cancellationToken);
            }
        }

        public static class FailedCommitDriver
        {
            /// <summary>
            /// One scope handles three requests: place A (its commit fails), open B (commits, records no
            /// event), place B (commits, records one). Returns command 1's failure and which orders'
            /// OrderPlaced events reached the dispatcher, in order.
            /// </summary>
            public static async Task<(string Failure, string Dispatched, int StillParked)> RunAsync()
            {
                using var connection = new SqliteConnection("DataSource=:memory:");
                connection.Open();
                var failNextSave = new FailNextSave();
                var dispatcher = new RecordingDispatcher();

                var services = new ServiceCollection();
                services.AddSalesInfrastructure(o => o.UseSqlite(connection).AddInterceptors(failNextSave));
                services.AddSalesApplication();
                services.AddSingleton<Koine.Runtime.IDomainEventDispatcher>(dispatcher);
                using var provider = services.BuildServiceProvider();

                OrderId orderA;
                using (var setup = provider.CreateScope())
                {
                    setup.ServiceProvider.GetRequiredService<SalesDbContext>().Database.EnsureCreated();
                    orderA = (await Send<OrderOpenRequest, Order>(setup.ServiceProvider, new OrderOpenRequest(Total: 10m))).Id;
                }

                var failure = "command 1 did not fail";
                var stillParked = -1;
                using (var scope = provider.CreateScope())
                {
                    failNextSave.Armed = true;
                    try
                    {
                        await Send<OrderPlaceRequest, MediatR.Unit>(scope.ServiceProvider, new OrderPlaceRequest(Id: orderA));
                    }
                    catch (Exception ex)
                    {
                        failure = ex.GetType().Name + ": " + ex.Message;
                    }

                    // Whatever the failed commit left parked is what the next commit in this scope
                    // would dispatch. (A second generated handler is refused in the same scope, ADR
                    // 0036, so the accumulator is read directly.)
                    stillParked = scope.ServiceProvider.GetRequiredService<Koine.Runtime.IDomainEventAccumulator>().Drain().Count;
                }

                // Each later command in a scope of its own, as the rule asks.
                OrderId orderB;
                using (var scope = provider.CreateScope())
                {
                    orderB = (await Send<OrderOpenRequest, Order>(scope.ServiceProvider, new OrderOpenRequest(Total: 20m))).Id;
                }

                using (var scope = provider.CreateScope())
                {
                    await Send<OrderPlaceRequest, MediatR.Unit>(scope.ServiceProvider, new OrderPlaceRequest(Id: orderB));
                }

                var dispatched = dispatcher.Dispatched
                    .Select(e => e is OrderPlaced placed ? "OrderPlaced(" + (placed.OrderId == orderA ? "A" : "B") + ")" : e.GetType().Name);
                return (failure, string.Join(",", dispatched), stillParked);
            }

            private static Task<TResponse> Send<TRequest, TResponse>(IServiceProvider scope, TRequest request)
                where TRequest : MediatR.IRequest<TResponse>
            {
                var handler = scope.GetRequiredService<MediatR.IRequestHandler<TRequest, TResponse>>();
                var transaction = scope.GetServices<MediatR.IPipelineBehavior<TRequest, TResponse>>()
                    .OfType<TransactionBehavior<TRequest, TResponse>>()
                    .Single();
                return transaction.Handle(request, _ => handler.Handle(request, CancellationToken.None), CancellationToken.None);
            }
        }
        """;

    [Fact]
    public async Task Mediatr_transaction_behavior_never_dispatches_the_domain_events_of_a_commit_that_failed()
    {
        // In MediatR mode the handler parks its domain events in a SCOPED accumulator and the
        // TransactionBehavior dispatches them after the commit. When the commit fails they must be
        // dropped there and then: left parked, the next commit in the same scope would dispatch them
        // after ITS commit, announcing a change that was never saved.
        var options = new CSharpEmitterOptions(
            new Dictionary<string, string>(StringComparer.Ordinal),
            Layers: new HashSet<CSharpLayer> { CSharpLayer.Domain, CSharpLayer.Application, CSharpLayer.Infrastructure })
        {
            ApplicationMediatr = true,
            DispatchEvents = true,
        };
        var result = new KoineCompiler().Compile(DomainEventFixture, new CSharpEmitter(options));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var (assembly, errors) = TestSupport.Compile(
            result.Files.Append(new EmittedFile("__FailedCommitDriver.cs", MediatrDriverSource)));
        assembly.ShouldNotBeNull("the generated layers and the driver did not compile:\n" + string.Join("\n", errors));

        var run = assembly.GetTypes().Single(t => t.Name == "FailedCommitDriver")
            .GetMethod("RunAsync", BindingFlags.Public | BindingFlags.Static)!;
        var (failure, dispatched, stillParked) = await (Task<(string, string, int)>)run.Invoke(null, null)!;

        failure.ShouldBe("TimeoutException: simulated database timeout");

        // Nothing is left parked in the failed commit's scope.
        stillParked.ShouldBe(0);

        // Only B's placement committed, so only B's event may be dispatched — never A's.
        dispatched.ShouldBe("OrderPlaced(B)");
    }
}
