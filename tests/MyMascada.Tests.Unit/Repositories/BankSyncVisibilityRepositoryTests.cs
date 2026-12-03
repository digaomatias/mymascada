using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.BankConnections.DTOs;
using MyMascada.Domain.Entities;
using MyMascada.Domain.Enums;
using MyMascada.Infrastructure.Data;
using MyMascada.Infrastructure.Repositories;
using MyMascada.Infrastructure.Services.BankIntegration.Providers;
using NSubstitute;
using Xunit;

namespace MyMascada.Tests.Unit.Repositories;

/// <summary>
/// The stored side of sync visibility: who may read a sync's skipped rows, that the provider
/// balance snapshot survives other connection updates, and how fresh Akahu says a balance is.
/// </summary>
public sealed class BankSyncVisibilityRepositoryTests
{
    private readonly ApplicationDbContext _database = new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _manager = Guid.NewGuid();

    private async Task<(int OwnLog, int ManagerLog)> SeedManagerFeedOnOwnersAccountAsync(AccountShareStatus shareStatus)
    {
        var account = new Account { UserId = _owner, Name = "Joint", Currency = "NZD" };
        _database.Accounts.Add(account);
        await _database.SaveChangesAsync();
        _database.AccountShares.Add(new AccountShare
        {
            AccountId = account.Id, SharedWithUserId = _manager, SharedByUserId = _owner,
            Role = AccountShareRole.Manager, Status = shareStatus
        });

        var managerFeed = new BankConnection { AccountId = account.Id, UserId = _manager, ProviderId = "akahu" };
        var ownAccount = new Account { UserId = _manager, Name = "Mine", Currency = "NZD" };
        _database.Accounts.Add(ownAccount);
        await _database.SaveChangesAsync();
        var ownFeed = new BankConnection { AccountId = ownAccount.Id, UserId = _manager, ProviderId = "akahu" };
        _database.BankConnections.AddRange(managerFeed, ownFeed);
        await _database.SaveChangesAsync();

        var managerLog = new BankSyncLog { BankConnectionId = managerFeed.Id, StartedAt = DateTime.UtcNow, Details = "{\"skipped\":[]}" };
        var ownLog = new BankSyncLog { BankConnectionId = ownFeed.Id, StartedAt = DateTime.UtcNow, Details = "{\"skipped\":[]}" };
        _database.BankSyncLogs.AddRange(managerLog, ownLog);
        await _database.SaveChangesAsync();
        return (ownLog.Id, managerLog.Id);
    }

    [Fact]
    public async Task AManagerSeesTheSkippedRowsOfTheirFeedWhileTheShareIsAccepted()
    {
        var (ownLog, managerLog) = await SeedManagerFeedOnOwnersAccountAsync(AccountShareStatus.Accepted);

        var details = await new BankSyncLogRepository(_database).GetDetailsForOwnerAsync(_manager, new[] { ownLog, managerLog });

        details.Keys.Should().BeEquivalentTo(new[] { ownLog, managerLog });
    }

    [Fact]
    public async Task ARevokedManagerNoLongerSeesWhichLedgerRowsTheirFeedMatched()
    {
        var (ownLog, managerLog) = await SeedManagerFeedOnOwnersAccountAsync(AccountShareStatus.Revoked);

        var details = await new BankSyncLogRepository(_database).GetDetailsForOwnerAsync(_manager, new[] { ownLog, managerLog });

        details.Keys.Should().Equal(ownLog);
        // The account owner does not own the Manager's feed, so its log stays hidden from them too.
        (await new BankSyncLogRepository(_database).GetDetailsForOwnerAsync(_owner, new[] { ownLog, managerLog }))
            .Should().BeEmpty();
    }

    [Fact]
    public async Task UpdatingAConnectionLoadedEarlierKeepsTheNewerBalanceSnapshot()
    {
        var account = new Account { UserId = _owner, Name = "Everyday", Currency = "NZD", CurrentBalance = 100m };
        _database.Accounts.Add(account);
        await _database.SaveChangesAsync();
        var connection = new BankConnection { AccountId = account.Id, UserId = _owner, ProviderId = "akahu", ExternalAccountId = "acc_old" };
        _database.BankConnections.Add(connection);
        await _database.SaveChangesAsync();
        _database.ChangeTracker.Clear();

        // A migration loaded the connection before a sync recorded the bank's balance...
        var stale = await _database.BankConnections.AsNoTracking().SingleAsync(c => c.Id == connection.Id);
        var fetchedAt = DateTime.UtcNow;
        var stored = await _database.BankConnections.SingleAsync(c => c.Id == connection.Id);
        stored.ProviderBalance = 512.34m;
        stored.ProviderAvailableBalance = 500m;
        stored.ProviderBalanceCurrency = "NZD";
        stored.ProviderBalanceAsOf = fetchedAt.AddMinutes(-5);
        stored.ProviderBalanceFetchedAt = fetchedAt;
        await _database.SaveChangesAsync();
        _database.ChangeTracker.Clear();

        // ...and then saves its own change from that older copy.
        stale.ExternalAccountId = "acc_new";
        await new BankConnectionRepository(_database).UpdateAsync(stale);
        _database.ChangeTracker.Clear();

        var reloaded = await _database.BankConnections.AsNoTracking().SingleAsync(c => c.Id == connection.Id);
        reloaded.ExternalAccountId.Should().Be("acc_new");
        reloaded.ProviderBalance.Should().Be(512.34m);
        reloaded.ProviderAvailableBalance.Should().Be(500m);
        reloaded.ProviderBalanceCurrency.Should().Be("NZD");
        reloaded.ProviderBalanceAsOf.Should().Be(fetchedAt.AddMinutes(-5));
        reloaded.ProviderBalanceFetchedAt.Should().Be(fetchedAt);
        (await _database.Accounts.AsNoTracking().SingleAsync(a => a.Id == account.Id)).CurrentBalance.Should().Be(100m);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AkahuBalancesCarryTheTimeAkahuLastRefreshedThem(bool akahuSaysWhen)
    {
        var refreshed = akahuSaysWhen ? ",\"refreshed\":{\"balance\":\"2026-12-02T21:15:00.000Z\",\"meta\":\"2026-12-02T20:00:00.000Z\"}" : "";
        var json = "{\"success\":true,\"item\":{\"_id\":\"acc_1\",\"name\":\"Everyday\",\"type\":\"CHECKING\","
                   + "\"balance\":{\"current\":1234.56,\"available\":1200,\"currency\":\"NZD\"}" + refreshed + "}}";
        var handler = new StubHandler(json);
        var client = new AkahuApiClient(new HttpClient(handler),
            Options.Create(new AkahuOptions { ApiBaseUrl = "https://api.akahu.io/v1/" }),
            Substitute.For<IApplicationLogger<AkahuApiClient>>());
        var credentials = Substitute.For<IAkahuUserCredentialRepository>();
        credentials.GetByUserIdAsync(_owner, Arg.Any<CancellationToken>())
            .Returns(new AkahuUserCredential { UserId = _owner, EncryptedAppToken = "app", EncryptedUserToken = "user" });
        var encryption = Substitute.For<ISettingsEncryptionService>();
        encryption.DecryptSettings<string>(Arg.Any<string>()).Returns("test-token");
        var provider = new AkahuBankProvider(client, credentials, encryption, Substitute.For<IApplicationLogger<AkahuBankProvider>>());

        var balance = await provider.FetchBalanceAsync(new BankConnectionConfig { UserId = _owner, ExternalAccountId = "acc_1" });

        handler.RequestedPath.Should().EndWith("/accounts/acc_1");
        balance!.IsSuccess.Should().BeTrue();
        balance.CurrentBalance.Should().Be(1234.56m);
        balance.AvailableBalance.Should().Be(1200m);
        if (akahuSaysWhen)
            balance.AsOf!.Value.ToUniversalTime().Should().Be(new DateTime(2026, 12, 2, 21, 15, 0, DateTimeKind.Utc));
        else
            balance.AsOf.Should().BeNull("an unknown refresh time must not look like a fresh balance");
    }

    private sealed class StubHandler(string json) : HttpMessageHandler
    {
        public string? RequestedPath { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedPath = request.RequestUri!.AbsolutePath;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            });
        }
    }
}
