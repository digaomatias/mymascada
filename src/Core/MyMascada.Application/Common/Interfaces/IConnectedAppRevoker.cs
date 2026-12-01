namespace MyMascada.Application.Common.Interfaces;

/// <summary>
/// Revokes every connected-app (OAuth connector, e.g. Claude) grant a user holds, together with
/// the tokens issued under them. Used when credentials change or the account is deleted.
/// </summary>
public interface IConnectedAppRevoker
{
    Task RevokeAllAsync(Guid userId, CancellationToken cancellationToken = default);
}
