using MyMascada.Application.Features.TransactionImports;
using MyMascada.Domain.Entities;

namespace MyMascada.Application.Common.Interfaces;

/// <summary>Data access for transaction import previews and batches.</summary>
public interface ITransactionImportRepository
{
    /// <summary>The account if the user owns it (shared accounts are excluded) and it is not deleted.</summary>
    Task<Account?> GetOwnedAccountAsync(Guid userId, int accountId, CancellationToken cancellationToken);

    /// <summary>The stored base balance plus every non-cancelled, non-deleted transaction, as get_account reports it.</summary>
    Task<decimal> GetLedgerBalanceAsync(int accountId, CancellationToken cancellationToken);

    /// <summary>Non-cancelled, non-deleted transactions of the account dated within the inclusive UTC day range.</summary>
    Task<IReadOnlyList<ImportMatchCandidate>> GetMatchCandidatesAsync(
        int accountId, DateOnly from, DateOnly to, CancellationToken cancellationToken);

    /// <summary>
    /// The UTC date of the last successful sync of the account's active bank connection, or null if it
    /// has none. <paramref name="hasConnection"/> is false when there is no active connection.
    /// </summary>
    Task<(bool hasConnection, DateTime? lastSyncAt)> GetBankSyncStateAsync(int accountId, CancellationToken cancellationToken);

    /// <summary>Hard-deletes the user's uncommitted previews that expired before <paramref name="cutoff"/>.</summary>
    Task DeleteExpiredPreviewsAsync(Guid userId, DateTime cutoff, CancellationToken cancellationToken);

    Task<int> CountOpenPreviewsAsync(Guid userId, DateTime now, CancellationToken cancellationToken);

    void Add(TransactionImport import);

    void AddTransactions(IEnumerable<Transaction> transactions);

    /// <summary>The user's import (tracked), or null.</summary>
    Task<TransactionImport?> GetAsync(Guid userId, Guid importId, CancellationToken cancellationToken);

    /// <summary>The batch's transactions that are not deleted (tracked).</summary>
    Task<List<Transaction>> GetBatchTransactionsAsync(Guid importId, CancellationToken cancellationToken);

    /// <summary>
    /// Whether any of the transactions is linked to something an undo would leave dangling: a
    /// transfer, a split, a wallet allocation, a reconciliation or a recurring-payment occurrence.
    /// </summary>
    Task<bool> AnyLinkedAsync(IReadOnlyCollection<int> transactionIds, CancellationToken cancellationToken);

    /// <summary>
    /// The user's committed batches on accounts they still own, newest first, optionally for one account.
    /// </summary>
    Task<IReadOnlyList<CommittedImportRecord>> ListCommittedAsync(
        Guid userId, int? accountId, int skip, int take, CancellationToken cancellationToken);

    Task SaveChangesAsync(CancellationToken cancellationToken);
}
