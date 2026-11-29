using MediatR;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.Transactions.DTOs;

namespace MyMascada.Application.Features.Transactions.Commands;

public class BulkReviewTransactionsCommand : IRequest<BulkReviewTransactionsResult>
{
    public Guid UserId { get; set; }
    public List<int> TransactionIds { get; set; } = new();
}

public class BulkReviewTransactionsResult
{
    public int ReviewedCount { get; set; }
    public int TotalProcessed { get; set; }
    public bool Success { get; set; }
    public string Message { get; set; } = string.Empty;

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<TransactionBatchIssue> Issues { get; set; } = [];

    [System.Text.Json.Serialization.JsonIgnore]
    public int AlreadyReviewedCount { get; set; }
}

public class BulkReviewTransactionsCommandHandler : IRequestHandler<BulkReviewTransactionsCommand, BulkReviewTransactionsResult>
{
    private readonly ITransactionRepository _transactionRepository;
    private readonly IAccountAccessService _accountAccessService;
    private readonly IApplicationLogger<BulkReviewTransactionsCommandHandler> _logger;

    public BulkReviewTransactionsCommandHandler(
        ITransactionRepository transactionRepository,
        IAccountAccessService accountAccessService,
        IApplicationLogger<BulkReviewTransactionsCommandHandler> logger)
    {
        _transactionRepository = transactionRepository;
        _accountAccessService = accountAccessService;
        _logger = logger;
    }

    public async Task<BulkReviewTransactionsResult> Handle(
        BulkReviewTransactionsCommand request,
        CancellationToken cancellationToken)
    {
        try
        {
            _logger.LogInformation("Starting bulk review of {Count} transactions for user {UserId}", request.TransactionIds.Count, request.UserId);

            if (request.TransactionIds.Count == 0)
            {
                return new BulkReviewTransactionsResult
                {
                    ReviewedCount = 0,
                    TotalProcessed = 0,
                    Success = true,
                    Message = "No transaction IDs provided"
                };
            }

            // Batch fetch all transactions in one query (fixes N+1)
            var transactions = (await _transactionRepository.GetTransactionsByIdsAsync(
                request.TransactionIds, request.UserId, cancellationToken)).ToList();

            var foundIds = transactions.Select(transaction => transaction.Id).ToHashSet();
            var issues = request.TransactionIds.Where(id => !foundIds.Contains(id))
                .Select(id => new TransactionBatchIssue("notFound", id)).ToList();
            var reviewedCount = 0;
            var alreadyReviewedCount = 0;
            var now = DateTime.UtcNow;

            foreach (var transaction in transactions)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await _accountAccessService.CanModifyAccountAsync(request.UserId, transaction.AccountId))
                {
                    issues.Add(new("notFound", transaction.Id));
                    continue;
                }

                if (transaction.IsReviewed)
                {
                    alreadyReviewedCount++;
                    continue;
                }

                transaction.IsReviewed = true;
                transaction.UpdatedAt = now;
                reviewedCount++;
            }

            // Save all changes in one batch
            await _transactionRepository.SaveChangesAsync(cancellationToken);

            _logger.LogInformation("Successfully reviewed {ReviewedCount} of {TotalProcessed} transactions", reviewedCount, transactions.Count);

            return new BulkReviewTransactionsResult
            {
                ReviewedCount = reviewedCount,
                TotalProcessed = transactions.Count,
                Issues = issues,
                AlreadyReviewedCount = alreadyReviewedCount,
                Success = true,
                Message = $"Successfully reviewed {reviewedCount} transaction{(reviewedCount != 1 ? "s" : "")}"
            };
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error during bulk review of transactions");
            return new BulkReviewTransactionsResult
            {
                ReviewedCount = 0,
                TotalProcessed = 0,
                Success = false,
                Message = "An error occurred while reviewing transactions"
            };
        }
    }
}
