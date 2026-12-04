using System.Data;
using MediatR;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.Transactions.DTOs;
using MyMascada.Application.Features.Transactions.Mappings;
using MyMascada.Domain.Enums;

namespace MyMascada.Application.Features.Transfers.Commands;

/// <summary>
/// Undoes a transfer link between two transactions that exist on their own (bank-fed or imported),
/// so both count as ordinary spending and income again. The transactions keep their amounts,
/// dates, categories and review state; the transfer record is soft-deleted.
/// </summary>
public sealed record UnlinkTransferCommand(Guid UserId, Guid TransferId) : IRequest<UnlinkTransferResult>;

/// <summary>
/// The outcome and, once unlinked, the transactions that were the transfer's source (money out)
/// and destination (money in) as committed.
/// </summary>
public sealed record UnlinkTransferResult(
    UnlinkTransferOutcome Outcome, TransactionDto? Source = null, TransactionDto? Destination = null);

public enum UnlinkTransferOutcome
{
    Unlinked,

    /// <summary>No such transfer, or the user cannot change both of its accounts.</summary>
    NotFound,

    /// <summary>
    /// A side was entered by hand or created along with the transfer. Unlinking it would leave a
    /// made-up expense or income, so it is refused.
    /// </summary>
    HasManualSide,

    /// <summary>The transfer does not have exactly its two transactions on its two accounts.</summary>
    Inconsistent
}

public sealed class UnlinkTransferCommandHandler(
    ITransferRepository transfers,
    ITransactionRepository transactions,
    IAccountAccessService access,
    IUnitOfWork unitOfWork) : IRequestHandler<UnlinkTransferCommand, UnlinkTransferResult>
{
    public async Task<UnlinkTransferResult> Handle(UnlinkTransferCommand request, CancellationToken cancellationToken)
    {
        // Reads and writes run in one serializable transaction, like linking: a concurrent link,
        // unlink or edit of either row cannot interleave with this one.
        await using var dbTransaction = await unitOfWork.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);
        // The caller may have these rows tracked from earlier reads; see them as they are now.
        unitOfWork.DiscardPendingChanges();

        var transfer = await transfers.GetByTransferIdAsync(request.TransferId, request.UserId);
        if (transfer is null)
            return new(UnlinkTransferOutcome.NotFound);

        // Both accounts must be writable (owner or Manager); hold any Manager share until commit.
        if (!await access.LockWriteAccessAsync(request.UserId, transfer.SourceAccountId, cancellationToken) ||
            !await access.LockWriteAccessAsync(request.UserId, transfer.DestinationAccountId, cancellationToken))
            return new(UnlinkTransferOutcome.NotFound);

        var sides = await transactions.GetByTransferIdAsync(request.TransferId, request.UserId);
        if (sides.Count != 2 || transfer.SourceAccountId == transfer.DestinationAccountId ||
            !sides.Select(t => t.AccountId).ToHashSet().SetEquals([transfer.SourceAccountId, transfer.DestinationAccountId]))
            return new(UnlinkTransferOutcome.Inconsistent);

        if (sides.Any(t => t.Source == TransactionSource.Manual))
            return new(UnlinkTransferOutcome.HasManualSide);

        // The source is the side on the account money left, which is not always the negative one:
        // the web app can link two same-sign rows.
        var source = sides.Single(t => t.AccountId == transfer.SourceAccountId);
        var destination = sides.Single(t => t.AccountId == transfer.DestinationAccountId);
        // Load their splits onto the same tracked rows, so the reply can show them as committed.
        foreach (var side in sides)
            await transactions.GetByIdWithSplitsAsync(side.Id, request.UserId, cancellationToken);

        var now = DateTime.UtcNow;
        foreach (var side in sides)
        {
            side.TransferId = null;
            side.RelatedTransactionId = null;
            side.IsTransferSource = false;
            side.Type = side.Amount >= 0 ? TransactionType.Income : TransactionType.Expense;
            side.UpdatedAt = now;
        }

        transfer.IsDeleted = true;
        transfer.DeletedAt = now;
        transfer.UpdatedAt = now;

        await transactions.SaveChangesAsync(cancellationToken);
        await dbTransaction.CommitAsync(cancellationToken);
        return new(UnlinkTransferOutcome.Unlinked, TransactionMapper.ToDto(source), TransactionMapper.ToDto(destination));
    }
}
