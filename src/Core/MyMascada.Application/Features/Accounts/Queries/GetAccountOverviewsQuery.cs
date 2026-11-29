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
    DateTime? LastSuccessfulBankSyncUtc);

public sealed record GetAccountOverviewsQuery(Guid UserId, int Skip, int Take, int? AccountId = null)
    : IRequest<IReadOnlyList<AccountOverview>>;

public sealed class GetAccountOverviewsQueryHandler(IAccountRepository accounts)
    : IRequestHandler<GetAccountOverviewsQuery, IReadOnlyList<AccountOverview>>
{
    public Task<IReadOnlyList<AccountOverview>> Handle(GetAccountOverviewsQuery request, CancellationToken cancellationToken) =>
        accounts.GetOverviewsAsync(request.UserId, request.Skip, request.Take, request.AccountId, cancellationToken);
}
