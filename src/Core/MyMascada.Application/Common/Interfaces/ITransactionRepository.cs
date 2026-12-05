using System.Linq.Expressions;
using MyMascada.Application.Features.Accounts.Queries;
using MyMascada.Application.Features.Reconciliation.Queries;
using MyMascada.Application.Features.Transactions.Queries;
using MyMascada.Application.Features.Transactions.DTOs;
using MyMascada.Application.Features.Transfers.Queries;
using MyMascada.Domain.Entities;
using MyMascada.Domain.Enums;

namespace MyMascada.Application.Common.Interfaces;

public interface ITransactionRepository
{
    Task<Transaction?> GetByIdAsync(int id, Guid userId);
    Task<Transaction?> GetByIdAsync(int id);

    /// <summary>
    /// Loads a transaction with its active (non-deleted) splits and their categories,
    /// in addition to the account and category navigations. Soft-deleted splits are
    /// excluded by the global query filter on TransactionSplit (see
    /// ApplicationDbContext), which also applies to Include. Used by the transaction
    /// detail read path and the split write path.
    /// </summary>
    Task<Transaction?> GetByIdWithSplitsAsync(int id, Guid userId, CancellationToken cancellationToken = default);
    Task<IEnumerable<Transaction>> GetByAccountIdAsync(int accountId, Guid userId);
    Task<bool> HasTransactionsAsync(int accountId, Guid userId);
    Task<IEnumerable<Transaction>> GetByCategoryIdAsync(int categoryId, Guid userId);
    Task<(IEnumerable<Transaction> transactions, int totalCount)> GetFilteredAsync(GetTransactionsQuery query, CancellationToken cancellationToken = default);
    Task<TransactionSummaryDto> GetSummaryAsync(GetTransactionsQuery query);
    Task<Transaction> AddAsync(Transaction transaction);
    Task UpdateAsync(Transaction transaction);
    Task DeleteAsync(Transaction transaction);
    /// <summary>
    /// Soft-deletes the account's transactions whose provider IDs are listed. Returns the count deleted.
    /// </summary>
    Task<int> DeleteByExternalIdsAsync(int accountId, IEnumerable<string> externalIds, CancellationToken ct = default);
    Task DeleteByAccountIdAsync(int accountId, Guid userId);
    Task<decimal> GetAccountBalanceAsync(int accountId, Guid userId);
    Task<IEnumerable<Transaction>> GetRecentTransactionsAsync(Guid userId, int count = 10, CancellationToken cancellationToken = default);
    Task<bool> ExistsByExternalIdAsync(string externalId, int accountId);
    Task<Transaction?> GetByExternalIdAsync(string externalId);
    Task<Transaction?> GetTransactionByExternalIdAsync(string userId, string externalId);
    Task<Transaction?> GetPotentialDuplicateAsync(int accountId, decimal amount, string description, DateTime startWindow, DateTime endWindow);
    Task<Transaction?> GetRecentDuplicateAsync(int accountId, decimal amount, string description, TimeSpan timeWindow);
    Task<IEnumerable<Transaction>> GetRecentAsync(Guid userId, int count = 5);
    Task<IEnumerable<Transaction>> GetByDateRangeAsync(Guid userId, int accountId, DateTime startDate, DateTime endDate, bool excludeReconciled = false);
    Task<IEnumerable<Transaction>> GetByDateRangeAsync(Guid userId, DateTime startDate, DateTime endDate);
    Task<IReadOnlyList<Transaction>> GetReportTransactionsAsync(
        Guid userId,
        DateTime startDate,
        DateTime endDate,
        string currency,
        CancellationToken cancellationToken,
        bool expensesOnly = false,
        bool categorizedOnly = false,
        IReadOnlyCollection<int>? categoryIds = null);
    Task<IEnumerable<Transaction>> GetTransactionsByDateRangeAsync(int accountId, DateTime startDate, DateTime endDate, Guid userId);
    Task<int> GetCountByUserIdAsync(Guid userId);
    Task<IEnumerable<Transaction>> GetUnreviewedAsync(Guid userId);
    Task<Dictionary<int, decimal>> GetAccountBalancesAsync(Guid userId);
    Task<IEnumerable<string>> GetUniqueDescriptionsAsync(Guid userId, string? searchTerm = null, int limit = 10);
    Task<(decimal currentMonth, decimal previousMonth)> GetMonthlySpendingAsync(int accountId, Guid userId);
    
    // LLM Categorization support
    Task<IEnumerable<Transaction>> GetTransactionsByIdsAsync(IEnumerable<int> transactionIds, Guid userId, CancellationToken cancellationToken = default);
    Task<IEnumerable<Category>> GetCategoriesAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<IEnumerable<CategorizationRule>> GetCategorizationRulesAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<IEnumerable<Transaction>> GetCategorizedTransactionsAsync(Guid userId, int count = 200, CancellationToken cancellationToken = default);
    // includeWizardHidden: when true, returns snoozed/"don't show again" rows too.
    // The auto-categorization pipeline passes true (those flags only hide rows from
    // the Quick-Categorize wizard; they don't opt a transaction out of categorization).
    Task<IEnumerable<Transaction>> GetUncategorizedTransactionsAsync(Guid userId, int maxCount = 500, bool includeWizardHidden = false, CancellationToken cancellationToken = default);
    Task<int> CountUncategorizedTransactionsAsync(Guid userId, bool includeWizardHidden = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns auto-categorization counts grouped by method ("Rule", "ML", "LLM", "Manual")
    /// for transactions whose CategorizedAt falls inside [start, end).
    /// </summary>
    Task<Dictionary<string, int>> GetAutoCategorizationCountsByMethodAsync(
        Guid userId, DateTime startUtc, DateTime endUtc, CancellationToken cancellationToken = default);

    Task SaveChangesAsync(CancellationToken cancellationToken = default);
    
    // Data integrity methods
    Task<IEnumerable<Transaction>> GetOrphanedTransactionsAsync(Guid userId);
    Task<int> GetOrphanedTransactionCountAsync(Guid userId);
    Task UpdateAccountIdAsync(int oldAccountId, int newAccountId, Guid userId);
    Task HardDeleteTransactionsByAccountIdAsync(int accountId, Guid userId);
    
    // Duplicate detection
    Task<List<Transaction>> GetAllForDuplicateDetectionAsync(Guid userId, bool includeReviewed = false, DateTime? sinceDate = null);

    // Transfer detection
    Task<List<Transaction>> GetUserTransactionsAsync(Guid userId, bool includeDeleted = false, bool includeReviewed = true, bool includeTransfers = true, DateTime? sinceDate = null);
    Task<List<Transaction>> GetByTransferIdAsync(Guid transferId, Guid userId);

    /// <summary>
    /// Unlinked outgoing/incoming pairs on the given accounts that may be one transfer: different
    /// accounts, same currency, exactly opposite amounts, at most <paramref name="maxDaysApart"/>
    /// calendar days apart, at least one side dated in [<paramref name="fromUtc"/>, <paramref name="toUtc"/>].
    /// When <paramref name="accountId"/> is set, one side must be on it. Ordered newest outgoing
    /// first; each pair carries how many candidate partners each side has in the whole search.
    /// Rows come with Account, Category and Splits loaded, untracked. Run it inside a repeatable-read
    /// transaction: it reads several times and expects them to agree.
    /// </summary>
    Task<IReadOnlyList<TransferCandidatePair>> GetTransferCandidatePairsAsync(
        IReadOnlyCollection<int> accountIds, int? accountId, DateTime fromUtc, DateTime toUtc, int maxDaysApart,
        int skip, int take, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pairs of non-cancelled transactions in the same account, among <paramref name="accountIds"/>,
    /// with exactly the same signed amount and dated at most
    /// <see cref="PossibleDuplicates.MaxDaysApart"/> calendar days apart, at least one side dated in
    /// [<paramref name="fromUtc"/>, <paramref name="toUtc"/>], both sides matching
    /// <paramref name="bothSides"/> when given, and no pair whose <see cref="PossibleDuplicates.PairKey"/>
    /// is in <paramref name="excludedPairKeys"/>. Ordered by the first (lower-ID) side's date, newest
    /// first. Rows come with Account, Category and Splits loaded, untracked. Run it inside a
    /// repeatable-read transaction: it reads twice and expects them to agree.
    /// </summary>
    Task<IReadOnlyList<DuplicatePair>> GetPossibleDuplicatePairsAsync(
        IReadOnlyCollection<int> accountIds, DateTime fromUtc, DateTime toUtc,
        Expression<Func<Transaction, bool>>? bothSides, IReadOnlyCollection<long> excludedPairKeys,
        int skip, int take, CancellationToken cancellationToken = default);

    /// <summary>
    /// The account's stored base balance plus its non-cancelled transactions matching
    /// <paramref name="counted"/> (all of them when null). The caller checks access.
    /// </summary>
    Task<decimal> GetLedgerBalanceAsync(int accountId, Expression<Func<Transaction, bool>>? counted,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// How many non-cancelled transactions of the account match <paramref name="filter"/>, their total,
    /// and the newest <paramref name="take"/> with Account, Category and Splits loaded, untracked.
    /// The caller checks access.
    /// </summary>
    Task<TransactionSlice> GetTransactionSliceAsync(int accountId, Expression<Func<Transaction, bool>> filter, int take,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Which of <paramref name="transactionIds"/> are non-cancelled transactions of the account that
    /// match <paramref name="counted"/>. The caller checks access.
    /// </summary>
    Task<IReadOnlySet<int>> GetCountedTransactionIdsAsync(int accountId, IReadOnlyCollection<int> transactionIds,
        Expression<Func<Transaction, bool>> counted, CancellationToken cancellationToken = default);

    // Amount normalization
    Task<IEnumerable<Transaction>> GetAllTransactionsForNormalizationAsync(Guid userId);
    
    // Categorization status checking
    Task<HashSet<int>> GetCategorizedTransactionIdsAsync(IEnumerable<int> transactionIds);
    
    // Bulk operations for categorization
    Task BulkUpdateCategorizationAsync<T>(IEnumerable<T> updates, Guid userId, CancellationToken cancellationToken = default)
        where T : class;

    /// <summary>
    /// Returns the oldest <see cref="Transaction.TransactionDate"/> for the given account, or
    /// null when the account has no transactions. Used by the Akahu classic-to-official
    /// migration to determine how far back to refetch transaction history when remapping
    /// external IDs.
    /// </summary>
    Task<DateTime?> GetOldestTransactionDateForAccountAsync(int accountId, CancellationToken ct = default);

    /// <summary>
    /// Updates <see cref="Transaction.ExternalId"/> for transactions on the given account
    /// according to the supplied old-to-new map. Only rows whose current <c>ExternalId</c>
    /// matches a key in the map are touched. Returns the number of rows actually updated.
    /// Used by the Akahu classic-to-official migration to rewrite <c>trans_xxx</c> IDs in
    /// bulk while preserving categorisation history.
    /// </summary>
    Task<int> RemapExternalIdsAsync(int accountId, IReadOnlyDictionary<string, string> oldToNewExternalIds, CancellationToken ct = default);
}

public interface IAccountRepository
{
    Task<IReadOnlyList<AccountOverview>> GetOverviewsAsync(
        Guid userId, int skip, int take, int? accountId, CancellationToken cancellationToken);
    Task<Account?> GetByIdAsync(int id, Guid userId);
    Task<IEnumerable<Account>> GetByUserIdAsync(Guid userId);
    Task<Account> AddAsync(Account account);
    Task UpdateAsync(Account account, CancellationToken cancellationToken = default);
    Task DeleteAsync(Account account);
    Task<bool> ExistsAsync(int id, Guid userId);
    
    // Data integrity methods
    Task<IEnumerable<Account>> GetSoftDeletedAccountsAsync(Guid userId);
    Task<IEnumerable<Account>> GetSoftDeletedAccountsWithTransactionsAsync(Guid userId);
    Task RestoreAccountAsync(int accountId, Guid userId);
    Task<Account?> GetByIdIncludingDeletedAsync(int id, Guid userId);

    /// <summary>Returns at most two distinct currency codes, enough to identify multi-currency accounts.</summary>
    Task<IReadOnlyList<string>> GetAccessibleCurrenciesAsync(Guid userId, CancellationToken cancellationToken);
}

public interface ICategoryRepository
{
    Task<IReadOnlyList<Category>> GetPageAsync(
        Guid userId, bool includeSystem, bool includeInactive, int skip, int take, CancellationToken cancellationToken);
    Task<Category?> GetByIdAsync(int id);
    Task<IEnumerable<Category>> GetByUserIdAsync(Guid userId);
    Task<IEnumerable<Category>> GetSystemCategoriesAsync();
    Task<Category?> GetByNameAsync(string name, Guid userId, bool includeInactive = false);
    Task<Category> AddAsync(Category category);
    Task UpdateAsync(Category category);
    Task DeleteAsync(Category category);
    Task<bool> ExistsAsync(int id, Guid? userId = null);
    Task<IEnumerable<CategoryWithTransactionCount>> GetCategoriesWithTransactionCountsAsync(
        Guid userId,
        int? accountId = null,
        DateTime? startDate = null,
        DateTime? endDate = null,
        decimal? minAmount = null,
        decimal? maxAmount = null,
        TransactionStatus? status = null,
        string? searchTerm = null,
        bool? isReviewed = null,
        bool? isExcluded = null,
        bool? includeTransfers = null,
        bool? onlyTransfers = null,
        Guid? transferId = null);

    // Batch operations for canonical key backfill
    Task<IEnumerable<Category>> GetCategoriesWithNullCanonicalKeyAsync();
    Task SaveChangesAsync();
}

public interface ITransferRepository
{
    Task<Transfer?> GetByIdAsync(int id, Guid userId);
    Task<Transfer?> GetByIdAsync(Guid transferId, Guid userId);
    Task<Transfer?> GetByTransferIdAsync(Guid transferId, Guid userId);
    Task<IEnumerable<Transfer>> GetByUserIdAsync(Guid userId);
    Task<(IEnumerable<Transfer> transfers, int totalCount)> GetFilteredAsync(
        Guid userId,
        int page = 1,
        int pageSize = 50,
        int? sourceAccountId = null,
        int? destinationAccountId = null,
        DateTime? startDate = null,
        DateTime? endDate = null,
        decimal? minAmount = null,
        decimal? maxAmount = null,
        TransferStatus? status = null,
        string sortBy = "TransferDate",
        string sortDirection = "desc");
    Task<Transfer> AddAsync(Transfer transfer);
    Task UpdateAsync(Transfer transfer);
    Task DeleteAsync(Transfer transfer);
    Task<bool> ExistsByTransferIdAsync(Guid transferId);
    Task<IEnumerable<Transfer>> GetRecentAsync(Guid userId, int count = 10);
    Task SaveChangesAsync();
}
