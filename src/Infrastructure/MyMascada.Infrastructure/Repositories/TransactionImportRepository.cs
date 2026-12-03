using Microsoft.EntityFrameworkCore;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.TransactionImports;
using MyMascada.Domain.Entities;
using MyMascada.Domain.Enums;
using MyMascada.Infrastructure.Data;

namespace MyMascada.Infrastructure.Repositories;

public class TransactionImportRepository(ApplicationDbContext context) : ITransactionImportRepository
{
    public Task<Account?> GetOwnedAccountAsync(Guid userId, int accountId, CancellationToken cancellationToken) =>
        context.Accounts.FirstOrDefaultAsync(a => a.Id == accountId && a.UserId == userId && !a.IsDeleted, cancellationToken);

    public async Task<decimal> GetLedgerBalanceAsync(int accountId, CancellationToken cancellationToken)
    {
        // Same formula as AccountRepository.GetOverviewsAsync, which get_account reports.
        var balance = await context.Accounts.AsNoTracking()
            .Where(a => a.Id == accountId)
            .Select(a => (decimal?)(a.CurrentBalance + a.Transactions.Where(t => t.Status != TransactionStatus.Cancelled)
                .Sum(t => (decimal?)t.Amount).GetValueOrDefault()))
            .FirstOrDefaultAsync(cancellationToken);
        return balance ?? throw new KeyNotFoundException("Account not found.");
    }

    public async Task<IReadOnlyList<ImportMatchCandidate>> GetMatchCandidatesAsync(
        int accountId, DateOnly from, DateOnly to, CancellationToken cancellationToken)
    {
        var start = from.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var end = to.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        return await context.Transactions.AsNoTracking()
            .Where(t => t.AccountId == accountId && t.Status != TransactionStatus.Cancelled &&
                        t.TransactionDate >= start && t.TransactionDate < end)
            .OrderBy(t => t.Id)
            .Select(t => new ImportMatchCandidate(t.Id, t.TransactionDate, t.Amount, t.Description, t.ReferenceNumber, t.ExternalId))
            .ToListAsync(cancellationToken);
    }

    public async Task<(bool hasConnection, DateTime? lastSyncAt)> GetBankSyncStateAsync(int accountId, CancellationToken cancellationToken)
    {
        var connection = await context.BankConnections.AsNoTracking()
            .Where(c => c.AccountId == accountId && c.IsActive)
            .Select(c => new { c.LastSyncAt })
            .FirstOrDefaultAsync(cancellationToken);
        return (connection is not null, connection?.LastSyncAt);
    }

    public async Task DeleteExpiredPreviewsAsync(Guid userId, DateTime cutoff, CancellationToken cancellationToken)
    {
        var expired = await context.TransactionImports
            .Where(i => i.UserId == userId && i.CommittedAt == null && i.ExpiresAt < cutoff)
            .ToListAsync(cancellationToken);
        context.TransactionImports.RemoveRange(expired);
    }

    public Task<int> CountOpenPreviewsAsync(Guid userId, DateTime now, CancellationToken cancellationToken) =>
        context.TransactionImports.CountAsync(i => i.UserId == userId && i.CommittedAt == null && i.ExpiresAt >= now, cancellationToken);

    public void Add(TransactionImport import) => context.TransactionImports.Add(import);

    public void AddTransactions(IEnumerable<Transaction> transactions) => context.Transactions.AddRange(transactions);

    public Task<TransactionImport?> GetAsync(Guid userId, Guid importId, CancellationToken cancellationToken) =>
        context.TransactionImports.FirstOrDefaultAsync(i => i.Id == importId && i.UserId == userId, cancellationToken);

    public Task<List<Transaction>> GetBatchTransactionsAsync(Guid importId, CancellationToken cancellationToken) =>
        context.Transactions.Where(t => t.ImportBatchId == importId).OrderBy(t => t.Id).ToListAsync(cancellationToken);

    public async Task<bool> AnyLinkedAsync(IReadOnlyCollection<int> transactionIds, CancellationToken cancellationToken) =>
        await context.Transactions.AnyAsync(t => transactionIds.Contains(t.Id) &&
            (t.TransferId != null || t.RelatedTransactionId != null || t.Status == TransactionStatus.Reconciled), cancellationToken) ||
        await context.TransactionSplits.AnyAsync(s => transactionIds.Contains(s.TransactionId), cancellationToken) ||
        await context.WalletAllocations.AnyAsync(w => transactionIds.Contains(w.TransactionId), cancellationToken) ||
        await context.ReconciliationItems.AnyAsync(r => r.TransactionId != null && transactionIds.Contains(r.TransactionId.Value), cancellationToken) ||
        // Categorization can match an imported payment to a recurring pattern, which records an
        // occurrence and moves the pattern's schedule; undo cannot reverse that.
        await context.RecurringOccurrences.AnyAsync(o => o.TransactionId != null && transactionIds.Contains(o.TransactionId.Value), cancellationToken) ||
        await context.RecurringTransactionOccurrences.AnyAsync(o => o.TransactionId != null && transactionIds.Contains(o.TransactionId.Value), cancellationToken);

    public async Task<IReadOnlyList<CommittedImportRecord>> ListCommittedAsync(
        Guid userId, int? accountId, int skip, int take, CancellationToken cancellationToken) =>
        await context.TransactionImports.AsNoTracking()
            .Where(i => i.UserId == userId && i.CommittedAt != null && (accountId == null || i.AccountId == accountId))
            .Join(context.Accounts.Where(a => a.UserId == userId && !a.IsDeleted), i => i.AccountId, a => a.Id,
                (i, a) => new { Import = i, AccountName = a.Name })
            .OrderByDescending(x => x.Import.CommittedAt).ThenBy(x => x.Import.Id)
            .Skip(skip)
            .Take(take)
            .Select(x => new CommittedImportRecord(x.Import.Id, x.Import.AccountId, x.AccountName, x.Import.Currency,
                x.Import.CommittedAt!.Value, x.Import.UndoneAt, x.Import.RowsJson, x.Import.CommittedRowsJson!))
            .ToListAsync(cancellationToken);

    public Task SaveChangesAsync(CancellationToken cancellationToken) => context.SaveChangesAsync(cancellationToken);
}
