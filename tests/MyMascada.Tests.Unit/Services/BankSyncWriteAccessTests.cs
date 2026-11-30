using FluentAssertions;
using Microsoft.Extensions.Options;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.BankConnections.Commands;
using MyMascada.Application.Features.BankConnections.DTOs;
using MyMascada.Application.Features.ImportReview.DTOs;
using MyMascada.Domain.Entities;
using MyMascada.Domain.Enums;
using MyMascada.Infrastructure.Services.BankIntegration;
using MyMascada.Infrastructure.Services.BankIntegration.Providers;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace MyMascada.Tests.Unit.Services;

/// <summary>
/// A bank feed writes transactions into an account, so the connection owner needs write access
/// (account owner or accepted Manager share) when queueing, when the worker starts, and again,
/// under a lock, in the transaction that saves the imported rows.
/// </summary>
public sealed class BankSyncWriteAccessTests
{
    private readonly Guid _userId = Guid.NewGuid();
    private readonly IBankConnectionRepository _connections = Substitute.For<IBankConnectionRepository>();
    private readonly IAccountAccessService _access = Substitute.For<IAccountAccessService>();
    private readonly IBankSyncJobService _jobs = Substitute.For<IBankSyncJobService>();
    private readonly IBankProviderFactory _providers = Substitute.For<IBankProviderFactory>();
    private readonly IBankProvider _provider = Substitute.For<IBankProvider>();
    private readonly IBankSyncLogRepository _syncLogs = Substitute.For<IBankSyncLogRepository>();
    private readonly IImportAnalysisService _analysis = Substitute.For<IImportAnalysisService>();
    private readonly ITransactionRepository _transactions = Substitute.For<ITransactionRepository>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly IUnitOfWorkTransaction _dbTransaction = Substitute.For<IUnitOfWorkTransaction>();
    private readonly BankConnection _connection;

    public BankSyncWriteAccessTests()
    {
        _connection = new BankConnection
        {
            Id = 7, UserId = _userId, AccountId = 42, ProviderId = "akahu", IsActive = true,
            Account = new Account { Id = 42, UserId = Guid.NewGuid(), Name = "Shared", Currency = "NZD" }
        };
        _connections.GetByIdAsync(7, Arg.Any<CancellationToken>()).Returns(_connection);
        _connections.GetCurrentByIdAsync(7, Arg.Any<CancellationToken>()).Returns(_connection);
        _jobs.EnqueueConnectionSync(_userId, 7).Returns(new BankSyncJobAcceptedDto { JobId = "job", Scope = "connection" });

        _syncLogs.AddAsync(Arg.Any<BankSyncLog>(), Arg.Any<CancellationToken>())
            .Returns(call => call.Arg<BankSyncLog>());
        _unitOfWork.BeginTransactionAsync(Arg.Any<CancellationToken>()).Returns(_dbTransaction);
        _transactions.AddAsync(Arg.Any<Transaction>()).Returns(call => call.Arg<Transaction>());

        // One new transaction from the bank that duplicate detection treats as clean.
        _providers.GetProvider("akahu").Returns(_provider);
        _provider.FetchTransactionsAsync(Arg.Any<BankConnectionConfig>(), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(BankTransactionFetchResult.Success(new[]
            {
                new BankTransactionDto { ExternalId = "trans_1", Amount = -12.5m, Description = "Coffee", Date = DateTime.UtcNow.Date }
            }));
        _analysis.AnalyzeImportAsync(Arg.Any<AnalyzeImportRequest>()).Returns(new ImportAnalysisResult
        {
            AccountId = 42,
            ReviewItems = new[]
            {
                new ImportReviewItemDto
                {
                    Id = "1",
                    ImportCandidate = new ImportCandidateDto
                    {
                        Amount = -12.5m, Date = DateTime.UtcNow.Date, Description = "Coffee",
                        ExternalReferenceId = "trans_1", Type = TransactionType.Expense
                    }
                }
            }
        });
    }

    private BankSyncService BuildService() => new(_providers, _connections, _syncLogs,
        Substitute.For<ISettingsEncryptionService>(), _analysis, _transactions,
        Substitute.For<IBankCategoryMappingService>(), _access, _unitOfWork, Options.Create(new AkahuOptions()),
        Substitute.For<IApplicationLogger<BankSyncService>>());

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

        var result = await BuildService().SyncAccountAsync(7, BankSyncType.Manual);

        result.IsSuccess.Should().BeFalse();
        _providers.DidNotReceiveWithAnyArgs().GetProvider(default!);
        await _transactions.DidNotReceiveWithAnyArgs().SaveChangesAsync(default(CancellationToken));
        await _syncLogs.Received(1).SaveOutcomeAsync(
            Arg.Is<BankSyncLog>(log => log.Status == BankSyncStatus.Failed), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WorkerSavesNothingWhenWriteAccessIsRevokedDuringTheProviderCall()
    {
        // Allowed when the sync starts; the share is revoked before the locked check at save time.
        _access.CanModifyAccountAsync(_userId, 42).Returns(true);
        _access.LockWriteAccessAsync(_userId, 42, Arg.Any<CancellationToken>()).Returns(false);

        var result = await BuildService().SyncAccountAsync(7, BankSyncType.Manual);

        result.IsSuccess.Should().BeFalse();
        await _transactions.DidNotReceiveWithAnyArgs().AddAsync(default!);
        await _transactions.DidNotReceiveWithAnyArgs().SaveChangesAsync(default(CancellationToken));
        await _dbTransaction.DidNotReceiveWithAnyArgs().CommitAsync(default);
        await _syncLogs.Received(1).SaveOutcomeAsync(
            Arg.Is<BankSyncLog>(log => log.Status == BankSyncStatus.Failed), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task WorkerSavesTheImportInsideTheLockedTransaction()
    {
        _access.CanModifyAccountAsync(_userId, 42).Returns(true);
        _access.LockWriteAccessAsync(_userId, 42, Arg.Any<CancellationToken>()).Returns(true);

        var result = await BuildService().SyncAccountAsync(7, BankSyncType.Manual);

        result.IsSuccess.Should().BeTrue();
        result.TransactionsImported.Should().Be(1);
        Received.InOrder(() =>
        {
            _unitOfWork.BeginTransactionAsync(Arg.Any<CancellationToken>());
            _access.LockWriteAccessAsync(_userId, 42, Arg.Any<CancellationToken>());
            _transactions.SaveChangesAsync(Arg.Any<CancellationToken>());
            _dbTransaction.CommitAsync(Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task WorkerWritesOnlyTheSyncStatusColumnsOfTheConnection()
    {
        // A migration may change the external account and settings while a sync runs; the sync
        // must not write back the copy it loaded.
        _access.CanModifyAccountAsync(_userId, 42).Returns(true);
        _access.LockWriteAccessAsync(_userId, 42, Arg.Any<CancellationToken>()).Returns(true);

        await BuildService().SyncAccountAsync(7, BankSyncType.Manual);

        await _connections.Received(1).UpdateSyncStatusAsync(7, Arg.Is<DateTime?>(at => at.HasValue), null, Arg.Any<CancellationToken>());
        await _connections.DidNotReceiveWithAnyArgs().UpdateAsync(default!, default);
        await _connections.DidNotReceiveWithAnyArgs().GetByIdAsync(default, default);
    }

    [Fact]
    public async Task AFailedSaveDiscardsTheStagedTransactionsBeforeRecordingTheFailure()
    {
        _access.CanModifyAccountAsync(_userId, 42).Returns(true);
        _access.LockWriteAccessAsync(_userId, 42, Arg.Any<CancellationToken>()).Returns(true);
        _transactions.SaveChangesAsync(Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("db down"));

        var result = await BuildService().SyncAccountAsync(7, BankSyncType.Manual);

        result.IsSuccess.Should().BeFalse();
        await _dbTransaction.DidNotReceiveWithAnyArgs().CommitAsync(default);
        Received.InOrder(() =>
        {
            _unitOfWork.DiscardPendingChanges();
            _syncLogs.SaveOutcomeAsync(Arg.Is<BankSyncLog>(log => log.Status == BankSyncStatus.Failed), Arg.Any<CancellationToken>());
        });
    }

    [Fact]
    public async Task ARowLeftStagedByAFailedInsertIsDiscardedBeforeAnyLaterSave()
    {
        // AddAsync saves each row; if one insert fails it is skipped but stays staged in EF.
        _access.CanModifyAccountAsync(_userId, 42).Returns(true);
        _access.LockWriteAccessAsync(_userId, 42, Arg.Any<CancellationToken>()).Returns(true);
        _transactions.AddAsync(Arg.Any<Transaction>()).ThrowsAsync(new TimeoutException("insert timed out"));

        var result = await BuildService().SyncAccountAsync(7, BankSyncType.Manual);

        result.TransactionsImported.Should().Be(0);
        Received.InOrder(() =>
        {
            _dbTransaction.CommitAsync(Arg.Any<CancellationToken>());
            _unitOfWork.DiscardPendingChanges();
            _syncLogs.SaveOutcomeAsync(Arg.Any<BankSyncLog>(), Arg.Any<CancellationToken>());
        });
        await _syncLogs.DidNotReceiveWithAnyArgs().UpdateAsync(default!, default);
    }

    [Fact]
    public async Task ProviderDeletesRunOnlyWhileTheOwnerCanWrite()
    {
        _access.LockWriteAccessAsync(_userId, 42, Arg.Any<CancellationToken>()).Returns(false);

        var deleted = await BuildService().DeleteProviderTransactionsAsync(7, new[] { "trans_1" });

        deleted.Should().BeNull();
        await _transactions.DidNotReceiveWithAnyArgs().DeleteByExternalIdsAsync(default, default!, default);
        await _dbTransaction.DidNotReceiveWithAnyArgs().CommitAsync(default);
    }

    [Fact]
    public async Task ProviderDeletesAreScopedToTheConnectionsAccount()
    {
        _access.LockWriteAccessAsync(_userId, 42, Arg.Any<CancellationToken>()).Returns(true);
        _transactions.DeleteByExternalIdsAsync(42, Arg.Any<IEnumerable<string>>(), Arg.Any<CancellationToken>()).Returns(1);

        var deleted = await BuildService().DeleteProviderTransactionsAsync(7, new[] { "trans_1" });

        deleted.Should().Be(1);
        await _dbTransaction.Received(1).CommitAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task ACancelledSyncStillRecordsItsFailure()
    {
        using var cancellation = new CancellationTokenSource();
        _access.CanModifyAccountAsync(_userId, 42).Returns(true);
        _provider.FetchTransactionsAsync(Arg.Any<BankConnectionConfig>(), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns<Task<BankTransactionFetchResult>>(_ =>
            {
                cancellation.Cancel();
                throw new OperationCanceledException(cancellation.Token);
            });

        var result = await BuildService().SyncAccountAsync(7, BankSyncType.Manual, cancellation.Token);

        result.IsSuccess.Should().BeFalse();
        await _syncLogs.Received(1).SaveOutcomeAsync(
            Arg.Is<BankSyncLog>(log => log.Status == BankSyncStatus.Failed), CancellationToken.None);
        await _connections.Received(1).UpdateSyncStatusAsync(7, null, Arg.Any<string>(), CancellationToken.None);
    }
}
