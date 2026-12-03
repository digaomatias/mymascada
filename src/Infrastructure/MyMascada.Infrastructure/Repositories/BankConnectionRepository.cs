using Microsoft.EntityFrameworkCore;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Domain.Entities;
using MyMascada.Infrastructure.Data;

namespace MyMascada.Infrastructure.Repositories;

/// <summary>
/// Repository implementation for managing bank connections.
/// </summary>
public class BankConnectionRepository : IBankConnectionRepository
{
    private readonly ApplicationDbContext _context;

    public BankConnectionRepository(ApplicationDbContext context)
    {
        _context = context;
    }

    /// <inheritdoc />
    public async Task<BankConnection?> GetByIdAsync(int id, CancellationToken ct = default)
    {
        return await _context.BankConnections
            .Include(bc => bc.Account)
            .FirstOrDefaultAsync(bc => bc.Id == id, ct);
    }

    /// <inheritdoc />
    public async Task<BankConnection?> GetByAccountIdAsync(int accountId, CancellationToken ct = default)
    {
        return await _context.BankConnections
            .Include(bc => bc.Account)
            .FirstOrDefaultAsync(bc => bc.AccountId == accountId, ct);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<BankConnection>> GetByUserIdAsync(Guid userId, CancellationToken ct = default)
    {
        return await _context.BankConnections
            .Include(bc => bc.Account)
            .Where(bc => bc.UserId == userId)
            .OrderBy(bc => bc.Account.Name)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<BankConnection>> GetByUserIdAsync(
        Guid userId, int offset, int limit, CancellationToken cancellationToken)
    {
        return await _context.BankConnections
            .AsNoTracking()
            .Include(connection => connection.Account)
            .Where(connection => connection.UserId == userId)
            .OrderBy(connection => connection.Account.Name)
            .ThenBy(connection => connection.Id)
            .Skip(offset)
            .Take(limit)
            .ToListAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IEnumerable<BankConnection>> GetActiveByUserIdAsync(Guid userId, CancellationToken ct = default)
    {
        return await _context.BankConnections
            .Include(bc => bc.Account)
            .Where(bc => bc.UserId == userId && bc.IsActive)
            .OrderBy(bc => bc.Account.Name)
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task<BankConnection> AddAsync(BankConnection bankConnection, CancellationToken ct = default)
    {
        await _context.BankConnections.AddAsync(bankConnection, ct);
        await _context.SaveChangesAsync(ct);
        return bankConnection;
    }

    /// <inheritdoc />
    public async Task UpdateAsync(BankConnection bankConnection, CancellationToken ct = default)
    {
        var entry = _context.BankConnections.Update(bankConnection);
        // The provider balance snapshot is written only by UpdateProviderBalanceAsync. A connection
        // loaded before a sync recorded a newer snapshot must not put the old one back.
        entry.Property(bc => bc.ProviderBalance).IsModified = false;
        entry.Property(bc => bc.ProviderAvailableBalance).IsModified = false;
        entry.Property(bc => bc.ProviderBalanceCurrency).IsModified = false;
        entry.Property(bc => bc.ProviderBalanceAsOf).IsModified = false;
        entry.Property(bc => bc.ProviderBalanceFetchedAt).IsModified = false;
        await _context.SaveChangesAsync(ct);
    }

    /// <inheritdoc />
    public async Task<BankConnection?> GetCurrentByIdAsync(int id, CancellationToken ct = default)
    {
        return await _context.BankConnections
            .AsNoTracking()
            .Include(bc => bc.Account)
            .FirstOrDefaultAsync(bc => bc.Id == id, ct);
    }

    /// <inheritdoc />
    public async Task UpdateSyncStatusAsync(int id, DateTime? lastSyncAt, string? lastSyncError, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        await _context.BankConnections
            .Where(bc => bc.Id == id)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(bc => bc.LastSyncAt, bc => lastSyncAt ?? bc.LastSyncAt)
                .SetProperty(bc => bc.LastSyncError, lastSyncError)
                .SetProperty(bc => bc.UpdatedAt, now), ct);
    }

    /// <inheritdoc />
    public async Task UpdateProviderBalanceAsync(int id, string? externalAccountId, decimal balance, decimal? availableBalance,
        string currency, DateTime? asOfUtc, DateTime fetchedAtUtc, CancellationToken ct = default)
    {
        await _context.BankConnections
            .Where(bc => bc.Id == id && bc.ExternalAccountId == externalAccountId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(bc => bc.ProviderBalance, balance)
                .SetProperty(bc => bc.ProviderAvailableBalance, availableBalance)
                .SetProperty(bc => bc.ProviderBalanceCurrency, currency)
                .SetProperty(bc => bc.ProviderBalanceAsOf, asOfUtc)
                .SetProperty(bc => bc.ProviderBalanceFetchedAt, fetchedAtUtc), ct);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<BankConnection>> GetAllByExternalAccountIdAsync(
        string externalAccountId, string providerId, CancellationToken ct = default)
    {
        return await _context.BankConnections
            .AsNoTracking()
            .Where(bc => bc.ExternalAccountId == externalAccountId && bc.ProviderId == providerId)
            .OrderBy(bc => bc.Id)
            .ToListAsync(ct);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(int id, CancellationToken ct = default)
    {
        var bankConnection = await _context.BankConnections
            .FirstOrDefaultAsync(bc => bc.Id == id, ct);

        if (bankConnection != null)
        {
            // Soft delete following the pattern from other repositories
            bankConnection.IsDeleted = true;
            bankConnection.DeletedAt = DateTime.UtcNow;
            _context.BankConnections.Update(bankConnection);
            await _context.SaveChangesAsync(ct);
        }
    }

    /// <inheritdoc />
    public async Task<bool> ExistsByExternalAccountIdAsync(string externalAccountId, string providerId, CancellationToken ct = default)
    {
        return await _context.BankConnections
            .AnyAsync(bc => bc.ExternalAccountId == externalAccountId && bc.ProviderId == providerId, ct);
    }

    /// <inheritdoc />
    public async Task<BankConnection?> GetByExternalAccountIdAsync(string externalAccountId, string providerId, CancellationToken ct = default)
    {
        return await _context.BankConnections
            .Include(bc => bc.Account)
            .FirstOrDefaultAsync(bc => bc.ExternalAccountId == externalAccountId && bc.ProviderId == providerId, ct);
    }
}
