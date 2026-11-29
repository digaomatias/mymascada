using System.ComponentModel;
using ModelContextProtocol.Server;
using MyMascada.Application.Features.Categorization.Queries;
using MyMascada.Application.Features.Transactions.Commands;
using MyMascada.Application.Features.Transactions.DTOs;
using MyMascada.Application.Features.Transactions.Queries;
using MyMascada.Domain.Enums;

namespace MyMascada.WebAPI.Mcp;

public sealed class TransactionTools(McpToolContext context)
{
    [McpServerTool(Name = "list_transactions", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Search accessible transactions, newest first. Amounts and amount filters are signed in each row's currency. Pass timestamps with UTC or an offset. Expenses are negative. Use needsCategorization=true for uncategorized non-transfer rows. Review is independent.")]
    public async Task<McpPage<McpTransaction>> ListAsync(
        int page = 1,
        int pageSize = 50,
        int? accountId = null,
        int? categoryId = null,
        DateTimeOffset? startDate = null,
        DateTimeOffset? endDate = null,
        decimal? minAmount = null,
        decimal? maxAmount = null,
        TransactionStatus? status = null,
        string? searchTerm = null,
        bool? isReviewed = null,
        bool? isReconciled = null,
        bool? isExcluded = null,
        bool? needsCategorization = null,
        bool? includeTransfers = null,
        bool? onlyTransfers = null,
        Guid? transferId = null,
        TransactionType? transactionType = null,
        CancellationToken cancellationToken = default)
    {
        McpValidation.Page(page, pageSize);
        McpValidation.PositiveId(accountId);
        McpValidation.PositiveId(categoryId);
        McpValidation.Require(startDate is null || endDate is null || startDate <= endDate, "dateRange");
        McpValidation.Require(minAmount is null || maxAmount is null || minAmount <= maxAmount, "amountRange");
        McpValidation.Require(searchTerm is null || searchTerm.Length <= 200, "searchTerm");
        McpValidation.Require(status is null || Enum.IsDefined(status.Value), "invalidInput");
        McpValidation.Require(transactionType is null || Enum.IsDefined(transactionType.Value), "invalidInput");
        McpValidation.Require((onlyTransfers is not true && transferId is null && transactionType != TransactionType.TransferComponent) ||
            includeTransfers is not false, "transferFilters");
        McpValidation.Require(transferId is null || transferId != Guid.Empty, "invalidInput");

        var result = await context.Sender.Send(new GetTransactionsQuery
        {
            UserId = context.UserId,
            Page = page,
            PageSize = pageSize,
            AccountId = accountId,
            CategoryId = categoryId,
            StartDate = startDate?.UtcDateTime,
            EndDate = endDate?.UtcDateTime,
            MinAmount = minAmount,
            MaxAmount = maxAmount,
            UseSignedAmountFilters = true,
            Status = status,
            SearchTerm = searchTerm,
            IsReviewed = isReviewed,
            IsReconciled = isReconciled,
            IsExcluded = isExcluded,
            NeedsCategorization = needsCategorization,
            IncludeTransfers = includeTransfers,
            OnlyTransfers = onlyTransfers,
            TransferId = transferId,
            TransactionType = transactionType?.ToString(),
            IncludeSummary = false
        }, cancellationToken);

        return new(result.Transactions.Select(McpTransaction.From).ToArray(), page, pageSize, result.HasNextPage, result.TotalCount);
    }

    [McpServerTool(Name = "get_transaction", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Get a transaction and any splits visible to the authenticated user.")]
    public async Task<McpTransaction> GetAsync(int transactionId, CancellationToken cancellationToken)
    {
        McpValidation.PositiveId(transactionId);
        var result = await context.Sender.Send(new GetTransactionQuery { UserId = context.UserId, Id = transactionId }, cancellationToken);
        return McpTransaction.From(McpValidation.Found(result));
    }

    [McpServerTool(Name = "categorize_transactions", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Assign or replace a category for up to 100 explicit transaction IDs. Transfers are skipped. Returns actual update counts and individual issues. Review status is preserved.")]
    public async Task<McpCategorizationResult> CategorizeAsync(int categoryId, int[] transactionIds, CancellationToken cancellationToken)
    {
        McpValidation.PositiveId(categoryId);
        var ids = McpValidation.TransactionIds(transactionIds);
        var result = await context.Sender.Send(new BulkAssignCategoryCommand
        {
            UserId = context.UserId, CategoryId = categoryId, TransactionIds = ids
        }, cancellationToken);

        return new(result.Success, ids.Count, result.TransactionsUpdated, result.Issues);
    }

    [McpServerTool(Name = "review_transactions", ReadOnly = false, Destructive = true, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Mark up to 100 explicit transaction IDs reviewed without changing their categories. Only review transactions whose classification you have verified.")]
    public async Task<McpReviewResult> ReviewAsync(int[] transactionIds, CancellationToken cancellationToken)
    {
        var ids = McpValidation.TransactionIds(transactionIds);
        var result = await context.Sender.Send(new BulkReviewTransactionsCommand
        {
            UserId = context.UserId, TransactionIds = ids
        }, cancellationToken);

        McpValidation.Require(result.Success, "operationFailed");
        return new(result.Issues.Count == 0, ids.Count, result.ReviewedCount, result.AlreadyReviewedCount, result.Issues);
    }

    [McpServerTool(Name = "update_manual_transaction_metadata", ReadOnly = false, Destructive = true, Idempotent = false,
        OpenWorld = false, UseStructuredContent = true)]
    [Description("Edit the user description or notes on a manual, non-transfer transaction. Omitted values are preserved. Empty values clear the field.")]
    public async Task<McpTransaction> UpdateManualMetadataAsync(int transactionId, string? userDescription = null,
        string? notes = null, CancellationToken cancellationToken = default)
    {
        McpValidation.PositiveId(transactionId);
        McpValidation.Require(userDescription is not null || notes is not null, "invalidInput");
        McpValidation.Require(userDescription is null || userDescription.Length <= 500, "description");
        McpValidation.Require(notes is null || notes.Length <= 1000, "notes");
        return McpTransaction.From(await context.Sender.Send(new UpdateManualTransactionMetadataCommand(
            context.UserId, transactionId, userDescription, notes), cancellationToken));
    }

    [McpServerTool(Name = "replace_transaction_splits", ReadOnly = false, Destructive = true, Idempotent = false,
        OpenWorld = false, UseStructuredContent = true)]
    [Description("Replace a non-transfer transaction's category splits. Use 0 to 20 lines in the transaction's currency, each with the same sign and a total equal to the transaction amount. An empty list clears splits. The original amount and parent category are preserved.")]
    public async Task<McpTransaction> ReplaceSplitsAsync(int transactionId, McpSplit[] splits, CancellationToken cancellationToken)
    {
        McpValidation.PositiveId(transactionId);
        McpValidation.Require(splits is { Length: <= 20 } && splits.All(split => split is not null &&
            split.CategoryId > 0 && split.Amount != 0 && decimal.Round(split.Amount, 2) == split.Amount &&
            split.Description is null or { Length: <= 500 }), "splits");
        var result = await context.Sender.Send(new UpdateTransactionSplitsCommand
        {
            UserId = context.UserId,
            TransactionId = transactionId,
            Splits = splits.Select(split => new TransactionSplitInputDto
            {
                CategoryId = split.CategoryId,
                Amount = split.Amount,
                Description = split.Description
            }).ToList()
        }, cancellationToken);
        return McpTransaction.From(result);
    }

    [McpServerTool(Name = "get_categorization_status", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Get the current UTC month's automatic categorization counts and outstanding work. Use list_transactions for exact review and categorization filters.")]
    public async Task<McpCategorizationStatus> GetCategorizationStatusAsync(CancellationToken cancellationToken)
    {
        var stats = await context.Sender.Send(
            new GetCategorizationStatsQuery { UserId = context.UserId }, cancellationToken);
        return new(stats.PeriodStart, stats.PeriodEnd, stats.AutoCategorizedThisMonth, stats.ProcessedByRules,
            stats.ProcessedByML, stats.ProcessedByLLM, stats.ProcessedByBankCategory, stats.NeedsReview,
            stats.PendingSuggestions);
    }
}

public sealed record McpPage<T>(IReadOnlyList<T> Items, int Page, int PageSize, bool HasNextPage, int? TotalCount = null);

public sealed record McpTransaction(
    int Id, int AccountId, string AccountName, string? Currency, decimal Amount, DateTime TransactionDate,
    string Description, string? UserDescription, TransactionStatus Status, TransactionSource Source,
    TransactionType Type, bool IsReviewed, bool IsExcluded, int? CategoryId, string? CategoryName,
    Guid? TransferId, bool IsTransferSource, string? Notes, IReadOnlyList<TransactionSplitDto>? Splits)
{
    internal static McpTransaction From(TransactionDto dto) => new(
        dto.Id, dto.AccountId, dto.AccountName, dto.Currency, dto.Amount, dto.TransactionDate, dto.Description,
        dto.UserDescription, dto.Status, dto.Source, dto.Type, dto.IsReviewed, dto.IsExcluded, dto.CategoryId,
        dto.CategoryName, dto.TransferId, dto.IsTransferSource, dto.Notes, dto.Splits);
}

public sealed record McpCategorizationResult(
    bool Success, int RequestedCount, int TransactionsUpdated, IReadOnlyList<TransactionBatchIssue> Issues);

public sealed record McpReviewResult(
    bool Success, int RequestedCount, int ReviewedCount, int AlreadyReviewedCount, IReadOnlyList<TransactionBatchIssue> Issues);

public sealed record McpSplit(int CategoryId, decimal Amount, string? Description = null);

public sealed record McpCategorizationStatus(DateTime PeriodStart, DateTime PeriodEnd, int AutoCategorizedThisMonth,
    int ProcessedByRules, int ProcessedByMl, int ProcessedByLlm, int ProcessedByBankCategory,
    int UncategorizedVisibleInWizard, int PendingSuggestions);
