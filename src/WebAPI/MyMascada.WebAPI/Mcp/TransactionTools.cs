using System.ComponentModel;
using ModelContextProtocol.Server;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.Categorization.Queries;
using MyMascada.Application.Features.Transactions.Commands;
using MyMascada.Application.Features.Transactions.DTOs;
using MyMascada.Application.Features.Transactions.Queries;
using MyMascada.Application.Features.Transfers.Commands;
using MyMascada.Application.Features.Transfers.Queries;
using MyMascada.Domain.Enums;

namespace MyMascada.WebAPI.Mcp;

public sealed class TransactionTools(McpToolContext context, IAccountAccessService access)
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

    [McpServerTool(Name = "link_transactions_as_transfer", ReadOnly = false, Destructive = true, Idempotent = false,
        OpenWorld = false, UseStructuredContent = true)]
    [Description("Link two existing transactions as one transfer between your accounts, such as a credit card payment and the bank debit that paid it. The outgoing one must be negative and the incoming one positive, in different accounts and the same currency, with amounts within 5% of each other, and neither may already be a transfer. Both then count as a transfer, not spending or income. Amounts, dates, categories and account balances are unchanged. unlink_transfer cannot undo a link that includes a hand-entered transaction (source Manual), so say so before linking one. Show the user both transactions first and link only a pair they confirm.")]
    public async Task<McpTransferLink> LinkAsTransferAsync(int outgoingTransactionId, int incomingTransactionId,
        CancellationToken cancellationToken)
    {
        McpValidation.PositiveId(outgoingTransactionId);
        McpValidation.PositiveId(incomingTransactionId);
        McpValidation.Require(outgoingTransactionId != incomingTransactionId, "transferPair");

        var outgoing = McpValidation.Found(await context.Sender.Send(
            new GetTransactionQuery { UserId = context.UserId, Id = outgoingTransactionId }, cancellationToken));
        var incoming = McpValidation.Found(await context.Sender.Send(
            new GetTransactionQuery { UserId = context.UserId, Id = incomingTransactionId }, cancellationToken));

        // A viewer share can read both rows but must not reclassify them; report it like other
        // write tools do, as unavailable.
        McpValidation.Require(await access.CanModifyAccountAsync(context.UserId, outgoing.AccountId) &&
            await access.CanModifyAccountAsync(context.UserId, incoming.AccountId), "notFound");

        McpValidation.Require(outgoing.TransferId is null && incoming.TransferId is null, "alreadyTransfer");
        McpValidation.Require(outgoing.AccountId != incoming.AccountId && outgoing.Amount < 0 && incoming.Amount > 0 &&
            string.Equals(outgoing.Currency, incoming.Currency, StringComparison.OrdinalIgnoreCase) &&
            LinkTransactionsAsTransferCommandHandler.AmountsMatch(outgoing.Amount, incoming.Amount), "transferPair");

        var result = await context.Sender.Send(new LinkTransactionsAsTransferCommand
        {
            UserId = context.UserId,
            SourceTransactionId = outgoingTransactionId,
            DestinationTransactionId = incomingTransactionId,
            RequireOutgoingToIncoming = true
        }, cancellationToken);
        // The checks above cover every rule the command enforces, so a refusal here means one of
        // the rows changed in between, for example another client linked it first.
        McpValidation.Require(result.Success, "invalidState");

        var linkedOutgoing = McpValidation.Found(await context.Sender.Send(
            new GetTransactionQuery { UserId = context.UserId, Id = outgoingTransactionId }, cancellationToken));
        var linkedIncoming = McpValidation.Found(await context.Sender.Send(
            new GetTransactionQuery { UserId = context.UserId, Id = incomingTransactionId }, cancellationToken));
        return new(linkedOutgoing.TransferId!.Value, McpTransaction.From(linkedOutgoing), McpTransaction.From(linkedIncoming));
    }

    [McpServerTool(Name = "find_transfer_candidates", ReadOnly = true, Destructive = false, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true)]
    [Description("Find pairs of unlinked transactions that may be one transfer between your accounts, such as a bank debit and the credit-card payment it made: an outgoing (negative) and an incoming (positive) transaction in different accounts you can change, in the same currency, with exactly opposite amounts and dated at most maxDaysApart calendar days apart (default 3, 0 to 7). At least one side is dated from startDate to endDate (default the last 90 days, at most 366 days). Newest first. These are candidates, not certainties: an unrelated purchase and deposit of the same amount also match, and outgoingAlternatives or incomingAlternatives above 0 means that side has other possible partners in any of your accounts, even outside the filters. Show the user each pair and link only those they confirm with link_transactions_as_transfer; a pair with a hand-entered transaction (source Manual) cannot be unlinked later with unlink_transfer.")]
    public async Task<McpPage<McpTransferCandidate>> FindTransferCandidatesAsync(
        DateTimeOffset? startDate = null,
        DateTimeOffset? endDate = null,
        int? accountId = null,
        int maxDaysApart = 3,
        int page = 1,
        int pageSize = 25,
        CancellationToken cancellationToken = default)
    {
        McpValidation.Page(page, pageSize);
        McpValidation.PositiveId(accountId);
        McpValidation.Require(maxDaysApart is >= 0 and <= 7, "maxDaysApart");
        var to = endDate?.UtcDateTime ?? DateTime.UtcNow;
        var from = startDate?.UtcDateTime ?? to.AddDays(-90);
        McpValidation.Require(from.Year >= 1900 && to.Year <= 9000, "invalidInput");
        McpValidation.Require(from <= to, "dateRange");
        McpValidation.Require(to - from <= TimeSpan.FromDays(366), "transferSearchSpan");

        var result = McpValidation.Found(await context.Sender.Send(new FindTransferCandidatesQuery(
            context.UserId, from, to, maxDaysApart, accountId, page, pageSize), cancellationToken));
        return new(result.Items.Select(c => new McpTransferCandidate(McpTransaction.From(c.Outgoing),
                McpTransaction.From(c.Incoming), c.DaysApart, c.OutgoingAlternatives, c.IncomingAlternatives)).ToList(),
            page, pageSize, result.HasNextPage);
    }

    [McpServerTool(Name = "find_possible_duplicates", ReadOnly = true, Destructive = false, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true)]
    [Description("Find pairs of transactions that may be the same payment recorded twice in one account you can view: exactly the same signed amount, neither cancelled, dated at most 3 calendar days apart, at least one dated from startDate to endDate (default the last 90 days, at most 366 days). Transfer rows are included. Pairs marked as not duplicates in the app are left out. first was added to MyMascada before second. similarDescription and sameReference make a duplicate more likely. The classic duplicate is a hand-entered (source Manual) or imported row that a bank sync later added again. differentBankIds means both rows came from the bank feed with different bank transaction IDs, which usually means two real payments, except when the bank re-sent a pending payment as posted or reissued its ID. Repeated identical purchases (two coffees on one day) are legitimate. Newest first. Nothing is deleted or changed: show the user the pairs and let them remove a duplicate in the app.")]
    public async Task<McpPage<McpPossibleDuplicate>> FindPossibleDuplicatesAsync(
        DateTimeOffset? startDate = null,
        DateTimeOffset? endDate = null,
        int? accountId = null,
        int page = 1,
        int pageSize = 25,
        CancellationToken cancellationToken = default)
    {
        McpValidation.Page(page, pageSize);
        McpValidation.PositiveId(accountId);
        var to = endDate?.UtcDateTime ?? DateTime.UtcNow;
        var from = startDate?.UtcDateTime ?? to.AddDays(-90);
        McpValidation.Require(from.Year >= 1900 && to.Year <= 9000, "invalidInput");
        McpValidation.Require(from <= to, "dateRange");
        McpValidation.Require(to - from <= TimeSpan.FromDays(366), "transferSearchSpan");

        var result = McpValidation.Found(await context.Sender.Send(new FindPossibleDuplicatesQuery(
            context.UserId, from, to, accountId, page, pageSize), cancellationToken));
        return new(result.Items.Select(McpPossibleDuplicate.From).ToList(), page, pageSize, result.HasNextPage);
    }

    [McpServerTool(Name = "unlink_transfer", ReadOnly = false, Destructive = true, Idempotent = false,
        OpenWorld = false, UseStructuredContent = true)]
    [Description("Undo a transfer link so its two transactions count as ordinary spending and income again, for example a pair linked by mistake. Pass the transferId shown on either transaction. Both keep their amounts, dates, categories and review state, and account balances are unchanged. Refused for a transfer with a hand-entered transaction (source Manual), because such a row may have been created only to record the transfer and unlinking it would leave an expense or income that never happened; also refused for transfers you can only view. Show the user both transactions and unlink only when they confirm.")]
    public async Task<McpTransferUnlink> UnlinkTransferAsync(Guid transferId, CancellationToken cancellationToken)
    {
        McpValidation.Require(transferId != Guid.Empty, "invalidInput");

        var result = await context.Sender.Send(new UnlinkTransferCommand(context.UserId, transferId), cancellationToken);
        McpValidation.Require(result.Outcome != UnlinkTransferOutcome.NotFound, "notFound");
        McpValidation.Require(result.Outcome != UnlinkTransferOutcome.HasManualSide, "transferNotUnlinkable");
        McpValidation.Require(result.Outcome == UnlinkTransferOutcome.Unlinked, "invalidState");

        return new(transferId, McpTransaction.From(result.Source!), McpTransaction.From(result.Destination!));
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

public sealed record McpTransferLink(Guid TransferId, McpTransaction Outgoing, McpTransaction Incoming);

public sealed record McpTransferCandidate(
    McpTransaction Outgoing, McpTransaction Incoming, int DaysApart, int OutgoingAlternatives, int IncomingAlternatives);

/// <summary>The former transfer's two transactions as they are now: Source is the side money left.</summary>
public sealed record McpTransferUnlink(Guid TransferId, McpTransaction Source, McpTransaction Destination);

/// <summary>A possible duplicate pair; first was added to MyMascada before second.</summary>
public sealed record McpPossibleDuplicate(
    McpTransaction First, McpTransaction Second, int DaysApart, bool SimilarDescription, bool SameReference,
    bool DifferentBankIds)
{
    internal static McpPossibleDuplicate From(PossibleDuplicate pair) => new(
        McpTransaction.From(pair.First), McpTransaction.From(pair.Second), pair.DaysApart, pair.SimilarDescription,
        pair.SameReference, pair.DifferentBankIds);
}

public sealed record McpSplit(int CategoryId, decimal Amount, string? Description = null);

public sealed record McpCategorizationStatus(DateTime PeriodStart, DateTime PeriodEnd, int AutoCategorizedThisMonth,
    int ProcessedByRules, int ProcessedByMl, int ProcessedByLlm, int ProcessedByBankCategory,
    int UncategorizedVisibleInWizard, int PendingSuggestions);
