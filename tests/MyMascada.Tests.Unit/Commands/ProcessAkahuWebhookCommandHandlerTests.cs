using MyMascada.Application.BackgroundJobs;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.BankConnections.Commands;
using MyMascada.Application.Features.BankConnections.DTOs;
using MyMascada.Domain.Entities;

namespace MyMascada.Tests.Unit.Commands;

public class ProcessAkahuWebhookCommandHandlerTests
{
    [Fact]
    public async Task Handle_AccountMigrateEvent_EnqueuesJobInsteadOfRunningInline()
    {
        // Regression: previously the handler called _mediator.Send for MigrateAkahuConnectionCommand
        // and awaited it. That blocked the webhook response until Akahu's API calls and DB remap
        // completed, risking webhook timeouts. The handler must hand off to Hangfire.
        var bankConnectionRepository = Substitute.For<IBankConnectionRepository>();
        var bankSyncService = Substitute.For<IBankSyncService>();
        var credentialRepository = Substitute.For<IAkahuUserCredentialRepository>();
        var transactionRepository = Substitute.For<ITransactionRepository>();
        var subscriptionRepository = Substitute.For<IAkahuWebhookSubscriptionRepository>();
        var migrationJobService = Substitute.For<IAkahuMigrationJobService>();
        var logger = Substitute.For<IApplicationLogger<ProcessAkahuWebhookCommandHandler>>();

        var userId = Guid.NewGuid();
        var connection = new BankConnection
        {
            Id = 42,
            UserId = userId,
            ProviderId = "akahu",
            ExternalAccountId = "acc_OLD",
            IsActive = true
        };
        bankConnectionRepository.GetByExternalAccountIdAsync("acc_OLD", "akahu", Arg.Any<CancellationToken>())
            .Returns(connection);

        migrationJobService.EnqueueMigration(userId, 42).Returns("job-123");

        var handler = new ProcessAkahuWebhookCommandHandler(
            bankConnectionRepository,
            bankSyncService,
            credentialRepository,
            transactionRepository,
            subscriptionRepository,
            migrationJobService,
            logger);

        var payload = new AkahuWebhookPayload
        {
            WebhookType = AkahuWebhookTypes.Account,
            WebhookCode = AkahuWebhookCodes.Migrate,
            PreviousItemId = "acc_OLD",
            ItemId = "acc_NEW"
        };

        await handler.Handle(new ProcessAkahuWebhookCommand(payload), CancellationToken.None);

        migrationJobService.Received(1).EnqueueMigration(userId, 42);
    }

    private readonly Guid _ownerId = Guid.NewGuid();
    private readonly IBankConnectionRepository _connections = Substitute.For<IBankConnectionRepository>();
    private readonly IBankSyncService _sync = Substitute.For<IBankSyncService>();

    private ProcessAkahuWebhookCommandHandler BuildDeleteHandler() => new(
        _connections,
        _sync,
        Substitute.For<IAkahuUserCredentialRepository>(),
        Substitute.For<ITransactionRepository>(),
        Substitute.For<IAkahuWebhookSubscriptionRepository>(),
        Substitute.For<IAkahuMigrationJobService>(),
        Substitute.For<IApplicationLogger<ProcessAkahuWebhookCommandHandler>>());

    private static AkahuWebhookPayload DeletePayload(string? itemId, string? state) => new()
    {
        WebhookType = AkahuWebhookTypes.Transaction,
        WebhookCode = AkahuWebhookCodes.Delete,
        ItemId = itemId,
        State = state,
        RemovedTransactions = new[] { "trans_1", "trans_2" }
    };

    private static BankConnection Link(int id, Guid userId, int accountId, string externalAccountId) =>
        new() { Id = id, UserId = userId, AccountId = accountId, ProviderId = "akahu", ExternalAccountId = externalAccountId };

    [Fact]
    public async Task TransactionDelete_GoesThroughTheSubscribersLinkedConnection()
    {
        _connections.GetByUserIdAsync(_ownerId, Arg.Any<CancellationToken>())
            .Returns(new[] { Link(7, _ownerId, 42, "acc_1"), Link(9, _ownerId, 44, "acc_other") });

        await BuildDeleteHandler().Handle(
            new ProcessAkahuWebhookCommand(DeletePayload("acc_1", _ownerId.ToString("N"))), CancellationToken.None);

        await _sync.Received(1).DeleteProviderTransactionsAsync(
            7, Arg.Is<IReadOnlyCollection<string>>(ids => ids.SequenceEqual(new[] { "trans_1", "trans_2" })), Arg.Any<CancellationToken>());
        await _sync.DidNotReceive().DeleteProviderTransactionsAsync(9, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransactionDelete_NeverTouchesAnotherUsersLinkOfTheSameAkahuAccount()
    {
        var otherUser = Guid.NewGuid();
        _connections.GetByUserIdAsync(otherUser, Arg.Any<CancellationToken>())
            .Returns(new[] { Link(8, otherUser, 43, "acc_1") });

        await BuildDeleteHandler().Handle(
            new ProcessAkahuWebhookCommand(DeletePayload("acc_1", otherUser.ToString("N"))), CancellationToken.None);

        await _sync.Received(1).DeleteProviderTransactionsAsync(8, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
        await _sync.DidNotReceive().DeleteProviderTransactionsAsync(7, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
        await _connections.DidNotReceiveWithAnyArgs().GetAllByExternalAccountIdAsync(default!, default!, default);
    }

    [Fact]
    public async Task TransactionDelete_ForANotYetMigratedAccountUsesTheSubscribersAkahuConnections()
    {
        // Akahu can name the new official account before the migration job has stored it.
        _connections.GetByUserIdAsync(_ownerId, Arg.Any<CancellationToken>())
            .Returns(new[] { Link(7, _ownerId, 42, "acc_CLASSIC") });

        await BuildDeleteHandler().Handle(
            new ProcessAkahuWebhookCommand(DeletePayload("acc_OFFICIAL", _ownerId.ToString("N"))), CancellationToken.None);

        await _sync.Received(1).DeleteProviderTransactionsAsync(7, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransactionDelete_WithoutStateUsesTheLinksOfThatAkahuAccount()
    {
        _connections.GetAllByExternalAccountIdAsync("acc_1", "akahu", Arg.Any<CancellationToken>())
            .Returns(new[] { Link(7, _ownerId, 42, "acc_1") });

        await BuildDeleteHandler().Handle(new ProcessAkahuWebhookCommand(DeletePayload("acc_1", null)), CancellationToken.None);

        await _sync.Received(1).DeleteProviderTransactionsAsync(7, Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TransactionDelete_WithNeitherStateNorAccountDeletesNothing()
    {
        await BuildDeleteHandler().Handle(new ProcessAkahuWebhookCommand(DeletePayload(null, null)), CancellationToken.None);

        await _sync.DidNotReceiveWithAnyArgs().DeleteProviderTransactionsAsync(default, default!, default);
    }

    private ProcessAkahuWebhookCommand UpdateFor(string itemId)
    {
        _connections.GetByExternalAccountIdAsync(itemId, "akahu", Arg.Any<CancellationToken>())
            .Returns(Link(7, _ownerId, 42, itemId));
        return new ProcessAkahuWebhookCommand(new AkahuWebhookPayload
        {
            WebhookType = AkahuWebhookTypes.Transaction,
            WebhookCode = AkahuWebhookCodes.DefaultUpdate,
            ItemId = itemId
        });
    }

    [Fact]
    public async Task TransactionUpdate_SyncInterruptedByShutdown_SurfacesTheCancellation()
    {
        using var shutdown = new CancellationTokenSource();
        shutdown.Cancel();
        _sync.SyncAccountAsync(7, Arg.Any<MyMascada.Domain.Enums.BankSyncType>(), Arg.Any<CancellationToken>())
            .Returns(BankSyncResult.Failure(7, 1, "Sync failed: The operation was canceled.", DateTime.UtcNow));

        var act = () => BuildDeleteHandler().Handle(UpdateFor("acc_1"), shutdown.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task TransactionUpdate_SyncThatCommittedBeforeShutdown_IsAcknowledged()
    {
        using var shutdown = new CancellationTokenSource();
        shutdown.Cancel();
        _sync.SyncAccountAsync(7, Arg.Any<MyMascada.Domain.Enums.BankSyncType>(), Arg.Any<CancellationToken>())
            .Returns(BankSyncResult.Success(7, 1, 1, 1, 0, DateTime.UtcNow, new List<int> { 5 }));

        var act = () => BuildDeleteHandler().Handle(UpdateFor("acc_1"), shutdown.Token);

        await act.Should().NotThrowAsync();
    }

    [Fact]
    public async Task TransactionUpdate_SyncThatFailedForAnotherReason_IsAcknowledged()
    {
        _sync.SyncAccountAsync(7, Arg.Any<MyMascada.Domain.Enums.BankSyncType>(), Arg.Any<CancellationToken>())
            .Returns(BankSyncResult.Failure(7, 1, "provider error", DateTime.UtcNow));

        var act = () => BuildDeleteHandler().Handle(UpdateFor("acc_1"), CancellationToken.None);

        await act.Should().NotThrowAsync();
    }
}
