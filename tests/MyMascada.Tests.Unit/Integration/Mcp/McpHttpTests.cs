using System.Collections.Concurrent;
using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MediatR;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using NSubstitute;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.BankConnections.DTOs;
using MyMascada.Application.Features.Categorization.Services;
using MyMascada.Application.Features.Transactions.Commands;
using MyMascada.Application.Features.Transactions.DTOs;
using MyMascada.Application.Features.Reconciliation.Queries;
using MyMascada.Application.Features.Transactions.Queries;
using MyMascada.Domain.Entities;
using MyMascada.Domain.Enums;
using MyMascada.Infrastructure.Data;
using MyMascada.Infrastructure.Repositories;
using MyMascada.Infrastructure.Services;
using MyMascada.Infrastructure.Services.Logging;
using MyMascada.WebAPI.Extensions;
using MyMascada.WebAPI.Services;
using Xunit;

namespace MyMascada.Tests.Unit.Integration.Mcp;

public sealed class McpHttpTests : IAsyncLifetime
{
    private const string Issuer = "mymascada-mcp-test";
    private const string Audience = "mymascada-mcp-test-api";
    private const string UnexpectedDetails = "private failure from test dependency";
    private readonly string _key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
    private readonly Guid _owner = Guid.NewGuid();
    private readonly Guid _viewer = Guid.NewGuid();
    private readonly Guid _manager = Guid.NewGuid();
    private readonly Guid _outsider = Guid.NewGuid();
    private readonly FakeBankSyncJobs _jobs = new();
    private readonly RequestProbe _probe = new();
    private WebApplication _host = null!;
    private TestServer _server = null!;
    private int _accountId;
    private int _otherAccountId;
    private int _categoryId;
    private int _managerCategoryId;
    private int _transactionId;
    private int _transferId;
    private int _foreignTransactionId;
    private int _connectionId;

    public async Task InitializeAsync()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Key"] = _key, ["Jwt:Issuer"] = Issuer, ["Jwt:Audience"] = Audience
        }).Build();
        var database = Guid.NewGuid().ToString("N");

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
        builder.WebHost.UseTestServer();
        var services = builder.Services;
        services.AddRouting();
        services.AddHttpContextAccessor();
        services.AddLocalization(options => options.ResourcesPath = "Resources");
        services.AddLocalizationServices();
        services.AddJwtAuthentication(config);
        services.AddRateLimitingConfiguration(config);
        services.AddMyMascadaMcp(urls: null, allowWebTokens: true);
        services.AddDbContext<ApplicationDbContext>(options => options.UseInMemoryDatabase(database)
            .ConfigureWarnings(warnings => warnings.Ignore(InMemoryEventId.TransactionIgnoredWarning)));
        services.AddScoped<IUnitOfWork, UnitOfWork>();
        services.AddScoped<ICurrentUserService, CurrentUserService>();
        services.AddScoped<AccountAccessService>();
        services.AddScoped<IAccountAccessService, InMemoryWriteLockAccess>();
        services.AddScoped<IAccountRepository, AccountRepository>();
        services.AddScoped<ITransactionQueryService, TransactionQueryService>();
        services.AddScoped<ITransactionRepository, TransactionRepository>();
        services.AddScoped<ITransferRepository, TransferRepository>();
        services.AddScoped<ITransactionImportRepository, TransactionImportRepository>();
        services.AddScoped<ICategoryRepository, CategoryRepository>();
        services.AddScoped<ICategorizationRuleRepository, CategorizationRuleRepository>();
        services.AddScoped<ICategorizationHistoryRepository, CategorizationHistoryRepository>();
        services.AddScoped<ICategorizationHistoryService, CategorizationHistoryService>();
        services.AddScoped<IBankConnectionRepository, BankConnectionRepository>();
        services.AddScoped<IBankSyncLogRepository, BankSyncLogRepository>();
        services.AddScoped<IDuplicateExclusionRepository, DuplicateExclusionRepository>();
        services.AddScoped<IUserRepository, UserRepository>();
        services.AddScoped(typeof(IApplicationLogger<>), typeof(ApplicationLoggerAdapter<>));
        services.AddSingleton<IBankSyncJobService>(_jobs);
        services.AddSingleton(Substitute.For<IBankProviderFactory>());
        services.AddSingleton(_probe);

        services.AddMediatR(cfg => cfg.RegisterServicesFromAssembly(typeof(GetTransactionsQuery).Assembly));
        services.AddScoped<IPipelineBehavior<GetTransactionsQuery, TransactionListResponse>, ProbeBehaviour>();

        _host = builder.Build();
        _host.UseRequestLocalization();
        _host.UseRouting();
        _host.UseMyMascadaMcpRequestControls();
        _host.UseAuthentication();
        _host.UseAuthorization();
        _host.UseRateLimiter();
        _host.MapMyMascadaMcp();
        await _host.StartAsync();
        _server = _host.GetTestServer();

        await using var scope = _server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var owned = new Account { UserId = _owner, Name = "Fixture checking", Currency = "NZD", Type = AccountType.Checking };
        var other = new Account { UserId = _outsider, Name = "Foreign savings", Currency = "USD", Type = AccountType.Savings };
        var category = new Category { UserId = _owner, Name = "Fixture category" };
        var managerCategory = new Category { UserId = _manager, Name = "Manager category" };
        db.AddRange(owned, other, category, managerCategory);
        await db.SaveChangesAsync();

        db.AddRange(
            new AccountShare { AccountId = owned.Id, SharedByUserId = _owner, SharedWithUserId = _viewer,
                Role = AccountShareRole.Viewer, Status = AccountShareStatus.Accepted },
            new AccountShare { AccountId = owned.Id, SharedByUserId = _owner, SharedWithUserId = _manager,
                Role = AccountShareRole.Manager, Status = AccountShareStatus.Accepted });
        var transaction = new Transaction { AccountId = owned.Id, Amount = -32m, Description = "Fixture grocer",
            TransactionDate = DateTime.UtcNow.AddDays(-1), Type = TransactionType.Expense, ExternalId = "private fixture id" };
        var another = new Transaction { AccountId = owned.Id, Amount = -44m, Description = "Fixture grocer second",
            TransactionDate = DateTime.UtcNow.AddDays(-2), Type = TransactionType.Expense };
        var transfer = new Transaction { AccountId = owned.Id, Amount = -12m, Description = "Fixture transfer",
            TransactionDate = DateTime.UtcNow.AddDays(-2), Type = TransactionType.TransferComponent, TransferId = Guid.NewGuid() };
        var foreign = new Transaction { AccountId = other.Id, Amount = -90m, Description = "Fixture grocer",
            TransactionDate = DateTime.UtcNow.AddDays(-1), Type = TransactionType.Expense };
        var connection = new BankConnection { UserId = _owner, AccountId = owned.Id, ProviderId = "fixture",
            ExternalAccountId = "private fixture account", EncryptedSettings = "private fixture settings",
            LastSyncError = UnexpectedDetails, LastSyncAt = DateTime.UtcNow.AddDays(-1),
            ProviderBalance = 1234.56m, ProviderAvailableBalance = 1200m, ProviderBalanceCurrency = "NZD",
            ProviderBalanceAsOf = DateTime.UtcNow.AddHours(-2), ProviderBalanceFetchedAt = DateTime.UtcNow.AddHours(-1) };
        db.AddRange(transaction, another, transfer, foreign, connection);
        await db.SaveChangesAsync();

        _accountId = owned.Id;
        _otherAccountId = other.Id;
        _categoryId = category.Id;
        _managerCategoryId = managerCategory.Id;
        _transactionId = transaction.Id;
        _transferId = transfer.Id;
        _foreignTransactionId = foreign.Id;
        _connectionId = connection.Id;
    }


    [Fact]
    public async Task ResultsMatchTheirPublishedOutputSchemas()
    {
        // Clients such as OpenBot validate structured results against each tool's output schema and
        // reject the whole reply when a required property is missing, so null fields must be sent.
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            // A rule with its optional fields empty, so list_rules returns a row and not just the page.
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Add(new CategorizationRule { UserId = _owner, Name = "Fixture rule", CategoryId = _categoryId,
                Type = RuleType.Contains, Pattern = "GROCER" });
            await db.SaveChangesAsync();
        }

        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        var schemas = (await client.ListToolsAsync()).ToDictionary(t => t.Name, t => t.ProtocolTool.OutputSchema);

        (string Tool, Dictionary<string, object?> Args)[] calls =
        [
            ("list_accounts", Args()),
            ("get_account", Args(("accountId", _accountId))),
            ("list_transactions", Args()),
            ("get_transaction", Args(("transactionId", _transactionId))),
            ("list_categories", Args()),
            ("list_rules", Args()),
            ("list_bank_connections", Args()),
            ("get_bank_connection", Args(("connectionId", _connectionId))),
            ("find_transfer_candidates", Args()),
            ("find_possible_duplicates", Args()),
            ("check_reconciliation", Args(("accountId", _accountId))),
            ("check_reconciliation", Args(("accountId", _accountId), ("statementBalance", 10m), ("statementDate", "2026-05-31")))
        ];
        // The import tools' results list every property as required (nullable ones typed "T or null").
        foreach (var name in new[] { "preview_transaction_import", "commit_transaction_import", "undo_transaction_import" })
            SchemaCheck.AllPropertiesRequired(schemas[name]!.Value, schemas[name]!.Value, name);

        foreach (var (tool, args) in calls)
        {
            var result = Success(await client.CallToolAsync(tool, args));
            Assert.True(schemas[tool].HasValue, $"{tool} publishes no output schema");
            var errors = new List<string>();
            SchemaCheck.Validate(schemas[tool]!.Value, schemas[tool]!.Value, result, tool, errors);
            Assert.True(errors.Count == 0, string.Join("\n", errors));
            if (tool == "list_rules")
                Assert.NotEmpty(result.GetProperty("items").EnumerateArray());
        }

        // The fixture's transaction has no category, notes or user description: they come back as null.
        var row = Success(await client.CallToolAsync("get_transaction", Args(("transactionId", _transactionId))));
        Assert.Equal(JsonValueKind.Null, row.GetProperty("categoryId").ValueKind);
        Assert.Equal(JsonValueKind.Null, row.GetProperty("notes").ValueKind);
    }

    [Fact]
    public async Task SdkDiscoversToolsAndSearchesOnlyAccessibleTransactions()
    {
        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        var tools = await client.ListToolsAsync();
        Assert.Contains(tools, t => t.Name == "list_transactions" && t.ProtocolTool.Annotations?.ReadOnlyHint is true);
        Assert.Contains(tools, t => t.Name == "sync_bank_connection" && t.ProtocolTool.Annotations?.OpenWorldHint is true);
        foreach (var tool in tools)
            Assert.DoesNotContain("userId", tool.JsonSchema.GetRawText(), StringComparison.OrdinalIgnoreCase);

        var accounts = Success(await client.CallToolAsync("list_accounts"));
        Assert.Equal(_accountId, accounts.GetProperty("items").EnumerateArray().Single().GetProperty("id").GetInt32());

        var page = Success(await client.CallToolAsync("list_transactions", new Dictionary<string, object?>
        {
            ["searchTerm"] = "grocer", ["pageSize"] = 1, ["isReviewed"] = false,
            ["startDate"] = DateTimeOffset.UtcNow.AddDays(-3), ["minAmount"] = -50m, ["maxAmount"] = -30m
        }));
        Assert.Equal(2, page.GetProperty("totalCount").GetInt32());
        Assert.True(page.GetProperty("hasNextPage").GetBoolean());
        var row = page.GetProperty("items").EnumerateArray().Single();
        Assert.Equal(_transactionId, row.GetProperty("id").GetInt32());
        Assert.Equal(-32m, row.GetProperty("amount").GetDecimal());
        Assert.Equal("NZD", row.GetProperty("currency").GetString());
        Assert.DoesNotContain("private fixture id", row.GetRawText());

        var transfers = Success(await client.CallToolAsync("list_transactions", Args(("onlyTransfers", true))));
        Assert.Equal(_transferId, transfers.GetProperty("items")[0].GetProperty("id").GetInt32());
        Error(await client.CallToolAsync("get_account", Args(("accountId", _otherAccountId))), "notFound");
        Error(await client.CallToolAsync("get_transaction", Args(("transactionId", _foreignTransactionId))), "notFound");
    }

    [Fact]
    public async Task RejectsMissingInvalidExpiredAndMalformedIdentityTokensAndForeignOrigin()
    {
        foreach (var (token, status) in new[]
        {
            ((string?)null, HttpStatusCode.Unauthorized),
            ("not-a-jwt", HttpStatusCode.Unauthorized),
            (Token(_owner.ToString(), DateTime.UtcNow.AddSeconds(-10)), HttpStatusCode.Forbidden),
            (Token("invalid-guid"), HttpStatusCode.Forbidden)
        })
        {
            using var response = await PostDiscoveryAsync(token);
            Assert.Equal(status, response.StatusCode);
        }

        using var originDenied = await PostDiscoveryAsync(Token(_owner.ToString()), "https://untrusted.example");
        Assert.Equal(HttpStatusCode.Forbidden, originDenied.StatusCode);
    }

    [Fact]
    public async Task CategorizationKeepsReviewStateAndReportsPartialResults()
    {
        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        var batch = Success(await client.CallToolAsync("categorize_transactions", Args(
            ("categoryId", _categoryId), ("transactionIds", new[] { _transactionId, _transferId, _foreignTransactionId }))));
        Assert.False(batch.GetProperty("success").GetBoolean());
        Assert.Equal(1, batch.GetProperty("transactionsUpdated").GetInt32());
        Assert.Equal(new[] { "notFound", "transferExcluded" }, batch.GetProperty("issues").EnumerateArray()
            .Select(issue => issue.GetProperty("code").GetString()).OrderBy(code => code).ToArray());

        var read = Success(await client.CallToolAsync("get_transaction", Args(("transactionId", _transactionId))));
        Assert.Equal(_categoryId, read.GetProperty("categoryId").GetInt32());
        Assert.False(read.GetProperty("isReviewed").GetBoolean());

        var review = Success(await client.CallToolAsync("review_transactions", Args(
            ("transactionIds", new[] { _transactionId, _foreignTransactionId }))));
        Assert.False(review.GetProperty("success").GetBoolean());
        Assert.Equal(1, review.GetProperty("reviewedCount").GetInt32());

        await using var scope = _server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.True((await db.Transactions.FindAsync(_transactionId))!.IsReviewed);
        Assert.Null((await db.Transactions.FindAsync(_transferId))!.CategoryId);
        Assert.Null((await db.Transactions.FindAsync(_foreignTransactionId))!.CategoryId);
    }

    [Fact]
    public async Task SharingPreservesViewerAndManagerPermissions()
    {
        using var viewerHttp = CreateHttp(_viewer);
        using var managerHttp = CreateHttp(_manager);
        await using var viewer = await ConnectAsync(viewerHttp);
        await using var manager = await ConnectAsync(managerHttp);
        var account = Success(await viewer.CallToolAsync("get_account", Args(("accountId", _accountId))));
        Assert.False(account.GetProperty("isOwner").GetBoolean());
        Assert.True(!account.TryGetProperty("lastSuccessfulBankSyncUtc", out var freshness) ||
            freshness.ValueKind == JsonValueKind.Null);
        // Only the bank connection's owner sees what the bank reports.
        Assert.Equal(JsonValueKind.Null, account.GetProperty("bankReportedBalance").ValueKind);
        Assert.Equal(JsonValueKind.Null, Success(await manager.CallToolAsync("get_account", Args(("accountId", _accountId))))
            .GetProperty("bankReportedBalance").ValueKind);

        Success(await viewer.CallToolAsync("get_transaction", Args(("transactionId", _transactionId))));
        var viewerCategory = Success(await viewer.CallToolAsync("create_category", Args(
            ("category", new { name = "Viewer category" }))));
        Error(await viewer.CallToolAsync("categorize_transactions", Args(
            ("categoryId", viewerCategory.GetProperty("id").GetInt32()),
            ("transactionIds", new[] { _transactionId }))), "notFound");
        var viewerReview = Success(await viewer.CallToolAsync("review_transactions", Args(("transactionIds", new[] { _transactionId }))));
        Assert.Equal(0, viewerReview.GetProperty("reviewedCount").GetInt32());

        var managerUpdate = Success(await manager.CallToolAsync("categorize_transactions", Args(
            ("categoryId", _managerCategoryId), ("transactionIds", new[] { _transactionId }))));
        Assert.Equal(1, managerUpdate.GetProperty("transactionsUpdated").GetInt32());
    }

    [Fact]
    public async Task MetadataAndSplitsPreserveAccountBalanceAndTransactionAmount()
    {
        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        using var managerHttp = CreateHttp(_manager);
        await using var manager = await ConnectAsync(managerHttp);
        var accountArgs = Args(("accountId", _accountId));
        var original = Success(await client.CallToolAsync("get_account", accountArgs));
        var editAccount = Args(("accountId", _accountId), ("name", "Renamed fixture"));
        Error(await manager.CallToolAsync("update_account_metadata", editAccount), "notFound");
        var renamed = Success(await client.CallToolAsync("update_account_metadata", editAccount));
        Assert.Equal("Renamed fixture", renamed.GetProperty("name").GetString());
        Assert.Equal(original.GetProperty("ledgerBalance").GetDecimal(), renamed.GetProperty("ledgerBalance").GetDecimal());

        var manual = Success(await manager.CallToolAsync("update_manual_transaction_metadata",
            Args(("transactionId", _transactionId), ("notes", "Edited on a shared account"))));
        Assert.Equal("Edited on a shared account", manual.GetProperty("notes").GetString());
        Assert.Equal(-32m, manual.GetProperty("amount").GetDecimal());

        var splits = new[] { new { categoryId = _categoryId, amount = -15m },
            new { categoryId = _categoryId, amount = -17m } };
        Error(await client.CallToolAsync("replace_transaction_splits", Args(("transactionId", _transferId), ("splits", splits))),
            "invalidInput");
        var split = Success(await client.CallToolAsync("replace_transaction_splits",
            Args(("transactionId", _transactionId), ("splits", splits))));
        Assert.Equal(2, split.GetProperty("splits").GetArrayLength());
        Assert.Equal(-32m, split.GetProperty("amount").GetDecimal());
        Assert.False(split.GetProperty("isReviewed").GetBoolean());

        var persisted = Success(await client.CallToolAsync("get_transaction", Args(("transactionId", _transactionId))));
        Assert.Equal(2, persisted.GetProperty("splits").GetArrayLength());
        var finalBalance = Success(await client.CallToolAsync("get_account", accountArgs)).GetProperty("ledgerBalance").GetDecimal();
        Assert.Equal(original.GetProperty("ledgerBalance").GetDecimal(), finalBalance);
    }

    [Fact]
    public async Task LinksAConfirmedPairAsATransferWithoutChangingAmountsOrBalances()
    {
        int cardId, debitId, paymentId, unrelatedId, sameAccountId, otherCurrencyId;
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            // A card payment: the bank debit that paid it, and the credit on the card.
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var card = new Account { UserId = _owner, Name = "Fixture card", Currency = "NZD", Type = AccountType.CreditCard };
            var usdCard = new Account { UserId = _owner, Name = "Fixture USD card", Currency = "USD", Type = AccountType.CreditCard };
            db.AddRange(card, usdCard);
            await db.SaveChangesAsync();
            db.Add(new AccountShare { AccountId = card.Id, SharedByUserId = _owner, SharedWithUserId = _viewer,
                Role = AccountShareRole.Viewer, Status = AccountShareStatus.Accepted });
            var debit = new Transaction { AccountId = _accountId, Amount = -500m, Description = "Fixture card payment",
                TransactionDate = DateTime.UtcNow.AddDays(-3), Type = TransactionType.Expense, CategoryId = _categoryId };
            var payment = new Transaction { AccountId = card.Id, Amount = 500m, Description = "Fixture payment received",
                TransactionDate = DateTime.UtcNow.AddDays(-2), Type = TransactionType.Income };
            var unrelated = new Transaction { AccountId = card.Id, Amount = 90m, Description = "Fixture refund",
                TransactionDate = DateTime.UtcNow.AddDays(-2), Type = TransactionType.Income };
            var sameAccount = new Transaction { AccountId = _accountId, Amount = 500m, Description = "Fixture deposit",
                TransactionDate = DateTime.UtcNow.AddDays(-2), Type = TransactionType.Income };
            var otherCurrency = new Transaction { AccountId = usdCard.Id, Amount = 500m, Description = "Fixture USD payment",
                TransactionDate = DateTime.UtcNow.AddDays(-2), Type = TransactionType.Income };
            db.AddRange(debit, payment, unrelated, sameAccount, otherCurrency);
            await db.SaveChangesAsync();
            (cardId, debitId, paymentId, unrelatedId, sameAccountId, otherCurrencyId) =
                (card.Id, debit.Id, payment.Id, unrelated.Id, sameAccount.Id, otherCurrency.Id);
        }

        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        using var viewerHttp = CreateHttp(_viewer);
        await using var viewer = await ConnectAsync(viewerHttp);
        using var foreignHttp = CreateHttp(_outsider);
        await using var foreign = await ConnectAsync(foreignHttp);
        var schema = (await client.ListToolsAsync()).Single(t => t.Name == "link_transactions_as_transfer")
            .ProtocolTool.OutputSchema!.Value;
        async Task<decimal> Balance(int accountId) => Success(await client.CallToolAsync("get_account",
            Args(("accountId", accountId)))).GetProperty("ledgerBalance").GetDecimal();
        var (checkingBefore, cardBefore) = (await Balance(_accountId), await Balance(cardId));
        Dictionary<string, object?> Pair(int outgoing, int incoming) =>
            Args(("outgoingTransactionId", outgoing), ("incomingTransactionId", incoming));

        // Pairs that are not one transfer, and callers who may not change them, are refused unchanged.
        Error(await client.CallToolAsync("link_transactions_as_transfer", Pair(paymentId, debitId)), "transferPair");
        Error(await client.CallToolAsync("link_transactions_as_transfer", Pair(debitId, unrelatedId)), "transferPair");
        Error(await client.CallToolAsync("link_transactions_as_transfer", Pair(_transactionId, paymentId)), "transferPair");
        Error(await client.CallToolAsync("link_transactions_as_transfer", Pair(debitId, debitId)), "transferPair");
        Error(await client.CallToolAsync("link_transactions_as_transfer", Pair(debitId, sameAccountId)), "transferPair");
        Error(await client.CallToolAsync("link_transactions_as_transfer", Pair(debitId, otherCurrencyId)), "transferPair");
        Error(await client.CallToolAsync("link_transactions_as_transfer", Pair(_transferId, paymentId)), "alreadyTransfer");
        Error(await client.CallToolAsync("link_transactions_as_transfer", Pair(_foreignTransactionId, paymentId)), "notFound");
        Error(await viewer.CallToolAsync("link_transactions_as_transfer", Pair(debitId, paymentId)), "notFound");
        Error(await foreign.CallToolAsync("link_transactions_as_transfer", Pair(debitId, paymentId)), "notFound");

        var linked = Success(await client.CallToolAsync("link_transactions_as_transfer", Pair(debitId, paymentId)));
        var errors = new List<string>();
        SchemaCheck.Validate(schema, schema, linked, "link_transactions_as_transfer", errors);
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        var transferId = linked.GetProperty("transferId").GetGuid();
        foreach (var (side, id, amount, isSource) in new[] { ("outgoing", debitId, -500m, true), ("incoming", paymentId, 500m, false) })
        {
            var row = linked.GetProperty(side);
            Assert.Equal(id, row.GetProperty("id").GetInt32());
            Assert.Equal(amount, row.GetProperty("amount").GetDecimal());
            Assert.Equal(transferId, row.GetProperty("transferId").GetGuid());
            Assert.Equal(isSource, row.GetProperty("isTransferSource").GetBoolean());
            var type = row.GetProperty("type");
            Assert.Equal(TransactionType.TransferComponent, type.ValueKind == JsonValueKind.Number
                ? (TransactionType)type.GetInt32() : Enum.Parse<TransactionType>(type.GetString()!));
        }
        Assert.Equal(_categoryId, linked.GetProperty("outgoing").GetProperty("categoryId").GetInt32());
        Assert.Equal(checkingBefore, await Balance(_accountId));
        Assert.Equal(cardBefore, await Balance(cardId));

        Error(await client.CallToolAsync("link_transactions_as_transfer", Pair(debitId, paymentId)), "alreadyTransfer");
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(1, await db.Transfers.CountAsync(t => t.TransferId == transferId));
            foreach (var untouched in new[] { unrelatedId, sameAccountId, otherCurrencyId })
                Assert.Null((await db.Transactions.FindAsync(untouched))!.TransferId);
        }
    }

    [Fact]
    public async Task LinkingRereadsARowThatAnotherRequestLinkedAfterItWasLoaded()
    {
        await using var scope = _server.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var card = new Account { UserId = _owner, Name = "Fixture card", Currency = "NZD", Type = AccountType.CreditCard };
        db.Add(card);
        await db.SaveChangesAsync();
        var credit = new Transaction { AccountId = card.Id, Amount = 32m, Description = "Fixture payment received",
            TransactionDate = DateTime.UtcNow.AddDays(-1), Type = TransactionType.Income };
        db.Add(credit);
        await db.SaveChangesAsync();

        // This request has both rows tracked unlinked, as the MCP tool's pre-check leaves them...
        Assert.Null((await db.Transactions.SingleAsync(t => t.Id == _transactionId)).TransferId);
        // ...when another request links the debit elsewhere.
        var elsewhere = Guid.NewGuid();
        await using (var other = _server.Services.CreateAsyncScope())
        {
            var otherDb = other.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await otherDb.Transactions.SingleAsync(t => t.Id == _transactionId)).TransferId = elsewhere;
            await otherDb.SaveChangesAsync();
        }

        var result = await scope.ServiceProvider.GetRequiredService<ISender>().Send(new LinkTransactionsAsTransferCommand
        {
            UserId = _owner, SourceTransactionId = _transactionId, DestinationTransactionId = credit.Id
        });

        Assert.False(result.Success);
        await using var check = _server.Services.CreateAsyncScope();
        var checkDb = check.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(elsewhere, (await checkDb.Transactions.SingleAsync(t => t.Id == _transactionId)).TransferId);
        Assert.Null((await checkDb.Transactions.SingleAsync(t => t.Id == credit.Id)).TransferId);
        Assert.Equal(0, await checkDb.Transfers.CountAsync());
    }

    [Fact]
    public async Task StrictLinkingRefusesASameSignPairThatTheLenientWebLinkAccepts()
    {
        // The MCP tool checks signs before linking; if an amount changes in between, the handler's
        // strict mode must still refuse the pair on the rows it reads itself.
        int firstId, secondId;
        await using (var setup = _server.Services.CreateAsyncScope())
        {
            var db = setup.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var card = new Account { UserId = _owner, Name = "Fixture card", Currency = "NZD", Type = AccountType.CreditCard };
            db.Add(card);
            await db.SaveChangesAsync();
            var first = new Transaction { AccountId = _accountId, Amount = -70m, Description = "Fixture debit",
                TransactionDate = DateTime.UtcNow.AddDays(-1), Type = TransactionType.Expense };
            var second = new Transaction { AccountId = card.Id, Amount = -70m, Description = "Fixture card charge",
                TransactionDate = DateTime.UtcNow.AddDays(-1), Type = TransactionType.Expense };
            db.AddRange(first, second);
            await db.SaveChangesAsync();
            (firstId, secondId) = (first.Id, second.Id);
        }

        LinkTransactionsAsTransferCommand Link(bool strict) => new()
        {
            UserId = _owner, SourceTransactionId = firstId, DestinationTransactionId = secondId,
            RequireOutgoingToIncoming = strict
        };
        await using (var strictScope = _server.Services.CreateAsyncScope())
            Assert.False((await strictScope.ServiceProvider.GetRequiredService<ISender>().Send(Link(true))).Success);
        await using (var lenientScope = _server.Services.CreateAsyncScope())
            Assert.True((await lenientScope.ServiceProvider.GetRequiredService<ISender>().Send(Link(false))).Success);
    }

    [Fact]
    public async Task FindsOppositeUnlinkedPairsBetweenWritableAccountsAndFlagsAmbiguousOnes()
    {
        int cardId, usdCardId, sharedId, debitId, nearId, laterId;
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var card = new Account { UserId = _owner, Name = "Fixture card", Currency = "NZD", Type = AccountType.CreditCard };
            var usdCard = new Account { UserId = _owner, Name = "Fixture USD card", Currency = "USD", Type = AccountType.CreditCard };
            var viewOnly = new Account { UserId = _outsider, Name = "Partner savings", Currency = "NZD", Type = AccountType.Savings };
            db.AddRange(card, usdCard, viewOnly);
            await db.SaveChangesAsync();
            db.Add(new AccountShare { AccountId = viewOnly.Id, SharedByUserId = _outsider, SharedWithUserId = _owner,
                Role = AccountShareRole.Viewer, Status = AccountShareStatus.Accepted });
            Transaction Row(int accountId, decimal amount, int daysAgo, string description,
                TransactionStatus status = TransactionStatus.Cleared) => new()
            {
                AccountId = accountId, Amount = amount, Description = description, Status = status,
                TransactionDate = DateTime.UtcNow.Date.AddDays(-daysAgo).AddHours(12), Source = TransactionSource.BankApi,
                Type = amount < 0 ? TransactionType.Expense : TransactionType.Income
            };
            var debit = Row(_accountId, -500m, 3, "Fixture card payment");
            var near = Row(card.Id, 500m, 2, "Fixture payment received");
            var later = Row(card.Id, 500m, 1, "Fixture second credit");
            db.AddRange(debit, near, later,
                Row(card.Id, 500m, 10, "Fixture old credit"),                       // 7 days from the debit
                Row(_accountId, 500m, 2, "Fixture deposit"),                         // same account
                Row(usdCard.Id, 500m, 2, "Fixture USD credit"),                      // other currency
                Row(viewOnly.Id, 500m, 2, "Fixture partner deposit"),                // view-only account
                Row(card.Id, 500m, 2, "Fixture reversed credit", TransactionStatus.Cancelled),
                Row(card.Id, 12m, 2, "Fixture credit matching the linked fixture")); // its partner is linked
            await db.SaveChangesAsync();
            (cardId, usdCardId, sharedId, debitId, nearId, laterId) = (card.Id, usdCard.Id, viewOnly.Id, debit.Id, near.Id, later.Id);
        }

        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        using var managerHttp = CreateHttp(_manager);
        await using var manager = await ConnectAsync(managerHttp);
        using var viewerHttp = CreateHttp(_viewer);
        await using var viewer = await ConnectAsync(viewerHttp);
        var schema = (await client.ListToolsAsync()).Single(t => t.Name == "find_transfer_candidates").ProtocolTool.OutputSchema!.Value;
        static List<(int Out, int In, int Days, int OutAlt, int InAlt)> Pairs(JsonElement page) =>
            page.GetProperty("items").EnumerateArray().Select(c => (
                c.GetProperty("outgoing").GetProperty("id").GetInt32(), c.GetProperty("incoming").GetProperty("id").GetInt32(),
                c.GetProperty("daysApart").GetInt32(), c.GetProperty("outgoingAlternatives").GetInt32(),
                c.GetProperty("incomingAlternatives").GetInt32())).ToList();

        // The debit can pair with either card credit, so it reports one alternative; newest pair first.
        var all = Success(await client.CallToolAsync("find_transfer_candidates", Args()));
        var errors = new List<string>();
        SchemaCheck.Validate(schema, schema, all, "find_transfer_candidates", errors);
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        Assert.Equal([(debitId, laterId, 2, 1, 0), (debitId, nearId, 1, 1, 0)], Pairs(all));
        var first = all.GetProperty("items")[0];
        Assert.Equal(-500m, first.GetProperty("outgoing").GetProperty("amount").GetDecimal());
        Assert.Equal("Fixture card", first.GetProperty("incoming").GetProperty("accountName").GetString());

        Assert.Equal([(debitId, nearId, 1, 0, 0)], Pairs(Success(await client.CallToolAsync("find_transfer_candidates",
            Args(("maxDaysApart", 1))))));
        Assert.Empty(Pairs(Success(await client.CallToolAsync("find_transfer_candidates", Args(("maxDaysApart", 0))))));
        Assert.Equal(2, Pairs(Success(await client.CallToolAsync("find_transfer_candidates", Args(("accountId", cardId))))).Count);
        Assert.Empty(Pairs(Success(await client.CallToolAsync("find_transfer_candidates", Args(("accountId", usdCardId))))));
        Assert.Empty(Pairs(Success(await client.CallToolAsync("find_transfer_candidates", Args(
            ("startDate", DateTimeOffset.UtcNow.AddDays(-40)), ("endDate", DateTimeOffset.UtcNow.AddDays(-20)))))));
        // A range ending the day before the credit still finds the pair through the debit inside it.
        Assert.Contains((debitId, nearId, 1, 0, 0), Pairs(Success(await client.CallToolAsync("find_transfer_candidates", Args(
            ("startDate", new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-5))), ("endDate", new DateTimeOffset(DateTime.UtcNow.Date.AddDays(-3).AddHours(13))),
            ("maxDaysApart", 1))))));

        var firstPage = Success(await client.CallToolAsync("find_transfer_candidates", Args(("pageSize", 1))));
        Assert.True(firstPage.GetProperty("hasNextPage").GetBoolean());
        Assert.Equal([(debitId, laterId, 2, 1, 0)], Pairs(firstPage));
        var secondPage = Success(await client.CallToolAsync("find_transfer_candidates", Args(("pageSize", 1), ("page", 2))));
        Assert.False(secondPage.GetProperty("hasNextPage").GetBoolean());
        Assert.Equal([(debitId, nearId, 1, 1, 0)], Pairs(secondPage));

        // Only accounts the caller can change: the Manager can change the checking account but not the
        // card, and a viewer can change neither.
        Assert.Empty(Pairs(Success(await manager.CallToolAsync("find_transfer_candidates", Args()))));
        Assert.Empty(Pairs(Success(await viewer.CallToolAsync("find_transfer_candidates", Args()))));
        Error(await client.CallToolAsync("find_transfer_candidates", Args(("accountId", sharedId))), "notFound");
        Error(await client.CallToolAsync("find_transfer_candidates", Args(("maxDaysApart", 8))), "maxDaysApart");
        Error(await client.CallToolAsync("find_transfer_candidates", Args(("maxDaysApart", -1))), "maxDaysApart");
        Error(await client.CallToolAsync("find_transfer_candidates", Args(
            ("startDate", DateTimeOffset.UtcNow.AddDays(-400)), ("endDate", DateTimeOffset.UtcNow))), "transferSearchSpan");
        Error(await client.CallToolAsync("find_transfer_candidates", Args(
            ("startDate", DateTimeOffset.UtcNow), ("endDate", DateTimeOffset.UtcNow.AddDays(-1)))), "dateRange");
        Error(await client.CallToolAsync("find_transfer_candidates", Args(
            ("startDate", new DateTimeOffset(1, 1, 10, 0, 0, 0, TimeSpan.Zero)),
            ("endDate", new DateTimeOffset(1, 2, 10, 0, 0, 0, TimeSpan.Zero)))), "invalidInput");

        // Nothing was linked by looking.
        await using var check = _server.Services.CreateAsyncScope();
        Assert.Equal(0, await check.ServiceProvider.GetRequiredService<ApplicationDbContext>().Transfers.CountAsync());
    }

    [Fact]
    public async Task AlternativesCountPartnersOutsideTheAccountFilter()
    {
        int savingsDebitId, checkingDebitId, creditId;
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var savings = new Account { UserId = _owner, Name = "Fixture savings", Currency = "NZD", Type = AccountType.Savings };
            var card = new Account { UserId = _owner, Name = "Fixture card", Currency = "NZD", Type = AccountType.CreditCard };
            db.AddRange(savings, card);
            await db.SaveChangesAsync();
            Transaction Row(int accountId, decimal amount) => new()
            {
                AccountId = accountId, Amount = amount, Description = "Fixture row", Source = TransactionSource.BankApi,
                TransactionDate = DateTime.UtcNow.Date.AddDays(-2).AddHours(12),
                Type = amount < 0 ? TransactionType.Expense : TransactionType.Income
            };
            var checkingDebit = Row(_accountId, -300m);
            checkingDebit.Splits.Add(new TransactionSplit { CategoryId = _categoryId, Amount = -300m });
            var savingsDebit = Row(savings.Id, -300m);
            var credit = Row(card.Id, 300m);
            db.AddRange(checkingDebit, savingsDebit, credit);
            await db.SaveChangesAsync();
            (savingsDebitId, checkingDebitId, creditId) = (savingsDebit.Id, checkingDebit.Id, credit.Id);
        }

        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);

        // Filtered to the checking account, the card credit still reports the savings debit as a rival.
        var filtered = Assert.Single(Success(await client.CallToolAsync("find_transfer_candidates",
            Args(("accountId", _accountId)))).GetProperty("items").EnumerateArray());
        Assert.Equal(checkingDebitId, filtered.GetProperty("outgoing").GetProperty("id").GetInt32());
        Assert.Equal(creditId, filtered.GetProperty("incoming").GetProperty("id").GetInt32());
        Assert.Equal(0, filtered.GetProperty("outgoingAlternatives").GetInt32());
        Assert.Equal(1, filtered.GetProperty("incomingAlternatives").GetInt32());
        // Split rows come back with their categories named.
        var split = Assert.Single(filtered.GetProperty("outgoing").GetProperty("splits").EnumerateArray());
        Assert.Equal("Fixture category", split.GetProperty("categoryName").GetString());
        Assert.Equal(2, Success(await client.CallToolAsync("find_transfer_candidates", Args()))
            .GetProperty("items").GetArrayLength());
        Assert.NotEqual(savingsDebitId, checkingDebitId);
    }

    [Fact]
    public async Task UnlinksALinkedPairBackToSpendingAndIncomeWithoutChangingAmountsOrBalances()
    {
        int cardId, debitId, paymentId, manualDebitId, manualPaymentId;
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var card = new Account { UserId = _owner, Name = "Fixture card", Currency = "NZD", Type = AccountType.CreditCard };
            db.Add(card);
            await db.SaveChangesAsync();
            db.Add(new AccountShare { AccountId = card.Id, SharedByUserId = _owner, SharedWithUserId = _viewer,
                Role = AccountShareRole.Viewer, Status = AccountShareStatus.Accepted });
            var debit = new Transaction { AccountId = _accountId, Amount = -500m, Description = "Fixture card payment",
                TransactionDate = DateTime.UtcNow.AddDays(-3), Type = TransactionType.Expense, CategoryId = _categoryId,
                Source = TransactionSource.BankApi, IsReviewed = true };
            var payment = new Transaction { AccountId = card.Id, Amount = 500m, Description = "Fixture payment received",
                TransactionDate = DateTime.UtcNow.AddDays(-2), Type = TransactionType.Income, Source = TransactionSource.CsvImport };
            var manualDebit = new Transaction { AccountId = _accountId, Amount = -80m, Description = "Fixture typed transfer",
                TransactionDate = DateTime.UtcNow.AddDays(-2), Type = TransactionType.Expense, Source = TransactionSource.Manual };
            var manualPayment = new Transaction { AccountId = card.Id, Amount = 80m, Description = "Fixture card credit",
                TransactionDate = DateTime.UtcNow.AddDays(-2), Type = TransactionType.Income, Source = TransactionSource.BankApi };
            db.AddRange(debit, payment, manualDebit, manualPayment);
            await db.SaveChangesAsync();
            (cardId, debitId, paymentId, manualDebitId, manualPaymentId) =
                (card.Id, debit.Id, payment.Id, manualDebit.Id, manualPayment.Id);
        }

        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        using var viewerHttp = CreateHttp(_viewer);
        await using var viewer = await ConnectAsync(viewerHttp);
        using var managerHttp = CreateHttp(_manager);
        await using var manager = await ConnectAsync(managerHttp);
        using var foreignHttp = CreateHttp(_outsider);
        await using var foreign = await ConnectAsync(foreignHttp);
        var schema = (await client.ListToolsAsync()).Single(t => t.Name == "unlink_transfer").ProtocolTool.OutputSchema!.Value;
        async Task<decimal> Balance(int accountId) => Success(await client.CallToolAsync("get_account",
            Args(("accountId", accountId)))).GetProperty("ledgerBalance").GetDecimal();
        async Task<Guid> Link(int outgoing, int incoming) => Success(await client.CallToolAsync("link_transactions_as_transfer",
            Args(("outgoingTransactionId", outgoing), ("incomingTransactionId", incoming)))).GetProperty("transferId").GetGuid();
        static TransactionType TypeOf(JsonElement row) => row.GetProperty("type") is var type && type.ValueKind == JsonValueKind.Number
            ? (TransactionType)type.GetInt32() : Enum.Parse<TransactionType>(type.GetString()!);

        var transferId = await Link(debitId, paymentId);
        var manualTransferId = await Link(manualDebitId, manualPaymentId);
        var (checkingBefore, cardBefore) = (await Balance(_accountId), await Balance(cardId));
        Dictionary<string, object?> Unlink(Guid id) => Args(("transferId", id));

        // Callers who cannot change both accounts, and unknown transfers, are refused unchanged.
        Error(await viewer.CallToolAsync("unlink_transfer", Unlink(transferId)), "notFound");
        Error(await manager.CallToolAsync("unlink_transfer", Unlink(transferId)), "notFound");
        Error(await foreign.CallToolAsync("unlink_transfer", Unlink(transferId)), "notFound");
        Error(await client.CallToolAsync("unlink_transfer", Unlink(Guid.NewGuid())), "notFound");
        Error(await client.CallToolAsync("unlink_transfer", Unlink(Guid.Empty)), "invalidInput");
        // A side typed in by hand might exist only because of the transfer, so it stays linked.
        Error(await client.CallToolAsync("unlink_transfer", Unlink(manualTransferId)), "transferNotUnlinkable");

        var unlinked = Success(await client.CallToolAsync("unlink_transfer", Unlink(transferId)));
        var errors = new List<string>();
        SchemaCheck.Validate(schema, schema, unlinked, "unlink_transfer", errors);
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        Assert.Equal(transferId, unlinked.GetProperty("transferId").GetGuid());
        foreach (var (side, id, amount, type) in new[]
                 {
                     ("source", debitId, -500m, TransactionType.Expense),
                     ("destination", paymentId, 500m, TransactionType.Income)
                 })
        {
            var row = unlinked.GetProperty(side);
            Assert.Equal(id, row.GetProperty("id").GetInt32());
            Assert.Equal(amount, row.GetProperty("amount").GetDecimal());
            Assert.Equal(JsonValueKind.Null, row.GetProperty("transferId").ValueKind);
            Assert.False(row.GetProperty("isTransferSource").GetBoolean());
            Assert.Equal(type, TypeOf(row));
        }
        Assert.Equal(_categoryId, unlinked.GetProperty("source").GetProperty("categoryId").GetInt32());
        Assert.True(unlinked.GetProperty("source").GetProperty("isReviewed").GetBoolean());
        Assert.Equal(checkingBefore, await Balance(_accountId));
        Assert.Equal(cardBefore, await Balance(cardId));

        Error(await client.CallToolAsync("unlink_transfer", Unlink(transferId)), "notFound");
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var record = await db.Transfers.IgnoreQueryFilters().SingleAsync(t => t.TransferId == transferId);
            Assert.True(record.IsDeleted);
            Assert.NotNull(record.DeletedAt);
            foreach (var id in new[] { debitId, paymentId })
                Assert.Null((await db.Transactions.FindAsync(id))!.RelatedTransactionId);
            Assert.False((await db.Transfers.SingleAsync(t => t.TransferId == manualTransferId)).IsDeleted);
            Assert.Equal(manualTransferId, (await db.Transactions.FindAsync(manualDebitId))!.TransferId);
        }

        // The pair is a candidate again and can be linked afresh.
        Assert.Contains(Success(await client.CallToolAsync("find_transfer_candidates", Args()))
            .GetProperty("items").EnumerateArray(), c => c.GetProperty("outgoing").GetProperty("id").GetInt32() == debitId &&
                                                         c.GetProperty("incoming").GetProperty("id").GetInt32() == paymentId);
        Assert.NotEqual(transferId, await Link(debitId, paymentId));
    }

    [Fact]
    public async Task UnlinkingRefusesATransferMissingOneOfItsTransactions()
    {
        Guid transferId;
        int debitId;
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var card = new Account { UserId = _owner, Name = "Fixture card", Currency = "NZD", Type = AccountType.CreditCard };
            db.Add(card);
            await db.SaveChangesAsync();
            transferId = Guid.NewGuid();
            db.Add(new Transfer { TransferId = transferId, Amount = 60m, Currency = "NZD", UserId = _owner,
                SourceAccountId = _accountId, DestinationAccountId = card.Id, Status = TransferStatus.Completed });
            var debit = new Transaction { AccountId = _accountId, Amount = -60m, Description = "Fixture lone side",
                TransactionDate = DateTime.UtcNow.AddDays(-1), Type = TransactionType.TransferComponent,
                TransferId = transferId, IsTransferSource = true, Source = TransactionSource.BankApi };
            db.Add(debit);
            await db.SaveChangesAsync();
            debitId = debit.Id;
        }

        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        Error(await client.CallToolAsync("unlink_transfer", Args(("transferId", transferId))), "invalidState");

        await using var check = _server.Services.CreateAsyncScope();
        var checkDb = check.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(transferId, (await checkDb.Transactions.FindAsync(debitId))!.TransferId);
        Assert.False((await checkDb.Transfers.SingleAsync(t => t.TransferId == transferId)).IsDeleted);
    }

    [Fact]
    public async Task FindsSameAmountPairsInOneAccountAndLeavesOutDismissedOnes()
    {
        int manualId, bankId, xOneId, xTwoId, refOneId, refTwoId, transferRowId, bankTransferId, dOne, dTwo, dThree, savingsId;
        // One date for the rows and the searches, so a run that crosses UTC midnight still lines up.
        var today = DateTime.UtcNow.Date;
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var savings = new Account { UserId = _owner, Name = "Fixture savings", Currency = "NZD", Type = AccountType.Savings };
            db.Add(savings);
            await db.SaveChangesAsync();
            Transaction Row(int accountId, decimal amount, int daysAgo, string description,
                TransactionSource source = TransactionSource.BankApi, string? externalId = null,
                TransactionStatus status = TransactionStatus.Cleared, string? reference = null) => new()
            {
                AccountId = accountId, Amount = amount, Description = description, Status = status, Source = source,
                ExternalId = externalId, ReferenceNumber = reference,
                // Bank rows are dated at midnight UTC; hand-entered ones carry a time of day.
                TransactionDate = today.AddDays(-daysAgo).AddHours(source == TransactionSource.Manual ? 9 : 0),
                Type = amount < 0 ? TransactionType.Expense : TransactionType.Income
            };
            // Hand-entered rows store a generated hash where bank rows keep the bank's ID.
            var manual = Row(_accountId, -25m, 5, "Fixture cafe", TransactionSource.Manual, externalId: "0f3a9c manual hash");
            var bank = Row(_accountId, -25m, 4, "FIXTURE CAFE 1234 AUCKLAND", externalId: "bank-1");
            var xOne = Row(_accountId, -7m, 30, "Fixture bakery", externalId: "bank-x1");
            var xTwo = Row(_accountId, -7m, 30, "Fixture bakery", externalId: "bank-x2");
            var refOne = Row(_accountId, -9m, 40, "Fixture parking", reference: "ref-1");
            var refTwo = Row(_accountId, -9m, 41, "Parking fee", TransactionSource.CsvImport, reference: " REF-1 ");
            var transferRow = Row(_accountId, -60m, 50, "Fixture transfer to savings", TransactionSource.Manual);
            transferRow.TransferId = Guid.NewGuid();
            transferRow.Type = TransactionType.TransferComponent;
            var bankTransfer = Row(_accountId, -60m, 50, "TFR TO SAVINGS");
            var d1 = Row(_accountId, -15m, 60, "Fixture lunch", TransactionSource.Manual);
            var d2 = Row(_accountId, -15m, 60, "Fixture lunch", TransactionSource.Manual);
            var d3 = Row(_accountId, -15m, 61, "Fixture lunch", TransactionSource.Manual);
            db.AddRange(manual, bank, xOne, xTwo, refOne, refTwo, transferRow, bankTransfer, d1, d2, d3,
                Row(_accountId, -25m, 9, "Fixture cafe again"),                                      // 4 and 5 days away
                Row(_accountId, -25m, 5, "Fixture cafe refund", status: TransactionStatus.Cancelled),
                Row(_accountId, 25m, 5, "Fixture cafe credit"),                                       // opposite sign
                Row(savings.Id, -25m, 5, "Fixture cafe on savings"),                                  // other account
                Row(_otherAccountId, -90m, 1, "Fixture grocer copy"));                                // someone else's
            await db.SaveChangesAsync();
            // Dismissals belong to a user row; the exclusion's required user is filtered with it.
            db.AddRange(
                new User { Id = _owner, Email = "owner@fixture.test", NormalizedEmail = "OWNER@FIXTURE.TEST",
                    UserName = "fixture-owner", NormalizedUserName = "FIXTURE-OWNER" },
                new User { Id = _outsider, Email = "outsider@fixture.test", NormalizedEmail = "OUTSIDER@FIXTURE.TEST",
                    UserName = "fixture-outsider", NormalizedUserName = "FIXTURE-OUTSIDER" });
            db.Add(new DuplicateExclusion { UserId = _owner, TransactionIds = $"{d1.Id},{d2.Id}" });
            db.Add(new DuplicateExclusion { UserId = _outsider, TransactionIds = $"{manual.Id},{bank.Id}" });
            await db.SaveChangesAsync();
            (manualId, bankId, xOneId, xTwoId, refOneId, refTwoId, transferRowId, bankTransferId, dOne, dTwo, dThree, savingsId) =
                (manual.Id, bank.Id, xOne.Id, xTwo.Id, refOne.Id, refTwo.Id, transferRow.Id, bankTransfer.Id, d1.Id, d2.Id, d3.Id, savings.Id);
        }

        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        using var viewerHttp = CreateHttp(_viewer);
        await using var viewer = await ConnectAsync(viewerHttp);
        using var foreignHttp = CreateHttp(_outsider);
        await using var foreign = await ConnectAsync(foreignHttp);
        var schema = (await client.ListToolsAsync()).Single(t => t.Name == "find_possible_duplicates").ProtocolTool.OutputSchema!.Value;
        static List<(int First, int Second, int Days, bool Similar, bool Reference, bool DifferentIds)> Pairs(JsonElement page) =>
            page.GetProperty("items").EnumerateArray().Select(p => (
                p.GetProperty("first").GetProperty("id").GetInt32(), p.GetProperty("second").GetProperty("id").GetInt32(),
                p.GetProperty("daysApart").GetInt32(), p.GetProperty("similarDescription").GetBoolean(),
                p.GetProperty("sameReference").GetBoolean(), p.GetProperty("differentBankIds").GetBoolean())).ToList();
        static (int, int) Ordered(int a, int b) => a < b ? (a, b) : (b, a);

        var all = Success(await client.CallToolAsync("find_possible_duplicates", Args(("pageSize", 100))));
        var errors = new List<string>();
        SchemaCheck.Validate(schema, schema, all, "find_possible_duplicates", errors);
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        var pairs = Pairs(all);
        Assert.Equal(new[]
        {
            (manualId, bankId, 1, true, false, false),
            (xOneId, xTwoId, 0, true, false, true),
            (refOneId, refTwoId, 1, false, true, false),
            (transferRowId, bankTransferId, 0, false, false, false),
            (Ordered(dOne, dThree).Item1, Ordered(dOne, dThree).Item2, 1, true, false, false),
            (Ordered(dTwo, dThree).Item1, Ordered(dTwo, dThree).Item2, 1, true, false, false)
        }.OrderBy(p => p.Item1).ThenBy(p => p.Item2), pairs.OrderBy(p => p.First).ThenBy(p => p.Second));
        // Newest first, by the earlier-added side's date.
        var firstDates = all.GetProperty("items").EnumerateArray()
            .Select(p => p.GetProperty("first").GetProperty("transactionDate").GetDateTime()).ToList();
        Assert.Equal(firstDates.OrderByDescending(d => d), firstDates);

        // One side in range is enough; a range neither side falls in finds nothing.
        var onlyBankDay = Pairs(Success(await client.CallToolAsync("find_possible_duplicates", Args(
            ("startDate", today.AddDays(-4)), ("endDate", today.AddDays(-4).AddHours(1))))));
        Assert.Equal([(manualId, bankId)], onlyBankDay.Select(p => (p.First, p.Second)));
        Assert.Empty(Pairs(Success(await client.CallToolAsync("find_possible_duplicates", Args(
            ("startDate", today.AddDays(-20)), ("endDate", today.AddDays(-15)))))));

        var firstPage = Pairs(Success(await client.CallToolAsync("find_possible_duplicates", Args(("pageSize", 2)))));
        var secondPage = Success(await client.CallToolAsync("find_possible_duplicates", Args(("pageSize", 2), ("page", 2))));
        Assert.True(secondPage.GetProperty("hasNextPage").GetBoolean());
        Assert.Equal(pairs.Skip(2).Take(2), Pairs(secondPage));
        Assert.Equal(pairs.Take(2), firstPage);

        // The viewer reads the shared account. Dismissals are each user's own, as on the web
        // duplicates page, so the viewer still sees the pair the owner dismissed.
        Assert.Equal(pairs.Select(p => (p.First, p.Second)).Append(Ordered(dOne, dTwo)).Order(),
            Pairs(Success(await viewer.CallToolAsync("find_possible_duplicates", Args(("pageSize", 100)))))
                .Select(p => (p.First, p.Second)).Order());
        Assert.Empty(Pairs(Success(await client.CallToolAsync("find_possible_duplicates", Args(("accountId", savingsId))))));
        // The other user finds only the pair in their own account, and their dismissal of the
        // owner's pair (seeded above) changes nothing for the owner.
        var foreignPair = Assert.Single(Success(await foreign.CallToolAsync("find_possible_duplicates", Args()))
            .GetProperty("items").EnumerateArray());
        Assert.Equal(_otherAccountId, foreignPair.GetProperty("first").GetProperty("accountId").GetInt32());
        Error(await foreign.CallToolAsync("find_possible_duplicates", Args(("accountId", _accountId))), "notFound");
        Error(await client.CallToolAsync("find_possible_duplicates", Args(("accountId", 0))), "positiveId");
        Error(await client.CallToolAsync("find_possible_duplicates", Args(
            ("startDate", DateTime.UtcNow.AddDays(-400)), ("endDate", DateTime.UtcNow))), "transferSearchSpan");
        Error(await client.CallToolAsync("find_possible_duplicates", Args(
            ("startDate", DateTime.UtcNow), ("endDate", DateTime.UtcNow.AddDays(-1)))), "dateRange");
    }

    [Fact]
    public void PairKeysOfDismissedGroupsNeverCollide()
    {
        var keys = PossibleDuplicates.DismissedPairKeys([
            new DuplicateExclusion { TransactionIds = "3, 1,x,2" },
            new DuplicateExclusion { TransactionIds = "5" }]);
        Assert.Equal(new[] { PossibleDuplicates.PairKey(1, 2), PossibleDuplicates.PairKey(1, 3), PossibleDuplicates.PairKey(2, 3) }
            .Order(), keys.Order());
        // Packing two 32-bit IDs: (1, 2^32 - 1) and (2, -1 wrapped) would collide without widening.
        Assert.NotEqual(PossibleDuplicates.PairKey(1, int.MaxValue), PossibleDuplicates.PairKey(2, 0));
        Assert.NotEqual(PossibleDuplicates.PairKey(1, 3), PossibleDuplicates.PairKey(2, 3));
    }

    [Theory]
    // Clocks go back from 01:00 to 00:00 on 25 October 2026, so midnight happens at 00:00Z and 01:00Z.
    [InlineData("Atlantic/Azores", 2026, 10, 24, "2026-10-25T00:00:00Z")]
    // Clocks jump from 00:00 to 01:00 on 6 September 2026, so the day starts at 01:00 (UTC-3).
    [InlineData("America/Santiago", 2026, 9, 5, "2026-09-06T04:00:00Z")]
    [InlineData("Pacific/Auckland", 2026, 5, 31, "2026-05-31T12:00:00Z")]
    public void AStatementDayEndsAtTheFirstMomentOfTheNextLocalDay(string zone, int year, int month, int day, string expected)
    {
        var end = CheckReconciliationQueryHandler.EndOfLocalDayUtc(new DateOnly(year, month, day),
            TimeZoneInfo.FindSystemTimeZoneById(zone));
        Assert.Equal(DateTime.Parse(expected, null, System.Globalization.DateTimeStyles.AdjustToUniversal), end);
        Assert.Equal(DateTimeKind.Utc, end.Kind);
    }

    [Fact]
    public async Task ComparesTheLedgerWithAStatementAndPointsAtWhatMayExplainTheGap()
    {
        int accountId, dupFirst, dupSecond, manualDupId, nextDayBankId, nextDayManualId, pendingId, cancelledId, countedBankId;
        decimal baseBalance = 1000m;
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Add(new User { Id = _owner, Email = "owner@fixture.test", NormalizedEmail = "OWNER@FIXTURE.TEST",
                UserName = "fixture-owner", NormalizedUserName = "FIXTURE-OWNER", TimeZone = "Pacific/Auckland" });
            var account = new Account { UserId = _owner, Name = "Fixture statement account", Currency = "NZD",
                Type = AccountType.Checking, CurrentBalance = baseBalance };
            db.Add(account);
            await db.SaveChangesAsync();
            Transaction Row(decimal amount, DateTime date, string description, TransactionSource source = TransactionSource.BankApi,
                TransactionStatus status = TransactionStatus.Cleared) => new()
            {
                AccountId = account.Id, Amount = amount, Description = description, Status = status, Source = source,
                TransactionDate = DateTime.SpecifyKind(date, DateTimeKind.Utc), Type = TransactionType.Expense
            };
            var countedBank = Row(-100m, new(2026, 5, 31), "Fixture rent");                               // through May 31 UTC
            var nextDayBank = Row(-40m, new(2026, 6, 1), "Fixture power");                                // June 1: not counted
            var lateManual = Row(-30m, new(2026, 5, 31, 11, 30, 0), "Fixture late dinner", TransactionSource.Manual); // 23:30 NZST
            var nextDayManual = Row(-20m, new(2026, 5, 31, 12, 30, 0), "Fixture breakfast", TransactionSource.Manual); // 00:30 June 1 NZST
            var pendingFuel = Row(-15m, new(2026, 5, 30), "Fixture pending fuel", status: TransactionStatus.Pending);
            var cancelled = Row(-999m, new(2026, 5, 20), "Fixture cancelled", status: TransactionStatus.Cancelled);
            var dupManual = Row(-50m, new(2026, 5, 20, 3, 0, 0), "Fixture gym", TransactionSource.Manual);
            var dupBank = Row(-50m, new(2026, 5, 21), "FIXTURE GYM");
            db.AddRange(countedBank, nextDayBank, lateManual, nextDayManual, pendingFuel, cancelled, dupManual, dupBank,
                Row(-80m, new(2026, 3, 1), "Fixture old purchase", TransactionSource.Manual),          // before the hints window
                Row(-40m, new(2026, 6, 2), "Fixture power"),     // pairs with the June 1 power bill, both after the statement
                Row(-12m, new(2026, 5, 28, 2, 0, 0), "Fixture voided taxi", TransactionSource.Manual, TransactionStatus.Cancelled),
                // Auckland moves to daylight time on 27 September 2026, so that day is 23 hours long.
                Row(-6m, new(2026, 9, 27, 10, 30, 0), "Fixture late snack", TransactionSource.Manual),     // 23:30 on the 27th
                Row(-7m, new(2026, 9, 27, 11, 30, 0), "Fixture early snack", TransactionSource.Manual));   // 00:30 on the 28th
            var connection = new BankConnection { UserId = _owner, AccountId = account.Id, ProviderId = "fixture" };
            db.Add(connection);
            await db.SaveChangesAsync();
            SkippedBankTransaction Skip(decimal amount, DateTime date, int? matched, string reason) =>
                new(DateTime.SpecifyKind(date, DateTimeKind.Utc), amount, $"SKIPPED {amount}", matched, reason, 0.9m);
            var gymSkip = Skip(-50m, new(2026, 5, 21), dupBank.Id, BankSyncSkipLog.LikelyDuplicate);
            db.AddRange(
                new BankSyncLog { BankConnectionId = connection.Id, Status = BankSyncStatus.Completed,
                    StartedAt = new DateTime(2026, 5, 25, 0, 0, 0, DateTimeKind.Utc), TransactionsSkipped = 4,
                    Details = new BankSyncSkipLog([
                        gymSkip,
                        Skip(-70m, new(2026, 5, 22), cancelled.Id, BankSyncSkipLog.SameProviderId), // its row no longer counts
                        Skip(-100m, new(2026, 5, 31), countedBank.Id, BankSyncSkipLog.SameProviderId), // certain and counted
                        Skip(-5m, new(2026, 6, 2), null, BankSyncSkipLog.LikelyDuplicate)]).Serialize() }, // after the statement
                new BankSyncLog { BankConnectionId = connection.Id, Status = BankSyncStatus.Completed,
                    StartedAt = new DateTime(2026, 5, 26, 0, 0, 0, DateTimeKind.Utc), TransactionsSkipped = 3,
                    // An overlapping sync saw the gym row again, and the -70 row again under another reason.
                    Details = new BankSyncSkipLog([gymSkip,
                        Skip(-70m, new(2026, 5, 22), cancelled.Id, BankSyncSkipLog.LikelyDuplicate)]).Serialize() },
                // Started the evening before the hints window (1 April), when it was already 1 April at
                // the bank in New Zealand, and skipped a row dated 1 April.
                new BankSyncLog { BankConnectionId = connection.Id, Status = BankSyncStatus.Completed,
                    StartedAt = new DateTime(2026, 3, 31, 18, 0, 0, DateTimeKind.Utc), TransactionsSkipped = 1,
                    Details = new BankSyncSkipLog([Skip(-3m, new(2026, 4, 1), null, BankSyncSkipLog.LikelyDuplicate)]).Serialize() },
                // The rent replayed with its own bank ID (certain, counted) alongside a second identical
                // rent debit the sync took for it (likely duplicate): the second must still be listed.
                new BankSyncLog { BankConnectionId = connection.Id, Status = BankSyncStatus.Completed,
                    StartedAt = new DateTime(2026, 5, 27, 0, 0, 0, DateTimeKind.Utc), TransactionsSkipped = 2,
                    Details = new BankSyncSkipLog([
                        Skip(-100m, new(2026, 5, 31), countedBank.Id, BankSyncSkipLog.SameProviderId),
                        Skip(-100m, new(2026, 5, 31), countedBank.Id, BankSyncSkipLog.LikelyDuplicate)]).Serialize() });
            await db.SaveChangesAsync();
            (accountId, dupFirst, dupSecond, manualDupId, nextDayBankId, nextDayManualId, pendingId, cancelledId, countedBankId) =
                (account.Id, dupManual.Id, dupBank.Id, dupManual.Id, nextDayBank.Id, nextDayManual.Id, pendingFuel.Id, cancelled.Id, countedBank.Id);
        }

        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        var schema = (await client.ListToolsAsync()).Single(t => t.Name == "check_reconciliation").ProtocolTool.OutputSchema!.Value;
        async Task<JsonElement> Check(decimal balance, params (string, object?)[] more) => Success(await client.CallToolAsync(
            "check_reconciliation", Args([("accountId", accountId), ("statementBalance", balance), ("statementDate", "2026-05-31"), .. more])));
        static List<(int Id, bool Explains)> Items(JsonElement hint) => hint.GetProperty("items").EnumerateArray()
            .Select(i => (i.GetProperty("transaction").GetProperty("id").GetInt32(), i.GetProperty("explainsDifference").GetBoolean()))
            .ToList();

        // Counted: rent, the 23:30 dinner, pending fuel, both gym rows and the March purchase. Not
        // counted: June 1 rows, including the breakfast entered at 00:30 June 1 Auckland time (12:30 May 31 UTC).
        const decimal ledger = 1000m - 100m - 30m - 15m - 50m - 50m - 80m;
        var result = await Check(ledger + 50m);
        var errors = new List<string>();
        SchemaCheck.Validate(schema, schema, result, "check_reconciliation", errors);
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        Assert.Equal("statement", result.GetProperty("mode").GetString());
        Assert.Equal("Pacific/Auckland", result.GetProperty("statementTimeZone").GetString());
        Assert.Equal(ledger, result.GetProperty("ledgerBalance").GetDecimal());
        Assert.Equal(ledger + 50m, result.GetProperty("comparedBalance").GetDecimal());
        Assert.Equal(-50m, result.GetProperty("difference").GetDecimal());
        Assert.False(result.GetProperty("balanced").GetBoolean());
        Assert.False(result.GetProperty("matchesWithOppositeSign").GetBoolean());
        Assert.Equal(new DateTime(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc), result.GetProperty("hintsFromUtc").GetDateTime().ToUniversalTime());

        // The ledger is 50 lower than the statement: one copy of the gym payment accounts for it.
        var duplicate = Assert.Single(result.GetProperty("possibleDuplicates").GetProperty("items").EnumerateArray());
        Assert.Equal(dupFirst, duplicate.GetProperty("pair").GetProperty("first").GetProperty("id").GetInt32());
        Assert.Equal(dupSecond, duplicate.GetProperty("pair").GetProperty("second").GetProperty("id").GetInt32());
        Assert.True(duplicate.GetProperty("explainsDifference").GetBoolean());
        var manual = result.GetProperty("manual");
        Assert.Equal(2, manual.GetProperty("count").GetInt32());
        Assert.Equal(-80m, manual.GetProperty("total").GetDecimal());
        Assert.Contains((manualDupId, true), Items(manual));
        var pending = result.GetProperty("pending");
        Assert.Equal([(pendingId, false)], Items(pending));
        Assert.False(pending.GetProperty("totalExplainsDifference").GetBoolean());
        var dayAfter = result.GetProperty("datedDayAfterStatement");
        Assert.Equal(new[] { nextDayBankId, nextDayManualId }.Order(), Items(dayAfter).Select(i => i.Id).Order());
        Assert.Equal(-60m, dayAfter.GetProperty("total").GetDecimal());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("datedOnOrAfterBankBalanceDay").ValueKind);

        // Skipped rows: the gym skip once despite two syncs, and the skip whose matched row was
        // cancelled. The certain skip of a counted row and the skip after the statement are left out.
        var skipped = result.GetProperty("skippedBySync");
        Assert.Equal(4, skipped.GetProperty("count").GetInt32());
        Assert.False(skipped.GetProperty("complete").GetBoolean());
        var skippedRows = skipped.GetProperty("items").EnumerateArray()
            .Select(i => (i.GetProperty("amount").GetDecimal(),
                i.GetProperty("matchedTransactionId").ValueKind == JsonValueKind.Null ? (int?)null : i.GetProperty("matchedTransactionId").GetInt32(),
                i.GetProperty("matchedTransactionCounted").GetBoolean(), i.GetProperty("reason").GetString())).ToList();
        Assert.Equal([(-100m, (int?)countedBankId, true, "likelyDuplicate"), (-70m, cancelledId, false, "sameProviderId"),
            (-50m, dupSecond, true, "likelyDuplicate"), (-3m, null, false, "likelyDuplicate")], skippedRows);

        // A missing row explains the gap when the ledger is higher by its amount.
        var missingPower = await Check(ledger - 70m);
        Assert.True(missingPower.GetProperty("skippedBySync").GetProperty("items").EnumerateArray()
            .Single(i => i.GetProperty("amount").GetDecimal() == -70m).GetProperty("explainsDifference").GetBoolean());
        var missingNextDay = await Check(ledger - 40m);
        Assert.Contains((nextDayBankId, true), Items(missingNextDay.GetProperty("datedDayAfterStatement")));
        Assert.True((await Check(ledger - 60m)).GetProperty("datedDayAfterStatement").GetProperty("totalExplainsDifference").GetBoolean());
        Assert.True((await Check(ledger + 15m)).GetProperty("pending").GetProperty("totalExplainsDifference").GetBoolean());

        var springDay = Success(await client.CallToolAsync("check_reconciliation", Args(("accountId", accountId),
            ("statementBalance", 0m), ("statementDate", "2026-09-26"))));
        Assert.Equal(["Fixture late snack"], springDay.GetProperty("datedDayAfterStatement").GetProperty("items").EnumerateArray()
            .Select(i => i.GetProperty("transaction").GetProperty("description").GetString()));

        Assert.True((await Check(ledger)).GetProperty("balanced").GetBoolean());
        Assert.True((await Check(-ledger)).GetProperty("matchesWithOppositeSign").GetBoolean());
        Assert.True((await Check(ledger, ("negateComparedBalance", true))).GetProperty("matchesWithOppositeSign").GetBoolean());
        var negated = await Check(-ledger, ("negateComparedBalance", true));
        Assert.True(negated.GetProperty("balanced").GetBoolean());
        Assert.True(negated.GetProperty("comparedBalanceNegated").GetBoolean());
        Assert.Equal(ledger, negated.GetProperty("comparedBalance").GetDecimal());

        // A shorter look-back leaves out the older gym pair and the March row.
        var recent = await Check(ledger + 50m, ("lookbackDays", 5));
        Assert.Empty(recent.GetProperty("possibleDuplicates").GetProperty("items").EnumerateArray());
        Assert.Equal(1, recent.GetProperty("manual").GetProperty("count").GetInt32());

        // In a time zone behind UTC, a hand-entered row at exactly midnight UTC on June 1 was made on
        // the evening of May 31 and counts; the breakfast (08:30 May 31 in New York) now counts too.
        int eveningId, generatedId;
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.Users.SingleAsync(u => u.Id == _owner)).TimeZone = "America/New_York";
            var evening = new Transaction { AccountId = accountId, Amount = -9m, Description = "Fixture evening taxi",
                TransactionDate = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc), Source = TransactionSource.Manual,
                Type = TransactionType.Expense };
            // A transfer side the app generated from a June 1 bank row: marked hand-entered, but dated
            // by the bank's calendar day, so it belongs to June 1 wherever the user lives.
            var generated = new Transaction { AccountId = accountId, Amount = -11m, Description = "Fixture generated transfer side",
                TransactionDate = new DateTime(2026, 6, 1, 0, 0, 0, DateTimeKind.Utc), Source = TransactionSource.Manual,
                Type = TransactionType.TransferComponent, TransferId = Guid.NewGuid() };
            db.AddRange(evening, generated);
            await db.SaveChangesAsync();
            (eveningId, generatedId) = (evening.Id, generated.Id);
        }
        var newYork = await Check(0m);
        Assert.Equal("America/New_York", newYork.GetProperty("statementTimeZone").GetString());
        Assert.Equal(ledger - 20m - 9m, newYork.GetProperty("ledgerBalance").GetDecimal());
        var newYorkNextDay = Items(newYork.GetProperty("datedDayAfterStatement")).Select(i => i.Id).ToList();
        Assert.DoesNotContain(eveningId, newYorkNextDay);
        Assert.Contains(generatedId, newYorkNextDay);

        // Nothing was written: amounts and the stored base balance are as seeded.
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(baseBalance, (await db.Accounts.FindAsync(accountId))!.CurrentBalance);
            Assert.Equal(-100m, (await db.Transactions.FindAsync(countedBankId))!.Amount);
        }

        Error(await client.CallToolAsync("check_reconciliation", Args(("accountId", accountId))), "noBalanceToCompare");
        Error(await client.CallToolAsync("check_reconciliation", Args(("accountId", accountId), ("statementBalance", 5m))),
            "statementBalanceAndDate");
        Error(await client.CallToolAsync("check_reconciliation", Args(("accountId", accountId), ("statementDate", "2026-05-31"))),
            "statementBalanceAndDate");
        Error(await client.CallToolAsync("check_reconciliation", Args(("accountId", accountId), ("statementBalance", 5m),
            ("statementDate", "2026-05-31"), ("lookbackDays", 0))), "lookbackDays");
        Error(await client.CallToolAsync("check_reconciliation", Args(("accountId", _otherAccountId), ("statementBalance", 5m),
            ("statementDate", "2026-05-31"))), "notFound");
        Error(await client.CallToolAsync("check_reconciliation", Args(("accountId", 0))), "positiveId");
    }

    [Fact]
    public async Task ComparesTheWholeLedgerWithTheBankReportedBalanceForTheConnectionOwnerOnly()
    {
        int todayId;
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var today = new Transaction { AccountId = _accountId, Amount = -5m, Description = "Fixture coffee today",
                TransactionDate = DateTime.UtcNow.Date, Type = TransactionType.Expense, Source = TransactionSource.BankApi };
            db.Add(today);
            await db.SaveChangesAsync();
            todayId = today.Id;
        }

        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        using var viewerHttp = CreateHttp(_viewer);
        await using var viewer = await ConnectAsync(viewerHttp);
        var ledger = Success(await client.CallToolAsync("get_account", Args(("accountId", _accountId))))
            .GetProperty("ledgerBalance").GetDecimal();

        var result = Success(await client.CallToolAsync("check_reconciliation", Args(("accountId", _accountId))));
        Assert.Equal("bankReported", result.GetProperty("mode").GetString());
        Assert.Equal(ledger, result.GetProperty("ledgerBalance").GetDecimal());
        Assert.Equal(1234.56m, result.GetProperty("comparedBalance").GetDecimal());
        Assert.Equal(ledger - 1234.56m, result.GetProperty("difference").GetDecimal());
        Assert.Equal(1200m, result.GetProperty("bankAvailableBalance").GetDecimal());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("statementDate").ValueKind);
        Assert.Equal(JsonValueKind.Null, result.GetProperty("datedDayAfterStatement").ValueKind);
        Assert.Contains(result.GetProperty("datedOnOrAfterBankBalanceDay").GetProperty("items").EnumerateArray(),
            i => i.GetProperty("transaction").GetProperty("id").GetInt32() == todayId);
        var skipped = result.GetProperty("skippedBySync");
        Assert.Equal(0, skipped.GetProperty("count").GetInt32());
        Assert.True(skipped.GetProperty("complete").GetBoolean());

        // With the bank and the ledger equal there is nothing to explain, even though today's rows
        // (-5 and +5) add up to the zero gap.
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Add(new Transaction { AccountId = _accountId, Amount = 5m, Description = "Fixture refund today",
                TransactionDate = DateTime.UtcNow.Date, Type = TransactionType.Income, Source = TransactionSource.BankApi });
            await db.SaveChangesAsync();
            (await db.BankConnections.SingleAsync(c => c.Id == _connectionId)).ProviderBalance = ledger + 5m;
            await db.SaveChangesAsync();
        }
        var level = Success(await client.CallToolAsync("check_reconciliation", Args(("accountId", _accountId))));
        Assert.True(level.GetProperty("balanced").GetBoolean());
        var sameDay = level.GetProperty("datedOnOrAfterBankBalanceDay");
        Assert.Equal(0m, sameDay.GetProperty("total").GetDecimal());
        Assert.False(sameDay.GetProperty("totalExplainsDifference").GetBoolean());

        // The viewer cannot see the bank's balance, but can check a statement; sync logs stay hidden.
        Error(await viewer.CallToolAsync("check_reconciliation", Args(("accountId", _accountId))), "noBalanceToCompare");
        var viewed = Success(await viewer.CallToolAsync("check_reconciliation", Args(("accountId", _accountId),
            ("statementBalance", 0m), ("statementDate", DateTime.UtcNow.ToString("yyyy-MM-dd")))));
        Assert.Equal(JsonValueKind.Null, viewed.GetProperty("skippedBySync").ValueKind);

        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.BankConnections.SingleAsync(c => c.Id == _connectionId)).ProviderBalanceCurrency = "USD";
            await db.SaveChangesAsync();
        }
        Error(await client.CallToolAsync("check_reconciliation", Args(("accountId", _accountId))), "balanceCurrencyMismatch");
    }

    [Fact]
    public async Task ImportsOnlyApprovedRowsOnceAndUndoesTheBatch()
    {
        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        using var managerHttp = CreateHttp(_manager);
        await using var manager = await ConnectAsync(managerHttp);
        var schemas = (await client.ListToolsAsync()).ToDictionary(t => t.Name, t => t.ProtocolTool.OutputSchema!.Value);
        void MatchesSchema(string tool, JsonElement result)
        {
            var errors = new List<string>();
            SchemaCheck.Validate(schemas[tool], schemas[tool], result, tool, errors);
            Assert.True(errors.Count == 0, string.Join("\n", errors));
        }
        async Task<decimal> Ledger() => Success(await client.CallToolAsync("get_account",
            Args(("accountId", _accountId)))).GetProperty("ledgerBalance").GetDecimal();
        decimal storedBase;
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            // The fixture's bank connection would cover recent dates; this test is about accounts without one.
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            storedBase = (await db.Accounts.FindAsync(_accountId))!.CurrentBalance;
            (await db.BankConnections.FindAsync(_connectionId))!.IsActive = false;
            await db.SaveChangesAsync();
        }
        var before = await Ledger();

        // The fixture has "Fixture grocer" -32 yesterday and "Fixture grocer second" -44 two days ago.
        var yesterday = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-1)).ToString("yyyy-MM-dd");
        var rows = new object[]
        {
            new { date = yesterday, amount = -32m, description = "FIXTURE GROCER 4021" },  // duplicate
            new { date = yesterday, amount = -32m, description = "Fixture grocer" },       // a second one: new
            new { date = yesterday, amount = -44m, description = "Parking" },              // possible duplicate
            new { date = yesterday, amount = 250m, description = "Refund", reference = "R-1" } // new
        };
        Dictionary<string, object?> PreviewArgs(object[] r) => Args(("accountId", _accountId), ("currency", "nzd"), ("rows", r));

        Error(await client.CallToolAsync("preview_transaction_import", Args(("accountId", _accountId), ("currency", "USD"),
            ("rows", rows))), "importCurrency");
        Error(await client.CallToolAsync("preview_transaction_import", PreviewArgs(
            [new { date = yesterday, amount = -1.234m, description = "Bad" }])), "importRows");
        Error(await client.CallToolAsync("preview_transaction_import", PreviewArgs(
            [new { date = yesterday, amount = -1m, description = "Nul\u0000byte" }])), "importRows");
        Error(await manager.CallToolAsync("preview_transaction_import", PreviewArgs(rows)), "notFound");

        var preview = Success(await client.CallToolAsync("preview_transaction_import", PreviewArgs(rows)));
        MatchesSchema("preview_transaction_import", preview);
        var verdicts = preview.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("status").GetString()).ToArray();
        Assert.Equal(new[] { "Duplicate", "New", "PossibleDuplicate", "New" }, verdicts);
        Assert.Equal(_transactionId, preview.GetProperty("rows")[0].GetProperty("match").GetProperty("transactionId").GetInt32());
        Assert.Equal(218m, preview.GetProperty("newRowsTotal").GetDecimal());
        Assert.Equal(before, preview.GetProperty("ledgerBalance").GetDecimal());
        Assert.Equal(before, await Ledger());
        var previewId = preview.GetProperty("previewId").GetGuid();

        Error(await client.CallToolAsync("commit_transaction_import", Args(("previewId", previewId), ("rowIndexes", new[] { 4 }))),
            "importSelection");
        Error(await manager.CallToolAsync("commit_transaction_import", Args(("previewId", previewId), ("rowIndexes", new[] { 1 }))),
            "notFound");
        var committed = Success(await client.CallToolAsync("commit_transaction_import",
            Args(("previewId", previewId), ("rowIndexes", new[] { 3, 1 }))));
        MatchesSchema("commit_transaction_import", committed);
        Assert.False(committed.GetProperty("alreadyCommitted").GetBoolean());
        Assert.Equal(218m, committed.GetProperty("ledgerChange").GetDecimal());
        Assert.Equal(before + 218m, await Ledger());
        var ids = committed.GetProperty("transactions").EnumerateArray().Select(t => t.GetProperty("transactionId").GetInt32()).ToArray();
        var batchId = committed.GetProperty("batchId").GetGuid();

        // The batch can be found again, by the owner only.
        var listed = Success(await client.CallToolAsync("list_transaction_imports", Args(("accountId", _accountId))));
        MatchesSchema("list_transaction_imports", listed);
        var batch = Assert.Single(listed.GetProperty("items").EnumerateArray());
        Assert.Equal(batchId, batch.GetProperty("batchId").GetGuid());
        Assert.Equal("Fixture checking", batch.GetProperty("accountName").GetString());
        Assert.Equal(2, batch.GetProperty("transactionCount").GetInt32());
        Assert.Equal(218m, batch.GetProperty("total").GetDecimal());
        Assert.Equal(yesterday, batch.GetProperty("firstDate").GetString());
        Assert.Equal(yesterday, batch.GetProperty("lastDate").GetString());
        Assert.Equal(JsonValueKind.Null, batch.GetProperty("undoneAt").ValueKind);
        Assert.Empty(Success(await manager.CallToolAsync("list_transaction_imports", Args())).GetProperty("items").EnumerateArray());
        Assert.Empty(Success(await client.CallToolAsync("list_transaction_imports", Args(("accountId", _otherAccountId))))
            .GetProperty("items").EnumerateArray());

        // Repeating the commit returns the same batch; a different selection is refused.
        var again = Success(await client.CallToolAsync("commit_transaction_import",
            Args(("previewId", previewId), ("rowIndexes", new[] { 1, 3 }))));
        Assert.True(again.GetProperty("alreadyCommitted").GetBoolean());
        Assert.Equal(ids, again.GetProperty("transactions").EnumerateArray().Select(t => t.GetProperty("transactionId").GetInt32()));
        Error(await client.CallToolAsync("commit_transaction_import", Args(("previewId", previewId), ("rowIndexes", new[] { 1 }))),
            "importCommitted");
        Assert.Equal(before + 218m, await Ledger());

        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var created = await db.Transactions.Where(t => ids.Contains(t.Id)).ToListAsync();
            Assert.Equal(2, created.Count);
            Assert.All(created, t =>
            {
                Assert.False(t.IsReviewed);
                Assert.Equal(TransactionSource.Import, t.Source);
                Assert.Equal(batchId, t.ImportBatchId);
            });
            Assert.Equal("R-1", created.Single(t => t.Amount == 250m).ReferenceNumber);
            Assert.Equal(storedBase, (await db.Accounts.FindAsync(_accountId))!.CurrentBalance);
        }

        // A preview whose account, currency or matched transaction changed, or that expired, commits nothing.
        Guid NewPreview(JsonElement result) => result.GetProperty("previewId").GetGuid();
        var expired = NewPreview(Success(await client.CallToolAsync("preview_transaction_import",
            PreviewArgs([new { date = yesterday, amount = -8m, description = "Expired" }]))));
        var movedMatch = NewPreview(Success(await client.CallToolAsync("preview_transaction_import",
            PreviewArgs([new { date = yesterday, amount = -32m, description = "Fixture grocer" }]))));
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.TransactionImports.FindAsync(expired))!.ExpiresAt = DateTime.UtcNow.AddMinutes(-1);
            // Same matched ID and verdict, but the transaction the user saw now reads differently.
            (await db.Transactions.FindAsync(_transactionId))!.Description = "Fixture grocer (edited)";
            await db.SaveChangesAsync();
        }
        Error(await client.CallToolAsync("commit_transaction_import", Args(("previewId", movedMatch), ("rowIndexes", new[] { 0 }))),
            "previewStale");

        var currency = NewPreview(Success(await client.CallToolAsync("preview_transaction_import",
            PreviewArgs([new { date = yesterday, amount = -7m, description = "Currency" }]))));
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.Accounts.FindAsync(_accountId))!.Currency = "AUD";
            await db.SaveChangesAsync();
        }
        Error(await client.CallToolAsync("commit_transaction_import", Args(("previewId", currency), ("rowIndexes", new[] { 0 }))),
            "previewStale");
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            (await db.Accounts.FindAsync(_accountId))!.Currency = "NZD";
            await db.SaveChangesAsync();
        }

        var stale = NewPreview(Success(await client.CallToolAsync("preview_transaction_import",
            PreviewArgs([new { date = yesterday, amount = -9m, description = "Stale" }]))));
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Add(new Transaction { AccountId = _accountId, Amount = -1m, Description = "Synced meanwhile",
                TransactionDate = DateTime.UtcNow, Type = TransactionType.Expense });
            await db.SaveChangesAsync();
        }
        Error(await client.CallToolAsync("commit_transaction_import", Args(("previewId", stale), ("rowIndexes", new[] { 0 }))),
            "previewStale");
        Error(await client.CallToolAsync("commit_transaction_import", Args(("previewId", expired), ("rowIndexes", new[] { 0 }))),
            "previewExpired");
        var afterSync = await Ledger();
        Assert.Equal(before + 218m - 1m, afterSync);

        // Undo removes the whole batch once; a manager share cannot.
        Error(await manager.CallToolAsync("undo_transaction_import", Args(("batchId", batchId))), "notFound");
        var undone = Success(await client.CallToolAsync("undo_transaction_import", Args(("batchId", batchId))));
        MatchesSchema("undo_transaction_import", undone);
        Assert.Equal(2, undone.GetProperty("removedCount").GetInt32());
        Assert.Equal(-218m, undone.GetProperty("ledgerChange").GetDecimal());
        Assert.Equal(afterSync - 218m, await Ledger());
        Assert.True(Success(await client.CallToolAsync("undo_transaction_import", Args(("batchId", batchId))))
            .GetProperty("alreadyUndone").GetBoolean());
        Assert.Equal(afterSync - 218m, await Ledger());

        // An undone batch is still listed, with its original count and total.
        var afterUndo = Assert.Single(Success(await client.CallToolAsync("list_transaction_imports", Args()))
            .GetProperty("items").EnumerateArray());
        Assert.Equal(2, afterUndo.GetProperty("transactionCount").GetInt32());
        Assert.Equal(218m, afterUndo.GetProperty("total").GetDecimal());
        Assert.NotEqual(JsonValueKind.Null, afterUndo.GetProperty("undoneAt").ValueKind);
    }

    [Fact]
    public async Task TheOwnerSeesTheBankReportedBalanceBesideTheUnchangedLedger()
    {
        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        decimal expectedLedger;
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            expectedLedger = (await db.Accounts.FindAsync(_accountId))!.CurrentBalance +
                db.Transactions.Where(t => t.AccountId == _accountId && t.Status != TransactionStatus.Cancelled).Sum(t => t.Amount);
        }

        var account = Success(await client.CallToolAsync("get_account", Args(("accountId", _accountId))));
        Assert.Equal(expectedLedger, account.GetProperty("ledgerBalance").GetDecimal());
        var reported = account.GetProperty("bankReportedBalance");
        Assert.Equal(1234.56m, reported.GetProperty("balance").GetDecimal());
        Assert.Equal(1200m, reported.GetProperty("availableBalance").GetDecimal());
        Assert.Equal("NZD", reported.GetProperty("currency").GetString());
        Assert.True(reported.GetProperty("asOfUtc").GetDateTime() < reported.GetProperty("fetchedAtUtc").GetDateTime());

        var listed = Success(await client.CallToolAsync("list_accounts", Args()));
        var row = listed.GetProperty("items").EnumerateArray().Single(a => a.GetProperty("id").GetInt32() == _accountId);
        Assert.Equal(1234.56m, row.GetProperty("bankReportedBalance").GetProperty("balance").GetDecimal());

        // A provider that does not say when it refreshed the balance leaves asOfUtc and
        // availableBalance null, and the result still matches the output schema.
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var connection = await db.BankConnections.SingleAsync(c => c.Id == _connectionId);
            connection.ProviderBalanceAsOf = null;
            connection.ProviderAvailableBalance = null;
            await db.SaveChangesAsync();
        }
        var schema = (await client.ListToolsAsync()).Single(t => t.Name == "get_account").ProtocolTool.OutputSchema!.Value;
        var unknownAge = Success(await client.CallToolAsync("get_account", Args(("accountId", _accountId))));
        var errors = new List<string>();
        SchemaCheck.Validate(schema, schema, unknownAge, "get_account", errors);
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        var unknown = unknownAge.GetProperty("bankReportedBalance");
        Assert.Equal(1234.56m, unknown.GetProperty("balance").GetDecimal());
        Assert.Equal(JsonValueKind.Null, unknown.GetProperty("asOfUtc").ValueKind);
        Assert.Equal(JsonValueKind.Null, unknown.GetProperty("availableBalance").ValueKind);
    }

    [Fact]
    public async Task SyncJobStatusListsTheSkippedRowsOfTheCallersOwnConnectionsOnly()
    {
        int ownLog, foreignLog;
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var foreignConnection = new BankConnection { UserId = _outsider, AccountId = _otherAccountId, ProviderId = "fixture" };
            db.Add(foreignConnection);
            await db.SaveChangesAsync();
            var skipped = new BankSyncSkipLog([
                new SkippedBankTransaction(DateTime.UtcNow.Date.AddDays(-1), -32m, "FIXTURE GROCER", _transactionId,
                    BankSyncSkipLog.SameProviderId, 1m)
            ]);
            var ownSync = new BankSyncLog { BankConnectionId = _connectionId, Status = BankSyncStatus.Completed,
                StartedAt = DateTime.UtcNow, TransactionsSkipped = 2, Details = skipped.Serialize() };
            var foreign = new BankSyncLog { BankConnectionId = foreignConnection.Id, Status = BankSyncStatus.Completed,
                StartedAt = DateTime.UtcNow, TransactionsSkipped = 1, Details = skipped.Serialize() };
            db.AddRange(ownSync, foreign);
            await db.SaveChangesAsync();
            (ownLog, foreignLog) = (ownSync.Id, foreign.Id);
        }

        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        var schema = (await client.ListToolsAsync()).Single(t => t.Name == "get_sync_job_status").ProtocolTool.OutputSchema!.Value;
        var jobId = Success(await client.CallToolAsync("sync_all_bank_connections", Args())).GetProperty("jobId").GetString()!;
        _jobs.Finish(jobId, successful: true,
            new BankSyncConnectionResultDto(_connectionId, ownLog, true, 0, 2),
            new BankSyncConnectionResultDto(999, foreignLog, true, 0, 1),
            new BankSyncConnectionResultDto(1000, null, false, 0, 0));

        var status = Success(await client.CallToolAsync("get_sync_job_status", Args(("jobId", jobId))));
        var errors = new List<string>();
        SchemaCheck.Validate(schema, schema, status, "get_sync_job_status", errors);
        Assert.True(errors.Count == 0, string.Join("\n", errors));
        SchemaCheck.AllPropertiesRequired(schema, schema, "get_sync_job_status");

        var connections = status.GetProperty("connections").EnumerateArray().ToArray();
        Assert.Equal(3, connections.Length);
        var own = connections[0];
        Assert.Equal(ownLog, own.GetProperty("syncLogId").GetInt32());
        var row = Assert.Single(own.GetProperty("skippedTransactions").EnumerateArray());
        Assert.Equal(_transactionId, row.GetProperty("matchedTransactionId").GetInt32());
        Assert.Equal(-32m, row.GetProperty("amount").GetDecimal());
        Assert.Equal("sameProviderId", row.GetProperty("reason").GetString());
        // Two were skipped but only one is listed.
        Assert.False(own.GetProperty("skippedListComplete").GetBoolean());

        // Another user's log is never read, even if its ID turns up in a job.
        Assert.Empty(connections[1].GetProperty("skippedTransactions").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, connections[1].GetProperty("syncLogId").ValueKind);
        Assert.Equal(JsonValueKind.Null, connections[2].GetProperty("syncLogId").ValueKind);
        Assert.False(connections[1].GetProperty("skippedListComplete").GetBoolean());
        Assert.False(connections[2].GetProperty("succeeded").GetBoolean());
        Assert.True(connections[2].GetProperty("skippedListComplete").GetBoolean());
    }

    [Fact]
    public async Task RowsTheBankSyncWillFetchCannotBeImported()
    {
        // The fixture account's connection last synced yesterday; its next sync re-fetches from three
        // days before that.
        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        string Day(int daysAgo) => DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-daysAgo)).ToString("yyyy-MM-dd");
        var preview = Success(await client.CallToolAsync("preview_transaction_import", Args(("accountId", _accountId),
            ("currency", "NZD"), ("rows", new object[]
            {
                new { date = Day(3), amount = -15m, description = "Recent" },
                new { date = Day(20), amount = -25m, description = "Old statement row" }
            }))));

        var covered = preview.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("coveredByBankSync").GetBoolean()).ToArray();
        Assert.Equal(new[] { true, false }, covered);
        Assert.Equal(Day(5), preview.GetProperty("bankSyncCoversFrom").GetString());
        Assert.Equal(-25m, preview.GetProperty("newRowsTotal").GetDecimal());

        var previewId = preview.GetProperty("previewId").GetGuid();
        Error(await client.CallToolAsync("commit_transaction_import", Args(("previewId", previewId), ("rowIndexes", new[] { 0, 1 }))),
            "importCoveredBySync");
        var receipt = Success(await client.CallToolAsync("commit_transaction_import",
            Args(("previewId", previewId), ("rowIndexes", new[] { 1 }))));
        Assert.Equal(-25m, receipt.GetProperty("ledgerChange").GetDecimal());
    }

    [Fact]
    public async Task UndoRefusesABatchWithATransactionLinkedSinceAndRemovesNothing()
    {
        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        var day = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-10)).ToString("yyyy-MM-dd");
        var preview = Success(await client.CallToolAsync("preview_transaction_import", Args(("accountId", _accountId),
            ("currency", "NZD"), ("rows", new object[]
            {
                new { date = day, amount = -70m, description = "Card repayment" },
                new { date = day, amount = -5m, description = "Fee" }
            }))));
        var receipt = Success(await client.CallToolAsync("commit_transaction_import",
            Args(("previewId", preview.GetProperty("previewId").GetGuid()), ("rowIndexes", new[] { 0, 1 }))));
        var ids = receipt.GetProperty("transactions").EnumerateArray().Select(t => t.GetProperty("transactionId").GetInt32()).ToArray();

        var batchId = receipt.GetProperty("batchId").GetGuid();
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            // Categorization matched the fee to a recurring pattern.
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.Add(RecurringOccurrence.CreatePosted(1, DateTime.UtcNow.AddDays(-10), -5m, ids[1], DateTime.UtcNow.AddDays(-10), -5m));
            await db.SaveChangesAsync();
        }
        Error(await client.CallToolAsync("undo_transaction_import", Args(("batchId", batchId))), "importNotUndoable");

        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            db.RemoveRange(db.RecurringOccurrences);
            (await db.Transactions.FindAsync(ids[0]))!.TransferId = Guid.NewGuid();
            await db.SaveChangesAsync();
        }
        Error(await client.CallToolAsync("undo_transaction_import", Args(("batchId", batchId))), "importNotUndoable");
        await using (var check = _server.Services.CreateAsyncScope())
        {
            var db = check.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            Assert.Equal(2, await db.Transactions.CountAsync(t => ids.Contains(t.Id)));
        }
    }

    [Fact]
    public async Task CreatesUpdatesAndPreviewsPersonalRulesWithoutAssigningTransactions()
    {
        using var http = CreateHttp(_owner);
        http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("pt-BR");
        await using var client = await ConnectAsync(http);
        var rule = new
        {
            name = "Grocer draft",
            categoryId = _categoryId,
            conditions = new[]
            {
                new { field = (int)RuleConditionField.Description, @operator = (int)RuleConditionOperator.Regex,
                    value = "^FIXTURE GROCER", isCaseSensitive = false },
                new { field = (int)RuleConditionField.Amount, @operator = (int)RuleConditionOperator.GreaterThan,
                    value = "31.50", isCaseSensitive = false }
            }
        };
        var preview = Success(await client.CallToolAsync("test_rule", Args(("draft", rule))));
        Assert.Equal(2, preview.GetProperty("returnedMatches").GetInt32());

        var created = Success(await client.CallToolAsync("create_rule", Args(("rule", rule))));
        var ruleId = created.GetProperty("id").GetInt32();
        Assert.False(created.GetProperty("isActive").GetBoolean());

        var updated = Success(await client.CallToolAsync("update_rule", Args(("ruleId", ruleId), ("rule", new
        {
            name = "Grocer enabled",
            categoryId = _categoryId,
            pattern = "grocer",
            isActive = true
        }))));
        Assert.True(updated.GetProperty("isActive").GetBoolean());
        var read = Success(await client.CallToolAsync("get_transaction", Args(("transactionId", _transactionId))));
        Assert.True(!read.TryGetProperty("categoryId", out var categoryId) || categoryId.ValueKind == JsonValueKind.Null);

        Error(await client.CallToolAsync("create_rule", Args(("rule", new
        {
            name = "Ignored limit", categoryId = _categoryId, minAmount = 100m,
            conditions = new[] { new { field = (int)RuleConditionField.Description,
                @operator = (int)RuleConditionOperator.Contains, value = "GROCER", isCaseSensitive = false } }
        }))), "ruleConditions");
        Error(await client.CallToolAsync("create_rule", Args(("rule", new
        {
            name = "Comma amount", categoryId = _categoryId,
            conditions = new[] { new { field = (int)RuleConditionField.Amount,
                @operator = (int)RuleConditionOperator.GreaterThan, value = "31,50", isCaseSensitive = false } }
        }))), "ruleConditions");

        using var foreignHttp = CreateHttp(_outsider);
        await using var foreign = await ConnectAsync(foreignHttp);
        Error(await foreign.CallToolAsync("test_rule", Args(("ruleId", ruleId))), "notFound");
        Error(await foreign.CallToolAsync("update_rule", Args(("ruleId", ruleId), ("rule", new
        {
            name = "Stolen", categoryId = _categoryId, pattern = "x"
        }))), "notFound");
    }

    [Fact]
    public async Task UpdatingARuleKeepsAStoredLegacyRegexThatTheLinearEngineRejects()
    {
        int ruleId;
        await using (var scope = _server.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var legacy = new CategorizationRule
            {
                UserId = _owner, Name = "Legacy lookahead", CategoryId = _categoryId, Type = RuleType.Regex,
                Pattern = "^FIXTURE(?= GROCER)", IsActive = true
            };
            db.Add(legacy);
            await db.SaveChangesAsync();
            ruleId = legacy.Id;
        }

        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        var updated = Success(await client.CallToolAsync("update_rule", Args(("ruleId", ruleId), ("rule", new
        {
            name = "Legacy lookahead disabled", categoryId = _categoryId, type = (int)RuleType.Regex,
            pattern = "^FIXTURE(?= GROCER)", isActive = false
        }))));
        Assert.False(updated.GetProperty("isActive").GetBoolean());

        Error(await client.CallToolAsync("update_rule", Args(("ruleId", ruleId), ("rule", new
        {
            name = "New lookahead", categoryId = _categoryId, type = (int)RuleType.Regex, pattern = "^OTHER(?= X)"
        }))), "rulePattern");
    }

    [Fact]
    public async Task ValidatesFiltersAndSanitizesFailures()
    {
        using var http = CreateHttp(_owner);
        http.DefaultRequestHeaders.AcceptLanguage.ParseAdd("pt-BR");
        await using var client = await ConnectAsync(http);
        var invalidPage = Error(await client.CallToolAsync("list_transactions", Args(("pageSize", 101))), "pageSize");
        Assert.Contains("limite", invalidPage.GetProperty("message").GetString()!);
        Error(await client.CallToolAsync("list_transactions", Args(("page", -1))), "page");
        Error(await client.CallToolAsync("list_transactions", Args(
            ("startDate", "2026-11-03T00:00:00Z"), ("endDate", "2026-11-01T00:00:00Z"))), "dateRange");
        var failure = await client.CallToolAsync("list_transactions", Args(("searchTerm", "test failure")));
        Error(failure, "operationFailed");
        Assert.DoesNotContain(UnexpectedDetails, JsonSerializer.Serialize(failure));
    }

    [Fact]
    public async Task SdkCallCancellationReachesTheApplicationHandler()
    {
        using var http = CreateHttp(_owner);
        await using var client = await ConnectAsync(http);
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var pending = client.CallToolAsync("list_transactions", Args(("searchTerm", "test cancellation")),
            cancellationToken: cancellation.Token).AsTask();
        await _probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await cancellation.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        await _probe.Canceled.Task.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task BankSyncIsQueuedAndOnlyTheOwnerCanPollCompletionOrFailure()
    {
        using var http = CreateHttp(_owner);
        using var otherHttp = CreateHttp(_viewer);
        await using var client = await ConnectAsync(http);
        await using var other = await ConnectAsync(otherHttp);

        var bank = await client.CallToolAsync("get_bank_connection", Args(("connectionId", _connectionId)));
        Success(bank);
        Assert.DoesNotContain("private fixture", JsonSerializer.Serialize(bank));
        Assert.DoesNotContain(UnexpectedDetails, JsonSerializer.Serialize(bank));
        Error(await other.CallToolAsync("sync_bank_connection", Args(("connectionId", _connectionId))), "notFound");

        var accepted = Success(await client.CallToolAsync("sync_bank_connection", Args(("connectionId", _connectionId))));
        Assert.Equal("queued", accepted.GetProperty("status").GetString());
        var jobId = accepted.GetProperty("jobId").GetString()!;
        var poll = Args(("jobId", jobId));
        Assert.Equal("queued", Success(await client.CallToolAsync("get_sync_job_status", poll)).GetProperty("status").GetString());
        Error(await other.CallToolAsync("get_sync_job_status", poll), "notFound");

        _jobs.Finish(jobId, successful: true);
        var succeeded = Success(await client.CallToolAsync("get_sync_job_status", poll));
        Assert.Equal("succeeded", succeeded.GetProperty("status").GetString());
        Assert.Equal(2, succeeded.GetProperty("transactionsImported").GetInt32());

        var next = Success(await client.CallToolAsync("sync_bank_connection", Args(("connectionId", _connectionId))));
        var failedJobId = next.GetProperty("jobId").GetString()!;
        _jobs.Finish(failedJobId, successful: false);
        var failure = await client.CallToolAsync("get_sync_job_status", Args(("jobId", failedJobId)));
        Assert.Equal("failed", Success(failure).GetProperty("status").GetString());
        Assert.DoesNotContain(UnexpectedDetails, JsonSerializer.Serialize(failure));
    }

    public async Task DisposeAsync()
    {
        if (_host is not null)
            await _host.DisposeAsync();
    }

    private HttpClient CreateHttp(Guid userId)
    {
        var http = _server.CreateClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Token(userId.ToString()));
        return http;
    }

    private async Task<HttpResponseMessage> PostDiscoveryAsync(string? token, string? origin = null)
    {
        using var http = _server.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp");
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (origin is not null)
            request.Headers.Add("Origin", origin);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""",
            Encoding.UTF8, "application/json");
        return await http.SendAsync(request);
    }

    private string Token(string subject, DateTime? expiry = null)
    {
        var token = new JwtSecurityToken(Issuer, Audience, [new Claim(ClaimTypes.NameIdentifier, subject)],
            DateTime.UtcNow.AddMinutes(-5), expiry ?? DateTime.UtcNow.AddMinutes(5),
            new SigningCredentials(new SymmetricSecurityKey(Encoding.ASCII.GetBytes(_key)), SecurityAlgorithms.HmacSha256));
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static Task<McpClient> ConnectAsync(HttpClient http) => McpClient.CreateAsync(new HttpClientTransport(
        new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp }, http));

    private static Dictionary<string, object?> Args(params (string Key, object? Value)[] args) =>
        args.ToDictionary(arg => arg.Key, arg => arg.Value);

    private static JsonElement Success(CallToolResult result)
    {
        Assert.False(result.IsError is true, JsonSerializer.Serialize(result));
        Assert.True(result.StructuredContent.HasValue);
        return result.StructuredContent.Value;
    }

    private static JsonElement Error(CallToolResult result, string code)
    {
        Assert.True(result.IsError, JsonSerializer.Serialize(result));
        Assert.True(result.StructuredContent.HasValue);
        var content = result.StructuredContent.Value;
        Assert.Equal(code, content.GetProperty("code").GetString());
        return content;
    }

    /// <summary>
    /// The parts of JSON Schema the SDK emits for tool results: true/false schemas, type (with
    /// null), required, properties, additionalProperties, items, enum, anyOf, oneOf and local $ref.
    /// </summary>
    private static class SchemaCheck
    {
        /// <summary>Asserts that every object schema reachable from <paramref name="schema"/> requires all its properties.</summary>
        public static void AllPropertiesRequired(JsonElement root, JsonElement schema, string path, int depth = 0)
        {
            if (depth > 20 || schema.ValueKind != JsonValueKind.Object)
                return;
            if (schema.TryGetProperty("$ref", out var reference) && reference.GetString() is { } pointer && pointer.StartsWith("#/"))
            {
                var target = root;
                foreach (var part in pointer[2..].Split('/'))
                    target = target.GetProperty(part.Replace("~1", "/").Replace("~0", "~"));
                AllPropertiesRequired(root, target, path, depth + 1);
            }
            if (schema.TryGetProperty("properties", out var properties))
            {
                var required = schema.TryGetProperty("required", out var list)
                    ? list.EnumerateArray().Select(r => r.GetString()).ToHashSet()
                    : [];
                foreach (var property in properties.EnumerateObject())
                {
                    Assert.True(required.Contains(property.Name), $"{path}.{property.Name} is not required");
                    AllPropertiesRequired(root, property.Value, $"{path}.{property.Name}", depth + 1);
                }
            }
            if (schema.TryGetProperty("items", out var items))
                AllPropertiesRequired(root, items, $"{path}[]", depth + 1);
            foreach (var keyword in new[] { "anyOf", "oneOf", "allOf" })
            {
                if (schema.TryGetProperty(keyword, out var options))
                    foreach (var option in options.EnumerateArray())
                        AllPropertiesRequired(root, option, path, depth + 1);
            }
        }

        public static void Validate(JsonElement root, JsonElement schema, JsonElement value, string path, List<string> errors)
        {
            if (schema.ValueKind == JsonValueKind.False)
                errors.Add($"{path}: the schema allows no value");
            if (schema.ValueKind != JsonValueKind.Object)
                return;
            // Keywords beside $ref still apply (draft 2019-09 and later), so no early return.
            if (schema.TryGetProperty("$ref", out var reference))
                Validate(root, Resolve(root, reference.GetString()!), value, path, errors);
            if (schema.TryGetProperty("anyOf", out var anyOf) &&
                !anyOf.EnumerateArray().Any(option => Passes(root, option, value)))
                errors.Add($"{path}: matches no anyOf option");
            if (schema.TryGetProperty("oneOf", out var oneOf) &&
                oneOf.EnumerateArray().Count(option => Passes(root, option, value)) != 1)
                errors.Add($"{path}: does not match exactly one oneOf option");
            if (schema.TryGetProperty("type", out var type))
            {
                var allowed = type.ValueKind == JsonValueKind.Array
                    ? type.EnumerateArray().Select(t => t.GetString()!).ToArray()
                    : [type.GetString()!];
                if (!allowed.Any(t => IsType(value, t)))
                {
                    errors.Add($"{path}: {value.ValueKind} is not {string.Join("|", allowed)}");
                    return;
                }
            }
            if (schema.TryGetProperty("enum", out var values) &&
                !values.EnumerateArray().Any(v => v.GetRawText() == value.GetRawText()))
                errors.Add($"{path}: {value.GetRawText()} is not in enum");
            if (value.ValueKind == JsonValueKind.Object)
            {
                if (schema.TryGetProperty("required", out var required))
                    foreach (var name in required.EnumerateArray().Select(r => r.GetString()!))
                        if (!value.TryGetProperty(name, out _))
                            errors.Add($"{path}.{name}: required but missing");
                var hasProperties = schema.TryGetProperty("properties", out var properties);
                if (hasProperties)
                    foreach (var property in properties.EnumerateObject())
                        if (value.TryGetProperty(property.Name, out var child))
                            Validate(root, property.Value, child, $"{path}.{property.Name}", errors);
                if (schema.TryGetProperty("additionalProperties", out var additional))
                    foreach (var member in value.EnumerateObject())
                        if (!hasProperties || !properties.TryGetProperty(member.Name, out _))
                            Validate(root, additional, member.Value, $"{path}.{member.Name}", errors);
            }
            if (value.ValueKind == JsonValueKind.Array && schema.TryGetProperty("items", out var items))
            {
                var index = 0;
                foreach (var item in value.EnumerateArray())
                    Validate(root, items, item, $"{path}[{index++}]", errors);
            }
        }

        private static bool Passes(JsonElement root, JsonElement schema, JsonElement value)
        {
            var errors = new List<string>();
            Validate(root, schema, value, "", errors);
            return errors.Count == 0;
        }

        private static bool IsType(JsonElement value, string type) => type switch
        {
            "null" => value.ValueKind == JsonValueKind.Null,
            "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "string" => value.ValueKind == JsonValueKind.String,
            "number" => value.ValueKind == JsonValueKind.Number,
            "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _),
            "array" => value.ValueKind == JsonValueKind.Array,
            "object" => value.ValueKind == JsonValueKind.Object,
            _ => true
        };

        private static JsonElement Resolve(JsonElement root, string reference)
        {
            Assert.StartsWith("#", reference);
            var node = root;
            foreach (var segment in reference[1..].Split('/', StringSplitOptions.RemoveEmptyEntries))
                node = node.GetProperty(segment.Replace("~1", "/").Replace("~0", "~"));
            return node;
        }
    }

    /// <summary>
    /// The in-memory provider has no transactions or row locks, so the PostgreSQL FOR SHARE lock is
    /// replaced by the same owner-or-Manager check without it. Everything else is the real service.
    /// </summary>
    private sealed class InMemoryWriteLockAccess(AccountAccessService inner) : IAccountAccessService
    {
        public Task<IReadOnlySet<int>> GetAccessibleAccountIdsAsync(Guid userId) => inner.GetAccessibleAccountIdsAsync(userId);
        public Task<bool> CanAccessAccountAsync(Guid userId, int accountId) => inner.CanAccessAccountAsync(userId, accountId);
        public Task<bool> CanModifyAccountAsync(Guid userId, int accountId) => inner.CanModifyAccountAsync(userId, accountId);
        public Task<bool> LockWriteAccessAsync(Guid userId, int accountId, CancellationToken cancellationToken = default) =>
            inner.CanModifyAccountAsync(userId, accountId);
        public Task<bool> IsOwnerAsync(Guid userId, int accountId) => inner.IsOwnerAsync(userId, accountId);
        public Task<Guid?> GetAccountOwnerIdAsync(int accountId) => inner.GetAccountOwnerIdAsync(accountId);
    }

    private sealed class RequestProbe
    {
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Canceled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private sealed class ProbeBehaviour(RequestProbe probe) : IPipelineBehavior<GetTransactionsQuery, TransactionListResponse>
    {
        public async Task<TransactionListResponse> Handle(GetTransactionsQuery request,
            RequestHandlerDelegate<TransactionListResponse> next, CancellationToken cancellationToken)
        {
            if (request.SearchTerm == "test failure")
                throw new HttpRequestException(UnexpectedDetails);

            if (request.SearchTerm == "test cancellation")
            {
                probe.Started.TrySetResult();
                using var registration = cancellationToken.Register(() => probe.Canceled.TrySetResult());
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            }

            return await next(cancellationToken);
        }
    }

    private sealed class FakeBankSyncJobs : IBankSyncJobService
    {
        private readonly ConcurrentDictionary<string, (Guid UserId, BankSyncJobStatusDto Status)> _status = new();

        public BankSyncJobAcceptedDto EnqueueConnectionSync(Guid userId, int connectionId) =>
            Enqueue(userId, [connectionId], "connection");

        public BankSyncJobAcceptedDto EnqueueAllConnectionsSync(Guid userId, IReadOnlyCollection<int> connectionIds) =>
            Enqueue(userId, connectionIds.ToArray(), "all");

        private BankSyncJobAcceptedDto Enqueue(Guid userId, int[] connections, string scope)
        {
            var job = new BankSyncJobAcceptedDto { JobId = Guid.NewGuid().ToString("N"), Scope = scope,
                StartedAt = DateTime.UtcNow, ConnectionIds = connections, TotalConnections = connections.Length };
            _status[job.JobId] = (userId, new BankSyncJobStatusDto { JobId = job.JobId, Scope = job.Scope,
                StartedAt = job.StartedAt, ConnectionIds = connections, TotalConnections = connections.Length });
            return job;
        }

        public BankSyncJobStatusDto GetStatus(string jobId, Guid userId) =>
            _status.TryGetValue(jobId, out var job) && job.UserId == userId
                ? job.Status
                : throw new ArgumentException("Missing isolated test job");

        public void Finish(string jobId, bool successful, params BankSyncConnectionResultDto[] connections)
        {
            var (owner, state) = _status[jobId];
            _status[jobId] = (owner, state with { Status = successful ? "succeeded" : "failed",
                CompletedAt = DateTime.UtcNow, CompletedConnections = 1, FailedConnections = successful ? 0 : 1,
                TransactionsImported = successful ? 2 : 0, ErrorMessage = successful ? null : UnexpectedDetails,
                Connections = connections });
        }
    }
}
