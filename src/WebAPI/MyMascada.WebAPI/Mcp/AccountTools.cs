using System.ComponentModel;
using ModelContextProtocol.Server;
using MyMascada.Application.Features.Accounts.Commands;
using MyMascada.Application.Features.Accounts.Queries;
using MyMascada.Application.Features.Reconciliation.Queries;
using MyMascada.Application.Features.Transactions.Queries;

namespace MyMascada.WebAPI.Mcp;

public sealed class AccountTools(McpToolContext context)
{
    [McpServerTool(Name = "list_accounts", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true)]
    [Description("List owned and accepted shared accounts with currency and role. Ledger balance uses the account's stored base plus non-canceled transactions. Last successful bank sync and the bank-reported balance are shown to the bank connection's owner.")]
    public async Task<McpPage<AccountOverview>> ListAsync(
        int page = 1, int pageSize = 50, CancellationToken cancellationToken = default)
    {
        McpValidation.Page(page, pageSize);
        var rows = await context.Sender.Send(new GetAccountOverviewsQuery(
            context.UserId, (page - 1) * pageSize, pageSize + 1), cancellationToken);
        return new(rows.Take(pageSize).ToArray(), page, pageSize, rows.Count > pageSize);
    }

    [McpServerTool(Name = "get_account", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Get one accessible account, its ledger balance, currency, sharing role and, for the bank connection's owner, bank sync freshness and bankReportedBalance: the balance the bank last reported during a sync, with when the bank last refreshed it (asOfUtc, null when the provider did not say) and when MyMascada fetched it (fetchedAtUtc). It can include pending transactions not yet synced, so a gap with the ledger balance is not by itself an error; for credit cards the bank's sign convention may differ from the ledger's. Null if no sync has fetched one.")]
    public async Task<AccountOverview> GetAsync(int accountId, CancellationToken cancellationToken)
    {
        McpValidation.PositiveId(accountId);
        var rows = await context.Sender.Send(new GetAccountOverviewsQuery(context.UserId, 0, 1, accountId), cancellationToken);
        return McpValidation.Found(rows.SingleOrDefault());
    }

    [McpServerTool(Name = "check_reconciliation", ReadOnly = true, Destructive = false, Idempotent = true,
        OpenWorld = false, UseStructuredContent = true)]
    [Description("Compare an account's ledger balance with a statement or the bank, and list what may explain a gap. Nothing is changed. Pass statementBalance and statementDate (the statement's closing day) to compare with a statement: the ledger then counts bank and imported rows dated through that day and hand-entered (source Manual) rows through the end of that day in your MyMascada time zone (statementTimeZone). Without them it compares the whole ledger with bankReportedBalance, the balance the bank last reported during a sync (only for the bank connection's owner); that balance can include pending payments the bank has not sent yet, so a gap is not by itself an error. difference = ledgerBalance - comparedBalance. The ledger records money owed on a card as negative; when the statement or bank uses the opposite sign, matchesWithOppositeSign is true: ask again with negateComparedBalance set the other way. Hints from hintsFromUtc (lookbackDays before the balance's day, default 60) are possibilities, not findings: pending and manual (hand-entered) rows, rows dated the day after the statement (datedDayAfterStatement, not counted) or on or after the day of the bank's balance (datedOnOrAfterBankBalanceDay, counted but maybe not in the bank's balance), possible duplicate pairs counted twice, and skippedBySync: bank rows syncs skipped as already present that may be missing (null when you don't own the account's bank connection; complete=false when the logs did not keep every skipped row). explainsDifference marks an item whose amount alone accounts for the gap, and totalExplainsDifference a whole group. Show the user the result; fixing anything is their call.")]
    public async Task<McpReconciliationCheck> CheckReconciliationAsync(
        int accountId,
        decimal? statementBalance = null,
        DateOnly? statementDate = null,
        bool negateComparedBalance = false,
        int lookbackDays = 60,
        CancellationToken cancellationToken = default)
    {
        McpValidation.PositiveId(accountId);
        McpValidation.Require(statementBalance is null == statementDate is null, "statementBalanceAndDate");
        McpValidation.Require(statementDate is null || statementDate.Value.Year is >= 1900 and <= 9000, "invalidInput");
        McpValidation.Require(lookbackDays is >= 1 and <= 366, "lookbackDays");

        var result = await context.Sender.Send(new CheckReconciliationQuery(context.UserId, accountId, statementBalance,
            statementDate, negateComparedBalance, lookbackDays), cancellationToken);
        McpValidation.Require(result.Outcome != ReconciliationCheckOutcome.NotFound, "notFound");
        McpValidation.Require(result.Outcome != ReconciliationCheckOutcome.NoBalanceToCompare, "noBalanceToCompare");
        McpValidation.Require(result.Outcome != ReconciliationCheckOutcome.BalanceCurrencyMismatch, "balanceCurrencyMismatch");
        return McpReconciliationCheck.From(result.Check!);
    }

    [McpServerTool(Name = "update_account_metadata", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false,
        UseStructuredContent = true)]
    [Description("Edit an owned account's name, institution, or notes. Omitted values are preserved. Pass an empty institution or notes to clear the field.")]
    public async Task<AccountOverview> UpdateMetadataAsync(int accountId, string? name = null, string? institution = null,
        string? notes = null, CancellationToken cancellationToken = default)
    {
        McpValidation.PositiveId(accountId);
        McpValidation.Require(name is not null || institution is not null || notes is not null, "invalidInput");
        McpValidation.Require(name is null || (name.Trim().Length is >= 1 and <= 100), "name");
        McpValidation.Require(institution is null || institution.Length <= 100, "name");
        McpValidation.Require(notes is null || notes.Length <= 500, "description");
        var updated = await context.Sender.Send(new UpdateAccountMetadataCommand(
            context.UserId, accountId, name, institution, notes), cancellationToken);
        McpValidation.Require(updated, "notFound");
        return await GetAsync(accountId, cancellationToken);
    }
}

public sealed record McpReconciliationCheck(
    int AccountId, string Currency, string Mode, DateOnly? StatementDate, string? StatementTimeZone,
    DateTime? BankBalanceAsOfUtc, DateTime? BankBalanceFetchedAtUtc, decimal? BankAvailableBalance,
    decimal LedgerBalance, decimal ComparedBalance, bool ComparedBalanceNegated, decimal Difference, bool Balanced,
    bool MatchesWithOppositeSign, DateTime HintsFromUtc,
    McpTransactionHint Pending, McpTransactionHint Manual, McpTransactionHint? DatedDayAfterStatement,
    McpTransactionHint? DatedOnOrAfterBankBalanceDay, McpDuplicateHint PossibleDuplicates, McpSkippedHint? SkippedBySync)
{
    internal static McpReconciliationCheck From(ReconciliationCheck c) => new(
        c.AccountId, c.Currency, c.Mode, c.StatementDate, c.StatementTimeZone, c.BankBalanceAsOfUtc,
        c.BankBalanceFetchedAtUtc, c.BankAvailableBalance, c.LedgerBalance, c.ComparedBalance, c.ComparedBalanceNegated,
        c.Difference, c.Balanced, c.MatchesWithOppositeSign, c.HintsFromUtc,
        McpTransactionHint.From(c.Pending), McpTransactionHint.From(c.Manual),
        c.DatedDayAfterStatement is null ? null : McpTransactionHint.From(c.DatedDayAfterStatement),
        c.DatedOnOrAfterBankBalanceDay is null ? null : McpTransactionHint.From(c.DatedOnOrAfterBankBalanceDay),
        new McpDuplicateHint(c.PossibleDuplicates.Items
            .Select(d => new McpHintDuplicate(McpPossibleDuplicate.From(d.Pair), d.ExplainsDifference)).ToList(),
            c.PossibleDuplicates.HasMore),
        c.SkippedBySync is null ? null : new McpSkippedHint(c.SkippedBySync.Count, c.SkippedBySync.Complete,
            c.SkippedBySync.Items.Select(s => new McpHintSkippedTransaction(s.Date, s.Amount, s.Description,
                s.MatchedTransactionId, s.MatchedTransactionCounted, s.Reason, s.Confidence, s.ExplainsDifference)).ToList()));
}

public sealed record McpTransactionHint(int Count, decimal Total, bool TotalExplainsDifference, IReadOnlyList<McpHintTransaction> Items)
{
    internal static McpTransactionHint From(TransactionHint hint) => new(hint.Count, hint.Total, hint.TotalExplainsDifference,
        hint.Items.Select(i => new McpHintTransaction(McpTransaction.From(i.Transaction), i.ExplainsDifference)).ToList());
}

public sealed record McpHintTransaction(McpTransaction Transaction, bool ExplainsDifference);

public sealed record McpDuplicateHint(IReadOnlyList<McpHintDuplicate> Items, bool HasMore);

public sealed record McpHintDuplicate(McpPossibleDuplicate Pair, bool ExplainsDifference);

public sealed record McpSkippedHint(int Count, bool Complete, IReadOnlyList<McpHintSkippedTransaction> Items);

public sealed record McpHintSkippedTransaction(
    DateTime Date, decimal Amount, string Description, int? MatchedTransactionId, bool MatchedTransactionCounted,
    string Reason, decimal Confidence, bool ExplainsDifference);
