using System.ComponentModel;
using ModelContextProtocol.Server;
using MyMascada.Application.Features.Accounts.Commands;
using MyMascada.Application.Features.Accounts.Queries;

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
