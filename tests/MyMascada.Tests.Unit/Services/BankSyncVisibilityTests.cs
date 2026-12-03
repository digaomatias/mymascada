using FluentAssertions;
using Microsoft.Extensions.Options;
using MyMascada.Application.Common.Interfaces;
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
/// A sync records which bank transactions it skipped as already present (and what they matched),
/// and the balance the bank reports, so an agent can explain a gap between bank and ledger. Neither
/// may change what the sync imports or the account's stored balance.
/// </summary>
public sealed class BankSyncVisibilityTests
{
    private readonly Guid _userId = Guid.NewGuid();
    private readonly IBankConnectionRepository _connections = Substitute.For<IBankConnectionRepository>();
    private readonly IAccountAccessService _access = Substitute.For<IAccountAccessService>();
    private readonly IBankProviderFactory _providers = Substitute.For<IBankProviderFactory>();
    private readonly IBankProvider _provider = Substitute.For<IBankProvider>();
    private readonly IBankSyncLogRepository _syncLogs = Substitute.For<IBankSyncLogRepository>();
    private readonly IImportAnalysisService _analysis = Substitute.For<IImportAnalysisService>();
    private readonly ITransactionRepository _transactions = Substitute.For<ITransactionRepository>();
    private readonly IUnitOfWork _unitOfWork = Substitute.For<IUnitOfWork>();
    private readonly BankConnection _connection;
    private readonly List<BankSyncLog> _savedOutcomes = new();

    public BankSyncVisibilityTests()
    {
        _connection = new BankConnection
        {
            Id = 7, UserId = _userId, AccountId = 42, ProviderId = "akahu", IsActive = true, ExternalAccountId = "acc_1",
            Account = new Account { Id = 42, UserId = _userId, Name = "Everyday", Currency = "NZD", CurrentBalance = 100m }
        };
        _connections.GetCurrentByIdAsync(7, Arg.Any<CancellationToken>()).Returns(_connection);
        _access.CanModifyAccountAsync(_userId, 42).Returns(true);
        _access.LockWriteAccessAsync(_userId, 42, Arg.Any<CancellationToken>()).Returns(true);
        _syncLogs.AddAsync(Arg.Any<BankSyncLog>(), Arg.Any<CancellationToken>()).Returns(call => call.Arg<BankSyncLog>());
        _syncLogs.SaveOutcomeAsync(Arg.Do<BankSyncLog>(log => _savedOutcomes.Add(log)), Arg.Any<CancellationToken>());
        _unitOfWork.BeginTransactionAsync(Arg.Any<CancellationToken>()).Returns(Substitute.For<IUnitOfWorkTransaction>());
        _transactions.AddAsync(Arg.Any<Transaction>()).Returns(call => call.Arg<Transaction>());
        _providers.GetProvider("akahu").Returns(_provider);
        _provider.FetchTransactionsAsync(Arg.Any<BankConnectionConfig>(), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(BankTransactionFetchResult.Success(new[]
            {
                new BankTransactionDto { ExternalId = "trans_1", Amount = -12.5m, Description = "Coffee", Date = DateTime.UtcNow.Date }
            }));
    }

    private BankSyncService BuildService() => new(_providers, _connections, _syncLogs,
        Substitute.For<ISettingsEncryptionService>(), _analysis, _transactions,
        Substitute.For<IBankCategoryMappingService>(), _access, _unitOfWork, Options.Create(new AkahuOptions()),
        Substitute.For<IApplicationLogger<BankSyncService>>());

    private static ImportReviewItemDto Item(string description, decimal amount, params ConflictInfoDto[] conflicts) => new()
    {
        Id = description,
        ImportCandidate = new ImportCandidateDto
        {
            Amount = amount, Date = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), Description = description,
            Type = amount > 0 ? TransactionType.Income : TransactionType.Expense
        },
        Conflicts = conflicts
    };

    private static ConflictInfoDto Conflict(ConflictType type, decimal confidence, int existingId) => new()
    {
        Type = type, ConfidenceScore = confidence,
        ConflictingTransaction = new ExistingTransactionDto { Id = existingId }
    };

    private void AnalysisReturns(params ImportReviewItemDto[] items) =>
        _analysis.AnalyzeImportAsync(Arg.Any<AnalyzeImportRequest>())
            .Returns(new ImportAnalysisResult { AccountId = 42, ReviewItems = items });

    private BankSyncSkipLog SavedSkipLog() =>
        BankSyncSkipLog.TryParse(_savedOutcomes.Single(log => log.Status == BankSyncStatus.Completed).Details)!;

    [Fact]
    public async Task SkippedRowsAreRecordedWithTheTransactionTheyMatchedAndImportsAreUnchanged()
    {
        AnalysisReturns(
            // A same-ID match is reported over an equally confident fuzzy one.
            Item("Coffee", -12.5m, Conflict(ConflictType.PotentialDuplicate, 1m, 700),
                Conflict(ConflictType.ExactDuplicate, 1m, 501)),
            // Of two fuzzy matches above the skip bar, the more confident one is reported.
            Item("PAK N SAVE", -80m, Conflict(ConflictType.PotentialDuplicate, 0.96m, 600),
                Conflict(ConflictType.PotentialDuplicate, 0.97m, 502), Conflict(ConflictType.PotentialDuplicate, 0.5m, 601)),
            // Below the skip bar, so it is imported and not logged.
            Item("Rent", -500m, Conflict(ConflictType.PotentialDuplicate, 0.9m, 503)));

        var result = await BuildService().SyncAccountAsync(7, BankSyncType.Manual);

        result.IsSuccess.Should().BeTrue();
        result.TransactionsImported.Should().Be(1);
        result.TransactionsSkipped.Should().Be(2);
        var log = SavedSkipLog();
        log.Skipped.Should().BeEquivalentTo(new[]
        {
            new SkippedBankTransaction(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), -12.5m, "Coffee", 501,
                BankSyncSkipLog.SameProviderId, 1m),
            new SkippedBankTransaction(new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc), -80m, "PAK N SAVE", 502,
                BankSyncSkipLog.LikelyDuplicate, 0.97m)
        }, options => options.WithStrictOrdering());
        await _transactions.Received(1).AddAsync(Arg.Is<Transaction>(t => t.Description == "Rent"));
    }

    [Fact]
    public async Task TheSkipLogIsCappedButTheSkipCountStaysTheTotal()
    {
        AnalysisReturns(Enumerable.Range(1, BankSyncSkipLog.MaxEntries + 20)
            .Select(i => Item(new string('x', 300) + i, -i, Conflict(ConflictType.ExactDuplicate, 1m, i)))
            .ToArray());

        var result = await BuildService().SyncAccountAsync(7, BankSyncType.Manual);

        result.TransactionsSkipped.Should().Be(BankSyncSkipLog.MaxEntries + 20);
        _savedOutcomes.Single(l => l.Status == BankSyncStatus.Completed).TransactionsSkipped.Should().Be(BankSyncSkipLog.MaxEntries + 20);
        var log = SavedSkipLog();
        log.Skipped.Should().HaveCount(BankSyncSkipLog.MaxEntries);
        log.Skipped.Should().OnlyContain(s => s.Description.Length == BankSyncSkipLog.MaxDescriptionLength);
    }

    [Fact]
    public async Task ASyncThatSkipsNothingStoresNoSkipLog()
    {
        AnalysisReturns(Item("Coffee", -12.5m));

        await BuildService().SyncAccountAsync(7, BankSyncType.Manual);

        _savedOutcomes.Single(l => l.Status == BankSyncStatus.Completed).Details.Should().BeNull();
    }

    [Fact]
    public async Task TheBankReportedBalanceIsStoredAfterTheImportWithoutTouchingTheAccount()
    {
        AnalysisReturns(Item("Coffee", -12.5m));
        _provider.SupportsBalanceFetch.Returns(true);
        var asOf = new DateTime(2026, 12, 3, 1, 2, 3, DateTimeKind.Unspecified);
        _provider.FetchBalanceAsync(Arg.Any<BankConnectionConfig>(), Arg.Any<CancellationToken>())
            .Returns(BankBalanceResult.Success(987.65m, 900m, "nzd", asOf));

        var result = await BuildService().SyncAccountAsync(7, BankSyncType.Manual);

        result.IsSuccess.Should().BeTrue();
        await _connections.Received(1).UpdateProviderBalanceAsync(7, "acc_1", 987.65m, 900m, "NZD",
            Arg.Is<DateTime?>(d => d == DateTime.SpecifyKind(asOf, DateTimeKind.Utc) && d!.Value.Kind == DateTimeKind.Utc),
            Arg.Is<DateTime>(d => d.Kind == DateTimeKind.Utc), Arg.Any<CancellationToken>());
        Received.InOrder(() =>
        {
            _transactions.SaveChangesAsync(Arg.Any<CancellationToken>());
            _connections.UpdateProviderBalanceAsync(Arg.Any<int>(), Arg.Any<string?>(), Arg.Any<decimal>(), Arg.Any<decimal?>(), Arg.Any<string>(),
                Arg.Any<DateTime?>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>());
        });
        _connection.Account.CurrentBalance.Should().Be(100m);
        await _connections.DidNotReceiveWithAnyArgs().UpdateAsync(default!, default);
    }

    [Fact]
    public async Task TheBalanceIsAlsoRecordedWhenTheBankSentNoTransactions()
    {
        _provider.FetchTransactionsAsync(Arg.Any<BankConnectionConfig>(), Arg.Any<DateTime>(), Arg.Any<DateTime>(), Arg.Any<CancellationToken>())
            .Returns(BankTransactionFetchResult.Success(Array.Empty<BankTransactionDto>()));
        _provider.SupportsBalanceFetch.Returns(true);
        _provider.FetchBalanceAsync(Arg.Any<BankConnectionConfig>(), Arg.Any<CancellationToken>())
            .Returns(BankBalanceResult.Success(10m, null, "NZD", null));

        (await BuildService().SyncAccountAsync(7, BankSyncType.Manual)).IsSuccess.Should().BeTrue();

        // The provider did not say when it refreshed the balance, so no as-of time is invented.
        await _connections.Received(1).UpdateProviderBalanceAsync(7, "acc_1", 10m, null, "NZD",
            null, Arg.Is<DateTime>(d => d.Kind == DateTimeKind.Utc), Arg.Any<CancellationToken>());
    }

    public static TheoryData<string> BalanceFailures => new() { "throws", "fails", "badCurrency", "saveThrows" };

    [Theory]
    [MemberData(nameof(BalanceFailures))]
    public async Task ABalanceProblemNeverFailsTheSyncOrStoresABadFigure(string failure)
    {
        AnalysisReturns(Item("Coffee", -12.5m));
        _provider.SupportsBalanceFetch.Returns(true);
        var fetch = _provider.FetchBalanceAsync(Arg.Any<BankConnectionConfig>(), Arg.Any<CancellationToken>());
        switch (failure)
        {
            case "throws": fetch.ThrowsAsync(new HttpRequestException("down")); break;
            case "fails": fetch.Returns(BankBalanceResult.Failure("no balance")); break;
            case "badCurrency": fetch.Returns(BankBalanceResult.Success(5m, null, "DOLLARS", DateTime.UtcNow)); break;
            default:
                fetch.Returns(BankBalanceResult.Success(5m, null, "NZD", DateTime.UtcNow));
                _connections.UpdateProviderBalanceAsync(default, default, default, default, default!, default, default, default)
                    .ReturnsForAnyArgs(Task.FromException(new InvalidOperationException("db down")));
                break;
        }

        var result = await BuildService().SyncAccountAsync(7, BankSyncType.Manual);

        result.IsSuccess.Should().BeTrue();
        result.TransactionsImported.Should().Be(1);
        _savedOutcomes.Should().ContainSingle(l => l.Status == BankSyncStatus.Completed);
        if (failure != "saveThrows")
            await _connections.DidNotReceiveWithAnyArgs().UpdateProviderBalanceAsync(default, default, default, default, default!, default, default, default);
    }

    [Fact]
    public async Task ASlowBalanceFetchIsAbandonedSoTheSyncReleasesItsGate()
    {
        AnalysisReturns(Item("Coffee", -12.5m));
        _provider.SupportsBalanceFetch.Returns(true);
        _provider.FetchBalanceAsync(Arg.Any<BankConnectionConfig>(), Arg.Any<CancellationToken>())
            .Returns(async call =>
            {
                await Task.Delay(Timeout.Infinite, call.Arg<CancellationToken>());
                return (BankBalanceResult?)BankBalanceResult.Success(1m, null, "NZD", null);
            });
        var sync = new BankSyncService(_providers, _connections, _syncLogs,
            Substitute.For<ISettingsEncryptionService>(), _analysis, _transactions,
            Substitute.For<IBankCategoryMappingService>(), _access, _unitOfWork, Options.Create(new AkahuOptions()),
            Substitute.For<IApplicationLogger<BankSyncService>>()) { ProviderBalanceTimeout = TimeSpan.FromMilliseconds(50) };
        // The outer token only bounds the test: without the fetch's own timeout the sync would hold
        // the (process-wide) connection gate until it fired, and the elapsed check fails.
        using var testLimit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var result = await sync.SyncAccountAsync(7, BankSyncType.Manual, testLimit.Token);
        clock.Stop();

        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        result.IsSuccess.Should().BeTrue();
        result.TransactionsImported.Should().Be(1);
        await _connections.DidNotReceiveWithAnyArgs().UpdateProviderBalanceAsync(default, default, default, default, default!, default, default, default);
    }

    [Fact]
    public async Task ASkipLogTheDatabaseRejectsIsDroppedRatherThanFailingTheCommittedImport()
    {
        AnalysisReturns(
            Item("Coffee", -12.5m),
            Item("Rent", -400m, Conflict(ConflictType.ExactDuplicate, 1m, 501)));
        var attempts = new List<string?>();
        _syncLogs.SaveOutcomeAsync(Arg.Any<BankSyncLog>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var log = call.Arg<BankSyncLog>();
                attempts.Add(log.Details);
                return log.Details != null ? Task.FromException(new InvalidOperationException("jsonb")) : Task.CompletedTask;
            });

        var result = await BuildService().SyncAccountAsync(7, BankSyncType.Manual);

        result.IsSuccess.Should().BeTrue();
        result.TransactionsImported.Should().Be(1);
        result.TransactionsSkipped.Should().Be(1);
        attempts.Should().HaveCount(2);
        attempts[0].Should().NotBeNull();
        attempts[1].Should().BeNull();
    }

    [Fact]
    public void DescriptionsAreShortenedToTextPostgresJsonbAccepts()
    {
        BankSyncSkipLog.Shorten("Caf\0e\0").Should().Be("Cafe");
        BankSyncSkipLog.Shorten("lone \uD800 high").Should().Be("lone \uFFFD high");
        BankSyncSkipLog.Shorten("lone \uDC00 low").Should().Be("lone \uFFFD low");

        // A surrogate pair that straddles the cut is left out whole, never split.
        var straddling = new string('a', BankSyncSkipLog.MaxDescriptionLength - 1) + "\U0001F600" + "tail";
        BankSyncSkipLog.Shorten(straddling).Should().Be(new string('a', BankSyncSkipLog.MaxDescriptionLength - 1));
        var fitting = new string('a', BankSyncSkipLog.MaxDescriptionLength - 2) + "\U0001F600" + "tail";
        BankSyncSkipLog.Shorten(fitting).Should().Be(new string('a', BankSyncSkipLog.MaxDescriptionLength - 2) + "\U0001F600");

        BankSyncSkipLog.Shorten(null).Should().BeEmpty();
        var serialized = new BankSyncSkipLog(new[]
        {
            new SkippedBankTransaction(DateTime.UtcNow, -1m, BankSyncSkipLog.Shorten("x\0y"), null, BankSyncSkipLog.LikelyDuplicate, 0.97m)
        }).Serialize();
        serialized.Should().NotContain("\\u0000");
    }

    [Theory]
    [InlineData("{\"skipped\":[null]}")]
    [InlineData("{\"skipped\":[{\"date\":\"2026-12-01T00:00:00Z\",\"amount\":1,\"matchedTransactionId\":null,\"reason\":\"likelyDuplicate\",\"confidence\":1}]}")]
    [InlineData("{\"skipped\":[{\"date\":\"2026-12-01T00:00:00Z\",\"amount\":1,\"description\":\"x\",\"confidence\":1}]}")]
    [InlineData("{\"other\":1}")]
    [InlineData("[1,2]")]
    [InlineData("not json")]
    public void MalformedStoredSkipLogsAreTreatedAsAbsent(string details)
    {
        BankSyncSkipLog.TryParse(details).Should().BeNull();
    }

    [Fact]
    public async Task ASingleConnectionJobThatThrowsStillReportsTheConnection()
    {
        var tracker = new InMemoryBankSyncJobTracker();
        tracker.Register("job", _userId, "single", new[] { 7 });
        var sync = Substitute.For<IBankSyncService>();
        sync.SyncAccountAsync(7, BankSyncType.Manual, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("boom"));
        var jobs = new BankSyncJobService(Substitute.For<Hangfire.IBackgroundJobClient>(), sync,
            Substitute.For<MediatR.IMediator>(), Substitute.For<IApplicationLogger<BankSyncJobService>>(), tracker);

        await FluentActions.Awaiting(() => jobs.ProcessConnectionSyncJobAsync("job", 7, _userId))
            .Should().ThrowAsync<InvalidOperationException>();

        var status = tracker.GetStatus("job", _userId);
        status.Status.Should().Be("failed");
        status.Connections.Should().Equal(new BankSyncConnectionResultDto(7, null, false, 0, 0));
    }

    [Fact]
    public async Task AJobThatThrowsAfterTheSyncReturnedReportsWhatTheSyncCommitted()
    {
        var tracker = new InMemoryBankSyncJobTracker();
        tracker.Register("job", _userId, "single", new[] { 7 });
        var sync = Substitute.For<IBankSyncService>();
        sync.SyncAccountAsync(7, BankSyncType.Manual, Arg.Any<CancellationToken>())
            .Returns(BankSyncResult.Success(7, 31, 3, 2, 1, DateTime.UtcNow, new List<int> { 90, 91 }));
        var mediator = Substitute.For<MediatR.IMediator>();
        mediator.Publish(Arg.Any<MyMascada.Application.Events.TransactionsCreatedEvent>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("bus"));
        var jobs = new BankSyncJobService(Substitute.For<Hangfire.IBackgroundJobClient>(), sync,
            mediator, Substitute.For<IApplicationLogger<BankSyncJobService>>(), tracker);

        await FluentActions.Awaiting(() => jobs.ProcessConnectionSyncJobAsync("job", 7, _userId))
            .Should().ThrowAsync<InvalidOperationException>();

        tracker.GetStatus("job", _userId).Connections.Should().Equal(new BankSyncConnectionResultDto(7, 31, true, 2, 1));
    }

    [Fact]
    public async Task ASyncAllJobReportsWhatEachConnectionCommittedEvenIfPublishingFails()
    {
        var tracker = new InMemoryBankSyncJobTracker();
        tracker.Register("job", _userId, "all", new[] { 7, 8, 9 });
        var sync = Substitute.For<IBankSyncService>();
        sync.SyncAccountAsync(7, BankSyncType.Manual, Arg.Any<CancellationToken>())
            .Returns(BankSyncResult.Success(7, 31, 3, 2, 1, DateTime.UtcNow, new List<int> { 90, 91 }));
        sync.SyncAccountAsync(8, BankSyncType.Manual, Arg.Any<CancellationToken>()).ThrowsAsync(new InvalidOperationException("boom"));
        sync.SyncAccountAsync(9, BankSyncType.Manual, Arg.Any<CancellationToken>())
            .Returns(BankSyncResult.Success(9, 33, 0, 0, 0, DateTime.UtcNow));
        var mediator = Substitute.For<MediatR.IMediator>();
        mediator.Publish(Arg.Any<MyMascada.Application.Events.TransactionsCreatedEvent>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("bus"));
        var jobs = new BankSyncJobService(Substitute.For<Hangfire.IBackgroundJobClient>(), sync,
            mediator, Substitute.For<IApplicationLogger<BankSyncJobService>>(), tracker);

        await jobs.ProcessAllConnectionsSyncJobAsync("job", _userId, new[] { 7, 8, 9 });

        var status = tracker.GetStatus("job", _userId);
        status.Status.Should().Be("completed_with_errors");
        status.Connections.Should().Equal(
            new BankSyncConnectionResultDto(7, 31, true, 2, 1),
            new BankSyncConnectionResultDto(8, null, false, 0, 0),
            new BankSyncConnectionResultDto(9, 33, true, 0, 0));
    }

    [Fact]
    public async Task NoBalanceIsFetchedWhenWriteAccessWasLostDuringTheSync()
    {
        AnalysisReturns(Item("Coffee", -12.5m));
        _provider.SupportsBalanceFetch.Returns(true);
        _access.LockWriteAccessAsync(_userId, 42, Arg.Any<CancellationToken>()).Returns(false);

        (await BuildService().SyncAccountAsync(7, BankSyncType.Manual)).IsSuccess.Should().BeFalse();

        await _provider.DidNotReceiveWithAnyArgs().FetchBalanceAsync(default!, default);
    }

    [Fact]
    public void TheJobTrackerReportsEachConnectionsOutcome()
    {
        var tracker = new InMemoryBankSyncJobTracker();
        tracker.Register("job", _userId, "all", new[] { 7, 8 });
        tracker.RecordConnectionResult("job", BankSyncResult.Success(7, 31, 5, 2, 3, DateTime.UtcNow));
        tracker.RecordUnhandledConnectionFailure("job", 8, "boom");

        tracker.GetStatus("job", _userId).Connections.Should().Equal(
            new BankSyncConnectionResultDto(7, 31, true, 2, 3),
            new BankSyncConnectionResultDto(8, null, false, 0, 0));
    }
}
