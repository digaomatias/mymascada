using System.Data;
using MediatR;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.Transactions.DTOs;
using MyMascada.Domain.Entities;
using MyMascada.Domain.Enums;

namespace MyMascada.Application.Features.Transactions.Commands;

/// <summary>
/// Handler for linking two existing transactions as a transfer
/// </summary>
public class LinkTransactionsAsTransferCommandHandler : IRequestHandler<LinkTransactionsAsTransferCommand, ConfirmTransfersResponse>
{
    private readonly ITransactionRepository _transactionRepository;
    private readonly ITransferRepository _transferRepository;
    private readonly IAccountAccessService _accountAccessService;
    private readonly IUnitOfWork _unitOfWork;

    public LinkTransactionsAsTransferCommandHandler(
        ITransactionRepository transactionRepository,
        ITransferRepository transferRepository,
        IAccountAccessService accountAccessService,
        IUnitOfWork unitOfWork)
    {
        _transactionRepository = transactionRepository;
        _transferRepository = transferRepository;
        _accountAccessService = accountAccessService;
        _unitOfWork = unitOfWork;
    }

    /// <summary>
    /// Whether two transaction amounts are close enough to be the two sides of one transfer: their
    /// absolute values differ by at most 5% of the larger one.
    /// </summary>
    public static bool AmountsMatch(decimal first, decimal second)
    {
        var a = Math.Abs(first);
        var b = Math.Abs(second);
        return Math.Abs(a - b) <= Math.Max(a, b) * 0.05m;
    }

    public async Task<ConfirmTransfersResponse> Handle(LinkTransactionsAsTransferCommand request, CancellationToken cancellationToken)
    {
        var response = new ConfirmTransfersResponse { Success = true };

        try
        {
            // Reads and writes run in one serializable transaction: two requests linking the same
            // transaction cannot both succeed, and a failure part-way leaves nothing linked.
            await using var dbTransaction = await _unitOfWork.BeginTransactionAsync(IsolationLevel.Serializable, cancellationToken);

            // The caller may already have loaded these rows into this request's context (the MCP tool
            // checks the pair first), and a tracked query would hand back those copies unrefreshed.
            // Forget them so the checks below see the rows as they are inside this transaction.
            _unitOfWork.DiscardPendingChanges();

            // Get both transactions (tracked, so only the properties set below are written)
            var sourceTransaction = await _transactionRepository.GetByIdAsync(request.SourceTransactionId, request.UserId);
            var destinationTransaction = await _transactionRepository.GetByIdAsync(request.DestinationTransactionId, request.UserId);

            if (sourceTransaction == null)
            {
                response.Success = false;
                response.Message = "Source transaction not found";
                response.Errors.Add("Source transaction not found");
                return response;
            }

            if (destinationTransaction == null)
            {
                response.Success = false;
                response.Message = "Destination transaction not found";
                response.Errors.Add("Destination transaction not found");
                return response;
            }

            // Verify the user has modify permission on both accounts (owner or Manager role), and hold
            // any Manager share until the commit so it cannot be revoked part-way through
            if (!await _accountAccessService.LockWriteAccessAsync(request.UserId, sourceTransaction.AccountId, cancellationToken))
            {
                throw new UnauthorizedAccessException("You do not have permission to modify transactions on the source account.");
            }
            if (!await _accountAccessService.LockWriteAccessAsync(request.UserId, destinationTransaction.AccountId, cancellationToken))
            {
                throw new UnauthorizedAccessException("You do not have permission to modify transactions on the destination account.");
            }

            // Validate transactions are from different accounts
            if (sourceTransaction.AccountId == destinationTransaction.AccountId)
            {
                response.Success = false;
                response.Message = "Cannot create transfer between transactions from the same account";
                response.Errors.Add("Source and destination transactions must be from different accounts");
                return response;
            }

            // Validate transactions are not already part of transfers
            if (sourceTransaction.TransferId.HasValue || destinationTransaction.TransferId.HasValue)
            {
                response.Success = false;
                response.Message = "One or both transactions are already part of a transfer";
                response.Errors.Add("Transactions are already linked to transfers");
                return response;
            }

            if (request.RequireOutgoingToIncoming &&
                (sourceTransaction.Amount >= 0 || destinationTransaction.Amount <= 0 ||
                 !string.Equals(sourceTransaction.Account?.Currency, destinationTransaction.Account?.Currency,
                     StringComparison.OrdinalIgnoreCase)))
            {
                response.Success = false;
                response.Message = "The source must be an outgoing and the destination an incoming transaction in the same currency";
                response.Errors.Add("Transactions do not form an outgoing-to-incoming transfer");
                return response;
            }

            // Determine transfer direction based on amounts
            var isSourceNegative = sourceTransaction.Amount < 0;
            var isDestinationPositive = destinationTransaction.Amount > 0;

            // Validate that amounts make sense for a transfer
            var sourceAmount = Math.Abs(sourceTransaction.Amount);
            var destinationAmount = Math.Abs(destinationTransaction.Amount);

            if (!AmountsMatch(sourceTransaction.Amount, destinationTransaction.Amount))
            {
                response.Success = false;
                response.Message = $"Transaction amounts differ too much (${sourceAmount:F2} vs ${destinationAmount:F2})";
                response.Errors.Add("Transaction amounts should be similar for a valid transfer");
                return response;
            }

            // Use the larger amount as the transfer amount
            var transferAmount = Math.Max(sourceAmount, destinationAmount);

            // Determine which transaction is actually the source (outgoing) and destination (incoming)
            Transaction actualSource, actualDestination;
            if (isSourceNegative && isDestinationPositive)
            {
                // Normal case: source is negative (outgoing), destination is positive (incoming)
                actualSource = sourceTransaction;
                actualDestination = destinationTransaction;
            }
            else if (!isSourceNegative && !isDestinationPositive)
            {
                // Both transactions have same sign - use the one specified as source
                actualSource = sourceTransaction;
                actualDestination = destinationTransaction;
            }
            else
            {
                // Reverse case: destination is negative, source is positive
                actualSource = destinationTransaction;
                actualDestination = sourceTransaction;
            }

            // Create Transfer entity
            var transferDate = actualSource.TransactionDate;
            var transfer = new Transfer
            {
                TransferId = Guid.NewGuid(),
                Amount = transferAmount,
                Currency = actualSource.Account?.Currency ?? "USD",
                Description = request.Description ?? $"Transfer from {actualSource.Account?.Name} to {actualDestination.Account?.Name}",
                Notes = request.Notes,
                Status = TransferStatus.Completed,
                TransferDate = DateTime.SpecifyKind(transferDate, DateTimeKind.Utc),
                CompletedDate = DateTime.UtcNow,
                SourceAccountId = actualSource.AccountId,
                DestinationAccountId = actualDestination.AccountId,
                UserId = request.UserId
            };

            // Save transfer
            await _transferRepository.AddAsync(transfer);

            // Mark both sides as transfer components. Amounts, dates and categories stay as they are.
            actualSource.TransferId = transfer.TransferId;
            actualSource.Type = TransactionType.TransferComponent;
            actualSource.IsTransferSource = true;
            actualSource.RelatedTransactionId = actualDestination.Id;
            actualSource.UpdatedAt = DateTime.UtcNow;

            actualDestination.TransferId = transfer.TransferId;
            actualDestination.Type = TransactionType.TransferComponent;
            actualDestination.IsTransferSource = false;
            actualDestination.RelatedTransactionId = actualSource.Id;
            actualDestination.UpdatedAt = DateTime.UtcNow;

            // Save all changes at once
            await _transactionRepository.SaveChangesAsync(cancellationToken);
            await dbTransaction.CommitAsync(cancellationToken);

            response.TransfersCreated = 1;
            response.TransactionsUpdated = 2;
            response.Message = $"Successfully linked transactions as transfer from {actualSource.Account?.Name} to {actualDestination.Account?.Name}";

            return response;
        }
        catch (Exception ex)
        {
            response.Success = false;
            response.Message = "Failed to link transactions as transfer";
            response.Errors.Add($"Error: {ex.Message}");
            return response;
        }
    }
}