using MediatR;
using MyMascada.Application.Common.Interfaces;
using MyMascada.Application.Features.Accounts.Services;

namespace MyMascada.Application.Features.Accounts.Commands;

public sealed record UpdateAccountMetadataCommand(Guid UserId, int AccountId, string? Name,
    string? Institution, string? Notes) : IRequest<bool>;

public sealed class UpdateAccountMetadataCommandHandler(IAccountRepository accounts, IAccountAccessService access)
    : IRequestHandler<UpdateAccountMetadataCommand, bool>
{
    public async Task<bool> Handle(UpdateAccountMetadataCommand request, CancellationToken cancellationToken)
    {
        var account = await AccountMetadataEditor.UpdateAsync(accounts, access, request.UserId, request.AccountId, account =>
        {
            if (request.Name is not null)
                account.Name = request.Name.Trim();
            if (request.Institution is not null)
                account.Institution = request.Institution.Trim();
            if (request.Notes is not null)
                account.Notes = request.Notes.Trim();
        }, cancellationToken);

        return account is not null;
    }
}
