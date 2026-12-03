using System.ComponentModel;
using ModelContextProtocol.Server;
using MyMascada.Application.Features.BankConnections.Commands;
using MyMascada.Application.Features.BankConnections.DTOs;
using MyMascada.Application.Features.BankConnections.Queries;

namespace MyMascada.WebAPI.Mcp;

[McpServerToolType]
public sealed class BankTools(McpToolContext context)
{
    [McpServerTool(Name = "list_bank_connections", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("List your bank connections and their last successful synchronization timestamps in UTC.")]
    public async Task<McpPage<BankConnectionSummary>> ListBankConnections(
        CancellationToken cancellationToken,
        [Description("One-based page number.")] int page = 1,
        [Description("Connections per page, from 1 to 100.")] int pageSize = 25)
    {
        McpValidation.Page(page, pageSize);
        var connections = (await context.Sender.Send(new GetBankConnectionsQuery(
            context.UserId, checked((page - 1) * pageSize), pageSize + 1), cancellationToken)).ToArray();

        return new McpPage<BankConnectionSummary>(
            connections.Take(pageSize).Select(MapConnection).ToArray(), page, pageSize,
            connections.Length > pageSize);
    }

    [McpServerTool(Name = "get_bank_connection", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Get synchronization freshness and the ten most recent sync attempts for your bank connection.")]
    public async Task<BankConnectionDetail> GetBankConnection(
        [Description("MyMascada bank connection ID from list_bank_connections.")] int connectionId,
        CancellationToken cancellationToken)
    {
        McpValidation.Require(connectionId > 0, "positiveId");
        var connection = await context.Sender.Send(
            new GetBankConnectionQuery(context.UserId, connectionId), cancellationToken)
            ?? throw new KeyNotFoundException();

        var recentSyncs = connection.RecentSyncLogs.Select(log => new BankSyncAttempt(
            log.Id, log.SyncType, log.Status, log.StartedAt, log.CompletedAt,
            log.TransactionsProcessed, log.TransactionsImported, log.TransactionsSkipped,
            !string.IsNullOrWhiteSpace(log.ErrorMessage))).ToArray();

        return new BankConnectionDetail(MapConnection(connection), recentSyncs);
    }

    [McpServerTool(Name = "sync_bank_connection", ReadOnly = false, Destructive = true,
        Idempotent = false, OpenWorld = true, UseStructuredContent = true)]
    [Description("Queue a sync with the bank provider for one of your connections. It may import transactions and update the provider-reported balance. Poll get_sync_job_status with the returned job ID.")]
    public async Task<QueuedBankSync> SyncBankConnection(
        [Description("MyMascada bank connection ID from list_bank_connections.")] int connectionId,
        CancellationToken cancellationToken)
    {
        McpValidation.Require(connectionId > 0, "positiveId");
        try
        {
            var job = await context.Sender.Send(
                new SyncBankConnectionCommand(context.UserId, connectionId), cancellationToken);
            return MapAcceptedJob(job);
        }
        catch (Exception exception) when (exception is ArgumentException or UnauthorizedAccessException)
        {
            throw new KeyNotFoundException();
        }
    }

    [McpServerTool(Name = "sync_all_bank_connections", ReadOnly = false, Destructive = true,
        Idempotent = false, OpenWorld = true, UseStructuredContent = true)]
    [Description("Queue a sync for all your active bank connections. It may import transactions and update provider-reported balances. Poll get_sync_job_status with the returned job ID.")]
    public async Task<QueuedBankSync> SyncAllBankConnections(CancellationToken cancellationToken)
    {
        var job = await context.Sender.Send(
            new SyncAllConnectionsCommand(context.UserId), cancellationToken);
        return MapAcceptedJob(job);
    }

    [McpServerTool(Name = "get_sync_job_status", ReadOnly = true, Destructive = false,
        Idempotent = true, OpenWorld = false, UseStructuredContent = true)]
    [Description("Poll an owned bank sync job. Queued and processing jobs are pending. Succeeded, completed_with_errors, and failed are terminal. Tracking can expire or disappear after a restart. connections lists each finished connection, with its sync log ID (syncLogId, as in get_bank_connection's recent syncs; null if the sync failed before logging or you can no longer read the account) and the bank transactions it skipped as already present: the bank's date, amount and description, the existing transaction it matched (matchedTransactionId), reason sameProviderId (the existing row has the same bank transaction ID) or likelyDuplicate (duplicate detection matched amount, date and description within its tolerances at or above the skip threshold; dates can differ by a day or more and descriptions need not match, so check the matched transaction), and confidence from 0 to 1. At most 100 skipped rows are listed per connection; skippedListComplete is false when some are left out.")]
    public async Task<BankSyncProgress> GetSyncJobStatus(
        [Description("Job ID returned when the sync was queued.")] string jobId,
        CancellationToken cancellationToken)
    {
        McpValidation.Require(
            jobId is { Length: 32 } && Guid.TryParseExact(jobId, "N", out _), "jobId");
        BankSyncJobStatusDto job;
        try
        {
            job = await context.Sender.Send(
                new GetBankSyncJobStatusQuery(context.UserId, jobId.ToLowerInvariant()), cancellationToken);
        }
        catch (ArgumentException)
        {
            throw new KeyNotFoundException();
        }

        var logIds = job.Connections.Where(c => c.SyncLogId is not null).Select(c => c.SyncLogId!.Value).Distinct().ToArray();
        var skipLogs = logIds.Length == 0
            ? new Dictionary<int, BankSyncSkipLog?>()
            : await context.Sender.Send(new GetBankSyncSkipLogsQuery(context.UserId, logIds), cancellationToken);

        return new BankSyncProgress(
            job.JobId, job.Scope, job.Status, job.StartedAt, job.CompletedAt,
            job.TotalConnections, job.CompletedConnections, job.FailedConnections,
            job.TransactionsImported, job.TransactionsSkipped,
            job.Connections.Select(c => MapOutcome(c, skipLogs)).ToArray());
    }

    private static BankSyncConnectionOutcome MapOutcome(
        BankSyncConnectionResultDto result, IReadOnlyDictionary<int, BankSyncSkipLog?> skipLogs)
    {
        // A log missing from the lookup belongs to a connection the caller no longer owns, so its
        // skipped rows stay hidden. A failed sync skipped nothing.
        var visible = result.SyncLogId is { } id && skipLogs.ContainsKey(id);
        var skipped = visible ? skipLogs[result.SyncLogId!.Value]?.Skipped ?? [] : [];
        var rows = skipped.Select(s => new BankSyncSkippedTransaction(
            s.Date, s.Amount, s.Description, s.MatchedTransactionId, s.Reason, s.Confidence)).ToArray();
        return new BankSyncConnectionOutcome(
            result.ConnectionId, visible ? result.SyncLogId : null, result.Succeeded, result.TransactionsImported, result.TransactionsSkipped,
            rows, result.TransactionsSkipped == 0 || (visible && rows.Length == result.TransactionsSkipped));
    }

    private static BankConnectionSummary MapConnection(BankConnectionDto connection) => new(
        connection.Id, connection.AccountId, connection.AccountName, connection.ProviderId,
        connection.ProviderName, connection.IsActive, connection.LastSyncAt,
        !string.IsNullOrWhiteSpace(connection.LastSyncError), connection.CreatedAt);

    private static QueuedBankSync MapAcceptedJob(BankSyncJobAcceptedDto job) => new(
        job.JobId, job.Scope, "queued", job.StartedAt, job.TotalConnections);
}

public sealed record BankConnectionSummary(
    int Id, int AccountId, string AccountName, string ProviderId, string ProviderName,
    bool IsActive, DateTime? LastSuccessfulSyncAt, bool HasSyncError, DateTime CreatedAt);

public sealed record BankConnectionDetail(
    BankConnectionSummary Connection, IReadOnlyList<BankSyncAttempt> RecentSyncs);

public sealed record BankSyncAttempt(
    int Id, string SyncType, string Status, DateTime StartedAt, DateTime? CompletedAt,
    int TransactionsProcessed, int TransactionsImported, int TransactionsSkipped, bool HasError);

public sealed record QueuedBankSync(
    string JobId, string Scope, string Status, DateTime QueuedAt, int TotalConnections);

public sealed record BankSyncProgress(
    string JobId, string Scope, string Status, DateTime StartedAt, DateTime? CompletedAt,
    int TotalConnections, int CompletedConnections, int FailedConnections,
    int TransactionsImported, int TransactionsSkipped, IReadOnlyList<BankSyncConnectionOutcome> Connections);

public sealed record BankSyncConnectionOutcome(
    int ConnectionId, int? SyncLogId, bool Succeeded, int TransactionsImported, int TransactionsSkipped,
    IReadOnlyList<BankSyncSkippedTransaction> SkippedTransactions, bool SkippedListComplete);

public sealed record BankSyncSkippedTransaction(
    DateTime Date, decimal Amount, string Description, int? MatchedTransactionId, string Reason, decimal Confidence);
