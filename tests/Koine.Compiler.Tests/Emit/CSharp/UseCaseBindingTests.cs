using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Use-case bindings: <c>usecase X(...) = Target[instance].behavior(args)</c> names the one command or
/// factory a use case invokes. The binding is parsed into the target-agnostic model, validated against
/// the aggregate it names, and — with the C# Application layer on — implemented by delegating to the
/// generated handler for that behaviour. An unbound use case stays the hand-implemented seam it was.
/// </summary>
public class UseCaseBindingTests
{
    private const string Fixture = """
        context Lending {
          enum LoanStatus { Open, Returned }

          aggregate Loans root Loan {
            entity Loan identified by LoanId {
              copy:     CopyId
              member:   MemberId
              renewals: Int = 0
              status:   LoanStatus = Open
              note:     String = ""

              command renew(): Int {
                requires renewals < 3   "a loan may be renewed three times"
                renewals -> renewals + 1
                result renewals
              }

              command close(note: String, status: LoanStatus) {
                note -> note
                status -> status
              }

              create open(copy: CopyId, member: MemberId) {
                copy -> copy
                member -> member
              }
            }
          }

          service LoanService {
            usecase BorrowCopy(copy: CopyId, member: MemberId): LoanId = Loan.open(copy: copy, member: member)
            usecase RenewLoan(loan: LoanId): Int = Loan[loan].renew()
            usecase ReturnCopy(loan: LoanId, remark: String) = Loans[loan].close(status: Returned, note: remark)
            usecase WriteOff(loan: LoanId)
          }
        }
        """;

    private static CSharpEmitterOptions AppOn => R18CSharpApplicationTests.AppOn;

    private static IReadOnlyList<EmittedFile> Emit(CSharpEmitterOptions options, string source = Fixture) =>
        R18CSharpApplicationTests.Emit(options, source);

    private static string Service(IReadOnlyList<EmittedFile> files) =>
        R18CSharpApplicationTests.File(files, "LoanServiceApplication.cs").Contents;

    // ------------------------------------------------------------------
    // Model
    // ------------------------------------------------------------------

    [Fact]
    public void A_binding_is_parsed_into_the_use_case()
    {
        var result = new KoineCompiler().Compile(new[] { new SourceFile("lending.koi", Fixture) }, new CSharpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        IReadOnlyList<UseCaseDecl> useCases = result.Model!.Contexts.Single().Services.Single().UseCases;

        BehaviorCall factory = useCases.Single(u => u.Name == "BorrowCopy").Binding.ShouldNotBeNull();
        factory.TargetType.ShouldBe("Loan");
        factory.BehaviorName.ShouldBe("open");
        factory.Instance.ShouldBeNull();
        factory.Args.Select(a => a.Parameter).ShouldBe(new[] { "copy", "member" });

        BehaviorCall command = useCases.Single(u => u.Name == "ReturnCopy").Binding.ShouldNotBeNull();
        command.TargetType.ShouldBe("Loans");
        command.BehaviorName.ShouldBe("close");
        command.Instance.ShouldNotBeNull();
        command.Args.Select(a => a.Parameter).ShouldBe(new[] { "status", "note" });

        useCases.Single(u => u.Name == "WriteOff").Binding.ShouldBeNull();
    }

    // ------------------------------------------------------------------
    // Validation
    // ------------------------------------------------------------------

    [Theory]
    [InlineData("usecase U(loan: LoanId) = Lone[loan].renew()", DiagnosticCodes.UseCaseUnknownTarget)]
    [InlineData("usecase U(loan: LoanId) = LoanStatus[loan].renew()", DiagnosticCodes.UseCaseUnknownTarget)]
    [InlineData("usecase U(loan: LoanId) = Loan[loan].extend()", DiagnosticCodes.UseCaseUnknownBehavior)]
    [InlineData("usecase U(loan: LoanId) = Loan[loan].close(note: \"x\")", DiagnosticCodes.UseCaseArgMismatch)]
    [InlineData("usecase U(loan: LoanId) = Loan[loan].renew(times: 2)", DiagnosticCodes.UseCaseArgMismatch)]
    [InlineData("usecase U(loan: LoanId, n: Int) = Loan[loan].close(note: n, status: Open)", DiagnosticCodes.UseCaseArgType)]
    [InlineData("usecase U(loan: LoanId) = Loan.renew()", DiagnosticCodes.UseCaseInstanceSelector)]
    [InlineData("usecase U(member: MemberId) = Loan[member].renew()", DiagnosticCodes.UseCaseInstanceSelector)]
    [InlineData("usecase U(loan: LoanId, c: CopyId, m: MemberId) = Loan[loan].open(copy: c, member: m)", DiagnosticCodes.UseCaseInstanceSelector)]
    [InlineData("usecase U(loan: LoanId): String = Loan[loan].renew()", DiagnosticCodes.UseCaseResultMismatch)]
    [InlineData("usecase U(loan: LoanId): Int = Loan[loan].close(note: \"x\", status: Open)", DiagnosticCodes.UseCaseResultMismatch)]
    [InlineData("usecase U(c: CopyId, m: MemberId): MemberId = Loan.open(copy: c, member: m)", DiagnosticCodes.UseCaseResultMismatch)]
    [InlineData("usecase U(loan: LoanId) = Loan[loan].close(note: missing, status: Open)", DiagnosticCodes.UnknownField)]
    // A possibly-absent value where one is always expected: the selector, an argument, the result.
    [InlineData("usecase U(loan: LoanId?) = Loan[loan].renew()", DiagnosticCodes.UseCaseInstanceSelector)]
    [InlineData("usecase U(loan: LoanId, n: String?) = Loan[loan].close(note: n, status: Open)", DiagnosticCodes.UseCaseArgType)]
    [InlineData("usecase U(c: CopyId?, m: MemberId) = Loan.open(copy: c, member: m)", DiagnosticCodes.UseCaseArgType)]
    public void A_wrong_binding_is_rejected(string useCase, string expectedCode)
    {
        var source = Fixture.Replace("usecase WriteOff(loan: LoanId)", useCase);
        var result = new KoineCompiler().Compile(new[] { new SourceFile("lending.koi", source) }, new CSharpEmitter());

        result.Success.ShouldBeFalse();
        result.Diagnostics.Select(d => d.Code).ShouldContain(expectedCode);
    }

    [Theory]
    [InlineData("usecase U(loan: LoanId): Int = Loan[loan].renew")]
    [InlineData("usecase U(loan: LoanId) = Loan.renew")]
    [InlineData("usecase U(loan: LoanId) = loan.value")]
    public void A_binding_without_parentheses_is_rejected_at_the_binding(string useCase)
    {
        // Unlike a policy reaction, a binding must carry its parentheses, so that it never reads as a
        // member access. It parses, and the validator reports that one thing: no syntax errors further
        // on, and no second diagnostic about a target the text does not really name.
        var source = Fixture.Replace("usecase WriteOff(loan: LoanId)", useCase);
        var result = new KoineCompiler().Compile(new[] { new SourceFile("lending.koi", source) }, new CSharpEmitter());

        result.Success.ShouldBeFalse();
        Diagnostic only = result.Diagnostics.ShouldHaveSingleItem();
        only.Code.ShouldBe(DiagnosticCodes.UseCaseBindingParentheses);
        only.Line.ShouldBe(source.Split('\n').ToList().FindIndex(l => l.Contains(useCase)) + 1);
    }

    [Theory]
    [InlineData("update", "usecase U(loan: LoanId) = Loan[loan].renew()")]
    [InlineData("getById", "usecase U(c: CopyId, m: MemberId) = Loan.open(copy: c, member: m)")]
    public void A_binding_needs_the_repository_operation_it_calls(string onlyOperation, string useCase)
    {
        var source = Fixture
            .Replace("aggregate Loans root Loan {", "aggregate Loans root Loan {\n    repository { operations: " + onlyOperation + " }")
            .Replace("usecase BorrowCopy(copy: CopyId, member: MemberId): LoanId = Loan.open(copy: copy, member: member)", string.Empty)
            .Replace("usecase RenewLoan(loan: LoanId): Int = Loan[loan].renew()", string.Empty)
            .Replace("usecase ReturnCopy(loan: LoanId, remark: String) = Loans[loan].close(status: Returned, note: remark)", string.Empty)
            .Replace("usecase WriteOff(loan: LoanId)", useCase);
        var result = new KoineCompiler().Compile(new[] { new SourceFile("lending.koi", source) }, new CSharpEmitter());

        result.Diagnostics.Select(d => d.Code).ShouldContain(DiagnosticCodes.UseCaseRepositoryOperation);
    }

    // ------------------------------------------------------------------
    // C# emission
    // ------------------------------------------------------------------

    [Fact]
    public void A_bound_use_case_delegates_to_the_generated_handler()
    {
        var service = Service(Emit(AppOn));

        service.ShouldContain("public LoanServiceApplication(LoanOpenHandler loanOpenHandler, LoanRenewHandler loanRenewHandler, LoanCloseHandler loanCloseHandler, IWriteOffHandler writeOffHandler)");
        // A factory hands back the identity of the aggregate it created.
        service.ShouldContain("return (await _loanOpenHandler.HandleAsync(new LoanOpenRequest(Copy: copy, Member: member), ct)).Id;");
        // A command hands back its own result.
        service.ShouldContain("return await _loanRenewHandler.HandleAsync(new LoanRenewRequest(Id: loan), ct);");
        // Arguments follow the request record's order, not the model's; an enum member is qualified.
        service.ShouldContain("await _loanCloseHandler.HandleAsync(new LoanCloseRequest(Id: loan, Note: remark, Status: LoanStatus.Returned), ct);");
    }

    [Fact]
    public void An_unbound_use_case_delegates_to_a_handler_contract_the_author_implements()
    {
        var files = Emit(AppOn);
        var service = Service(files);

        // The same shape as a bound use case: a request, sent to an injected handler.
        service.ShouldContain("private readonly IWriteOffHandler _writeOffHandler;");
        service.ShouldContain("public async Task WriteOff(LoanId loan, CancellationToken ct = default)");
        service.ShouldContain("await _writeOffHandler.HandleAsync(new WriteOffRequest(Loan: loan), ct);");
        service.ShouldNotContain("NotImplementedException");

        R18CSharpApplicationTests.File(files, "Application/WriteOffRequest.cs").Contents
            .ShouldContain("public sealed record WriteOffRequest(LoanId Loan);");
        var contract = R18CSharpApplicationTests.File(files, "Application/IWriteOffHandler.cs").Contents;
        contract.ShouldContain("public interface IWriteOffHandler");
        contract.ShouldContain("Task HandleAsync(WriteOffRequest request, CancellationToken ct = default);");

    }

    // ------------------------------------------------------------------
    // Registering the hand-written handlers
    // ------------------------------------------------------------------

    private static string Registration(IReadOnlyList<EmittedFile> files) =>
        R18CSharpApplicationTests.File(files, "LendingApplicationServiceCollectionExtensions.cs").Contents;

    [Fact]
    public void The_registration_method_takes_the_handlers_of_the_unbound_use_cases()
    {
        var files = Emit(AppOn);

        var options = R18CSharpApplicationTests.File(files, "Application/LendingUseCaseHandlers.cs").Contents;
        options.ShouldContain("public sealed class LendingUseCaseHandlers");
        options.ShouldContain("public required IUseCaseHandlerChoice<IWriteOffHandler> WriteOff { get; init; }");

        var registration = Registration(files);
        registration.ShouldContain("AddLendingApplication(this Microsoft.Extensions.DependencyInjection.IServiceCollection services, LendingUseCaseHandlers handlers)");
        registration.ShouldContain("services.AddTransient(typeof(IWriteOffHandler), handlers.WriteOff.Implementation);");

        files.ShouldContain(f => f.RelativePath.EndsWith("Runtime/UseCaseHandler.cs", StringComparison.Ordinal));
        files.ShouldContain(f => f.RelativePath.EndsWith("Runtime/IUseCaseHandlerChoice.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void A_context_with_every_use_case_bound_keeps_its_registration_method()
    {
        var files = Emit(AppOn, Fixture.Replace("usecase WriteOff(loan: LoanId)", string.Empty));

        Registration(files).ShouldContain("AddLendingApplication(this Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
        files.ShouldNotContain(f => f.RelativePath.Contains("UseCaseHandler", StringComparison.Ordinal));
    }

    [Fact]
    public void In_mediatr_mode_the_registration_method_takes_no_handlers()
    {
        // MediatR finds an IRequestHandler by scanning, so there is nothing for Koine to be told.
        var files = Emit(AppOn with { ApplicationMediatr = true });

        Registration(files).ShouldContain("AddLendingApplication(this Microsoft.Extensions.DependencyInjection.IServiceCollection services)");
        files.ShouldNotContain(f => f.RelativePath.Contains("UseCaseHandler", StringComparison.Ordinal));
    }

    /// <summary>A host that registers the Lending application layer with <paramref name="handlers"/>.</summary>
    private static string Host(string handlers) => $$"""
        using System.Threading;
        using System.Threading.Tasks;
        using Koine.Runtime;
        using Lending;
        using Microsoft.Extensions.DependencyInjection;

        public sealed class WriteOffHandler : IWriteOffHandler
        {
            public static LoanId? Seen;

            public Task HandleAsync(WriteOffRequest request, CancellationToken ct = default)
            {
                Seen = request.Loan;
                return Task.CompletedTask;
            }
        }

        public sealed class NotAHandler
        {
        }

        public static class Host
        {
            public static IServiceCollection Register(IServiceCollection services) =>
                services.AddLendingApplication({{handlers}});
        }
        """;

    private static IReadOnlyList<string> CompileHost(string handlers)
    {
        var files = Emit(AppOn).Append(new EmittedFile("__Host.cs", Host(handlers))).ToList();
        var (assembly, errors) = TestSupport.Compile(files);
        (assembly is null).ShouldBe(errors.Count > 0);
        return errors;
    }

    [Fact]
    public void A_host_that_names_every_handler_compiles()
    {
        CompileHost("new LendingUseCaseHandlers { WriteOff = UseCaseHandler.Of<WriteOffHandler>() }").ShouldBeEmpty();
    }

    [Theory]
    // No handlers at all.
    [InlineData("", "CS7036")]
    // A handler left out: `required` makes the object initializer incomplete.
    [InlineData("new LendingUseCaseHandlers { }", "CS9035")]
    // A class that does not implement the contract.
    [InlineData("new LendingUseCaseHandlers { WriteOff = UseCaseHandler.Of<NotAHandler>() }", "CS0266")]
    public void A_host_that_forgets_or_misnames_a_handler_does_not_compile(string handlers, string expectedError)
    {
        var errors = CompileHost(handlers);

        errors.ShouldContain(e => e.Contains(expectedError, StringComparison.Ordinal), string.Join("\n", errors));
    }

    [Fact]
    public void The_registered_handler_is_the_one_the_service_calls()
    {
        const string resolve = """
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Lending;
            using Microsoft.Extensions.DependencyInjection;

            public sealed class NoUnitOfWork : IUnitOfWork
            {
                public ILoanRepository Loans => throw new InvalidOperationException("not used");

                public Task<int> SaveChangesAsync(CancellationToken ct = default) => Task.FromResult(0);
            }

            public static class Resolve
            {
                public static async Task<bool> Run()
                {
                    var services = new ServiceCollection();
                    services.AddSingleton<IUnitOfWork, NoUnitOfWork>();
                    Host.Register(services);

                    using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
                    var loan = LoanId.New();
                    await provider.GetRequiredService<ILoanService>().WriteOff(loan);
                    return loan.Equals(WriteOffHandler.Seen);
                }
            }
            """;

        var files = Emit(AppOn)
            .Append(new EmittedFile("__Host.cs", Host("new LendingUseCaseHandlers { WriteOff = UseCaseHandler.Of<WriteOffHandler>() }")))
            .Append(new EmittedFile("__Resolve.cs", resolve))
            .ToList();
        var (assembly, errors) = TestSupport.Compile(files);
        assembly.ShouldNotBeNull(string.Join("\n", errors));

        var run = assembly.GetType("Resolve")!.GetMethod("Run")!;
        ((Task<bool>)run.Invoke(null, null)!).GetAwaiter().GetResult().ShouldBeTrue();
    }

    [Fact]
    public void A_service_with_no_binding_delegates_every_use_case()
    {
        // The R18 fixture declares two unbound use cases, one of them with a result.
        var files = Emit(AppOn, R18CSharpApplicationTests.Fixture);
        var service = R18CSharpApplicationTests.File(files, "OrderServiceApplication.cs").Contents;

        service.ShouldContain("public OrderServiceApplication(IPlaceOrderHandler placeOrderHandler, IOpenOrderHandler openOrderHandler)");
        service.ShouldContain("await _placeOrderHandler.HandleAsync(new PlaceOrderRequest(Order: order), ct);");
        service.ShouldContain("return await _openOrderHandler.HandleAsync(new OpenOrderRequest(Customer: customer, Total: total), ct);");
        R18CSharpApplicationTests.File(files, "Application/IOpenOrderHandler.cs").Contents
            .ShouldContain("Task<OrderId> HandleAsync(OpenOrderRequest request, CancellationToken ct = default);");
    }

    [Fact]
    public void In_mediatr_mode_an_unbound_use_case_is_a_request_with_no_contract_of_its_own()
    {
        var files = Emit(AppOn with { ApplicationMediatr = true });

        // The contract is MediatR's own IRequestHandler, so Koine adds none.
        R18CSharpApplicationTests.File(files, "Application/WriteOffRequest.cs").Contents
            .ShouldContain("public sealed record WriteOffRequest(LoanId Loan) : MediatR.IRequest<MediatR.Unit>;");
        files.ShouldNotContain(f => f.RelativePath.EndsWith("IWriteOffHandler.cs", StringComparison.Ordinal));
        Service(files).ShouldContain("await _mediator.Send(new WriteOffRequest(Loan: loan), ct);");
    }

    [Fact]
    public void A_use_case_named_like_a_generated_handler_gets_names_qualified_by_its_service()
    {
        // Unbound and called LoanClose: LoanCloseRequest and LoanCloseHandler already belong to Loan.close.
        var files = Emit(AppOn, Fixture.Replace("usecase WriteOff(loan: LoanId)", "usecase LoanClose(loan: LoanId)"));

        Service(files).ShouldContain("await _loanServiceLoanCloseHandler.HandleAsync(new LoanServiceLoanCloseRequest(Loan: loan), ct);");
        files.ShouldContain(f => f.RelativePath.EndsWith("Application/ILoanServiceLoanCloseHandler.cs", StringComparison.Ordinal));
        var (assembly, errors) = TestSupport.Compile(files);
        assembly.ShouldNotBeNull(string.Join("\n", errors));
    }

    [Fact]
    public void In_mediatr_mode_a_bound_use_case_sends_the_request()
    {
        var service = Service(Emit(AppOn with { ApplicationMediatr = true }));

        service.ShouldContain("public LoanServiceApplication(MediatR.IMediator mediator)");
        service.ShouldContain("return (await _mediator.Send(new LoanOpenRequest(Copy: copy, Member: member), ct)).Id;");
        service.ShouldContain("await _mediator.Send(new LoanCloseRequest(Id: loan, Note: remark, Status: LoanStatus.Returned), ct);");
    }

    [Fact]
    public void A_miss_still_throws_when_handlers_return_null()
    {
        var service = Service(Emit(AppOn with { NotFound = CSharpNotFound.Nullable }));

        service.ShouldContain("return await _loanRenewHandler.HandleAsync(new LoanRenewRequest(Id: loan), ct) ?? throw new AggregateNotFoundException(\"Loan\", loan.Value);");
        service.ShouldContain("_ = await _loanCloseHandler.HandleAsync(");
    }

    [Fact]
    public void A_miss_still_throws_when_handlers_return_a_result()
    {
        var service = Service(Emit(AppOn with { NotFound = CSharpNotFound.Result }));

        // The miss is read off the result; Result<T>.Value is never left to throw its own, anonymous one.
        service.ShouldContain("var result = await _loanRenewHandler.HandleAsync(new LoanRenewRequest(Id: loan), ct);");
        service.ShouldContain("if (result.IsNotFound)");
        service.ShouldContain("throw new AggregateNotFoundException(\"Loan\", loan.Value);");
        service.ShouldContain("return result.Value;");
        service.ShouldNotContain(").Value;");
    }

    [Fact]
    public void A_handler_names_the_missing_aggregate_by_the_value_of_its_identity()
    {
        // An identity type has no ToString of its own, so interpolating it printed its type name.
        var handler = R18CSharpApplicationTests.File(Emit(AppOn), "LoanRenewHandler.cs").Contents;

        handler.ShouldContain("?? throw new AggregateNotFoundException(\"Loan\", request.Id.Value);");
        handler.ShouldContain("using Koine.Runtime;");
    }

    [Fact]
    public void The_not_found_exception_is_emitted_only_when_something_throws_it()
    {
        static bool Emitted(IReadOnlyList<EmittedFile> files) =>
            files.Any(f => f.RelativePath.EndsWith("AggregateNotFoundException.cs", StringComparison.Ordinal));

        Emitted(Emit(AppOn)).ShouldBeTrue();
        Emitted(Emit(AppOn with { NotFound = CSharpNotFound.Result })).ShouldBeTrue();
        Emitted(Emit(AppOn with { Layers = null })).ShouldBeFalse();

        // No bound use case, and handlers that report a miss in their result: nothing throws it.
        Emitted(Emit(AppOn with { NotFound = CSharpNotFound.Result }, Fixture.Replace(" = Loan[loan].renew()", "").Replace(" = Loans[loan].close(status: Returned, note: remark)", ""))).ShouldBeFalse();
    }

    [Fact]
    public void In_mediatr_mode_a_handler_no_longer_claims_to_commit()
    {
        var mediatr = R18CSharpApplicationTests.File(Emit(AppOn with { ApplicationMediatr = true }), "LoanRenewHandler.cs").Contents;
        var plain = R18CSharpApplicationTests.File(Emit(AppOn), "LoanRenewHandler.cs").Contents;

        mediatr.ShouldContain("by invoking Loan.Renew; the transaction behavior commits the unit of work.");
        mediatr.ShouldNotContain("SaveChangesAsync");
        plain.ShouldContain("by invoking Loan.Renew and committing the unit of work.");
    }

    /// <summary>The application-layer modes that change what a handler returns, keyed by name.</summary>
    private static CSharpEmitterOptions Mode(string mode) => mode switch
    {
        "plain" => AppOn,
        "mediatr" => AppOn with { ApplicationMediatr = true },
        "nullable" => AppOn with { NotFound = CSharpNotFound.Nullable },
        "result" => AppOn with { NotFound = CSharpNotFound.Result },
        "aggregate" => AppOn with { HandlerResult = CSharpHandlerResult.Aggregate },
        "aggregate+nullable" => AppOn with { HandlerResult = CSharpHandlerResult.Aggregate, NotFound = CSharpNotFound.Nullable },
        "mediatr+result" => AppOn with { ApplicationMediatr = true, NotFound = CSharpNotFound.Result },
        _ => throw new ArgumentOutOfRangeException(nameof(mode), mode, "unknown mode"),
    };

    [Theory]
    [InlineData("plain")]
    [InlineData("mediatr")]
    [InlineData("nullable")]
    [InlineData("result")]
    [InlineData("aggregate")]
    [InlineData("aggregate+nullable")]
    [InlineData("mediatr+result")]
    public void The_generated_service_compiles_in_every_application_mode(string mode)
    {
        var (assembly, errors) = TestSupport.Compile(Emit(Mode(mode)));

        assembly.ShouldNotBeNull(string.Join("\n", errors));
    }

    /// <summary>
    /// The end-to-end proof: the generated service, over the generated handlers and a hand-written
    /// in-memory unit of work, creates a loan through the factory-bound use case, mutates it through the
    /// two command-bound ones, and reports a missing loan.
    /// </summary>
    [Theory]
    [InlineData("plain")]
    [InlineData("nullable")]
    [InlineData("result")]
    public void Bound_use_cases_run_against_the_generated_handlers(string mode)
    {
        const string driver = """
            using System;
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Lending;

            public sealed class InMemoryLoans : ILoanRepository
            {
                private readonly Dictionary<Guid, Loan> _store = new();

                public Loan Single(LoanId id) => _store[id.Value];

                public Task<Loan?> GetByIdAsync(LoanId id, CancellationToken ct = default)
                    => Task.FromResult(_store.TryGetValue(id.Value, out var loan) ? loan : null);

                public Task AddAsync(Loan aggregate, CancellationToken ct = default)
                {
                    _store[aggregate.Id.Value] = aggregate;
                    return Task.CompletedTask;
                }

                public Task UpdateAsync(Loan aggregate, CancellationToken ct = default) => Task.CompletedTask;

                public Task RemoveAsync(Loan aggregate, CancellationToken ct = default) => Task.CompletedTask;
            }

            public sealed class InMemoryUnitOfWork : IUnitOfWork
            {
                public InMemoryLoans Store { get; } = new();

                public int Saves { get; private set; }

                public ILoanRepository Loans => Store;

                public Task<int> SaveChangesAsync(CancellationToken ct = default)
                {
                    Saves++;
                    return Task.FromResult(1);
                }
            }

            // The hand-written side of the unbound WriteOff use case.
            public sealed class WriteOffHandler : IWriteOffHandler
            {
                public LoanId? Seen { get; private set; }

                public Task HandleAsync(WriteOffRequest request, CancellationToken ct = default)
                {
                    Seen = request.Loan;
                    return Task.CompletedTask;
                }
            }

            public static class Driver
            {
                public static async Task<string> Run()
                {
                    var unitOfWork = new InMemoryUnitOfWork();
                    var writeOff = new WriteOffHandler();
                    ILoanService service = new LoanServiceApplication(
                        new LoanOpenHandler(unitOfWork), new LoanRenewHandler(unitOfWork), new LoanCloseHandler(unitOfWork), writeOff);

                    LoanId id = await service.BorrowCopy(CopyId.New(), MemberId.New());
                    int renewals = await service.RenewLoan(id);
                    await service.ReturnCopy(id, "back on the shelf");

                    await service.WriteOff(id);

                    Loan loan = unitOfWork.Store.Single(id);
                    string renewMiss = await Miss(absent => service.RenewLoan(absent));
                    string closeMiss = await Miss(absent => service.ReturnCopy(absent, "never borrowed"));

                    string writtenOff = writeOff.Seen is { } seen && seen.Equals(id) ? "written off" : "not written off";
                    return $"{renewals}|{loan.Renewals}|{loan.Status}|{loan.Note}|{unitOfWork.Saves}|{renewMiss}|{closeMiss}|{writtenOff}";
                }

                // What a use case reports for a loan that does not exist: the aggregate's name, whether the
                // exception carries the identity asked for, and whether its message shows that identity.
                private static async Task<string> Miss(Func<LoanId, Task> useCase)
                {
                    var absent = LoanId.New();
                    try
                    {
                        await useCase(absent);
                        return "no exception";
                    }
                    catch (Koine.Runtime.AggregateNotFoundException e)
                    {
                        bool sameId = e.Id.Equals(absent.Value);
                        bool shown = e.Message == $"Loan '{absent.Value}' was not found.";
                        return $"{e.TypeName},{(sameId ? "its id" : "another id")},{(shown ? "shown" : e.Message)}";
                    }
                    catch (InvalidOperationException e)
                    {
                        return "untyped: " + e.Message;
                    }
                }
            }
            """;

        var files = Emit(Mode(mode)).Append(new EmittedFile("__UseCaseDriver.cs", driver)).ToList();
        var (assembly, errors) = TestSupport.Compile(files);
        assembly.ShouldNotBeNull(string.Join("\n", errors));

        var run = assembly.GetType("Driver")!.GetMethod("Run")!;
        var outcome = ((Task<string>)run.Invoke(null, null)!).GetAwaiter().GetResult();

        // One renewal, the closing note and status applied, one save per successful use case, and a miss
        // reported the same way under every not-found policy: typed, and naming the loan asked for. The
        // unbound use case reaches the hand-written handler with the loan it was given.
        outcome.ShouldBe("1|1|Returned|back on the shelf|3|Loan,its id,shown|Loan,its id,shown|written off");
    }
}
