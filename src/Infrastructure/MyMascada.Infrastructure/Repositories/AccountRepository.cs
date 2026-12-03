using Microsoft.EntityFrameworkCore;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.Accounts.Queries;
using MyMascada.Domain.Entities;
using MyMascada.Domain.Enums;
using MyMascada.Infrastructure.Data;

namespace MyMascada.Infrastructure.Repositories;

public class AccountRepository : IAccountRepository
{
    private readonly ApplicationDbContext _context;
    private readonly IAccountAccessService _accountAccess;

    public AccountRepository(ApplicationDbContext context, IAccountAccessService accountAccess)
    {
        _context = context;
        _accountAccess = accountAccess;
    }

    public async Task<IReadOnlyList<AccountOverview>> GetOverviewsAsync(
        Guid userId, int skip, int take, int? accountId, CancellationToken cancellationToken)
    {
        var accessibleIds = await _accountAccess.GetAccessibleAccountIdsAsync(userId);
        return await _context.Accounts
            .AsNoTracking()
            .Where(a => accessibleIds.Contains(a.Id) && (accountId == null || a.Id == accountId))
            .OrderBy(a => a.Id)
            .Skip(skip)
            .Take(take)
            .Select(a => new AccountOverview(
                a.Id, a.Name, a.Type, a.Currency, a.Institution, a.IsActive, a.UserId == userId,
                a.UserId == userId
                    ? null
                    : a.Shares.Where(s => s.SharedWithUserId == userId && s.Status == AccountShareStatus.Accepted)
                        .OrderByDescending(s => s.Role)
                        .Select(s => (AccountShareRole?)s.Role)
                        .FirstOrDefault(),
                a.CurrentBalance + a.Transactions.Where(t => t.Status != TransactionStatus.Cancelled)
                    .Sum(t => (decimal?)t.Amount).GetValueOrDefault(),
                a.BankConnection != null && a.BankConnection.UserId == userId ? a.BankConnection.LastSyncAt : null,
                a.BankConnection != null && a.BankConnection.UserId == userId &&
                a.BankConnection.ProviderBalance != null && a.BankConnection.ProviderBalanceCurrency != null &&
                a.BankConnection.ProviderBalanceAsOf != null && a.BankConnection.ProviderBalanceFetchedAt != null
                    ? new BankReportedBalance(
                        a.BankConnection.ProviderBalance.Value, a.BankConnection.ProviderAvailableBalance,
                        a.BankConnection.ProviderBalanceCurrency, a.BankConnection.ProviderBalanceAsOf.Value,
                        a.BankConnection.ProviderBalanceFetchedAt.Value)
                    : null))
            .ToListAsync(cancellationToken);
    }

    public async Task<Account?> GetByIdAsync(int id, Guid userId)
    {
        if (!await _accountAccess.CanAccessAccountAsync(userId, id))
            return null;

        return await _context.Accounts
            .FirstOrDefaultAsync(a => a.Id == id && !a.IsDeleted);
    }

    public async Task<IEnumerable<Account>> GetByUserIdAsync(Guid userId)
    {
        var accessibleIds = await _accountAccess.GetAccessibleAccountIdsAsync(userId);

        return await _context.Accounts
            .Where(a => accessibleIds.Contains(a.Id) && !a.IsDeleted)
            .OrderBy(a => a.Name)
            .ToListAsync();
    }

    public async Task<Account> AddAsync(Account account)
    {
        await _context.Accounts.AddAsync(account);
        await _context.SaveChangesAsync();
        return account;
    }

    public async Task UpdateAsync(Account account, CancellationToken cancellationToken = default)
    {
        if (_context.Entry(account).State == EntityState.Detached)
            _context.Accounts.Update(account);

        await _context.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteAsync(Account account)
    {
        account.IsDeleted = true;
        account.DeletedAt = DateTime.UtcNow;
        _context.Accounts.Update(account);
        await _context.SaveChangesAsync();
    }

    public async Task<bool> ExistsAsync(int id, Guid userId)
    {
        return await _accountAccess.CanAccessAccountAsync(userId, id);
    }

    public async Task<IReadOnlyList<string>> GetAccessibleCurrenciesAsync(Guid userId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var accessibleIds = await _accountAccess.GetAccessibleAccountIdsAsync(userId);
        return await _context.Accounts
            .Where(account => accessibleIds.Contains(account.Id) && !account.IsDeleted)
            .Select(account => account.Currency.ToUpper())
            .Distinct()
            .OrderBy(currency => currency)
            .Take(2)
            .ToListAsync(cancellationToken);
    }

    // Data integrity methods - owner-only operations
    public async Task<IEnumerable<Account>> GetSoftDeletedAccountsAsync(Guid userId)
    {
        return await _context.Accounts
            .IgnoreQueryFilters()
            .Where(a => a.UserId == userId && a.IsDeleted)
            .OrderBy(a => a.Name)
            .ToListAsync();
    }

    public async Task<IEnumerable<Account>> GetSoftDeletedAccountsWithTransactionsAsync(Guid userId)
    {
        return await _context.Accounts
            .IgnoreQueryFilters()
            .Where(a => a.UserId == userId &&
                       a.IsDeleted &&
                       a.Transactions.Any(t => !t.IsDeleted))
            .OrderBy(a => a.Name)
            .ToListAsync();
    }

    public async Task RestoreAccountAsync(int accountId, Guid userId)
    {
        var account = await _context.Accounts
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(a => a.Id == accountId && a.UserId == userId && a.IsDeleted);

        if (account != null)
        {
            account.IsDeleted = false;
            account.DeletedAt = null;
            account.UpdatedAt = DateTime.UtcNow;

            _context.Accounts.Update(account);
            await _context.SaveChangesAsync();
        }
    }

    public async Task<Account?> GetByIdIncludingDeletedAsync(int id, Guid userId)
    {
        return await _context.Accounts
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(a => a.Id == id && a.UserId == userId);
    }
}
