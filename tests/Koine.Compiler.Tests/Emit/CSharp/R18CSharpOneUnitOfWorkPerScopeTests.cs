using System.Reflection;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// One unit of work per scope (ADR 0036). The generated EF Core unit of work shares one
/// <c>DbContext</c> with every command in its scope, so whatever one command leaves tracked — most
/// sharply, the fields a command assigned before an invariant refused it — is written by the next
/// command's save. The generated code therefore keeps to one command per scope and enforces it:
/// <list type="bullet">
/// <item>every generated command handler announces itself to the unit of work, and the generated
/// unit of work refuses the second one;</item>
/// <item>the generated outbox dispatcher, the one place generated code runs several deliveries,
/// delivers each event in a scope of its own.</item>
/// </list>
/// The behaviour tests run the emitted Domain + Application + Infrastructure layers against a real
/// (SQLite in-memory) database through the emitted DI extensions.
/// </summary>
public class R18CSharpOneUnitOfWorkPerScopeTests
{
    /// <summary>
    /// An order whose discount may not exceed its total. <c>applyDiscount</c> assigns its fields and
    /// is then refused by the invariant when the amount is too large, which is what leaves a changed
    /// aggregate tracked. It publishes an event so the context has an outbox and a dispatcher.
    /// </summary>
    private const string Fixture = """
        context Sales {
          aggregate Orders root Order {
            entity Order identified by OrderId {
              total: Decimal
              discount: Decimal = 0
              note: String = ""

              invariant discount <= total "a discount cannot exceed the total"

              command applyDiscount(amount: Decimal, reason: String) {
                note -> reason
                discount -> amount
                publish DiscountGranted(orderId: id, discount: amount)
              }

              command rename(text: String) {
                note -> text
              }

              create open(total: Decimal) {
                total -> total
              }
            }
          }

          publishes DiscountGranted
          integration event DiscountGranted { orderId: OrderId  discount: Decimal }
        }
        """;

    private static CSharpEmitterOptions Options(bool mediatr = false) => new(
        new Dictionary<string, string>(StringComparer.Ordinal),
        Layers: new HashSet<CSharpLayer> { CSharpLayer.Domain, CSharpLayer.Application, CSharpLayer.Infrastructure })
    {
        ApplicationMediatr = mediatr,
    };

    private static IReadOnlyList<EmittedFile> Emit(bool mediatr = false)
    {
        var result = new KoineCompiler().Compile(Fixture, new CSharpEmitter(Options(mediatr)));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static string Contents(IReadOnlyList<EmittedFile> files, string path) =>
        files.Single(f => f.RelativePath == path).Contents;

    // ----------------------------------------------------------------------
    // The emitted shape
    // ----------------------------------------------------------------------

    [Fact]
    public void The_contract_declares_BeginCommand_with_a_body_so_a_hand_written_unit_of_work_still_compiles()
    {
        var contract = Contents(Emit(), "Sales/Abstractions/IUnitOfWork.cs");

        contract.ShouldContain("    void BeginCommand(string command) { }\n");
    }

    [Fact]
    public void The_generated_unit_of_work_refuses_a_second_command()
    {
        var uow = Contents(Emit(), "Sales/Infrastructure/UnitOfWork.cs");

        uow.ShouldContain("    private string? _command;\n");
        uow.ShouldContain("    public void BeginCommand(string command)\n");
        uow.ShouldContain("        if (_command is not null)\n");
        uow.ShouldContain("A unit of work serves one command: create a new scope for each command.");
        uow.ShouldContain("        _command = command;\n");
    }

    [Theory]
    [InlineData(false, "OrderApplyDiscountHandler", "HandleAsync")]
    [InlineData(false, "OrderRenameHandler", "HandleAsync")]
    [InlineData(false, "OrderOpenHandler", "HandleAsync")]
    [InlineData(true, "OrderApplyDiscountHandler", "Handle")]
    [InlineData(true, "OrderRenameHandler", "Handle")]
    [InlineData(true, "OrderOpenHandler", "Handle")]
    public void Every_command_and_factory_handler_begins_by_announcing_itself(bool mediatr, string handler, string method)
    {
        var source = Contents(Emit(mediatr), $"Sales/Application/{handler}.cs");

        // The first statement of the handler method, before anything is loaded or created.
        var body = source[source.IndexOf($" {method}(", StringComparison.Ordinal)..];
        var firstStatement = body[(body.IndexOf("    {\n", StringComparison.Ordinal) + 6)..];
        firstStatement.ShouldStartWith($"        _unitOfWork.BeginCommand(nameof({handler}));\n");
    }

    [Fact]
    public void The_outbox_dispatcher_delivers_each_event_in_a_scope_of_its_own()
    {
        var dispatcher = Contents(Emit(), "Sales/Infrastructure/IntegrationEventDispatcher.cs");

        dispatcher.ShouldContain("using Microsoft.Extensions.DependencyInjection;");
        dispatcher.ShouldContain("public IntegrationEventDispatcher(SalesDbContext context, IServiceScopeFactory scopes)");
        dispatcher.ShouldNotContain("IIntegrationEventHandler _handler");

        // The scope is opened inside the loop, per message, and closed before the message is marked.
        var loop = dispatcher.IndexOf("foreach (var message in pending)", StringComparison.Ordinal);
        var scope = dispatcher.IndexOf("await using (var delivery = _scopes.CreateAsyncScope())", StringComparison.Ordinal);
        var mark = dispatcher.IndexOf("message.ProcessedOn = DateTimeOffset.UtcNow;", StringComparison.Ordinal);
        loop.ShouldBeGreaterThan(-1, dispatcher);
        scope.ShouldBeGreaterThan(loop, dispatcher);
        mark.ShouldBeGreaterThan(scope, dispatcher);
    }

    // ----------------------------------------------------------------------
    // Behaviour, against a real database
    // ----------------------------------------------------------------------

    /// <summary>
    /// The hand-written consumer, compiled alongside the emitted files. Each public method is one
    /// scenario and returns what it observed as text, one fact per line.
    /// </summary>
    private const string DriverSource = """
        using System;
        using System.Collections.Generic;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;
        using Koine.Runtime;
        using Microsoft.Data.Sqlite;
        using Microsoft.EntityFrameworkCore;
        using Microsoft.EntityFrameworkCore.Infrastructure;
        using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
        using Microsoft.Extensions.DependencyInjection;

        namespace Sales;

        public static class ScopeDriver
        {
            private static ServiceProvider Build(SqliteConnection connection, Action<IServiceCollection>? more = null)
            {
                var services = new ServiceCollection();
                // SQLite cannot ORDER BY a DateTimeOffset, which the dispatcher does; store them as numbers.
                services.AddSalesInfrastructure(o => o.UseSqlite(connection)
                    .ReplaceService<IModelCustomizer, SortableDatesOnSqlite>());
                services.AddSalesApplication();
                more?.Invoke(services);
                var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
                using var setup = provider.CreateScope();
                setup.ServiceProvider.GetRequiredService<SalesDbContext>().Database.EnsureCreated();
                return provider;
            }

            private static async Task<OrderId> OpenAsync(IServiceProvider provider, decimal total)
            {
                using var scope = provider.CreateScope();
                return (await scope.ServiceProvider.GetRequiredService<OrderOpenHandler>()
                    .HandleAsync(new OrderOpenRequest(Total: total))).Id;
            }

            private static async Task<string> TryAsync(Func<Task> action)
            {
                try
                {
                    await action();
                    return "ok";
                }
                catch (Exception ex)
                {
                    return ex.GetType().Name + ": " + ex.Message;
                }
            }

            private static async Task<string> ReadAsync(IServiceProvider provider, OrderId id)
            {
                using var scope = provider.CreateScope();
                var o = await scope.ServiceProvider.GetRequiredService<SalesDbContext>().Set<Order>().SingleAsync(x => x.Id == id);
                return $"total {o.Total:0.##}, discount {o.Discount:0.##}, note '{o.Note}'";
            }

            /// <summary>One scope: a refused discount on A, then a second generated handler.</summary>
            public static async Task<string> RefusedThenSecondCommandAsync(bool sameAggregate)
            {
                using var connection = new SqliteConnection("DataSource=:memory:");
                connection.Open();
                using var provider = Build(connection);
                var a = await OpenAsync(provider, 10m);

                var lines = new List<string>();
                using (var scope = provider.CreateScope())
                {
                    lines.Add("first: " + await TryAsync(() => scope.ServiceProvider.GetRequiredService<OrderApplyDiscountHandler>()
                        .HandleAsync(new OrderApplyDiscountRequest(Id: a, Amount: 99m, Reason: "goodwill"))));
                    lines.Add("second: " + await TryAsync(() => sameAggregate
                        ? scope.ServiceProvider.GetRequiredService<OrderRenameHandler>()
                            .HandleAsync(new OrderRenameRequest(Id: a, Text: "renamed"))
                        : scope.ServiceProvider.GetRequiredService<OrderOpenHandler>()
                            .HandleAsync(new OrderOpenRequest(Total: 20m))));
                }

                lines.Add("A: " + await ReadAsync(provider, a));
                using var check = provider.CreateScope();
                lines.Add("orders: " + await check.ServiceProvider.GetRequiredService<SalesDbContext>().Set<Order>().CountAsync());
                return string.Join("\n", lines);
            }

            /// <summary>The same two commands, each in a scope of its own: the rule followed.</summary>
            public static async Task<string> RefusedThenSecondCommandInItsOwnScopeAsync()
            {
                using var connection = new SqliteConnection("DataSource=:memory:");
                connection.Open();
                using var provider = Build(connection);
                var a = await OpenAsync(provider, 10m);

                var lines = new List<string>();
                using (var scope = provider.CreateScope())
                {
                    lines.Add("first: " + await TryAsync(() => scope.ServiceProvider.GetRequiredService<OrderApplyDiscountHandler>()
                        .HandleAsync(new OrderApplyDiscountRequest(Id: a, Amount: 99m, Reason: "goodwill"))));
                }

                using (var scope = provider.CreateScope())
                {
                    lines.Add("second: " + await TryAsync(() => scope.ServiceProvider.GetRequiredService<OrderRenameHandler>()
                        .HandleAsync(new OrderRenameRequest(Id: a, Text: "renamed"))));
                }

                lines.Add("A: " + await ReadAsync(provider, a));
                return string.Join("\n", lines);
            }

            /// <summary>A hand-written unit of work that does not override BeginCommand serves two commands.</summary>
            public static async Task<string> HandWrittenUnitOfWorkAsync()
            {
                var unitOfWork = new InMemoryUnitOfWork();
                var first = await new OrderOpenHandler(unitOfWork).HandleAsync(new OrderOpenRequest(Total: 10m));
                var second = await TryAsync(() => new OrderRenameHandler(unitOfWork)
                    .HandleAsync(new OrderRenameRequest(Id: first.Id, Text: "renamed")));
                return $"second: {second}\nsaves: {unitOfWork.Saves}\nnote: {first.Note}";
            }

            /// <summary>
            /// The outbox holds one DiscountGranted for a big order. The subscriber reacts by giving
            /// <paramref name="partnerTotal"/>'s order the same discount through a generated handler and,
            /// if that is refused, logs it and carries on. The host then drains the outbox once.
            /// </summary>
            public static async Task<string> DrainAsync(decimal partnerTotal, int events)
            {
                using var connection = new SqliteConnection("DataSource=:memory:");
                connection.Open();
                using var provider = Build(connection, s => s.AddScoped<IIntegrationEventHandler, MatchDiscount>());
                var partner = await OpenAsync(provider, partnerTotal);
                MatchDiscount.Partner = partner;
                MatchDiscount.Log.Clear();

                for (var i = 0; i < events; i++)
                {
                    var big = await OpenAsync(provider, 500m);
                    using var scope = provider.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<OrderApplyDiscountHandler>()
                        .HandleAsync(new OrderApplyDiscountRequest(Id: big, Amount: 90m + i, Reason: "loyalty"));
                }

                var lines = new List<string>();
                using (var scope = provider.CreateScope())
                {
                    lines.Add("drain: " + await TryAsync(() =>
                        scope.ServiceProvider.GetRequiredService<IntegrationEventDispatcher>().DispatchPendingAsync()));
                }

                lines.AddRange(MatchDiscount.Log);
                lines.Add("partner: " + await ReadAsync(provider, partner));
                using var check = provider.CreateScope();
                var outbox = await check.ServiceProvider.GetRequiredService<SalesDbContext>().Set<OutboxMessage>().ToListAsync();
                lines.Add($"outbox: {outbox.Count} rows, {outbox.Count(m => m.ProcessedOn == null)} pending");
                return string.Join("\n", lines);
            }
        }

        public sealed class MatchDiscount(OrderApplyDiscountHandler applyDiscount) : IIntegrationEventHandler
        {
            public static OrderId Partner = default!;
            public static readonly List<string> Log = new();

            public async Task HandleAsync(IIntegrationEvent integrationEvent, CancellationToken ct = default)
            {
                if (integrationEvent is not DiscountGranted granted || granted.OrderId.Equals(Partner))
                {
                    return;
                }

                try
                {
                    await applyDiscount.HandleAsync(
                        new OrderApplyDiscountRequest(Id: Partner, Amount: granted.Discount, Reason: "matched"), ct);
                    Log.Add($"subscriber: matched {granted.Discount:0.##}");
                }
                catch (DomainInvariantViolationException)
                {
                    Log.Add($"subscriber: refused {granted.Discount:0.##}");
                }
            }
        }

        /// <summary>A hand-written IUnitOfWork written before BeginCommand existed: it does not mention it.</summary>
        public sealed class InMemoryUnitOfWork : IUnitOfWork, IOrderRepository
        {
            private readonly Dictionary<OrderId, Order> _orders = new();

            public int Saves { get; private set; }

            public IOrderRepository Orders => this;

            public void Enqueue(IIntegrationEvent integrationEvent) { }

            public Task<int> SaveChangesAsync(CancellationToken ct = default)
            {
                Saves++;
                return Task.FromResult(0);
            }

            public Task<Order?> GetByIdAsync(OrderId id, CancellationToken ct = default) =>
                Task.FromResult(_orders.GetValueOrDefault(id));

            public Task AddAsync(Order aggregate, CancellationToken ct = default)
            {
                _orders[aggregate.Id] = aggregate;
                return Task.CompletedTask;
            }

            public Task UpdateAsync(Order aggregate, CancellationToken ct = default) => Task.CompletedTask;

            public Task RemoveAsync(Order aggregate, CancellationToken ct = default)
            {
                _orders.Remove(aggregate.Id);
                return Task.CompletedTask;
            }
        }

        public sealed class SortableDatesOnSqlite(ModelCustomizerDependencies dependencies) : ModelCustomizer(dependencies)
        {
            public override void Customize(ModelBuilder modelBuilder, DbContext context)
            {
                base.Customize(modelBuilder, context);
                foreach (var entity in modelBuilder.Model.GetEntityTypes().ToList())
                {
                    foreach (var property in entity.GetProperties()
                        .Where(p => p.ClrType == typeof(DateTimeOffset) || p.ClrType == typeof(DateTimeOffset?)).ToList())
                    {
                        property.SetValueConverter(new DateTimeOffsetToBinaryConverter());
                    }
                }
            }
        }
        """;

    private static readonly Lazy<Type> Driver = new(() =>
    {
        var (assembly, errors) = TestSupport.Compile(Emit().Append(new EmittedFile("__ScopeDriver.cs", DriverSource)));
        assembly.ShouldNotBeNull("the generated layers and the driver did not compile:\n" + string.Join("\n", errors));
        return assembly.GetTypes().Single(t => t.Name == "ScopeDriver");
    });

    private static async Task<string[]> RunAsync(string scenario, params object[] args)
    {
        var method = Driver.Value.GetMethod(scenario, BindingFlags.Public | BindingFlags.Static)!;
        return (await (Task<string>)method.Invoke(null, args)!).Split('\n');
    }

    private const string Refused = "first: DomainInvariantViolationException: Invariant violated on Order: a discount cannot exceed the total";

    [Theory]
    [InlineData(false, "OrderOpenHandler")]
    [InlineData(true, "OrderRenameHandler")]
    public async Task A_second_command_in_the_same_scope_is_refused_and_a_refused_commands_changes_are_never_saved(
        bool sameAggregate, string secondHandler)
    {
        var lines = await RunAsync("RefusedThenSecondCommandAsync", sameAggregate);

        lines[0].ShouldBe(Refused);
        lines[1].ShouldBe(
            $"second: InvalidOperationException: This unit of work already served 'OrderApplyDiscountHandler', so it cannot serve '{secondHandler}'. " +
            "A unit of work serves one command: create a new scope for each command.");

        // The discount of 99 that the first command assigned before it was refused never reached the
        // database, and neither did anything from the second command.
        lines[2].ShouldBe("A: total 10, discount 0, note ''");
        lines[3].ShouldBe("orders: 1");
    }

    [Fact]
    public async Task Each_command_in_a_scope_of_its_own_works_and_does_not_see_the_refused_commands_changes()
    {
        var lines = await RunAsync("RefusedThenSecondCommandInItsOwnScopeAsync");

        lines[0].ShouldBe(Refused);
        lines[1].ShouldBe("second: ok");
        lines[2].ShouldBe("A: total 10, discount 0, note 'renamed'");
    }

    [Fact]
    public async Task A_hand_written_unit_of_work_that_does_not_override_BeginCommand_is_not_restricted()
    {
        var lines = await RunAsync("HandWrittenUnitOfWorkAsync");

        lines[0].ShouldBe("second: ok");
        lines[1].ShouldBe("saves: 2");
        lines[2].ShouldBe("note: renamed");
    }

    [Fact]
    public async Task Draining_the_outbox_never_saves_what_a_refused_subscriber_command_left_behind()
    {
        // The partner order's total is 10, so matching a discount of 90 is refused after it was assigned.
        var lines = await RunAsync("DrainAsync", 10m, 1);

        lines[0].ShouldBe("drain: ok");
        lines[1].ShouldBe("subscriber: refused 90");
        lines[2].ShouldBe("partner: total 10, discount 0, note ''");

        // The delivery itself completed, so the message is marked processed.
        lines[3].ShouldBe("outbox: 1 rows, 0 pending");
    }

    [Fact]
    public async Task Draining_the_outbox_lets_each_delivery_run_a_command_of_its_own()
    {
        // Two events, so the subscriber runs the same generated handler twice in one drain. In one
        // shared scope the second would be refused; each delivery has its own scope, so both succeed.
        // The matched discounts publish events of their own, which stay pending for the next drain.
        var lines = await RunAsync("DrainAsync", 1000m, 2);

        lines[0].ShouldBe("drain: ok");
        lines[1].ShouldBe("subscriber: matched 90");
        lines[2].ShouldBe("subscriber: matched 91");
        lines[3].ShouldBe("partner: total 1000, discount 91, note 'matched'");
        lines[4].ShouldBe("outbox: 4 rows, 2 pending");
    }
}
