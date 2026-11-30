using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Domain.Entities;
using MyMascada.Domain.Enums;
using MyMascada.Infrastructure.Data;
using MyMascada.Infrastructure.Repositories;
using NSubstitute;
using Xunit;

namespace MyMascada.Tests.Unit.Repositories;

/// <summary>
/// The bank import saves rows one by one and skips a row whose insert fails. EF keeps a failed
/// row staged, so without care the next row's save would try it again: that save fails too (and
/// every later valid row is lost) or, if the error was transient, writes a row the import skipped.
/// </summary>
public sealed class TransactionRepositoryFailedInsertTests
{
    [Fact]
    public async Task AFailedInsertIsNotRetriedByTheNextRowsSave()
    {
        var options = new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        const int takenId = 9_001;
        int accountId;
        await using (var seed = new ApplicationDbContext(options))
        {
            var account = new Account { Name = "Everyday", Currency = "NZD", UserId = Guid.NewGuid() };
            seed.Accounts.Add(account);
            await seed.SaveChangesAsync();
            accountId = account.Id;
            seed.Transactions.Add(new Transaction
            {
                Id = takenId, AccountId = accountId, Amount = -1, Description = "existing",
                TransactionDate = DateTime.UtcNow, Source = TransactionSource.BankApi
            });
            await seed.SaveChangesAsync();
        }

        await using var context = new ApplicationDbContext(options);
        var repository = new TransactionRepository(context, null!, Substitute.For<IAccountAccessService>());

        // The store already has this key, so the insert fails at save time.
        var failing = () => repository.AddAsync(new Transaction
        {
            Id = takenId, AccountId = accountId, Amount = -2, Description = "fails",
            TransactionDate = DateTime.UtcNow, ExternalId = "trans_bad", Source = TransactionSource.BankApi
        });
        await failing.Should().ThrowAsync<Exception>();

        var valid = await repository.AddAsync(new Transaction
        {
            AccountId = accountId, Amount = -3, Description = "valid",
            TransactionDate = DateTime.UtcNow, ExternalId = "trans_good", Source = TransactionSource.BankApi
        });

        valid.Id.Should().NotBe(takenId);
        context.ChangeTracker.Entries<Transaction>().Should().NotContain(e => e.State == EntityState.Added);
        await using var verify = new ApplicationDbContext(options);
        (await verify.Transactions.Select(t => t.Description).OrderBy(d => d).ToListAsync())
            .Should().Equal("existing", "valid");
    }
}
