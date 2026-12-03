namespace MyMascada.Application.Features.TransactionImports;

/// <summary>A row to import: a calendar date, a signed amount in the account's currency, a description.</summary>
public sealed record ImportRow(DateOnly Date, decimal Amount, string Description, string? Reference);

public enum ImportRowStatus
{
    /// <summary>No existing transaction matches the row.</summary>
    New,

    /// <summary>An existing transaction has the same amount, a date within the window, and a similar description or the same reference.</summary>
    Duplicate,

    /// <summary>An existing transaction has the same amount and a date within the window, but neither a similar description nor the same reference.</summary>
    PossibleDuplicate
}

/// <summary>An existing transaction the matcher compares rows against.</summary>
public sealed record ImportMatchCandidate(
    int Id, DateTime TransactionDate, decimal Amount, string Description, string? ReferenceNumber, string? ExternalId);

/// <summary>Why a row matched an existing transaction.</summary>
public sealed record ImportRowMatch(
    int TransactionId, DateTime TransactionDate, decimal Amount, string Description,
    int DayDifference, bool SimilarDescription, bool SameReference);

/// <param name="CoveredByBankSync">
/// The account has an active bank connection whose next sync fetches this date. The feed brings
/// such rows in with the bank's own ID; importing them as well would make a duplicate, so they
/// cannot be committed.
/// </param>
public sealed record ImportRowResult(int Index, ImportRow Row, ImportRowStatus Status, ImportRowMatch? Match,
    bool CoveredByBankSync = false);

public sealed record TransactionImportPreview(
    Guid PreviewId, DateTime ExpiresAt, int AccountId, string Currency, decimal LedgerBalance,
    DateOnly? BankSyncCoversFrom, IReadOnlyList<ImportRowResult> Rows)
{
    /// <summary>Ledger change if exactly the committable rows marked new are committed.</summary>
    public decimal NewRowsTotal => Rows.Where(r => r.Status == ImportRowStatus.New && !r.CoveredByBankSync).Sum(r => r.Row.Amount);
}

public sealed record ImportedRow(int Index, int TransactionId);

public sealed record TransactionImportReceipt(
    Guid BatchId, int AccountId, IReadOnlyList<ImportedRow> Transactions, decimal LedgerChange,
    decimal LedgerBalance, bool AlreadyCommitted);

/// <summary>A committed import batch as stored, before its rows are summarised.</summary>
public sealed record CommittedImportRecord(
    Guid BatchId, int AccountId, string AccountName, string Currency, DateTime CommittedAt, DateTime? UndoneAt,
    string RowsJson, string CommittedRowsJson);

/// <summary>A committed import batch: what it added to the ledger and whether it was undone.</summary>
public sealed record TransactionImportSummary(
    Guid BatchId, int AccountId, string AccountName, string Currency, DateTime CommittedAt, DateTime? UndoneAt,
    int TransactionCount, decimal Total, DateOnly FirstDate, DateOnly LastDate);

public sealed record TransactionImportUndoReceipt(
    Guid BatchId, int AccountId, int RemovedCount, decimal LedgerChange, decimal LedgerBalance, bool AlreadyUndone);

public enum TransactionImportError
{
    /// <summary>The account or import is not one of the caller's.</summary>
    NotFound,

    /// <summary>The preview is past its expiry and was never committed.</summary>
    PreviewExpired,

    /// <summary>The account's ledger or the rows' matches changed since the preview.</summary>
    PreviewStale,

    /// <summary>The preview was already committed with a different selection of rows.</summary>
    AlreadyCommitted,

    /// <summary>The selected indexes are not rows of the preview.</summary>
    InvalidSelection,

    /// <summary>A selected row is dated where the account's bank sync will fetch it.</summary>
    CoveredByBankSync,

    /// <summary>The rows' stated currency is not the account's currency.</summary>
    CurrencyMismatch,

    /// <summary>The caller has too many open previews.</summary>
    TooManyPreviews,

    /// <summary>Some of the batch's transactions are linked to a transfer, split, wallet, reconciliation or recurring payment.</summary>
    NotUndoable,

    /// <summary>Another request changed the import at the same time.</summary>
    Conflict
}

public sealed class TransactionImportException(TransactionImportError error)
    : Exception($"Transaction import refused: {error}")
{
    public TransactionImportError Error { get; } = error;
}
