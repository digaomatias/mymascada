using FluentAssertions;
using Microsoft.Extensions.Options;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.BankConnections.Commands;
using MyMascada.Application.Features.BankConnections.DTOs;
using MyMascada.Domain.Entities;
using MyMascada.Domain.Enums;
using MyMascada.Infrastructure.Services.BankIntegration;
using MyMascada.Infrastructure.Services.BankIntegration.Providers;
using NSubstitute;
using Xunit;

namespace MyMascada.Tests.Unit.Services;

/// <summary>
/// A bank feed writes transactions into an account, so the connection owner needs write access
/// (account owner or accepted Manager share) when queueing and when the worker runs.
/// </summary>
public sealed class BankSyncWriteAccessTests
{
    private readonly Guid _userId = Guid.NewGuid();
    private readonly IBankConnectionRepository _connections = Substitute.For<IBankConnectionRepository>();
    private readonly IAccountAccessService _access = Substitute.For<IAccountAccessService>();
    private readonly IBankSyncJobService _jobs = Substitute.For<IBankSyncJobService>();
    private readonly BankConnection _connection;

    public BankSyncWriteAccessTests()
    {
        _connection = new BankConnection
        {
            Id = 7, UserId = _userId, AccountId = 42, ProviderId = "akahu", IsActive = true,
            Account = new Account { Id = 42, UserId = Guid.NewGuid(), Name = "Shared", Currency = "NZD" }
        };
        _connections.GetByIdAsync(7, Arg.Any<CancellationToken>()).Returns(_connection);
        _jobs.EnqueueConnectionSync(_userId, 7).Returns(new BankSyncJobAcceptedDto { JobId = "job", Scope = "connection" });
    }

    [Fact]
    public async Task QueueingIsRejectedWhenTheConnectionOwnerCannotWriteToTheAccount()
    {
        _access.CanModifyAccountAsync(_userId, 42).Returns(false);
        var handler = new SyncBankConnectionCommandHandler(_connections, _jobs, _access,
            Substitute.For<IApplicationLogger<SyncBankConnectionCommandHandler>>());

        var act = () => handler.Handle(new SyncBankConnectionCommand(_userId, 7), CancellationToken.None);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        _jobs.DidNotReceiveWithAnyArgs().EnqueueConnectionSync(default, default);
    }

    [Fact]
    public async Task QueueingSucceedsForAManagerShare()
    {
        _access.CanModifyAccountAsync(_userId, 42).Returns(true);
        var handler = new SyncBankConnectionCommandHandler(_connections, _jobs, _access,
            Substitute.For<IApplicationLogger<SyncBankConnectionCommandHandler>>());

        var accepted = await handler.Handle(new SyncBankConnectionCommand(_userId, 7), CancellationToken.None);

        accepted.JobId.Should().Be("job");
    }

    [Fact]
    public async Task WorkerFailsWithoutImportingWhenWriteAccessWasRevoked()
    {
        _access.CanModifyAccountAsync(_userId, 42).Returns(false);
        var providers = Substitute.For<IBankProviderFactory>();
        var syncLogs = Substitute.For<IBankSyncLogRepository>();
        syncLogs.AddAsync(Arg.Any<BankSyncLog>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<BankSyncLog>());
        var transactions = Substitute.For<ITransactionRepository>();
        var service = new BankSyncService(providers, _connections, syncLogs,
            Substitute.For<ISettingsEncryptionService>(), Substitute.For<IImportAnalysisService>(), transactions,
            Substitute.For<IBankCategoryMappingService>(), _access, Options.Create(new AkahuOptions()),
            Substitute.For<IApplicationLogger<BankSyncService>>());

        var result = await service.SyncAccountAsync(7, BankSyncType.Manual);

        result.IsSuccess.Should().BeFalse();
        providers.DidNotReceiveWithAnyArgs().GetProvider(default!);
        await transactions.DidNotReceiveWithAnyArgs().SaveChangesAsync();
        await syncLogs.Received(1).UpdateAsync(
            Arg.Is<BankSyncLog>(log => log.Status == BankSyncStatus.Failed), Arg.Any<CancellationToken>());
    }
}
