using Microsoft.EntityFrameworkCore;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.Reconciliation.Queries;
using MyMascada.Domain.Entities;
using MyMascada.Domain.Enums;
using MyMascada.Infrastructure.Data;

namespace MyMascada.Infrastructure.Repositories;

/// <summary>
/// Repository implementation for managing bank sync logs.
/// </summary>
public class BankSyncLogRepository : IBankSyncLogRepository
{
    private readonly ApplicationDbContext _context;

    public BankSyncLogRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    /// <inheritdoc />
    public async Task<BankSyncLog?> GetByIdAsync(int id, CancellationToken ct = default)
    {
        return await _context.BankSyncLogs
            .Include(sl => sl.BankConnection)
            .FirstOrDefaultAsync(sl => sl.Id == id, ct);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<BankSyncLog>> GetByBankConnectionIdAsync(int bankConnectionId, int limit = 20, CancellationToken ct = default)
    {
        return await _context.BankSyncLogs
            .Include(sl => sl.BankConnection)
            .Where(sl => sl.BankConnectionId == bankConnectionId)
            .OrderByDescending(sl => sl.StartedAt)
            .Take(limit)
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<BankSyncLog?> GetLatestByBankConnectionIdAsync(int bankConnectionId, CancellationToken ct = default)
    {
        return await _context.BankSyncLogs
            .Include(sl => sl.BankConnection)
            .Where(sl => sl.BankConnectionId == bankConnectionId)
            .OrderByDescending(sl => sl.StartedAt)
            .FirstOrDefaultAsync(ct);
    }

    /// <inheritdoc />
    public async Task<BankSyncLog> AddAsync(BankSyncLog syncLog, CancellationToken ct = default)
    {
        await _context.BankSyncLogs.AddAsync(syncLog, ct);
        await _context.SaveChangesAsync(ct);
        return syncLog;
    }

    /// <inheritdoc />
    public async Task UpdateAsync(BankSyncLog syncLog, CancellationToken ct = default)
    {
        _context.BankSyncLogs.Update(syncLog);
        await _context.SaveChangesAsync(ct);
    }

    /// <inheritdoc />
    public async Task SaveOutcomeAsync(BankSyncLog syncLog, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        await _context.BankSyncLogs
            .Where(log => log.Id == syncLog.Id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(log => log.Status, syncLog.Status)
                .SetProperty(log => log.CompletedAt, syncLog.CompletedAt)
                .SetProperty(log => log.TransactionsProcessed, syncLog.TransactionsProcessed)
                .SetProperty(log => log.TransactionsImported, syncLog.TransactionsImported)
                .SetProperty(log => log.TransactionsSkipped, syncLog.TransactionsSkipped)
                .SetProperty(log => log.ErrorMessage, syncLog.ErrorMessage)
                .SetProperty(log => log.Details, syncLog.Details)
                .SetProperty(log => log.UpdatedAt, now), ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyDictionary<int, string?>> GetDetailsForOwnerAsync(
        Guid userId, IReadOnlyCollection<int> syncLogIds, CancellationToken ct = default)
    {
        if (syncLogIds.Count == 0)
            return new Dictionary<int, string?>();

        return await _context.BankSyncLogs
            .AsNoTracking()
            .Where(log => syncLogIds.Contains(log.Id) && log.BankConnection.UserId == userId &&
                // The rows name transactions in the account's ledger, so the caller must still be
                // able to read it: a Manager whose share was revoked keeps the connection, not the ledger.
                (log.BankConnection.Account.UserId == userId ||
                 _context.AccountShares.Any(s => s.AccountId == log.BankConnection.AccountId &&
                     s.SharedWithUserId == userId && s.Status == AccountShareStatus.Accepted)))
            .ToDictionaryAsync(log => log.Id, log => log.Details, ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<BankSyncLogDetails>?> GetOwnerDetailsForAccountAsync(
        Guid userId, int accountId, DateTime startedFromUtc, int take, CancellationToken ct = default)
    {
        if (!await _context.BankConnections.AnyAsync(c => c.AccountId == accountId && c.UserId == userId, ct))
            return null;

        return await _context.BankSyncLogs
            .AsNoTracking()
            .Where(log => log.BankConnection.AccountId == accountId && log.BankConnection.UserId == userId &&
                          log.TransactionsSkipped > 0 && log.StartedAt >= startedFromUtc)
            .OrderByDescending(log => log.StartedAt).ThenByDescending(log => log.Id)
            .Take(take)
            .Select(log => new BankSyncLogDetails(log.Id, log.StartedAt, log.TransactionsSkipped, log.Details))
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<(int TotalSyncs, int SuccessfulSyncs, int TotalTransactionsImported)> GetSyncStatisticsAsync(int bankConnectionId, CancellationToken ct = default)
    {
        var logs = await _context.BankSyncLogs
            .Where(sl => sl.BankConnectionId == bankConnectionId)
            .ToListAsync(ct);

        var totalSyncs = logs.Count;
        var successfulSyncs = logs.Count(sl => sl.Status == BankSyncStatus.Completed || sl.Status == BankSyncStatus.PartialSuccess);
        var totalTransactionsImported = logs.Sum(sl => sl.TransactionsImported);

        return (totalSyncs, successfulSyncs, totalTransactionsImported);
    }
}
