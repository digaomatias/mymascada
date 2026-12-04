using System.Data;
using MediatR;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.Transactions.DTOs;
using MyMascada.Application.Features.Transactions.Mappings;
using MyMascada.Domain.Entities;

namespace MyMascada.Application.Features.Transfers.Queries;

/// <summary>
/// Pairs of unlinked transactions that may be the two sides of one transfer between accounts the
/// user can change: an outgoing (negative) and an incoming (positive) transaction in different
/// accounts of the same currency, with exactly opposite amounts, dated at most
/// <see cref="MaxDaysApart"/> calendar days apart, at least one of them dated within
/// [<see cref="FromUtc"/>, <see cref="ToUtc"/>]. Newest outgoing first. Nothing is linked.
/// </summary>
public sealed record FindTransferCandidatesQuery(
    Guid UserId, DateTime FromUtc, DateTime ToUtc, int MaxDaysApart, int? AccountId, int Page, int PageSize)
    : IRequest<TransferCandidatesPage?>;

/// <summary>
/// A suggested pair, with how many other candidate partners each side has across the whole search
/// (not just this page): above zero means the pairing is ambiguous.
/// </summary>
public sealed record TransferCandidate(
    TransactionDto Outgoing, TransactionDto Incoming, int DaysApart, int OutgoingAlternatives, int IncomingAlternatives);

public sealed record TransferCandidatesPage(IReadOnlyList<TransferCandidate> Items, bool HasNextPage);

/// <summary>A candidate pair as the repository finds it, with each side's total number of candidate partners.</summary>
public sealed record TransferCandidatePair(Transaction Outgoing, Transaction Incoming, int OutgoingMatches, int IncomingMatches);

public sealed class FindTransferCandidatesQueryHandler(
    IAccountAccessService access, ITransactionRepository transactions, IUnitOfWork unitOfWork)
    : IRequestHandler<FindTransferCandidatesQuery, TransferCandidatesPage?>
{
    /// <summary>
    /// The candidates, or null when <see cref="FindTransferCandidatesQuery.AccountId"/> names an
    /// account the user cannot change.
    /// </summary>
    public async Task<TransferCandidatesPage?> Handle(FindTransferCandidatesQuery request, CancellationToken cancellationToken)
    {
        // One snapshot for the permission check, the page, the counts and the rows: a share revoked,
        // or a row linked, moved or inserted while the search runs cannot make its answers disagree.
        await using var snapshot = await unitOfWork.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);

        // Only accounts the user may change: a pair they cannot link is no use to them. A user has a
        // handful of accounts, so one check per account is cheap.
        var writable = new List<int>();
        foreach (var accountId in await access.GetAccessibleAccountIdsAsync(request.UserId))
        {
            if (await access.CanModifyAccountAsync(request.UserId, accountId))
                writable.Add(accountId);
        }

        if (request.AccountId is { } only && !writable.Contains(only))
            return null;

        var pairs = await transactions.GetTransferCandidatePairsAsync(writable, request.AccountId,
            request.FromUtc, request.ToUtc, request.MaxDaysApart,
            (request.Page - 1) * request.PageSize, request.PageSize + 1, cancellationToken);

        var items = pairs.Take(request.PageSize).Select(pair => new TransferCandidate(
            TransactionMapper.ToDto(pair.Outgoing),
            TransactionMapper.ToDto(pair.Incoming),
            Math.Abs((pair.Incoming.TransactionDate.Date - pair.Outgoing.TransactionDate.Date).Days),
            pair.OutgoingMatches - 1,
            pair.IncomingMatches - 1)).ToList();
        return new TransferCandidatesPage(items, pairs.Count > request.PageSize);
    }
}
