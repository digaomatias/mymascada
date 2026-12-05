using System.Data;
using MediatR;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.TransactionImports;
using MyMascada.Application.Features.Transactions.DTOs;
using MyMascada.Application.Features.Transactions.Mappings;
using MyMascada.Domain.Entities;
using MyMascada.Domain.Enums;

namespace MyMascada.Application.Features.Transactions.Queries;

/// <summary>
/// Pairs of transactions in one account the user can read that may be the same payment recorded
/// twice: exactly the same signed amount, neither cancelled, dated at most
/// <see cref="PossibleDuplicates.MaxDaysApart"/> calendar days apart, at least one of them dated
/// within [<see cref="FromUtc"/>, <see cref="ToUtc"/>]. Pairs the user marked as not duplicates in
/// the app are left out. Nothing is changed.
/// </summary>
public sealed record FindPossibleDuplicatesQuery(
    Guid UserId, DateTime FromUtc, DateTime ToUtc, int? AccountId, int Page, int PageSize)
    : IRequest<PossibleDuplicatesPage?>;

/// <summary>
/// A suggested pair. <see cref="First"/> was added to MyMascada before <see cref="Second"/>.
/// <see cref="DifferentBankIds"/> is true when both came from the bank feed and their bank
/// transaction IDs differ. Other sources do not count: a hand-entered row stores a generated hash
/// in the same column, and a file's IDs are whatever the file used.
/// </summary>
public sealed record PossibleDuplicate(
    TransactionDto First, TransactionDto Second, int DaysApart, bool SimilarDescription, bool SameReference,
    bool DifferentBankIds);

public sealed record PossibleDuplicatesPage(IReadOnlyList<PossibleDuplicate> Items, bool HasNextPage);

/// <summary>A pair as the repository finds it; <see cref="First"/> has the lower ID.</summary>
public sealed record DuplicatePair(Transaction First, Transaction Second);

public static class PossibleDuplicates
{
    /// <summary>The same window the import preview uses to call a row a duplicate.</summary>
    public const int MaxDaysApart = TransactionImportMatcher.DateWindowDays;

    /// <summary>
    /// The key of a pair, lower ID first. Widened before multiplying, so distinct pairs never share a key.
    /// </summary>
    public static long PairKey(int lowerId, int higherId) => (long)lowerId * 4_294_967_296L + higherId;

    /// <summary>
    /// The keys of every pair inside the groups the user marked as not duplicates. A dismissal hides
    /// only pairs whose two transactions were both in the dismissed group, not every pair that shares
    /// one of them, so dismissing (A, B) does not hide a later (A, C). Unreadable IDs are ignored.
    /// </summary>
    public static IReadOnlyList<long> DismissedPairKeys(IEnumerable<DuplicateExclusion> exclusions)
    {
        var keys = new HashSet<long>();
        foreach (var exclusion in exclusions)
        {
            var ids = exclusion.TransactionIds
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(text => int.TryParse(text, out var id) ? id : 0)
                .Where(id => id > 0)
                .Distinct()
                .Order()
                .ToArray();
            for (var i = 0; i < ids.Length; i++)
                for (var j = i + 1; j < ids.Length; j++)
                    keys.Add(PairKey(ids[i], ids[j]));
        }
        return keys.ToList();
    }

    public static PossibleDuplicate Describe(DuplicatePair pair)
    {
        var (first, second) = (pair.First, pair.Second);
        var firstReference = first.ReferenceNumber?.Trim();
        return new PossibleDuplicate(
            TransactionMapper.ToDto(first),
            TransactionMapper.ToDto(second),
            Math.Abs((second.TransactionDate.Date - first.TransactionDate.Date).Days),
            TransactionImportMatcher.SimilarDescriptions(first.Description, second.Description),
            !string.IsNullOrEmpty(firstReference) &&
                string.Equals(firstReference, second.ReferenceNumber?.Trim(), StringComparison.OrdinalIgnoreCase),
            first.Source == TransactionSource.BankApi && second.Source == TransactionSource.BankApi &&
                !string.IsNullOrWhiteSpace(first.ExternalId) && !string.IsNullOrWhiteSpace(second.ExternalId) &&
                !string.Equals(first.ExternalId.Trim(), second.ExternalId.Trim(), StringComparison.Ordinal));
    }
}

public sealed class FindPossibleDuplicatesQueryHandler(
    IAccountAccessService access, ITransactionRepository transactions, IDuplicateExclusionRepository exclusions,
    IUnitOfWork unitOfWork)
    : IRequestHandler<FindPossibleDuplicatesQuery, PossibleDuplicatesPage?>
{
    /// <summary>
    /// The pairs, or null when <see cref="FindPossibleDuplicatesQuery.AccountId"/> names an account the
    /// user cannot read.
    /// </summary>
    public async Task<PossibleDuplicatesPage?> Handle(FindPossibleDuplicatesQuery request, CancellationToken cancellationToken)
    {
        // One snapshot for the access check, the page and the rows it loads.
        await using var snapshot = await unitOfWork.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);

        var readable = await access.GetAccessibleAccountIdsAsync(request.UserId);
        if (request.AccountId is { } only && !readable.Contains(only))
            return null;
        IReadOnlyCollection<int> accountIds = request.AccountId is { } id ? [id] : readable.ToList();

        var dismissed = PossibleDuplicates.DismissedPairKeys(await exclusions.GetByUserIdAsync(request.UserId));
        var pairs = await transactions.GetPossibleDuplicatePairsAsync(accountIds, request.FromUtc, request.ToUtc,
            bothSides: null, dismissed, (request.Page - 1) * request.PageSize, request.PageSize + 1, cancellationToken);

        return new PossibleDuplicatesPage(
            pairs.Take(request.PageSize).Select(PossibleDuplicates.Describe).ToList(),
            pairs.Count > request.PageSize);
    }
}
