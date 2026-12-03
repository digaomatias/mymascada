using System.ComponentModel;
using System.Text.Json.Serialization;
using ModelContextProtocol.Server;
using MyMascada.Application.Features.TransactionImports;

namespace MyMascada.WebAPI.Mcp;

public sealed class ImportTools(McpToolContext context)
{
    [McpServerTool(Name = "preview_transaction_import", ReadOnly = true, Destructive = false, Idempotent = false,
        OpenWorld = false, UseStructuredContent = true)]
    [Description("Dry run of importing up to 100 transactions into an account you own, for example rows read from a bank statement. Changes nothing in the ledger. For each row returns new, duplicate (an existing transaction with the same amount within 3 days and a similar description or the same reference) or possibleDuplicate (same amount within 3 days only), with the matched transaction. Amounts are signed in the account's currency: expenses negative. Rows dated where the account's bank sync will fetch them (coveredByBankSync, from bankSyncCoversFrom) cannot be imported: sync the account instead. Returns the ledger balance, the change if only the importable new rows are imported, and a previewId valid for 15 minutes. Show the user the result before committing.")]
    public async Task<McpImportPreview> PreviewAsync(int accountId, string currency, McpImportRow[] rows,
        CancellationToken cancellationToken)
    {
        McpValidation.PositiveId(accountId);
        McpValidation.Require(currency is { Length: 3 } && currency.All(char.IsAsciiLetter), "currency");
        McpValidation.Require(rows is { Length: >= 1 and <= 100 } && rows.All(IsValid), "importRows");

        var preview = await Run(() => context.Sender.Send(new PreviewTransactionImportCommand(context.UserId, accountId,
            currency.ToUpperInvariant(), rows.Select(r => new ImportRow(r.Date, r.Amount, r.Description.Trim(),
                string.IsNullOrWhiteSpace(r.Reference) ? null : r.Reference.Trim())).ToList()), cancellationToken));

        return new McpImportPreview(preview.PreviewId, preview.ExpiresAt, preview.AccountId, preview.Currency,
            preview.LedgerBalance, preview.NewRowsTotal, preview.LedgerBalance + preview.NewRowsTotal, preview.BankSyncCoversFrom,
            preview.Rows.Count(r => r.Status == ImportRowStatus.New),
            preview.Rows.Count(r => r.Status == ImportRowStatus.Duplicate),
            preview.Rows.Count(r => r.Status == ImportRowStatus.PossibleDuplicate),
            preview.Rows.Select(r => new McpImportPreviewRow(r.Index, r.Row.Date, r.Row.Amount, r.Row.Description,
                r.Row.Reference, r.Status, r.CoveredByBankSync, r.Match is null ? null : new McpImportMatch(r.Match.TransactionId,
                    r.Match.TransactionDate, r.Match.Amount, r.Match.Description, r.Match.DayDifference,
                    r.Match.SimilarDescription, r.Match.SameReference))).ToList());
    }

    [McpServerTool(Name = "commit_transaction_import", ReadOnly = false, Destructive = true, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true)]
    [Description("Import the chosen rows of a preview as new, unreviewed transactions in one batch. Pass the previewId and the row indexes the user approved; duplicates are only imported if their index is passed. Refused if the preview expired or the account's balance or matches changed since; preview again then. Repeating the same commit returns the same batch without importing twice. Adds to the ledger balance; never changes the account's stored base balance. Returns the new transaction IDs and a batchId for undo_transaction_import.")]
    public async Task<McpImportReceipt> CommitAsync(Guid previewId, int[] rowIndexes, CancellationToken cancellationToken)
    {
        McpValidation.Require(previewId != Guid.Empty, "invalidInput");
        McpValidation.Require(rowIndexes is { Length: >= 1 and <= 100 } && rowIndexes.All(i => i >= 0), "importSelection");
        var receipt = await Run(() => context.Sender.Send(
            new CommitTransactionImportCommand(context.UserId, previewId, rowIndexes), cancellationToken));
        return new McpImportReceipt(receipt.BatchId, receipt.AccountId,
            receipt.Transactions.Select(t => new McpImportedRow(t.Index, t.TransactionId)).ToList(),
            receipt.LedgerChange, receipt.LedgerBalance, receipt.AlreadyCommitted);
    }

    [McpServerTool(Name = "undo_transaction_import", ReadOnly = false, Destructive = true, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true)]
    [Description("Remove every transaction an import batch created, for example after importing the wrong rows. Refused, with nothing removed, if any of them has since been linked to a transfer, split, wallet, reconciliation or recurring payment. Repeating it does nothing more. Returns how many were removed and the ledger change.")]
    public async Task<McpImportUndoReceipt> UndoAsync(Guid batchId, CancellationToken cancellationToken)
    {
        McpValidation.Require(batchId != Guid.Empty, "invalidInput");
        var receipt = await Run(() => context.Sender.Send(new UndoTransactionImportCommand(context.UserId, batchId), cancellationToken));
        return new McpImportUndoReceipt(receipt.BatchId, receipt.AccountId, receipt.RemovedCount, receipt.LedgerChange,
            receipt.LedgerBalance, receipt.AlreadyUndone);
    }

    [McpServerTool(Name = "list_transaction_imports", ReadOnly = true, Destructive = false, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true)]
    [Description("List your committed import batches, newest first, optionally for one account, to find a batchId for undo_transaction_import. Each batch shows its account, when it was committed, how many transactions it added, their total and date range, and undoneAt if it was undone.")]
    public async Task<McpPage<McpImportBatch>> ListAsync(int? accountId = null, int page = 1, int pageSize = 25,
        CancellationToken cancellationToken = default)
    {
        McpValidation.PositiveId(accountId);
        McpValidation.Page(page, pageSize);
        var batches = await context.Sender.Send(new ListTransactionImportsQuery(
            context.UserId, accountId, (page - 1) * pageSize, pageSize + 1), cancellationToken);
        return new McpPage<McpImportBatch>(batches.Take(pageSize).Select(b => new McpImportBatch(b.BatchId, b.AccountId,
            b.AccountName, b.Currency, b.CommittedAt, b.UndoneAt, b.TransactionCount, b.Total, b.FirstDate, b.LastDate)).ToList(),
            page, pageSize, batches.Count > pageSize);
    }

    private static bool IsValid(McpImportRow? row) =>
        row is not null && row.Amount != 0 && decimal.Round(row.Amount, 2) == row.Amount && Math.Abs(row.Amount) < 1_000_000_000_000m &&
        row.Date.Year is >= 1900 and <= 2200 &&
        !string.IsNullOrWhiteSpace(row.Description) && row.Description.Trim().Length <= 500 && !row.Description.Any(char.IsControl) &&
        (row.Reference is null || (row.Reference.Trim().Length <= 50 && !row.Reference.Any(char.IsControl)));

    /// <summary>Turns the import commands' refusals into the MCP error codes clients see.</summary>
    private static async Task<T> Run<T>(Func<Task<T>> send)
    {
        try
        {
            return await send();
        }
        catch (TransactionImportException refusal)
        {
            throw new McpInputException(refusal.Error switch
            {
                TransactionImportError.NotFound => "notFound",
                TransactionImportError.PreviewExpired => "previewExpired",
                TransactionImportError.PreviewStale => "previewStale",
                TransactionImportError.AlreadyCommitted => "importCommitted",
                TransactionImportError.InvalidSelection => "importSelection",
                TransactionImportError.CoveredByBankSync => "importCoveredBySync",
                TransactionImportError.CurrencyMismatch => "importCurrency",
                TransactionImportError.TooManyPreviews => "importPreviewLimit",
                TransactionImportError.NotUndoable => "importNotUndoable",
                _ => "invalidState"
            });
        }
    }
}

public sealed record McpImportRow(DateOnly Date, decimal Amount, string Description, string? Reference = null);

public sealed record McpImportMatch(int TransactionId, DateTime TransactionDate, decimal Amount, string Description,
    int DayDifference, bool SimilarDescription, bool SameReference);

public sealed record McpImportPreviewRow(int Index, DateOnly Date, decimal Amount, string Description, string? Reference,
    [property: JsonConverter(typeof(JsonStringEnumConverter<ImportRowStatus>))] ImportRowStatus Status,
    bool CoveredByBankSync, McpImportMatch? Match);

public sealed record McpImportPreview(Guid PreviewId, DateTime ExpiresAt, int AccountId, string Currency,
    decimal LedgerBalance, decimal NewRowsTotal, decimal LedgerBalanceIfNewRowsImported, DateOnly? BankSyncCoversFrom,
    int NewCount, int DuplicateCount,
    int PossibleDuplicateCount, IReadOnlyList<McpImportPreviewRow> Rows);

public sealed record McpImportedRow(int Index, int TransactionId);

public sealed record McpImportReceipt(Guid BatchId, int AccountId, IReadOnlyList<McpImportedRow> Transactions,
    decimal LedgerChange, decimal LedgerBalance, bool AlreadyCommitted);

public sealed record McpImportBatch(Guid BatchId, int AccountId, string AccountName, string Currency,
    DateTime CommittedAt, DateTime? UndoneAt, int TransactionCount, decimal Total, DateOnly FirstDate, DateOnly LastDate);

public sealed record McpImportUndoReceipt(Guid BatchId, int AccountId, int RemovedCount, decimal LedgerChange,
    decimal LedgerBalance, bool AlreadyUndone);
