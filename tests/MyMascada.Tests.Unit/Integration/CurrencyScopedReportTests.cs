using Microsoft.EntityFrameworkCore;
using MyMascada.Application.Features.Goals.Commands;
using MyMascada.Application.Features.Goals.Queries;
using MyMascada.Application.Features.Reports.Queries;
using MyMascada.Application.Features.UpcomingBills.Services;
using MyMascada.Domain.Entities;
using MyMascada.Domain.Enums;
using MyMascada.Infrastructure.Data;
using MyMascada.Infrastructure.Repositories;
using MyMascada.Infrastructure.Services;

namespace MyMascada.Tests.Unit.Integration;

public sealed class CurrencyScopedReportTests : IDisposable
{
    private readonly Guid _actorId = Guid.NewGuid();
    private readonly Guid _otherUserId = Guid.NewGuid();
    private readonly ApplicationDbContext _database = new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    [Fact]
    public async Task MonthlyAndCategoryReports_UseOnlyMatchingOwnedAndAcceptedSharedAccounts()
    {
        var date = new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc);
        SeedAccounts();
        _database.Categories.AddRange(
            new Category { Id = 101, Name = "Food", UserId = _actorId },
            new Category { Id = 102, Name = "Travel", UserId = _actorId });
        _database.Transactions.AddRange(
            Entry(1, -20m, date, 101),
            Entry(3, -30m, date, 102),
            Entry(3, 100m, date),
            Entry(2, -200m, date, 101),
            Entry(4, -400m, date, 101),
            Entry(5, -500m, date, 101),
            Entry(1, -600m, date, 101, excluded: true),
            Entry(1, -700m, date, 101, status: TransactionStatus.Cancelled),
            Entry(1, -800m, date, 101, type: TransactionType.TransferComponent),
            Entry(1, -900m, date, 101, transferId: Guid.NewGuid()));
        await _database.SaveChangesAsync();
        var transactions = CreateTransactionRepository();

        var summary = await new GetMonthlySummaryQueryHandler(transactions).Handle(new GetMonthlySummaryQuery
        {
            UserId = _actorId, Year = date.Year, Month = date.Month, Currency = "NZD"
        }, CancellationToken.None);
        var trends = await new GetCategoryTrendsQueryHandler(transactions).Handle(new GetCategoryTrendsQuery
        {
            UserId = _actorId, StartDate = date, EndDate = date, Currency = "NZD", Limit = 1
        }, CancellationToken.None);

        summary.TotalExpenses.Should().Be(50m);
        summary.TotalIncome.Should().Be(100m);
        summary.TransactionCount.Should().Be(3);
        trends.Categories.Should().ContainSingle().Which.TotalSpent.Should().Be(30m);
        trends.TotalSpending.Should().Be(50m);
        trends.PeriodSummaries.Should().ContainSingle().Which.TotalSpent.Should().Be(50m);
    }

    [Fact]
    public async Task UpcomingBills_ComputeEstimatesWithinCurrencyForTheSameMerchant()
    {
        SeedAccounts();
        var today = DateTime.UtcNow.Date;
        _database.Transactions.AddRange(
            Entry(1, -20m, today.AddDays(-27)),
            Entry(3, -20m, today.AddDays(-57)),
            Entry(2, -40m, today.AddDays(-27)),
            Entry(2, -40m, today.AddDays(-57)),
            Entry(4, -60m, today.AddDays(-27)),
            Entry(4, -60m, today.AddDays(-57)));
        await _database.SaveChangesAsync();
        var service = new RecurringPatternService(CreateTransactionRepository());

        var nzd = await service.GetUpcomingBillsAsync(_actorId, currency: "NZD");
        var usd = await service.GetUpcomingBillsAsync(_actorId, currency: "USD");

        nzd.Bills.Should().ContainSingle().Which.ExpectedAmount.Should().Be(20m);
        usd.Bills.Should().ContainSingle().Which.ExpectedAmount.Should().Be(40m);
    }

    [Fact]
    public async Task GoalProgress_HidesUnavailableLinkedAccountAndKeepsAccessibleCurrency()
    {
        SeedAccounts();
        _database.Goals.AddRange(
            new Goal { Id = 1, Name = "Allowed", LinkedAccountId = 3, TargetAmount = 200m, UserId = _actorId },
            new Goal { Id = 2, Name = "Unavailable", LinkedAccountId = 4, TargetAmount = 200m, UserId = _actorId });
        await _database.SaveChangesAsync();
        var handler = new GetGoalQueryHandler(new GoalRepository(_database), CreateTransactionRepository());

        var allowed = await handler.Handle(
            new GetGoalQuery { UserId = _actorId, GoalId = 1 }, CancellationToken.None);
        var unavailable = await handler.Handle(
            new GetGoalQuery { UserId = _actorId, GoalId = 2 }, CancellationToken.None);

        allowed!.ProgressAvailable.Should().BeTrue();
        allowed.LinkedAccountCurrency.Should().Be("NZD");
        allowed.CurrentAmount.Should().Be(100m);
        unavailable!.ProgressAvailable.Should().BeFalse();
        unavailable.LinkedAccountCurrency.Should().BeNull();
        unavailable.LinkedAccountName.Should().BeNull();
        unavailable.LinkedAccountId.Should().BeNull();
    }

    [Fact]
    public async Task UpdatingLinkedGoalTarget_RequiresMatchingCurrencyAndPreservesAccountBalance()
    {
        SeedAccounts();
        _database.Goals.Add(new Goal
        {
            Id = 1, Name = "Savings", LinkedAccountId = 3, TargetAmount = 200m, UserId = _actorId
        });
        await _database.SaveChangesAsync();
        var access = new AccountAccessService(_database);
        var handler = new UpdateGoalCommandHandler(
            new GoalRepository(_database), new AccountRepository(_database, access), CreateTransactionRepository());

        var command = new UpdateGoalCommand
        {
            UserId = _actorId, GoalId = 1, ExpectedTargetCurrency = "USD", TargetAmount = 400m
        };

        await FluentActions.Awaiting(() => handler.Handle(command, CancellationToken.None))
            .Should().ThrowAsync<InvalidOperationException>();
        (await _database.Goals.SingleAsync()).TargetAmount.Should().Be(200m);

        command.ExpectedTargetCurrency = "NZD";
        var updated = await handler.Handle(command, CancellationToken.None);

        updated.TargetAmount.Should().Be(400m);
        updated.CurrentAmount.Should().Be(100m);
        (await _database.Accounts.SingleAsync(account => account.Id == 3)).CurrentBalance.Should().Be(100m);
    }

    private void SeedAccounts()
    {
        _database.Accounts.AddRange(
            new Account { Id = 1, Name = "NZD", Currency = "nzd", UserId = _actorId },
            new Account { Id = 2, Name = "USD", Currency = "USD", UserId = _actorId },
            new Account { Id = 3, Name = "Accepted share", Currency = "NZD", UserId = _otherUserId, CurrentBalance = 100m },
            new Account { Id = 4, Name = "Revoked share", Currency = "NZD", UserId = _otherUserId, CurrentBalance = 900m },
            new Account { Id = 5, Name = "Other account", Currency = "NZD", UserId = _otherUserId });
        _database.AccountShares.AddRange(
            Share(3, AccountShareStatus.Accepted),
            Share(4, AccountShareStatus.Revoked));
    }

    private AccountShare Share(int accountId, AccountShareStatus status) => new()
    {
        AccountId = accountId,
        SharedByUserId = _otherUserId,
        SharedWithUserId = _actorId,
        Status = status,
        Role = AccountShareRole.Viewer
    };

    private static Transaction Entry(
        int accountId, decimal amount, DateTime date, int? categoryId = null, bool excluded = false,
        TransactionStatus status = TransactionStatus.Cleared, TransactionType type = TransactionType.Expense,
        Guid? transferId = null) => new()
    {
        AccountId = accountId,
        Amount = amount,
        TransactionDate = date,
        CategoryId = categoryId,
        Description = "Example subscription",
        IsExcluded = excluded,
        Status = status,
        Type = type,
        TransferId = transferId
    };

    private TransactionRepository CreateTransactionRepository()
    {
        var access = new AccountAccessService(_database);
        return new TransactionRepository(_database, new TransactionQueryService(_database, access), access);
    }

    public void Dispose() => _database.Dispose();
}
