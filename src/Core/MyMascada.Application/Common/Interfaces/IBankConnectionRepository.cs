using MyMascada.Domain.Entities;

namespace MyMascada.Application.Common.Interfaces;

/// <summary>
/// Repository interface for managing bank connections.
/// </summary>
public interface IBankConnectionRepository
{
    /// <summary>
    /// Gets a bank connection by its ID.
    /// </summary>
    /// <param name="id">The bank connection ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>The bank connection, or null if not found</returns>
    Task<BankConnection?> GetByIdAsync(int id, CancellationToken ct = default);

    /// <summary>
    /// Gets the bank connection for a specific account.
    /// </summary>
    /// <param name="accountId">The account ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>The bank connection, or null if not found</returns>
    Task<BankConnection?> GetByAccountIdAsync(int accountId, CancellationToken ct = default);

    /// <summary>
    /// Gets all bank connections for a user.
    /// </summary>
    /// <param name="userId">The user ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Collection of bank connections</returns>
    Task<IEnumerable<BankConnection>> GetByUserIdAsync(Guid userId, CancellationToken ct = default);

    Task<IReadOnlyList<BankConnection>> GetByUserIdAsync(
        Guid userId, int offset, int limit, CancellationToken cancellationToken);

    /// <summary>
    /// Gets all active bank connections for a user.
    /// </summary>
    /// <param name="userId">The user ID</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Collection of active bank connections</returns>
    Task<IEnumerable<BankConnection>> GetActiveByUserIdAsync(Guid userId, CancellationToken ct = default);

    /// <summary>
    /// Adds a new bank connection.
    /// </summary>
    /// <param name="bankConnection">The bank connection to add</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>The created bank connection with generated ID</returns>
    Task<BankConnection> AddAsync(BankConnection bankConnection, CancellationToken ct = default);

    /// <summary>
    /// Updates an existing bank connection.
    /// </summary>
    /// <param name="bankConnection">The bank connection to update</param>
    /// <param name="ct">Cancellation token</param>
    Task UpdateAsync(BankConnection bankConnection, CancellationToken ct = default);

    /// <summary>
    /// Gets a bank connection straight from the database without tracking it, so callers see
    /// changes another request saved after this request first loaded the connection.
    /// </summary>
    Task<BankConnection?> GetCurrentByIdAsync(int id, CancellationToken ct = default);

    /// <summary>
    /// Writes only the sync status columns, leaving settings and the external account untouched
    /// even if a migration changed them while the sync ran.
    /// </summary>
    /// <param name="id">The bank connection ID</param>
    /// <param name="lastSyncAt">New last-sync time, or null to keep the current value</param>
    /// <param name="lastSyncError">The error to record, or null to clear it</param>
    /// <param name="ct">Cancellation token</param>
    Task UpdateSyncStatusAsync(int id, DateTime? lastSyncAt, string? lastSyncError, CancellationToken ct = default);

    /// <summary>
    /// Records the balance the provider reported for the connection's account. Writes only the
    /// provider balance columns; the account's stored balance is never touched. Nothing is written
    /// when the connection no longer points at <paramref name="externalAccountId"/>, the provider
    /// account the balance was fetched for.
    /// </summary>
    /// <param name="asOfUtc">When the provider last refreshed the balance, or null when it did not say</param>
    Task UpdateProviderBalanceAsync(int id, string? externalAccountId, decimal balance, decimal? availableBalance,
        string currency, DateTime? asOfUtc, DateTime fetchedAtUtc, CancellationToken ct = default);

    /// <summary>
    /// Gets every connection linked to an external account. Several users can link the same
    /// provider account, each to their own MyMascada account.
    /// </summary>
    Task<IReadOnlyList<BankConnection>> GetAllByExternalAccountIdAsync(string externalAccountId, string providerId, CancellationToken ct = default);

    /// <summary>
    /// Deletes a bank connection by its ID.
    /// </summary>
    /// <param name="id">The bank connection ID to delete</param>
    /// <param name="ct">Cancellation token</param>
    Task DeleteAsync(int id, CancellationToken ct = default);

    /// <summary>
    /// Checks if a bank connection exists by external account ID and provider.
    /// </summary>
    /// <param name="externalAccountId">The external account ID from the provider</param>
    /// <param name="providerId">The provider identifier</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>True if a connection exists</returns>
    Task<bool> ExistsByExternalAccountIdAsync(string externalAccountId, string providerId, CancellationToken ct = default);

    /// <summary>
    /// Gets a bank connection by external account ID and provider.
    /// </summary>
    /// <param name="externalAccountId">The external account ID from the provider</param>
    /// <param name="providerId">The provider identifier</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>The bank connection, or null if not found</returns>
    Task<BankConnection?> GetByExternalAccountIdAsync(string externalAccountId, string providerId, CancellationToken ct = default);
}
