using MediatR;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.BankConnections.DTOs;

namespace MyMascada.Application.Features.BankConnections.Queries;

/// <summary>
/// The skip logs of the given sync logs, keyed by log ID, for connections the user owns on accounts
/// the user can still read. A log
/// with no recorded skip log (none skipped, a failed sync, or written before skip logs existed)
/// maps to null; other logs are left out.
/// </summary>
public sealed record GetBankSyncSkipLogsQuery(Guid UserId, IReadOnlyCollection<int> SyncLogIds)
    : IRequest<IReadOnlyDictionary<int, BankSyncSkipLog?>>;

public sealed class GetBankSyncSkipLogsQueryHandler(IBankSyncLogRepository syncLogs)
    : IRequestHandler<GetBankSyncSkipLogsQuery, IReadOnlyDictionary<int, BankSyncSkipLog?>>
{
    public async Task<IReadOnlyDictionary<int, BankSyncSkipLog?>> Handle(
        GetBankSyncSkipLogsQuery request, CancellationToken cancellationToken)
    {
        var details = await syncLogs.GetDetailsForOwnerAsync(request.UserId, request.SyncLogIds, cancellationToken);
        return details.ToDictionary(entry => entry.Key, entry => BankSyncSkipLog.TryParse(entry.Value));
    }
}
