using System.Data;
using System.Text.Json;
using MediatR;
using Microsoft.Extensions.Logging;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Events;
using MyMascada.Application.Features.BankConnections.Services;
using MyMascada.Domain.Entities;
using MyMascada.Domain.Enums;

namespace MyMascada.Application.Features.TransactionImports;

/// <summary>Matches rows against an owned account and stores them as a short-lived preview. Writes nothing to the ledger.</summary>
public sealed record PreviewTransactionImportCommand(Guid UserId, int AccountId, string Currency, IReadOnlyList<ImportRow> Rows)
    : IRequest<TransactionImportPreview>;

/// <summary>Creates the selected rows of a preview as unreviewed, imported transactions in one batch.</summary>
public sealed record CommitTransactionImportCommand(Guid UserId, Guid PreviewId, IReadOnlyList<int> RowIndexes)
    : IRequest<TransactionImportReceipt>;

/// <summary>Soft-deletes every transaction a committed batch created.</summary>
public sealed record UndoTransactionImportCommand(Guid UserId, Guid BatchId) : IRequest<TransactionImportUndoReceipt>;

internal static class TransactionImportRules
{
    public const int MaxRows = 100;
    public const int MaxOpenPreviews = 20;
    public static readonly TimeSpan PreviewLifetime = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Expired previews are kept this long before cleanup, so a late commit is told the preview
    /// expired rather than that it does not exist.
    /// </summary>
    public static readonly TimeSpan ExpiredPreviewRetention = TimeSpan.FromDays(1);

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// Matches the rows against the account's transactions dated within the matching window, and
    /// flags the rows its bank sync will fetch. Returns the first such date, or null without a
    /// connection.
    /// </summary>
    public static async Task<(IReadOnlyList<ImportRowResult> results, DateOnly? syncCoversFrom)> MatchAsync(
        ITransactionImportRepository imports, int accountId, IReadOnlyList<ImportRow> rows, CancellationToken cancellationToken)
    {
        var from = rows.Min(r => r.Date).AddDays(-TransactionImportMatcher.DateWindowDays);
        var to = rows.Max(r => r.Date).AddDays(TransactionImportMatcher.DateWindowDays);
        var existing = await imports.GetMatchCandidatesAsync(accountId, from, to, cancellationToken);
        var results = TransactionImportMatcher.Match(rows, existing);

        var (hasConnection, lastSyncAt) = await imports.GetBankSyncStateAsync(accountId, cancellationToken);
        if (!hasConnection)
            return (results, null);
        // A statement date can be a day either side of the feed's UTC date (New Zealand is ahead of
        // UTC, the Americas behind), so the window starts a day before the sync's first date.
        var syncCoversFrom = DateOnly.FromDateTime(BankSyncWindow.FetchFrom(lastSyncAt, DateTime.UtcNow)).AddDays(-1);
        return (results.Select(r => r with { CoveredByBankSync = r.Row.Date >= syncCoversFrom }).ToList(), syncCoversFrom);
    }

    /// <summary>
    /// What a commit must see again for the preview to still describe the account: every row's
    /// verdict, the matched transaction as shown (date, amount, description) and the sync flag.
    /// </summary>
    public static IEnumerable<(ImportRowStatus, ImportRowMatch?, bool)> Outcome(IEnumerable<ImportRowResult> results) =>
        results.Select(r => (r.Status, r.Match, r.CoveredByBankSync));

    public static DateTime ToTransactionDate(DateOnly date) => date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
}

public sealed class PreviewTransactionImportCommandHandler(ITransactionImportRepository imports)
    : IRequestHandler<PreviewTransactionImportCommand, TransactionImportPreview>
{
    public async Task<TransactionImportPreview> Handle(PreviewTransactionImportCommand request, CancellationToken cancellationToken)
    {
        if (request.Rows.Count is 0 or > TransactionImportRules.MaxRows)
            throw new ArgumentException("Provide 1 to 100 rows.", nameof(request));

        var account = await imports.GetOwnedAccountAsync(request.UserId, request.AccountId, cancellationToken)
            ?? throw new TransactionImportException(TransactionImportError.NotFound);
        if (!string.Equals(account.Currency, request.Currency, StringComparison.OrdinalIgnoreCase))
            throw new TransactionImportException(TransactionImportError.CurrencyMismatch);

        var now = DateTime.UtcNow;
        await imports.DeleteExpiredPreviewsAsync(request.UserId, now - TransactionImportRules.ExpiredPreviewRetention, cancellationToken);
        if (await imports.CountOpenPreviewsAsync(request.UserId, now, cancellationToken) >= TransactionImportRules.MaxOpenPreviews)
            throw new TransactionImportException(TransactionImportError.TooManyPreviews);

        var (results, syncCoversFrom) = await TransactionImportRules.MatchAsync(imports, account.Id, request.Rows, cancellationToken);
        var ledger = await imports.GetLedgerBalanceAsync(account.Id, cancellationToken);
        var preview = new TransactionImport
        {
            Id = Guid.NewGuid(),
            UserId = request.UserId,
            AccountId = account.Id,
            CreatedAt = now,
            ExpiresAt = now + TransactionImportRules.PreviewLifetime,
            Currency = account.Currency,
            RowsJson = JsonSerializer.Serialize(results, TransactionImportRules.Json),
            LedgerBalanceAtPreview = ledger
        };
        imports.Add(preview);
        await imports.SaveChangesAsync(cancellationToken);

        return new TransactionImportPreview(preview.Id, preview.ExpiresAt, account.Id, account.Currency, ledger,
            syncCoversFrom, results);
    }
}

public sealed class CommitTransactionImportCommandHandler(
    ITransactionImportRepository imports,
    IUnitOfWork unitOfWork,
    IPublisher publisher,
    ILogger<CommitTransactionImportCommandHandler> logger)
    : IRequestHandler<CommitTransactionImportCommand, TransactionImportReceipt>
{
    public async Task<TransactionImportReceipt> Handle(CommitTransactionImportCommand request, CancellationToken cancellationToken)
    {
        var selection = request.RowIndexes.Distinct().Order().ToList();
        if (selection.Count == 0)
            throw new TransactionImportException(TransactionImportError.InvalidSelection);

        TransactionImportReceipt receipt;
        try
        {
            // One serializable transaction: the preview is claimed, the account re-checked and the
            // rows inserted together, so two commits of one preview cannot both insert.
            await using var dbTransaction = await unitOfWork.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

            var preview = await imports.GetAsync(request.UserId, request.PreviewId, cancellationToken)
                ?? throw new TransactionImportException(TransactionImportError.NotFound);

            if (preview.CommittedAt is not null)
            {
                var committed = JsonSerializer.Deserialize<List<ImportedRow>>(preview.CommittedRowsJson!, TransactionImportRules.Json)!;
                if (!committed.Select(r => r.Index).SequenceEqual(selection))
                    throw new TransactionImportException(TransactionImportError.AlreadyCommitted);
                var amounts = JsonSerializer.Deserialize<List<ImportRowResult>>(preview.RowsJson, TransactionImportRules.Json)!;
                return new TransactionImportReceipt(preview.Id, preview.AccountId, committed,
                    committed.Sum(r => amounts[r.Index].Row.Amount),
                    await imports.GetLedgerBalanceAsync(preview.AccountId, cancellationToken), AlreadyCommitted: true);
            }

            if (preview.ExpiresAt < DateTime.UtcNow)
                throw new TransactionImportException(TransactionImportError.PreviewExpired);

            var previewed = JsonSerializer.Deserialize<List<ImportRowResult>>(preview.RowsJson, TransactionImportRules.Json)!;
            if (selection[0] < 0 || selection[^1] >= previewed.Count)
                throw new TransactionImportException(TransactionImportError.InvalidSelection);

            var account = await imports.GetOwnedAccountAsync(request.UserId, preview.AccountId, cancellationToken)
                ?? throw new TransactionImportException(TransactionImportError.NotFound);
            if (selection.Any(index => previewed[index].CoveredByBankSync))
                throw new TransactionImportException(TransactionImportError.CoveredByBankSync);

            // The commit applies exactly what the preview showed: the same ledger balance and, for
            // every row, the same verdict and matched transaction.
            var rows = previewed.Select(r => r.Row).ToList();
            var (current, _) = await TransactionImportRules.MatchAsync(imports, account.Id, rows, cancellationToken);
            if (!string.Equals(account.Currency, preview.Currency, StringComparison.Ordinal) ||
                await imports.GetLedgerBalanceAsync(account.Id, cancellationToken) != preview.LedgerBalanceAtPreview ||
                !TransactionImportRules.Outcome(current).SequenceEqual(TransactionImportRules.Outcome(previewed)))
                throw new TransactionImportException(TransactionImportError.PreviewStale);

            var now = DateTime.UtcNow;
            var created = selection.Select(index => (index, transaction: new Transaction
            {
                AccountId = account.Id,
                Amount = rows[index].Amount,
                TransactionDate = TransactionImportRules.ToTransactionDate(rows[index].Date),
                Description = rows[index].Description,
                ReferenceNumber = rows[index].Reference,
                Status = TransactionStatus.Cleared,
                Type = rows[index].Amount > 0 ? TransactionType.Income : TransactionType.Expense,
                Source = TransactionSource.Import,
                IsReviewed = false,
                ImportBatchId = preview.Id,
                CreatedAt = now,
                UpdatedAt = now
            })).ToList();
            imports.AddTransactions(created.Select(c => c.transaction));
            await imports.SaveChangesAsync(cancellationToken);

            var receiptRows = created.Select(c => new ImportedRow(c.index, c.transaction.Id)).ToList();
            preview.CommittedAt = now;
            preview.CommittedRowsJson = JsonSerializer.Serialize(receiptRows, TransactionImportRules.Json);
            await imports.SaveChangesAsync(cancellationToken);
            var ledger = await imports.GetLedgerBalanceAsync(account.Id, cancellationToken);
            await dbTransaction.CommitAsync(cancellationToken);

            receipt = new TransactionImportReceipt(preview.Id, account.Id, receiptRows,
                created.Sum(c => c.transaction.Amount), ledger, AlreadyCommitted: false);
        }
        catch (Exception exception) when (exception is not (TransactionImportException or OperationCanceledException))
        {
            // Most likely a serialization failure from a concurrent commit of the same preview or
            // a write to the account; nothing was saved.
            logger.LogWarning("Transaction import commit failed with {ExceptionType}", exception.GetType().Name);
            throw new TransactionImportException(TransactionImportError.Conflict);
        }

        try
        {
            // Queue categorization and description cleaning, as file imports do.
            await publisher.Publish(new TransactionsCreatedEvent(
                receipt.Transactions.Select(t => t.TransactionId).ToList(), request.UserId), cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Could not queue categorization for imported batch {BatchId}: {ExceptionType}",
                receipt.BatchId, exception.GetType().Name);
        }

        return receipt;
    }
}

public sealed class UndoTransactionImportCommandHandler(
    ITransactionImportRepository imports,
    IUnitOfWork unitOfWork,
    ILogger<UndoTransactionImportCommandHandler> logger)
    : IRequestHandler<UndoTransactionImportCommand, TransactionImportUndoReceipt>
{
    public async Task<TransactionImportUndoReceipt> Handle(UndoTransactionImportCommand request, CancellationToken cancellationToken)
    {
        try
        {
            await using var dbTransaction = await unitOfWork.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

            var batch = await imports.GetAsync(request.UserId, request.BatchId, cancellationToken);
            if (batch?.CommittedAt is null ||
                await imports.GetOwnedAccountAsync(request.UserId, batch.AccountId, cancellationToken) is null)
                throw new TransactionImportException(TransactionImportError.NotFound);

            if (batch.UndoneAt is not null)
            {
                return new TransactionImportUndoReceipt(batch.Id, batch.AccountId, 0, 0m,
                    await imports.GetLedgerBalanceAsync(batch.AccountId, cancellationToken), AlreadyUndone: true);
            }

            var transactions = await imports.GetBatchTransactionsAsync(batch.Id, cancellationToken);
            if (await imports.AnyLinkedAsync(transactions.Select(t => t.Id).ToList(), cancellationToken))
                throw new TransactionImportException(TransactionImportError.NotUndoable);

            var now = DateTime.UtcNow;
            foreach (var transaction in transactions)
            {
                transaction.IsDeleted = true;
                transaction.DeletedAt = now;
                transaction.UpdatedAt = now;
            }
            batch.UndoneAt = now;
            await imports.SaveChangesAsync(cancellationToken);
            var ledger = await imports.GetLedgerBalanceAsync(batch.AccountId, cancellationToken);
            await dbTransaction.CommitAsync(cancellationToken);

            return new TransactionImportUndoReceipt(batch.Id, batch.AccountId, transactions.Count,
                -transactions.Where(t => t.Status != TransactionStatus.Cancelled).Sum(t => t.Amount), ledger, AlreadyUndone: false);
        }
        catch (Exception exception) when (exception is not (TransactionImportException or OperationCanceledException))
        {
            logger.LogWarning("Transaction import undo failed with {ExceptionType}", exception.GetType().Name);
            throw new TransactionImportException(TransactionImportError.Conflict);
        }
    }
}

/// <summary>The user's committed import batches, newest first, so a batch can be found again to undo it.</summary>
public sealed record ListTransactionImportsQuery(Guid UserId, int? AccountId, int Skip, int Take)
    : IRequest<IReadOnlyList<TransactionImportSummary>>;

public sealed class ListTransactionImportsQueryHandler(ITransactionImportRepository imports)
    : IRequestHandler<ListTransactionImportsQuery, IReadOnlyList<TransactionImportSummary>>
{
    public async Task<IReadOnlyList<TransactionImportSummary>> Handle(ListTransactionImportsQuery request, CancellationToken cancellationToken)
    {
        var batches = await imports.ListCommittedAsync(request.UserId, request.AccountId, request.Skip, request.Take, cancellationToken);

        // Counts and totals come from the batch's stored rows: one page holds at most a few
        // thousand rows, and the transactions an undo soft-deleted still belong to the batch.
        return batches.Select(batch =>
        {
            var rows = JsonSerializer.Deserialize<List<ImportRowResult>>(batch.RowsJson, TransactionImportRules.Json)!
                .ToDictionary(r => r.Index, r => r.Row);
            var committed = JsonSerializer.Deserialize<List<ImportedRow>>(batch.CommittedRowsJson, TransactionImportRules.Json)!
                .Select(r => rows[r.Index]).ToList();
            return new TransactionImportSummary(batch.BatchId, batch.AccountId, batch.AccountName, batch.Currency,
                batch.CommittedAt, batch.UndoneAt, committed.Count, committed.Sum(r => r.Amount),
                committed.Min(r => r.Date), committed.Max(r => r.Date));
        }).ToList();
    }
}
