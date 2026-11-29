using MediatR;
using Microsoft.Extensions.Logging;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.Categorization.Services;
using MyMascada.Application.Features.Transactions.DTOs;
using MyMascada.Domain.Entities;

namespace MyMascada.Application.Features.Transactions.Commands;

public class BulkAssignCategoryCommand : IRequest<BulkAssignCategoryResponse>
{
    public Guid UserId { get; set; }
    public List<int> TransactionIds { get; set; } = new();
    public int CategoryId { get; set; }
}

public class BulkAssignCategoryCommandHandler : IRequestHandler<BulkAssignCategoryCommand, BulkAssignCategoryResponse>
{
    private readonly ITransactionRepository _transactionRepository;
    private readonly ICategoryRepository _categoryRepository;
    private readonly IAccountAccessService _accountAccessService;
    private readonly ICategorizationHistoryService _historyService;
    private readonly ILogger<BulkAssignCategoryCommandHandler> _logger;

    public BulkAssignCategoryCommandHandler(
        ITransactionRepository transactionRepository,
        ICategoryRepository categoryRepository,
        IAccountAccessService accountAccessService,
        ICategorizationHistoryService historyService,
        ILogger<BulkAssignCategoryCommandHandler> logger)
    {
        _transactionRepository = transactionRepository;
        _categoryRepository = categoryRepository;
        _accountAccessService = accountAccessService;
        _historyService = historyService;
        _logger = logger;
    }

    public async Task<BulkAssignCategoryResponse> Handle(BulkAssignCategoryCommand request, CancellationToken cancellationToken)
    {
        var errors = new List<string>();
        var issues = new List<TransactionBatchIssue>();

        if (request.TransactionIds == null || request.TransactionIds.Count == 0)
        {
            return new BulkAssignCategoryResponse
            {
                Success = false,
                Message = "No transaction IDs provided",
                Errors = new List<string> { "No transaction IDs provided" },
                Issues = [new("transactionIds")]
            };
        }

        if (!await _categoryRepository.ExistsAsync(request.CategoryId, request.UserId))
        {
            return new BulkAssignCategoryResponse
            {
                Success = false,
                Message = "Category not found or access denied",
                Errors = new List<string> { "Category not found or access denied" },
                Issues = [new("categoryUnavailable")]
            };
        }

        var transactions = (await _transactionRepository.GetTransactionsByIdsAsync(
            request.TransactionIds,
            request.UserId,
            cancellationToken)).ToList();

        var foundIds = transactions.Select(t => t.Id).ToHashSet();
        var missingIds = request.TransactionIds.Where(id => !foundIds.Contains(id)).ToList();
        if (missingIds.Count > 0)
        {
            issues.AddRange(missingIds.Select(id => new TransactionBatchIssue("notFound", id)));
            errors.Add($"Transactions not found or access denied: {string.Join(", ", missingIds)}");
        }

        var accountIds = transactions.Select(t => t.AccountId).Distinct().ToList();
        foreach (var accountId in accountIds)
        {
            if (!await _accountAccessService.CanModifyAccountAsync(request.UserId, accountId))
            {
                throw new UnauthorizedAccessException("You do not have permission to update transactions on one or more of these accounts.");
            }
        }

        var updatedCount = 0;
        var changedTransactions = new List<Domain.Entities.Transaction>();
        var now = DateTime.UtcNow;

        foreach (var transaction in transactions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (transaction.TransferId.HasValue || transaction.Type == Domain.Enums.TransactionType.TransferComponent)
            {
                issues.Add(new("transferExcluded", transaction.Id));
                errors.Add($"Transaction {transaction.Id} is part of a transfer and cannot be categorized.");
                continue;
            }

            // Track whether the category actually changed for history recording
            var categoryChanged = transaction.CategoryId != request.CategoryId;

            transaction.CategoryId = request.CategoryId;
            transaction.UpdatedAt = now;
            transaction.UpdatedBy = request.UserId.ToString();
            updatedCount++;

            if (categoryChanged)
                changedTransactions.Add(transaction);
        }

        await _transactionRepository.SaveChangesAsync(cancellationToken);

        // Record categorization history (best-effort — transaction updates already persisted above)
        try
        {
            var historyEvents = changedTransactions
                .Select(t => new CategorizationHistoryEvent(
                    request.UserId,
                    t.Description,
                    request.CategoryId,
                    CategorizationHistorySource.Manual))
                .ToList();

            if (historyEvents.Count > 0)
            {
                await _historyService.RecordCategorizationBatchAsync(historyEvents, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to record categorization history for bulk assign of {Count} transactions to category {CategoryId} (categorization was applied successfully)",
                changedTransactions.Count, request.CategoryId);
        }

        return new BulkAssignCategoryResponse
        {
            Success = errors.Count == 0,
            Message = errors.Count == 0
                ? $"Successfully updated {updatedCount} transaction(s)"
                : $"Updated {updatedCount} transaction(s) with {errors.Count} issue(s)",
            TransactionsUpdated = updatedCount,
            Errors = errors,
            Issues = issues
        };
    }
}
