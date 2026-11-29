using MyMascada.Application.Common.Interfaces;
using MyMascada.Domain.Common;
using MyMascada.Domain.Entities;

namespace MyMascada.Application.Features.Accounts.Services;

public static class AccountMetadataEditor
{
    public static async Task<Account?> UpdateAsync(IAccountRepository accounts, IAccountAccessService access,
        Guid userId, int id, Action<Account> update, CancellationToken cancellationToken = default)
    {
        if (!await access.IsOwnerAsync(userId, id))
            return null;

        var account = await accounts.GetByIdAsync(id, userId);
        if (account is null)
            return null;

        cancellationToken.ThrowIfCancellationRequested();
        update(account);
        account.UpdatedAt = DateTimeProvider.UtcNow;
        await accounts.UpdateAsync(account, cancellationToken);
        return account;
    }
}
