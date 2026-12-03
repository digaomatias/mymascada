namespace MyMascada.Domain.Entities;

/// <summary>
/// A set of transaction rows a client asked to import into one account. It starts as a short-lived
/// preview (nothing written to the ledger) and becomes an import batch once committed: the
/// transactions it created carry its <see cref="Id"/> in <see cref="Transaction.ImportBatchId"/>, so
/// the whole batch can be undone together. Expired previews that were never committed are
/// hard-deleted; committed ones are kept as the batch record.
/// </summary>
public class TransactionImport
{
    public Guid Id { get; set; }

    public Guid UserId { get; set; }

    public int AccountId { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>When the preview stops being committable.</summary>
    public DateTime ExpiresAt { get; set; }

    /// <summary>The account's currency when the preview was made; the rows' amounts are in it.</summary>
    public string Currency { get; set; } = string.Empty;

    /// <summary>The previewed rows and what each matched, as JSON.</summary>
    public string RowsJson { get; set; } = string.Empty;

    /// <summary>The account's ledger balance when the preview was made.</summary>
    public decimal LedgerBalanceAtPreview { get; set; }

    public DateTime? CommittedAt { get; set; }

    /// <summary>The committed row indexes and the transaction each created, as JSON.</summary>
    public string? CommittedRowsJson { get; set; }

    public DateTime? UndoneAt { get; set; }
}
