using System.Data;
using System.Linq.Expressions;
using MediatR;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.Accounts.Queries;
using MyMascada.Application.Features.BankConnections.DTOs;
using MyMascada.Application.Features.Transactions.DTOs;
using MyMascada.Application.Features.Transactions.Mappings;
using MyMascada.Application.Features.Transactions.Queries;
using MyMascada.Domain.Entities;
using MyMascada.Domain.Enums;

namespace MyMascada.Application.Features.Reconciliation.Queries;

/// <summary>
/// Compares an account's ledger balance with a statement closing balance (when
/// <see cref="StatementBalance"/> is given) or with the balance the bank last reported during a
/// sync, and lists what may explain a gap. Read-only.
/// </summary>
/// <param name="StatementDate">The statement's closing day, required with <see cref="StatementBalance"/>.</param>
/// <param name="NegateComparedBalance">
/// Compare against the opposite of the statement or bank balance, for a card that reports the amount
/// owed as a positive number while the ledger records it as negative.
/// </param>
/// <param name="LookbackDays">How many days before the balance's date the hints look at.</param>
public sealed record CheckReconciliationQuery(
    Guid UserId, int AccountId, decimal? StatementBalance, DateOnly? StatementDate, bool NegateComparedBalance,
    int LookbackDays) : IRequest<ReconciliationCheckResult>;

public enum ReconciliationCheckOutcome
{
    Checked,
    NotFound,
    NoBalanceToCompare,
    BalanceCurrencyMismatch
}

public sealed record ReconciliationCheckResult(ReconciliationCheckOutcome Outcome, ReconciliationCheck? Check = null);

/// <summary>
/// The comparison. <see cref="Difference"/> is <see cref="LedgerBalance"/> minus
/// <see cref="ComparedBalance"/>: negative when the ledger is lower than the statement or bank.
/// </summary>
public sealed record ReconciliationCheck(
    int AccountId,
    string Currency,
    string Mode,
    DateOnly? StatementDate,
    string? StatementTimeZone,
    DateTime? BankBalanceAsOfUtc,
    DateTime? BankBalanceFetchedAtUtc,
    decimal? BankAvailableBalance,
    decimal LedgerBalance,
    decimal ComparedBalance,
    bool ComparedBalanceNegated,
    decimal Difference,
    bool Balanced,
    bool MatchesWithOppositeSign,
    DateTime HintsFromUtc,
    TransactionHint Pending,
    TransactionHint Manual,
    TransactionHint? DatedDayAfterStatement,
    TransactionHint? DatedOnOrAfterBankBalanceDay,
    DuplicateHint PossibleDuplicates,
    SkippedHint? SkippedBySync);

/// <summary>
/// Transactions that may explain the gap. <see cref="Count"/> and <see cref="Total"/> cover all of
/// them; <see cref="Items"/> lists the newest. <see cref="TotalExplainsDifference"/> is true when
/// the whole group accounts for the gap.
/// </summary>
public sealed record TransactionHint(int Count, decimal Total, bool TotalExplainsDifference, IReadOnlyList<HintTransaction> Items);

/// <summary>A transaction that alone accounts for the gap when <see cref="ExplainsDifference"/> is true.</summary>
public sealed record HintTransaction(TransactionDto Transaction, bool ExplainsDifference);

public sealed record DuplicateHint(IReadOnlyList<HintDuplicate> Items, bool HasMore);

/// <summary>A possible duplicate; removing one copy alone accounts for the gap when <see cref="ExplainsDifference"/> is true.</summary>
public sealed record HintDuplicate(PossibleDuplicate Pair, bool ExplainsDifference);

/// <summary>
/// Bank transactions syncs skipped as already present that may be missing from the ledger.
/// <see cref="Complete"/> is false when the sync logs did not keep every skipped row.
/// </summary>
public sealed record SkippedHint(int Count, bool Complete, IReadOnlyList<HintSkippedTransaction> Items);

public sealed record HintSkippedTransaction(
    DateTime Date, decimal Amount, string Description, int? MatchedTransactionId, bool MatchedTransactionCounted,
    string Reason, decimal Confidence, bool ExplainsDifference);

/// <summary>A transaction as the repository returns it for a hint, with the group's size and total.</summary>
public sealed record TransactionSlice(int Count, decimal Total, IReadOnlyList<Transaction> Newest);

/// <summary>The stored details of one bank sync, for reading its skip log.</summary>
public sealed record BankSyncLogDetails(int Id, DateTime StartedAt, int TransactionsSkipped, string? Details);

public sealed class CheckReconciliationQueryHandler(
    IAccountAccessService access,
    IAccountRepository accounts,
    ITransactionRepository transactions,
    IBankSyncLogRepository syncLogs,
    IDuplicateExclusionRepository exclusions,
    IUserRepository users,
    IUnitOfWork unitOfWork)
    : IRequestHandler<CheckReconciliationQuery, ReconciliationCheckResult>
{
    public const int MaxHintItems = 20;

    /// <summary>Sync logs read for skipped rows; a longer history is reported as incomplete.</summary>
    public const int MaxSyncLogs = 200;

    public async Task<ReconciliationCheckResult> Handle(CheckReconciliationQuery request, CancellationToken cancellationToken)
    {
        // One snapshot, so the ledger sum and every hint describe the same moment.
        await using var snapshot = await unitOfWork.BeginTransactionAsync(IsolationLevel.RepeatableRead, cancellationToken);

        if (!await access.CanAccessAccountAsync(request.UserId, request.AccountId))
            return new(ReconciliationCheckOutcome.NotFound);
        var account = (await accounts.GetOverviewsAsync(request.UserId, 0, 1, request.AccountId, cancellationToken))
            .SingleOrDefault();
        if (account is null)
            return new(ReconciliationCheckOutcome.NotFound);

        var statement = request.StatementBalance is not null;
        var bank = account.BankReportedBalance;
        if (!statement && bank is null)
            return new(ReconciliationCheckOutcome.NoBalanceToCompare);
        if (!statement && !string.Equals(bank!.Currency, account.Currency, StringComparison.OrdinalIgnoreCase))
            return new(ReconciliationCheckOutcome.BalanceCurrencyMismatch);

        // Which transactions the compared balance should include. Bank, file and import rows are
        // dated by calendar day (midnight UTC), so a statement includes them through that UTC day. So
        // is a transfer side the app generated from one of them: it is marked hand-entered but copies
        // the bank row's date, midnight UTC. Any other hand-entered row carries the moment it was
        // entered for, so it counts through the end of the statement day in the user's time zone,
        // even when that moment happens to be midnight UTC.
        Expression<Func<Transaction, bool>> counted;
        DateTime referenceDay, utcEnd = default, localEnd = default;
        string? timeZoneId = null;
        var zone = TimeZoneInfo.Utc;
        if (statement)
        {
            var day = request.StatementDate!.Value;
            zone = await UserTimeZoneAsync(request.UserId);
            timeZoneId = zone.Id;
            referenceDay = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
            utcEnd = referenceDay.AddDays(1);
            localEnd = EndOfLocalDayUtc(day, zone);
            var (u, l) = (utcEnd, localEnd);
            counted = t =>
                ((t.Source != TransactionSource.Manual || (t.TransferId != null && t.TransactionDate == t.TransactionDate.Date)) &&
                 t.TransactionDate < u) ||
                (t.Source == TransactionSource.Manual && !(t.TransferId != null && t.TransactionDate == t.TransactionDate.Date) &&
                 t.TransactionDate < l);
        }
        else
        {
            referenceDay = (bank!.AsOfUtc ?? bank.FetchedAtUtc).Date;
            counted = t => true;
        }

        var ledger = await transactions.GetLedgerBalanceAsync(request.AccountId, statement ? counted : null, cancellationToken);
        var reported = statement ? request.StatementBalance!.Value : bank!.Balance;
        var compared = request.NegateComparedBalance ? -reported : reported;
        var difference = ledger - compared;

        var hintsFrom = referenceDay.AddDays(-request.LookbackDays);
        var inWindow = And(counted, t => t.TransactionDate >= hintsFrom);

        // A row in the ledger that should not be there accounts for the gap when its amount equals it;
        // a row missing from the ledger does when its amount is the gap's opposite.
        // With no gap there is nothing to explain, even for a group that nets to zero.
        bool Extra(decimal amount) => difference != 0m && amount == difference;
        bool Missing(decimal amount) => difference != 0m && -amount == difference;

        var pending = await Hint(And(inWindow, t => t.Status == TransactionStatus.Pending), Extra);
        var manual = await Hint(And(inWindow, t => t.Source == TransactionSource.Manual), Extra);

        TransactionHint? dayAfter = null, onOrAfterBankDay = null;
        if (statement)
        {
            var (u, l) = (utcEnd, localEnd);
            // The local day after can be 23 or 25 hours long, so its end is computed, not added.
            var (u2, l2) = (utcEnd.AddDays(1), EndOfLocalDayUtc(request.StatementDate!.Value.AddDays(1), zone));
            dayAfter = await Hint(t =>
                ((t.Source != TransactionSource.Manual || (t.TransferId != null && t.TransactionDate == t.TransactionDate.Date)) &&
                 t.TransactionDate >= u && t.TransactionDate < u2) ||
                (t.Source == TransactionSource.Manual && !(t.TransferId != null && t.TransactionDate == t.TransactionDate.Date) &&
                 t.TransactionDate >= l && t.TransactionDate < l2), Missing);
        }
        else
        {
            var day = referenceDay;
            onOrAfterBankDay = await Hint(t => t.TransactionDate >= day, Extra);
        }

        var dismissed = PossibleDuplicates.DismissedPairKeys(await exclusions.GetByUserIdAsync(request.UserId));
        var windowEnd = statement ? (utcEnd > localEnd ? utcEnd : localEnd) : new DateTime(9000, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var pairs = await transactions.GetPossibleDuplicatePairsAsync([request.AccountId], hintsFrom, windowEnd,
            counted, dismissed, 0, MaxHintItems + 1, cancellationToken);
        var duplicates = new DuplicateHint(
            pairs.Take(MaxHintItems).Select(p => new HintDuplicate(PossibleDuplicates.Describe(p), Extra(p.First.Amount))).ToList(),
            pairs.Count > MaxHintItems);

        var skipped = await SkippedAsync(request, counted, hintsFrom, statement ? utcEnd : null, Missing, cancellationToken);

        return new(ReconciliationCheckOutcome.Checked, new ReconciliationCheck(
            account.Id, account.Currency, statement ? "statement" : "bankReported",
            request.StatementDate, timeZoneId,
            statement ? null : bank!.AsOfUtc, statement ? null : bank!.FetchedAtUtc, statement ? null : bank!.AvailableBalance,
            ledger, compared, request.NegateComparedBalance, difference, difference == 0m,
            difference != 0m && ledger == -compared,
            hintsFrom, pending, manual, dayAfter, onOrAfterBankDay, duplicates, skipped));

        async Task<TransactionHint> Hint(Expression<Func<Transaction, bool>> filter, Func<decimal, bool> explains)
        {
            var slice = await transactions.GetTransactionSliceAsync(request.AccountId, filter, MaxHintItems, cancellationToken);
            return new TransactionHint(slice.Count, slice.Total, slice.Count > 0 && explains(slice.Total),
                slice.Newest.Select(t => new HintTransaction(TransactionMapper.ToDto(t), explains(t.Amount))).ToList());
        }
    }

    /// <summary>
    /// Rows syncs skipped as already present that may be missing from the ledger: every likely
    /// duplicate (the bank may have had two real payments), and a same-bank-ID skip only when the row
    /// it matched no longer counts (cancelled, deleted or outside the compared period). The same bank
    /// row skipped by several overlapping syncs is listed once. Null when the user does not own a bank
    /// connection on the account.
    /// </summary>
    private async Task<SkippedHint?> SkippedAsync(CheckReconciliationQuery request,
        Expression<Func<Transaction, bool>> counted, DateTime from, DateTime? utcEnd, Func<decimal, bool> explains,
        CancellationToken cancellationToken)
    {
        // A bank dates rows by its own calendar day, which in time zones ahead of UTC starts up to 14
        // hours before that UTC day, so a sync started the day before the window can hold skips
        // dated inside it. Entries are filtered by their own dates below.
        var logs = await syncLogs.GetOwnerDetailsForAccountAsync(request.UserId, request.AccountId, from.AddDays(-1),
            MaxSyncLogs + 1, cancellationToken);
        if (logs is null)
            return null;

        var complete = logs.Count <= MaxSyncLogs;
        var perLog = new List<List<SkippedBankTransaction>>();
        foreach (var log in logs.Take(MaxSyncLogs))
        {
            var parsed = BankSyncSkipLog.TryParse(log.Details);
            if ((parsed?.Skipped.Count ?? 0) < log.TransactionsSkipped)
                complete = false;
            if (parsed is not null)
                perLog.Add(parsed.Skipped.Where(e => e.Date >= from && (utcEnd is null || e.Date < utcEnd)).ToList());
        }

        var matchedIds = perLog.SelectMany(entries => entries)
            .Where(e => e.MatchedTransactionId is not null).Select(e => e.MatchedTransactionId!.Value).Distinct().ToList();
        var stillCounted = matchedIds.Count == 0
            ? new HashSet<int>()
            : await transactions.GetCountedTransactionIdsAsync(request.AccountId, matchedIds, counted, cancellationToken);
        bool Counted(SkippedBankTransaction e) => e.MatchedTransactionId is { } id && stillCounted.Contains(id);

        // Overlapping syncs see the same bank rows again, so identical entries in different logs are
        // one row, even when a later sync gives a different skip reason. Identical entries within one
        // log are separate bank rows (two equal payments), so each kind of entry is listed as many
        // times as the log that has the most of it. Relevance is decided per entry first, so a
        // replay of a counted row never hides a real skip that looks the same.
        var relevant = perLog
            .SelectMany(entries => entries
                .Where(e => e.Reason == BankSyncSkipLog.LikelyDuplicate || !Counted(e))
                .GroupBy(e => (e.Date, e.Amount, e.Description, e.MatchedTransactionId))
                .Select(g => (g.Key, Entries: g.ToList())))
            .GroupBy(x => x.Key)
            // Where logs disagree on the reason, the one naming the bank ID is the more certain.
            .SelectMany(g => g.OrderByDescending(x => x.Entries.Count)
                .ThenByDescending(x => x.Entries.Count(e => e.Reason == BankSyncSkipLog.SameProviderId))
                .First().Entries)
            .Select(e => (Entry: e, Counted: Counted(e)))
            .OrderByDescending(x => x.Entry.Date)
            .ThenBy(x => x.Entry.Amount)
            .ToList();

        return new SkippedHint(relevant.Count, complete, relevant.Take(MaxHintItems)
            .Select(x => new HintSkippedTransaction(x.Entry.Date, x.Entry.Amount, x.Entry.Description,
                x.Entry.MatchedTransactionId, x.Counted, x.Entry.Reason, x.Entry.Confidence, explains(x.Entry.Amount)))
            .ToList());
    }

    private async Task<TimeZoneInfo> UserTimeZoneAsync(Guid userId)
    {
        var id = (await users.GetByIdAsync(userId))?.TimeZone;
        return !string.IsNullOrWhiteSpace(id) && TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone)
            ? zone
            : TimeZoneInfo.Utc;
    }

    /// <summary>
    /// The UTC moment the day after <paramref name="day"/> begins in <paramref name="zone"/>. Where a
    /// daylight-saving change skips local midnight, the day begins at the first local time that exists.
    /// </summary>
    internal static DateTime EndOfLocalDayUtc(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        while (zone.IsInvalidTime(local))
            local = local.AddMinutes(15);
        // Where clocks go back over midnight, midnight happens twice; the day ends at the first one.
        if (zone.IsAmbiguousTime(local))
            return DateTime.SpecifyKind(local - zone.GetAmbiguousTimeOffsets(local).Max(), DateTimeKind.Utc);
        return TimeZoneInfo.ConvertTimeToUtc(local, zone);
    }

    private static Expression<Func<Transaction, bool>> And(
        Expression<Func<Transaction, bool>> left, Expression<Func<Transaction, bool>> right)
    {
        var parameter = left.Parameters[0];
        var body = new ParameterReplacer(right.Parameters[0], parameter).Visit(right.Body);
        return Expression.Lambda<Func<Transaction, bool>>(Expression.AndAlso(left.Body, body), parameter);
    }

    private sealed class ParameterReplacer(ParameterExpression from, ParameterExpression to) : ExpressionVisitor
    {
        protected override Expression VisitParameter(ParameterExpression node) => node == from ? to : base.VisitParameter(node);
    }
}
