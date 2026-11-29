using MediatR;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.Transactions.DTOs;
using MyMascada.Application.Features.Transactions.Mappings;
using MyMascada.Domain.Common;
using MyMascada.Domain.Enums;

namespace MyMascada.Application.Features.Transactions.Commands;

public sealed record UpdateManualTransactionMetadataCommand(Guid UserId, int TransactionId, string? UserDescription,
    string? Notes) : IRequest<TransactionDto>;

public sealed class UpdateManualTransactionMetadataCommandHandler(
    ITransactionRepository transactions, IAccountAccessService access)
    : IRequestHandler<UpdateManualTransactionMetadataCommand, TransactionDto>
{
    public async Task<TransactionDto> Handle(UpdateManualTransactionMetadataCommand request,
        CancellationToken cancellationToken)
    {
        var transaction = await transactions.GetByIdWithSplitsAsync(
            request.TransactionId, request.UserId, cancellationToken);
        if (transaction is null || !await access.CanModifyAccountAsync(request.UserId, transaction.AccountId))
            throw new KeyNotFoundException("Transaction unavailable.");
        if (transaction.Source != TransactionSource.Manual || transaction.IsTransfer())
            throw new InvalidOperationException("Transaction metadata is not editable with this operation.");

        if (request.UserDescription is not null)
            transaction.UserDescription = request.UserDescription.Trim();
        if (request.Notes is not null)
            transaction.Notes = request.Notes.Trim();
        transaction.UpdatedAt = DateTimeProvider.UtcNow;
        transaction.UpdatedBy = request.UserId.ToString();
        await transactions.SaveChangesAsync(cancellationToken);
        return TransactionMapper.ToDto(transaction);
    }
}
