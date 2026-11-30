using Microsoft.EntityFrameworkCore;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Domain.Enums;
using MyMascada.Infrastructure.Data;

namespace MyMascada.Infrastructure.Services;

/// <summary>
/// Central authorization service for account access.
/// Scoped lifetime: caches accessible account IDs per-request to avoid repeated DB hits.
/// Returns owned accounts plus any accepted shares.
/// </summary>
public class AccountAccessService : IAccountAccessService
{
    private readonly ApplicationDbContext _context;

    // Per-request cache keyed by userId
    private readonly Dictionary<Guid, IReadOnlySet<int>> _accessCache = new();
    private readonly Dictionary<Guid, HashSet<int>> _ownedCache = new();

    public AccountAccessService(ApplicationDbContext context)
    {
        _context = context;
    }

    public async Task<IReadOnlySet<int>> GetAccessibleAccountIdsAsync(Guid userId)
    {
        if (_accessCache.TryGetValue(userId, out var cached))
            return cached;

        var ownedIds = await GetOwnedAccountIdsAsync(userId);
        var result = new HashSet<int>(ownedIds);

        var sharedIds = await _context.AccountShares
            .Where(s => s.SharedWithUserId == userId && s.Status == AccountShareStatus.Accepted)
            .Select(s => s.AccountId)
            .ToListAsync();

        result.UnionWith(sharedIds);

        _accessCache[userId] = result;
        return result;
    }

    public async Task<bool> CanAccessAccountAsync(Guid userId, int accountId)
    {
        var accessible = await GetAccessibleAccountIdsAsync(userId);
        return accessible.Contains(accountId);
    }

    public async Task<bool> CanModifyAccountAsync(Guid userId, int accountId)
    {
        // Owner can always modify
        if (await IsOwnerAsync(userId, accountId))
            return true;

        // Manager role can modify
        return await _context.AccountShares
            .AnyAsync(s =>
                s.AccountId == accountId &&
                s.SharedWithUserId == userId &&
                s.Status == AccountShareStatus.Accepted &&
                s.Role == AccountShareRole.Manager);
    }

    public async Task<bool> LockWriteAccessAsync(Guid userId, int accountId, CancellationToken cancellationToken = default)
    {
        if (_context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("LockWriteAccessAsync must run inside a database transaction.");

        // Ownership never moves to another user, so the owner needs no lock. Read it fresh rather
        // than from the per-request cache.
        if (await _context.Accounts.AnyAsync(a => a.Id == accountId && a.UserId == userId, cancellationToken))
            return true;

        // FOR SHARE makes a concurrent revoke or role change (an UPDATE of this row) wait until our
        // transaction ends. If one committed first, PostgreSQL re-checks the WHERE clause against
        // the new row version and returns nothing. Shared locks don't block each other, so
        // concurrent syncs into the same account don't serialize on this row.
        var accepted = (int)AccountShareStatus.Accepted;
        var manager = (int)AccountShareRole.Manager;
        var lockedShares = await _context.Database.SqlQuery<int>($@"
            SELECT ""Id"" AS ""Value"" FROM ""AccountShares""
            WHERE ""AccountId"" = {accountId} AND ""SharedWithUserId"" = {userId}
              AND ""Status"" = {accepted} AND ""Role"" = {manager} AND ""IsDeleted"" = false
            FOR SHARE").ToListAsync(cancellationToken);

        return lockedShares.Count > 0;
    }

    public async Task<bool> IsOwnerAsync(Guid userId, int accountId)
    {
        var ownedIds = await GetOwnedAccountIdsAsync(userId);
        return ownedIds.Contains(accountId);
    }

    public async Task<Guid?> GetAccountOwnerIdAsync(int accountId)
    {
        return await _context.Accounts
            .Where(a => a.Id == accountId)
            .Select(a => (Guid?)a.UserId)
            .FirstOrDefaultAsync();
    }

    private async Task<HashSet<int>> GetOwnedAccountIdsAsync(Guid userId)
    {
        if (_ownedCache.TryGetValue(userId, out var cached))
            return cached;

        var ids = await _context.Accounts
            .Where(a => a.UserId == userId)
            .Select(a => a.Id)
            .ToListAsync();

        var set = new HashSet<int>(ids);
        _ownedCache[userId] = set;
        return set;
    }
}
