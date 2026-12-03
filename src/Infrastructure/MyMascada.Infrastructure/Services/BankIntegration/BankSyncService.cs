using MyMascada.Application.Features.BankConnections.Services;
using System.Collections.Concurrent;
using Microsoft.Extensions.Options;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.BankConnections.DTOs;
using MyMascada.Application.Features.ImportReview.DTOs;
using MyMascada.Domain.Common;
using MyMascada.Domain.Entities;
using MyMascada.Domain.Enums;
using MyMascada.Infrastructure.Services.BankIntegration.Providers;

namespace MyMascada.Infrastructure.Services.BankIntegration;

/// <summary>
/// Service for orchestrating bank synchronization operations.
/// Coordinates between bank providers and the import analysis pipeline.
/// </summary>
public class BankSyncService : IBankSyncService
{
    private readonly IBankProviderFactory _providerFactory;
    private readonly IBankConnectionRepository _connectionRepository;
    private readonly IBankSyncLogRepository _syncLogRepository;
    private readonly ISettingsEncryptionService _encryptionService;
    private readonly IImportAnalysisService _importAnalysisService;
    private readonly ITransactionRepository _transactionRepository;
    private readonly IBankCategoryMappingService _categoryMappingService;
    private readonly IAccountAccessService _accountAccessService;
    private readonly IUnitOfWork _unitOfWork;
    private readonly AkahuOptions _akahuOptions;
    private readonly IApplicationLogger<BankSyncService> _logger;

    /// <summary>
    /// Provider ID of Akahu connections.
    /// </summary>
    private const string AkahuProviderId = "akahu";

    /// <summary>
    /// How long after a migration the loosened dedup tolerance applies.
    /// </summary>
    private const int MigrationFallbackWindowDays = 30;

    /// <summary>
    /// Minimum confidence score for auto-categorization (transaction marked as reviewed).
    /// </summary>
    private const decimal AutoCategorizeMinConfidence = 0.9m;

    /// <summary>
    /// Confidence at or above which a potential duplicate is skipped during a normal sync.
    /// </summary>
    private const decimal DuplicateSkipConfidence = 0.95m;

    /// <summary>
    /// Lowered skip confidence used inside the post-migration window. Akahu re-emits
    /// historical transactions with date/description drift that caps the fuzzy-match
    /// confidence (see ImportAnalysisService) well below the normal 0.95 bar — a 1-day
    /// date drift with an exact-amount match maxes out around 0.8 — so without this the
    /// widened tolerances would flag the re-imports but never actually suppress them.
    /// </summary>
    private const decimal MigrationDuplicateSkipConfidence = 0.60m;

    public BankSyncService(
        IBankProviderFactory providerFactory,
        IBankConnectionRepository connectionRepository,
        IBankSyncLogRepository syncLogRepository,
        ISettingsEncryptionService encryptionService,
        IImportAnalysisService importAnalysisService,
        ITransactionRepository transactionRepository,
        IBankCategoryMappingService categoryMappingService,
        IAccountAccessService accountAccessService,
        IUnitOfWork unitOfWork,
        IOptions<AkahuOptions> akahuOptions,
        IApplicationLogger<BankSyncService> logger)
    {
        _providerFactory = providerFactory ?? throw new ArgumentNullException(nameof(providerFactory));
        _connectionRepository = connectionRepository ?? throw new ArgumentNullException(nameof(connectionRepository));
        _syncLogRepository = syncLogRepository ?? throw new ArgumentNullException(nameof(syncLogRepository));
        _encryptionService = encryptionService ?? throw new ArgumentNullException(nameof(encryptionService));
        _accountAccessService = accountAccessService ?? throw new ArgumentNullException(nameof(accountAccessService));
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _importAnalysisService = importAnalysisService ?? throw new ArgumentNullException(nameof(importAnalysisService));
        _transactionRepository = transactionRepository ?? throw new ArgumentNullException(nameof(transactionRepository));
        _categoryMappingService = categoryMappingService ?? throw new ArgumentNullException(nameof(categoryMappingService));
        _akahuOptions = akahuOptions?.Value ?? throw new ArgumentNullException(nameof(akahuOptions));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    /// One gate per connection. Duplicate detection reads existing rows before inserting, so two
    /// overlapping syncs of the same connection (e.g. a manual sync and a sync-all job, or a
    /// webhook) could each import the same provider transaction. Serializing them lets the second
    /// sync see the first one's rows. This is process-local: it assumes a single API instance runs
    /// the Hangfire server and receives webhooks.
    /// </summary>
    private static readonly ConcurrentDictionary<int, SemaphoreSlim> ConnectionGates = new();

    private const string NoWriteAccessError = "The connection owner no longer has write access to this account";

    /// <summary>
    /// How long the optional balance fetch may hold the connection's sync gate once the import has
    /// committed.
    /// </summary>
    public TimeSpan ProviderBalanceTimeout { get; init; } = TimeSpan.FromSeconds(15);

    /// <inheritdoc />
    public async Task<BankSyncResult> SyncAccountAsync(int bankConnectionId, BankSyncType syncType, CancellationToken ct = default)
    {
        var gate = ConnectionGates.GetOrAdd(bankConnectionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return await SyncAccountCoreAsync(bankConnectionId, syncType, ct);
        }
        finally
        {
            gate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<int?> DeleteProviderTransactionsAsync(int bankConnectionId, IReadOnlyCollection<string> externalIds, CancellationToken ct = default)
    {
        var gate = ConnectionGates.GetOrAdd(bankConnectionId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var connection = await _connectionRepository.GetCurrentByIdAsync(bankConnectionId, ct);
            if (connection == null)
                return null;

            await using var transaction = await _unitOfWork.BeginTransactionAsync(ct);
            if (!await _accountAccessService.LockWriteAccessAsync(connection.UserId, connection.AccountId, ct))
            {
                _logger.LogWarning(
                    "Ignoring provider transaction delete for connection {ConnectionId}: user {UserId} cannot modify account {AccountId}",
                    connection.Id, connection.UserId, connection.AccountId);
                return null;
            }

            var deleted = await _transactionRepository.DeleteByExternalIdsAsync(connection.AccountId, externalIds, ct);
            await transaction.CommitAsync(ct);
            return deleted;
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task<BankSyncResult> SyncAccountCoreAsync(int bankConnectionId, BankSyncType syncType, CancellationToken ct)
    {
        var startedAt = DateTime.UtcNow;

        // 1. Get the bank connection. Read it fresh after taking the gate: a caller (e.g. the
        // webhook handler) may have loaded it before waiting, and a migration may have changed
        // its external account and settings since.
        var connection = await _connectionRepository.GetCurrentByIdAsync(bankConnectionId, ct);
        if (connection == null)
        {
            _logger.LogWarning("Bank connection {ConnectionId} not found", bankConnectionId);
            return BankSyncResult.Failure(bankConnectionId, 0, "Bank connection not found", startedAt);
        }

        // 2. Create sync log entry (InProgress)
        var syncLog = new BankSyncLog
        {
            BankConnectionId = bankConnectionId,
            SyncType = syncType,
            Status = BankSyncStatus.InProgress,
            StartedAt = startedAt,
            TransactionsProcessed = 0,
            TransactionsImported = 0,
            TransactionsSkipped = 0
        };
        syncLog = await _syncLogRepository.AddAsync(syncLog, ct);

        try
        {
            // The connection owner must still be able to write to the account (owner or accepted
            // Manager share). This stops imports after a share is revoked or downgraded to Viewer.
            if (!await _accountAccessService.CanModifyAccountAsync(connection.UserId, connection.AccountId))
            {
                _logger.LogWarning(
                    "Skipping sync for connection {ConnectionId}: user {UserId} can no longer modify account {AccountId}",
                    bankConnectionId, connection.UserId, connection.AccountId);
                return await CompleteSyncWithErrorAsync(syncLog, connection, NoWriteAccessError);
            }

            // 3. Get the provider
            var provider = _providerFactory.GetProvider(connection.ProviderId);
            if (provider == null)
            {
                return await CompleteSyncWithErrorAsync(syncLog, connection, $"Bank provider '{connection.ProviderId}' not found");
            }

            // 4. Build config for provider
            var config = BuildConnectionConfig(connection);

            // 5. Calculate date range (last 30 days by default, or from last sync with overlap)
            var to = DateTime.UtcNow.Date.AddDays(1); // Include today's transactions
            var from = BankSyncWindow.FetchFrom(connection.LastSyncAt, to.AddDays(-1));

            _logger.LogInformation(
                "Starting bank sync for connection {ConnectionId} ({ProviderId}) from {From:yyyy-MM-dd} to {To:yyyy-MM-dd}",
                bankConnectionId, connection.ProviderId, from, to);

            // 6. Fetch transactions from provider
            var fetchResult = await provider.FetchTransactionsAsync(config, from, to, ct);
            if (!fetchResult.IsSuccess)
            {
                _logger.LogWarning("Failed to fetch transactions for connection {ConnectionId}: {Error}",
                    bankConnectionId, fetchResult.ErrorMessage ?? "Unknown error");
                return await CompleteSyncWithErrorAsync(syncLog, connection, fetchResult.ErrorMessage ?? "Failed to fetch transactions");
            }

            syncLog.TransactionsProcessed = fetchResult.Transactions.Count;
            _logger.LogInformation("Fetched {Count} transactions from {ProviderId}",
                fetchResult.Transactions.Count, connection.ProviderId);

            // 7. Handle case where no transactions were fetched
            if (fetchResult.Transactions.Count == 0)
            {
                _logger.LogInformation("No transactions to process for connection {ConnectionId}", bankConnectionId);
                await RecordProviderBalanceAsync(provider, config, connection.Id, ct);
                return await CompleteSyncSuccessAsync(syncLog, connection, 0, 0);
            }

            // 8. Map to ImportCandidateDto for duplicate detection
            var candidates = fetchResult.Transactions
                .Select(tx => MapToImportCandidate(tx))
                .ToList();

            // 9. Use ImportAnalysisService for duplicate detection
            // Akahu's classic-to-official migration re-emits historical transactions with new IDs
            // and documented drift in date/type/description, so exact-match dedup misses them.
            // For recently-migrated Akahu connections we widen the tolerance during a 30-day
            // window so near-duplicate re-imports are still caught.
            var usesMigrationFallback =
                _akahuOptions.MigrationFallbackEnabled
                && connection.ProviderId == AkahuProviderId
                && connection.LastMigratedAt.HasValue
                && connection.LastMigratedAt.Value >= DateTime.UtcNow.AddDays(-MigrationFallbackWindowDays);

            var importOptions = usesMigrationFallback
                ? new ImportAnalysisOptions
                {
                    DateToleranceDays = 2,
                    AmountTolerance = 0.005m,
                    DescriptionSimilarityThreshold = 0.7,
                    IncludeManualTransactions = true,
                    IncludeRecentImports = true
                }
                : new ImportAnalysisOptions
                {
                    DateToleranceDays = 0, // Exact date match for bank API (bank APIs provide precise dates)
                    AmountTolerance = 0m, // Exact amount match
                    DescriptionSimilarityThreshold = 0.5,
                    IncludeManualTransactions = true,
                    IncludeRecentImports = true
                };

            // The skip bar moves with the tolerance: a normal sync demands near-certain
            // matches, but during the migration window the confidence formula cannot
            // reach 0.95 for a drifted re-import, so the bar drops to match.
            var duplicateSkipConfidence = usesMigrationFallback
                ? MigrationDuplicateSkipConfidence
                : DuplicateSkipConfidence;

            var analysisRequest = new AnalyzeImportRequest
            {
                Source = "bankapi",
                AccountId = connection.AccountId,
                UserId = connection.UserId,
                Candidates = candidates,
                Options = importOptions
            };

            var analysisResult = await _importAnalysisService.AnalyzeImportAsync(analysisRequest);

            // 10. Resolve bank category mappings for transactions that have categories
            var bankCategories = fetchResult.Transactions
                .Where(tx => !string.IsNullOrEmpty(tx.Category))
                .Select(tx => tx.Category!)
                .Distinct()
                .ToList();

            Dictionary<string, BankCategoryMappingResult> categoryMappings = new();
            if (bankCategories.Any())
            {
                _logger.LogInformation("Resolving bank category mappings for {Count} unique categories", bankCategories.Count);
                try
                {
                    categoryMappings = await _categoryMappingService.ResolveAndCreateMappingsAsync(
                        bankCategories,
                        connection.ProviderId,
                        connection.UserId,
                        ct);

                    var mappedCount = categoryMappings.Count(m => m.Value.CategoryId > 0);
                    _logger.LogInformation("Resolved {MappedCount}/{TotalCount} bank categories to MyMascada categories",
                        mappedCount, bankCategories.Count);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to resolve bank category mappings, transactions will flow through normal categorization");
                }
            }

            // 11. Auto-import clean transactions, skip duplicates. Write access is checked again
            // here, in the transaction that saves the rows and holding a lock on the share, so a
            // share revoked while the provider call ran cannot still receive these transactions.
            var imported = 0;
            var skipped = 0;
            var createdTransactions = new List<Transaction>();
            var mappingIdsToRecord = new List<int>();
            var skippedDetails = new List<SkippedBankTransaction>();

            var writeAccessLost = false;

            // AddAsync saves each row as it goes. A row whose insert failed (and was skipped below)
            // stays staged, so discard everything staged once the transaction ends; a later save
            // outside the lock must not write it.
            try
            {
                await using (var importTransaction = await _unitOfWork.BeginTransactionAsync(ct))
                {
                    if (!await _accountAccessService.LockWriteAccessAsync(connection.UserId, connection.AccountId, ct))
                    {
                        _logger.LogWarning(
                            "Not importing for connection {ConnectionId}: user {UserId} lost write access to account {AccountId} during the sync",
                            bankConnectionId, connection.UserId, connection.AccountId);
                        writeAccessLost = true;
                    }
                    else
                    {
                        foreach (var item in analysisResult.ReviewItems)
                        {
                            // Check for exact duplicates (same external reference ID) or other high-confidence duplicates
                            var skipReason = item.Conflicts
                                .Where(c => c.Type == ConflictType.ExactDuplicate ||
                                            (c.Type == ConflictType.PotentialDuplicate && c.ConfidenceScore >= duplicateSkipConfidence))
                                .OrderBy(c => c.Type == ConflictType.ExactDuplicate ? 0 : 1)
                                .ThenByDescending(c => c.ConfidenceScore)
                                .FirstOrDefault();

                            if (skipReason != null)
                            {
                                _logger.LogDebug(
                                    "Skipping duplicate transaction: {Description} ({Amount:C}) - ExternalId: {ExternalId}",
                                    item.ImportCandidate.Description,
                                    item.ImportCandidate.Amount,
                                    item.ImportCandidate.ExternalReferenceId ?? "(none)");
                                skipped++;
                                if (skippedDetails.Count < BankSyncSkipLog.MaxEntries)
                                {
                                    skippedDetails.Add(new SkippedBankTransaction(
                                        item.ImportCandidate.Date,
                                        item.ImportCandidate.Amount,
                                        BankSyncSkipLog.Shorten(item.ImportCandidate.Description),
                                        skipReason.ConflictingTransaction?.Id,
                                        skipReason.Type == ConflictType.ExactDuplicate
                                            ? BankSyncSkipLog.SameProviderId
                                            : BankSyncSkipLog.LikelyDuplicate,
                                        skipReason.ConfidenceScore));
                                }
                                continue;
                            }

                            // Insert the transaction (TransactionRepository.AddAsync saves it inside the import transaction)
                            try
                            {
                                var (transaction, mappingId) = await CreateTransactionFromCandidateAsync(
                                    item.ImportCandidate,
                                    connection.AccountId,
                                    connection.UserId,
                                    categoryMappings,
                                    ct);

                                createdTransactions.Add(transaction);
                                if (mappingId.HasValue)
                                    mappingIdsToRecord.Add(mappingId.Value);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogError(ex,
                                    "Failed to create transaction from candidate: {Description} ({Amount:C})",
                                    item.ImportCandidate.Description,
                                    item.ImportCandidate.Amount);
                                // Continue processing other transactions
                            }
                        }

                        // Flush anything still staged before committing
                        if (createdTransactions.Count > 0)
                        {
                            _logger.LogDebug(
                                "Saving {Count} created transactions for connection {ConnectionId}",
                                createdTransactions.Count,
                                bankConnectionId);

                            await _transactionRepository.SaveChangesAsync(ct);
                        }

                        await importTransaction.CommitAsync(ct);
                    }
                }
            }
            finally
            {
                _unitOfWork.DiscardPendingChanges();
            }

            if (writeAccessLost)
                return await CompleteSyncWithErrorAsync(syncLog, connection, NoWriteAccessError);

            imported = createdTransactions.Count;

            // IDs are now populated after SaveChanges
            var importedTransactionIds = createdTransactions.Select(t => t.Id).ToList();

            // Record mapping applications once the import has committed
            foreach (var mappingId in mappingIdsToRecord.Distinct())
            {
                try
                {
                    await _categoryMappingService.RecordMappingApplicationAsync(mappingId, ct);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to record mapping application for mapping {MappingId}", mappingId);
                }
            }

            _logger.LogInformation(
                "Bank sync completed for connection {ConnectionId}: {Imported} imported, {Skipped} skipped (duplicates)",
                bankConnectionId, imported, skipped);

            if (skipped > 0)
                syncLog.Details = new BankSyncSkipLog(skippedDetails).Serialize();

            await RecordProviderBalanceAsync(provider, config, connection.Id, ct);

            return await CompleteSyncSuccessAsync(syncLog, connection, imported, skipped, importedTransactionIds);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Bank sync failed for connection {ConnectionId}", bankConnectionId);
            // The import block already discarded anything it staged, and the outcome is written by ID.
            return await CompleteSyncWithErrorAsync(syncLog, connection, $"Sync failed: {ex.Message}");
        }
    }

    /// <inheritdoc />
    public async Task<IEnumerable<BankSyncResult>> SyncAllConnectionsAsync(Guid userId, BankSyncType syncType, CancellationToken ct = default)
    {
        _logger.LogInformation("Starting sync of all active connections for user {UserId}", userId);

        var connections = await _connectionRepository.GetActiveByUserIdAsync(userId, ct);
        var connectionsList = connections.ToList();

        if (!connectionsList.Any())
        {
            _logger.LogInformation("No active bank connections found for user {UserId}", userId);
            return Enumerable.Empty<BankSyncResult>();
        }

        _logger.LogInformation("Found {Count} active bank connections to sync for user {UserId}",
            connectionsList.Count, userId);

        var results = new List<BankSyncResult>();

        foreach (var connection in connectionsList)
        {
            try
            {
                var result = await SyncAccountAsync(connection.Id, syncType, ct);
                results.Add(result);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error syncing connection {ConnectionId} for user {UserId}",
                    connection.Id, userId);

                // Create a failure result for this connection
                results.Add(BankSyncResult.Failure(
                    connection.Id,
                    0,
                    $"Unexpected error: {ex.Message}",
                    DateTime.UtcNow));
            }
        }

        var successful = results.Count(r => r.IsSuccess);
        var failed = results.Count - successful;
        var totalImported = results.Sum(r => r.TransactionsImported);
        var totalSkipped = results.Sum(r => r.TransactionsSkipped);

        _logger.LogInformation(
            "Completed sync of all connections for user {UserId}: {Successful} successful, {Failed} failed, {Imported} transactions imported, {Skipped} skipped",
            userId, successful, failed, totalImported, totalSkipped);

        return results;
    }

    /// <summary>
    /// Stores the balance the provider reports for the account, for comparison with the ledger.
    /// Best effort: a failed or slow fetch keeps the previous figure (its timestamps show its age) and
    /// never fails the sync, whose transactions are already committed. The write is tied to the
    /// provider account the balance came from, so a migration to another account in the meantime
    /// is not overwritten with the old account's figure.
    /// </summary>
    private async Task RecordProviderBalanceAsync(IBankProvider provider, BankConnectionConfig config, int connectionId, CancellationToken ct)
    {
        if (!provider.SupportsBalanceFetch)
            return;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(ProviderBalanceTimeout);
        try
        {
            var balance = await provider.FetchBalanceAsync(config, timeout.Token);
            if (balance is not { IsSuccess: true })
            {
                _logger.LogWarning("Could not fetch the provider balance for connection {ConnectionId}: {Error}",
                    connectionId, balance?.ErrorMessage ?? "not supported");
                return;
            }

            var currency = balance.Currency?.Trim().ToUpperInvariant();
            if (currency is not { Length: 3 } || !currency.All(char.IsAsciiLetterUpper))
            {
                _logger.LogWarning("Ignoring the provider balance for connection {ConnectionId}: unexpected currency code", connectionId);
                return;
            }

            var fetchedAt = DateTime.UtcNow;
            DateTime? asOf = balance.AsOf is { } reported && reported != default ? DateTimeProvider.ToUtc(reported) : null;
            await _connectionRepository.UpdateProviderBalanceAsync(
                connectionId, config.ExternalAccountId, balance.CurrentBalance, balance.AvailableBalance, currency, asOf, fetchedAt, timeout.Token);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to record the provider balance for connection {ConnectionId}", connectionId);
        }
    }

    /// <summary>
    /// Builds the connection config for the provider from the bank connection entity.
    /// </summary>
    private BankConnectionConfig BuildConnectionConfig(BankConnection connection)
    {
        var settings = new Dictionary<string, object>();

        if (!string.IsNullOrEmpty(connection.EncryptedSettings))
        {
            // Pass the encrypted settings to the provider
            // The provider will use the encryption service to decrypt if needed
            settings["encrypted"] = connection.EncryptedSettings;
        }

        return new BankConnectionConfig
        {
            BankConnectionId = connection.Id,
            AccountId = connection.AccountId,
            UserId = connection.UserId,
            ProviderId = connection.ProviderId,
            ExternalAccountId = connection.ExternalAccountId,
            Settings = settings
        };
    }

    /// <summary>
    /// Maps a bank transaction DTO to an import candidate DTO for duplicate detection.
    /// </summary>
    private static ImportCandidateDto MapToImportCandidate(BankTransactionDto tx)
    {
        // Akahu and most bank APIs use standard convention: negative = expense, positive = income
        var isIncome = tx.Amount > 0;

        return new ImportCandidateDto
        {
            TempId = Guid.NewGuid().ToString(),
            Amount = tx.Amount, // Already correctly signed from bank API
            Date = tx.Date,
            Description = tx.Description ?? "Bank transaction",
            ExternalReferenceId = tx.ExternalId, // Critical for duplicate detection
            ReferenceId = tx.Reference,
            Type = isIncome ? TransactionType.Income : TransactionType.Expense,
            Status = TransactionStatus.Cleared,
            Category = tx.Category,
            Notes = BuildNotes(tx)
        };
    }

    /// <summary>
    /// Builds notes from transaction metadata.
    /// </summary>
    private static string? BuildNotes(BankTransactionDto tx)
    {
        if (tx.Metadata == null || !tx.Metadata.Any())
            return null;

        var notes = new List<string>();

        if (tx.Metadata.TryGetValue("otherAccount", out var otherAccount) && otherAccount != null)
            notes.Add($"Other party: {otherAccount}");

        if (tx.Metadata.TryGetValue("foreignAmount", out var foreignAmount) &&
            tx.Metadata.TryGetValue("foreignCurrency", out var foreignCurrency) &&
            foreignAmount != null && foreignCurrency != null)
            notes.Add($"Foreign: {foreignAmount} {foreignCurrency}");

        if (tx.Metadata.TryGetValue("akahuCategoryGroup", out var categoryGroup) && categoryGroup != null)
            notes.Add($"Akahu category: {tx.Category} ({categoryGroup})");

        if (tx.MerchantName != null)
            notes.Add($"Merchant: {tx.MerchantName}");

        return notes.Count != 0 ? string.Join("\n", notes) : null;
    }

    /// <summary>
    /// Creates a transaction entity from an import candidate and adds it to the change tracker.
    /// TransactionRepository.AddAsync saves the row immediately, inside the caller's import transaction.
    /// Returns the transaction and an optional mapping ID that should be recorded after save.
    /// </summary>
    private async Task<(Transaction Transaction, int? MappingIdToRecord)> CreateTransactionFromCandidateAsync(
        ImportCandidateDto candidate,
        int accountId,
        Guid userId,
        Dictionary<string, BankCategoryMappingResult> categoryMappings,
        CancellationToken ct)
    {
        // Determine category and review status from bank category mapping
        int? categoryId = null;
        bool isReviewed = false;
        int? mappingIdToRecord = null;

        if (!string.IsNullOrEmpty(candidate.Category) &&
            categoryMappings.TryGetValue(candidate.Category, out var mappingResult) &&
            mappingResult.CategoryId > 0)
        {
            categoryId = mappingResult.CategoryId;

            // Auto-review if confidence is high enough
            if (mappingResult.ConfidenceScore >= AutoCategorizeMinConfidence)
            {
                isReviewed = true;
                _logger.LogDebug(
                    "Auto-categorizing transaction '{Description}' to category {CategoryId} ({CategoryName}) with confidence {Confidence:P0}",
                    candidate.Description, categoryId, mappingResult.CategoryName, mappingResult.ConfidenceScore);
            }
            else
            {
                _logger.LogDebug(
                    "Pre-filling category {CategoryId} ({CategoryName}) for transaction '{Description}' - requires review (confidence: {Confidence:P0})",
                    categoryId, mappingResult.CategoryName, candidate.Description, mappingResult.ConfidenceScore);
            }

            // Collect mapping ID for batch recording after save
            if (mappingResult.Mapping != null)
            {
                mappingIdToRecord = mappingResult.Mapping.Id;
            }
        }

        // Note: UserId is not stored on Transaction entity - it's derived from the Account relationship
        var transaction = new Transaction
        {
            AccountId = accountId,
            TransactionDate = candidate.Date,
            Description = candidate.Description ?? "Bank transaction",
            Amount = candidate.Amount, // Already normalized by ImportAnalysisService
            Type = candidate.Type,
            Status = candidate.Status,
            Source = TransactionSource.BankApi, // Critical: Mark as BankApi source
            ExternalId = candidate.ExternalReferenceId,
            ReferenceNumber = candidate.ReferenceId,
            Notes = candidate.Notes,
            CategoryId = categoryId,
            IsReviewed = isReviewed,
            CreatedAt = DateTime.UtcNow,
            UpdatedAt = DateTime.UtcNow
        };

        var addedTransaction = await _transactionRepository.AddAsync(transaction);

        return (addedTransaction, mappingIdToRecord);
    }

    /// <summary>
    /// Completes the sync operation successfully and updates the sync log and connection.
    /// </summary>
    private async Task<BankSyncResult> CompleteSyncSuccessAsync(
        BankSyncLog syncLog,
        BankConnection connection,
        int imported,
        int skipped,
        List<int>? importedTransactionIds = null)
    {
        // Status bookkeeping runs even when the sync was cancelled, so the log never stays InProgress.
        var ct = CancellationToken.None;
        syncLog.Status = BankSyncStatus.Completed;
        syncLog.CompletedAt = DateTime.UtcNow;
        syncLog.TransactionsImported = imported;
        syncLog.TransactionsSkipped = skipped;
        try
        {
            await _syncLogRepository.SaveOutcomeAsync(syncLog, ct);
        }
        catch (Exception ex) when (syncLog.Details != null)
        {
            // The skip log is optional: never let it turn a committed import into a failed sync.
            _logger.LogWarning(ex, "Could not save the skip log of sync log {SyncLogId}; saving the outcome without it", syncLog.Id);
            syncLog.Details = null;
            await _syncLogRepository.SaveOutcomeAsync(syncLog, ct);
        }

        connection.LastSyncAt = DateTime.UtcNow;
        connection.LastSyncError = null;
        await _connectionRepository.UpdateSyncStatusAsync(connection.Id, connection.LastSyncAt, null, ct);

        return BankSyncResult.Success(
            connection.Id,
            syncLog.Id,
            syncLog.TransactionsProcessed,
            imported,
            skipped,
            syncLog.StartedAt,
            importedTransactionIds);
    }

    /// <summary>
    /// Completes the sync operation with an error and updates the sync log and connection.
    /// </summary>
    private async Task<BankSyncResult> CompleteSyncWithErrorAsync(
        BankSyncLog syncLog,
        BankConnection connection,
        string error)
    {
        var ct = CancellationToken.None;
        syncLog.Status = BankSyncStatus.Failed;
        syncLog.CompletedAt = DateTime.UtcNow;
        syncLog.ErrorMessage = error;
        await _syncLogRepository.SaveOutcomeAsync(syncLog, ct);

        connection.LastSyncError = error;
        await _connectionRepository.UpdateSyncStatusAsync(connection.Id, null, error, ct);

        return BankSyncResult.Failure(connection.Id, syncLog.Id, error, syncLog.StartedAt);
    }
}
