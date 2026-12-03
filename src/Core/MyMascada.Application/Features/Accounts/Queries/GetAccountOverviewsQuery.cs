using MediatR;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Domain.Enums;

namespace MyMascada.Application.Features.Accounts.Queries;

public sealed record AccountOverview(
    int Id,
    string Name,
    AccountType Type,
    string Currency,
    string? Institution,
    bool IsActive,
    bool IsOwner,
    AccountShareRole? ShareRole,
    decimal LedgerBalance,
    DateTime? LastSuccessfulBankSyncUtc,
    BankReportedBalance? BankReportedBalance);

/// <summary>
/// The balance the bank provider last reported for the account, recorded during a sync. It can
/// include pending transactions the feed has not delivered yet, so it may differ from the ledger.
/// </summary>
public sealed record BankReportedBalance(
    decimal Balance, decimal? AvailableBalance, string Currency, DateTime? AsOfUtc, DateTime FetchedAtUtc);

public sealed record GetAccountOverviewsQuery(Guid UserId, int Skip, int Take, int? AccountId = null)
    : IRequest<IReadOnlyList<AccountOverview>>;

public sealed class GetAccountOverviewsQueryHandler(IAccountRepository accounts)
    : IRequestHandler<GetAccountOverviewsQuery, IReadOnlyList<AccountOverview>>
{
    public Task<IReadOnlyList<AccountOverview>> Handle(GetAccountOverviewsQuery request, CancellationToken cancellationToken) =>
        accounts.GetOverviewsAsync(request.UserId, request.Skip, request.Take, request.AccountId, cancellationToken);
}
